import asyncio, io, base64, json
import httpx, pytest
from PIL import Image
from fastapi.testclient import TestClient
from server import app, model
from server.questions import Question, fingerprint


@pytest.fixture
def client(tmp_path, monkeypatch):
    monkeypatch.setattr(app, "HOME", tmp_path)
    monkeypatch.setenv("PRACTICE_ADMIN_PASSWORD", "correct-test-pw")
    with TestClient(app.api) as c:
        c.headers.update(auth(c, "admin", "correct-test-pw"))
        yield c


def auth(c, name, password):
    r = c.post("/api/login", json=dict(name=name, password=password))
    assert r.status_code == 200
    return {"Authorization": "Bearer " + r.json()["token"]}


def test_five_types_and_reorder(client):
    demo = client.get("/api/demo").json()
    assert len(demo) == 5
    for q in demo:
        q["options"].reverse()
        r = client.post("/api/resolve", json={"bank": 1, "question": q})
        assert r.status_code == 200 and r.json()["source"] == "题库"
        if q["type"] == "single":
            assert r.json()["answers"] == ["北京"]
            assert q["options"].index("北京") == 1
        if q["type"] == "multi":
            assert r.json()["answers"] == ["北京", "上海"]


def test_permissions(client):
    d = dict(name="alice", password="1234567", new=True)
    assert client.post("/api/users", json=dict(d, password="123456")).status_code == 400
    assert client.post("/api/users", json=d).status_code == 200
    headers = auth(client, "alice", d["password"])
    client.post("/api/bank", json={"name": "另一个科目"})
    assert len(client.get("/api/banks", headers=headers).json()) == 2
    assert "banks" not in client.get("/api/admin").json()["users"][0]
    assert client.get("/api/admin", headers=headers).status_code == 403
    assert client.post("/api/admin/agent-key", headers=headers).status_code == 403
    q = client.get("/api/demo").json()[0]
    assert (
        client.post(
            "/api/resolve", headers=headers, json=dict(question=q, bank=1)
        ).status_code
        == 200
    )
    assert (
        client.post(
            "/api/resolve", headers=headers, json=dict(question=q, bank=2)
        ).status_code
        == 503
    )
    client.post("/api/bank", json=dict(id=2, name="另一个科目", enabled=False))
    assert len(client.get("/api/banks", headers=headers).json()) == 1
    assert (
        client.post(
            "/api/resolve", headers=headers, json=dict(question=q, bank=2)
        ).status_code
        == 403
    )
    client.post("/api/users", json=dict(d, new=False, enabled=False, password=""))
    assert client.get("/api/banks", headers=headers).status_code == 401


def agent(client):
    key = client.post("/api/admin/agent-key").json()["token"]
    assert key not in client.get("/api/admin").text
    assert key != app.one("select digest from agent_key")[0]
    return {"Authorization": "Bearer " + key}


def test_import_scope_and_rotation(client):
    h = agent(client)
    assert client.get("/api/agent/banks").status_code == 401
    assert (
        client.get("/api/agent/banks", headers=h).json()
        == client.get("/api/banks").json()
    )
    assert client.get("/api/admin", headers=h).status_code == 401
    assert client.post("/api/remove/1", headers=h).status_code == 401
    assert client.post("/api/admin/agent-key", headers=h).status_code == 401
    new = agent(client)
    assert client.get("/api/agent/banks", headers=h).status_code == 401
    app.write("update agent_key set expires=0")
    assert client.get("/api/agent/banks", headers=new).status_code == 401
    new = agent(client)
    client.post("/api/admin/agent-key/revoke")
    assert client.get("/api/agent/banks", headers=new).status_code == 401


def test_import(client):
    h = agent(client)
    client.post("/api/bank", json={"name": "语文"})

    def upload(d):
        return client.post("/api/agent/questions", headers=h, json=d)

    for q in client.get("/api/demo").json():
        answers = client.post("/api/resolve", json=dict(question=q, bank=1)).json()[
            "answers"
        ]
        body = dict(bank=2, question=q, answers=answers)
        first = upload(body)
        assert first.json()["status"] == "created", first.text
        q["options"].reverse()
        answers.reverse()
        again = upload(body).json()
        assert again["status"] == "duplicate" and again["id"] == first.json()["id"]
        result = client.post("/api/resolve", json=dict(question=q, bank=2)).json()
        assert result["source"] == "题库" and result["answers"] == answers
    assert len(client.get("/api/questions?bank=2").json()) == 5
    q = client.get("/api/demo").json()[0]
    body = dict(bank=2, question=q, answers=["广州"])
    assert upload(body).status_code == 409
    assert client.post("/api/resolve", json=dict(question=q, bank=2)).json()[
        "answers"
    ] == ["北京"]
    assert upload(dict(body, answers=["B"])).status_code == 422
    assert upload(dict(body, question=dict(q, complete=False))).status_code == 422
    assert upload(dict(body, question=dict(q, noise=1))).status_code == 422
    assert upload([body, body]).status_code == 422
    assert upload(dict(body, bank=999)).status_code == 403
    client.post("/api/bank", json=dict(id=2, name="语文", enabled=False))
    assert upload(body).status_code == 403
    assert len(client.get("/api/agent/banks", headers=h).json()) == 1


def test_five_concurrent(client, monkeypatch):
    calls = []

    async def solve(c, q):
        calls.append(q)
        await asyncio.sleep(0.15)
        return dict(answers=["北京"], explanation="北京")

    monkeypatch.setattr(model, "solve", solve)
    monkeypatch.setitem(app.config, "key", "TEST")

    async def concurrent():
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app.api),
            base_url="http://test",
            headers=client.headers,
        ) as c:
            jobs = []
            for i in range(5):
                opts = ["南京", "东京", "上海", "台北"]
                opts.insert(i, "北京")
                q = dict(type="single", stem="测试中国首都", options=opts)
                jobs.append(c.post("/api/resolve", json=dict(bank=1, question=q)))
            replies = await asyncio.gather(*jobs)
            for idx, res in enumerate(replies):
                data = res.json()
                assert (
                    data["answers"] == ["北京"]
                    and data["question"]["options"][idx] == "北京"
                )
            assert sum(r.json()["source"] == "合并" for r in replies) == 4

    asyncio.run(concurrent())
    assert len(calls) == 1


def test_noise_and_differences(client):
    q = client.get("/api/demo").json()[0]
    q["stem"] = "中国的首都是哪里?"
    assert client.post("/api/resolve", json=dict(bank=1, question=q)).status_code == 200
    for s in ["中国的首都不是哪里？", "中国的首都01是哪里？"]:
        q["stem"] = s
        assert (
            client.post("/api/resolve", json=dict(bank=1, question=q)).status_code
            == 503
        )
    q["stem"] = "中国的首都是哪里？ 下一题"
    assert client.post("/api/resolve", json=dict(bank=1, question=q)).status_code == 422
    q["stem"] = "选择正确项"
    q["options"] = ["北京", "以上都对"]
    a = Question(**q)
    q["options"].reverse()
    assert fingerprint(a) != fingerprint(Question(**q))


def test_bad_answer_not_saved(client, monkeypatch):
    async def wrong(*args):
        return {"answers": ["C"]}

    monkeypatch.setattr(model, "invoke", wrong)
    monkeypatch.setitem(app.config, "key", "test")
    q = dict(type="single", stem="新的问题", options=["甲", "乙"])
    assert client.post("/api/resolve", json=dict(bank=1, question=q)).status_code == 422
    assert len(client.get("/api/questions?bank=1").json()) == 5
    assert not app.jobs


def test_image_to_bank(client, monkeypatch):
    calls = []

    async def vision(c, prompt, content):
        calls.append(content)
        return dict(
            stem="中国的首都是哪里？",
            type="single",
            options=["广州", "深圳", "北京", "上海"],
            complete=True,
            garbage="下一题",
        )

    monkeypatch.setattr(model, "invoke", vision)
    monkeypatch.setitem(app.config, "vision", True)
    b = io.BytesIO()
    Image.new("RGB", (100, 50), "white").save(b, "PNG")
    r = client.post(
        "/api/resolve", json=dict(bank=1, image=base64.b64encode(b.getvalue()).decode())
    ).json()
    assert (
        r["source"] == "题库"
        and r["answers"] == ["北京"]
        and "garbage" not in r["question"]
    )
    assert len(calls) == 1


def test_encrypted_config(client, monkeypatch):
    monkeypatch.setattr(model, "check_url", lambda url: None)
    cfg = dict(app.DEFAULT, key="private-test-secret", model="demo")
    assert client.post("/api/config", json=cfg).status_code == 200
    assert "private-test-secret" not in client.get("/api/admin").text
    assert b"private-test-secret" not in app.one("select secret from settings")[0]
    assert (
        client.post(
            "/api/config", json=dict(cfg, key="", base="https://example.com")
        ).status_code
        == 400
    )


def test_provider_protocol(monkeypatch):
    monkeypatch.setattr(model, "check_url", lambda u: None)

    async def post(self, url, json, headers):
        assert url == "https://example.com/v1/chat/completions"
        assert json["messages"][0]["role"] == "system"
        assert headers["Authorization"] == "Bearer test"
        return httpx.Response(
            200,
            request=httpx.Request("POST", url),
            json={"choices": [{"message": {"content": '{"answers":["北京"]}'}}]},
        )

    monkeypatch.setattr(httpx.AsyncClient, "post", post)
    r = asyncio.run(
        model.solve(
            dict(app.DEFAULT, base="https://example.com/v1", key="test", model="demo"),
            Question(type="single", stem="首都", options=["北京", "南京"]),
        )
    )
    assert r["answers"] == ["北京"]


def test_provider_reasoning_effort_defaults_and_values(monkeypatch):
    monkeypatch.setattr(model, "check_url", lambda u: None)
    seen = []

    async def post(self, url, json, headers):
        seen.append(json.get("reasoning_effort"))
        return httpx.Response(
            200,
            request=httpx.Request("POST", url),
            json={"choices": [{"message": {"content": '{"answers":["北京"]}'}}]},
        )

    monkeypatch.setattr(httpx.AsyncClient, "post", post)
    q = Question(type="single", stem="首都", options=["北京", "南京"])
    base = dict(app.DEFAULT, base="https://example.com/v1", key="test", model="demo")
    asyncio.run(model.solve(base, q))
    for effort in ("minimal", "low", "high", "max"):
        asyncio.run(model.solve(dict(base, effort=effort), q))
    # minimal omits the parameter entirely instead of sending "minimal".
    assert seen == ["low", None, "low", "high", "max"]
    with pytest.raises(Exception):
        asyncio.run(model.solve(dict(base, effort="medium"), q))


def test_upgrade_legacy_database(tmp_path, monkeypatch):

    monkeypatch.setattr(app, "HOME", tmp_path)
    monkeypatch.setenv("PRACTICE_ADMIN_PASSWORD", "correct-test-pw")
    with TestClient(app.api):
        app.write("alter table users add column banks text")
        app.write(
            "insert into users(name,password,banks) values(?,?,?)",
            "old",
            app.secret("test-old-user"),
            "[]",
        )
        app.write("pragma user_version=0")
        app.write("drop table agent_key")
        q = Question(type="blank", stem="冬天以后是（ ）。")
        app.write(
            "insert into questions(bank,exact,loose,question,result) values(1,?,?,?,?)",
            "legacy",
            "legacy",
            q.model_dump_json(),
            '{"answers":["春天"],"explanation":""}',
        )
    with TestClient(app.api) as c:
        h = auth(c, "old", "test-old-user")
        assert len(c.get("/api/banks", headers=h).json()) == 1
        r = c.post(
            "/api/resolve",
            headers=h,
            json=dict(bank=1, question=dict(type="blank", stem="冬天以后是____。")),
        )
        assert r.json()["answers"] == ["春天"]
        assert app.one("select count(*) from questions")[0] == 6


def test_agent_guide_examples(client):
    import json

    text = client.get("/static/AGENT.md").text
    examples = text.split("~~~jsonl")[1].split("~~~")[0]
    h = agent(client)
    for name in ("地理一", "地理二"):
        client.post("/api/bank", json=dict(name=name))
    items = [json.loads(line) for line in examples.strip().splitlines()]
    assert len(items) == 5
    for item in items:
        r = client.post("/api/agent/questions", headers=h, json=item)
        assert r.json()["status"] == "created"
    assert len(client.get("/api/questions?bank=3").json()) == 5


PANEL = dict(
    type="single",
    stem="执行___命令，可以设置浮动控制面板的颜色深浅。",
    options=["单位与标尺", "用户界面", "常规", "性能"],
)


def import_panel(client):
    payload = dict(
        bank=1, question=PANEL, answers=["用户界面"], explanation="题库原解析"
    )
    response = client.post("/api/agent/questions", headers=agent(client), json=payload)
    assert response.json()["status"] == "created"
    return response.json()["id"]


def test_retrieve_fragments_without_weakening_import(client):
    import_panel(client)
    for stem in (
        PANEL["stem"],
        "第12题 执行什么命令，可以设置浮动控制面板的颜色深浅。",
        "执行（ ）命令，可以设置浮动",
        "执行哪个命令可以设置浮动控制面板的颜色深浅?",
        "设置浮动控制面板的颜色深浅。",
        "浮动控制面板",
        "  浮动 控制 面板的颜色  ",
        "设置浮动控制面版的颜色深浅。",  # one OCR substitution
    ):
        for kind in ("stem", "single", "short", "blank"):
            body = dict(bank=1, question=dict(stem=stem, type=kind, options=[]))
            response = client.post("/api/resolve", json=body)
            assert response.status_code == 200, (body, response.text)
            data = response.json()
            assert data["source"] == "题库" and data["answers"] == ["用户界面"]
            assert data["question"]["stem"] == PANEL["stem"]
            assert data["question"]["options"] == PANEL["options"]
            assert data["options_from_bank"] and "ai_answers" not in data
    bad = dict(type="single", stem=PANEL["stem"], options=[])
    for question in (bad, dict(bad, type="stem")):
        payload = dict(bank=1, question=question, answers=["用户界面"])
        assert (
            client.post(
                "/api/agent/questions", headers=agent(client), json=payload
            ).status_code
            == 422
        )
    assert app.one("select count(*) from questions")[0] == 6


def test_no_false_fragment_or_wrong_option_order(client, monkeypatch):
    import_panel(client)
    client.post("/api/bank", json={"name": "另一科"})
    monkeypatch.setitem(app.config, "key", "test")

    async def never(*args):
        pytest.fail("Unresolved fragments must not be sent to AI or stored")

    monkeypatch.setattr(model, "solve", never)
    for stem in (
        "设置",
        "执行什么命令，可以",
        "不能设置浮动控制面板的颜色深浅",
        "下列说法正确的是",
        "与本题完全无关的文字",
    ):
        response = client.post(
            "/api/resolve", json=dict(bank=1, question=dict(stem=stem))
        )
        assert response.status_code == 422, (stem, response.text)
    assert (
        client.post(
            "/api/resolve", json=dict(bank=2, question=dict(stem="浮动控制面板"))
        ).status_code
        == 422
    )
    monkeypatch.setitem(app.config, "key", "")
    bad = dict(PANEL, options=["设置", "添加", "删除", "用户界面"])
    assert (
        client.post("/api/resolve", json=dict(bank=1, question=bad)).status_code == 503
    )
    assert app.one("select count(*) from questions")[0] == 6


def test_independent_ai_comparison_reordered_and_stem_only(client, monkeypatch):
    qid = import_panel(client)
    original = app.one("select result from questions where id=?", qid)[0]
    calls = []

    async def solve(c, q):
        calls.append(q)
        return dict(
            answers=["用户界面" if len(calls) == 1 else "常规"],
            explanation="另一份解析",
        )

    monkeypatch.setattr(model, "solve", solve)
    monkeypatch.setitem(app.config, "key", "test")
    result = client.post(
        "/api/resolve",
        json=dict(bank=1, question=dict(stem="设置浮动控制面板的颜色深浅。")),
    ).json()
    assert result["answers_match"] is True
    assert result["answers"] == result["ai_answers"] == ["用户界面"]
    assert calls[0].stem == PANEL["stem"] and calls[0].options == PANEL["options"]
    changed = dict(
        PANEL,
        stem="执行什么命令，可以设置浮动控制面板的颜色深浅？",
        options=PANEL["options"][::-1],
    )
    result = client.post("/api/resolve", json=dict(bank=1, question=changed)).json()
    assert result["answers_match"] is False and not result["options_from_bank"]
    assert result["answers"] == ["用户界面"] and result["ai_answers"] == ["常规"]
    assert (
        result["ai_explanation"] == "另一份解析"
        and result["explanation"] == "题库原解析"
    )
    assert calls[1].options == result["question"]["options"] == changed["options"]
    assert app.one("select result from questions where id=?", qid)[0] == original
    assert app.one("select count(*) from questions")[0] == 6
    assert not app.jobs


def test_ai_error_keeps_bank_answer(client, monkeypatch):
    monkeypatch.setitem(app.config, "key", "TEST")
    for error in (
        app.HTTPException(504, "模型超时"),
        ValueError("无效的选项"),
        TimeoutError(),
    ):

        async def fail(*args):
            raise error

        monkeypatch.setattr(model, "solve", fail)
        result = client.post(
            "/api/resolve", json=dict(bank=1, question=dict(stem="中国的首都"))
        ).json()
        assert result["answers"] == ["北京"] and "ai_answers" not in result
        assert result["source"] == "题库"
        assert not app.jobs


def test_multi_judge_blank_and_short_comparison(client, monkeypatch):
    answers = iter(
        [
            ["北京", "上海"],
            ["正确"],
            ["21"],
            ["绿色植物利用光能，把二氧化碳和水转化为有机物并释放氧气"],
        ]
    )

    async def reply(*args):
        return dict(answers=next(answers))

    monkeypatch.setattr(model, "invoke", reply)
    monkeypatch.setitem(app.config, "key", "TEST")
    multi, judge, blank, short = client.get("/api/demo").json()[1:]
    judge["options"] = ["错", "对"]
    for question, same in [(multi, True), (judge, True), (blank, False), (short, True)]:
        result = client.post(
            "/api/resolve", json=dict(bank=1, question=question)
        ).json()
        assert result["answers_match"] == same, result
        if question == judge:
            assert result["answers"] == result["ai_answers"] == ["对"]
    assert app.one("select count(*) from questions")[0] == 5


def test_image_only_stem_and_no_guessing(client, monkeypatch):
    import_panel(client)

    async def extract(*args):
        return dict(stem="浮动控制面板", type="stem", options=[], complete=False)

    monkeypatch.setattr(model, "invoke", extract)
    monkeypatch.setitem(app.config, "vision", True)
    b = io.BytesIO()
    Image.new("RGB", (50, 50), "white").save(b, "PNG")
    payload = dict(bank=1, image=base64.b64encode(b.getvalue()).decode())
    r = client.post("/api/resolve", json=payload)
    assert r.json()["answers"] == ["用户界面"]

    async def incomplete(*args):
        return dict(stem=PANEL["stem"], type="single", options=["A"], complete=False)

    monkeypatch.setattr(model, "invoke", incomplete)
    r = client.post("/api/resolve", json=payload)
    assert r.status_code == 422 and r.json()["detail"] == "截图内未包含题目"

    async def blank(*args):
        return dict(stem="", type="stem", options=[], complete=False)

    monkeypatch.setattr(model, "invoke", blank)
    r = client.post("/api/resolve", json=payload)
    assert r.status_code == 422 and r.json()["detail"] == "截图内未包含题目"

    async def fragment(*args):
        return dict(stem="完全不在题库中的片段", type="stem", options=[], complete=False)

    monkeypatch.setattr(model, "invoke", fragment)
    r = client.post("/api/resolve", json=payload)
    assert r.status_code == 422 and r.json()["detail"] == "截图内未包含题目"


def test_ambiguous_stem_and_specific_context(client):
    for prefix, ans in [("春季", "甲"), ("夏季", "乙")]:
        app.save(
            1,
            Question(
                type="single",
                stem=prefix + "观测水温变化如何记录？",
                options=["甲", "乙"],
            ),
            dict(answers=[ans]),
        )
    r = client.post(
        "/api/resolve", json=dict(bank=1, question=dict(stem="观测水温变化"))
    )
    assert r.status_code == 422 and "补充" in r.json()["detail"]
    r = client.post(
        "/api/resolve", json=dict(bank=1, question=dict(stem="夏季观测水温变化"))
    )
    assert r.json()["answers"] == ["乙"]


def test_concurrent_bank_reviews_merge_and_keep_each_page_order(client, monkeypatch):
    calls = []

    async def solve(c, q):
        calls.append(q)
        await asyncio.sleep(0.1)
        return dict(answers=["广州"], explanation="")

    monkeypatch.setattr(model, "solve", solve)
    monkeypatch.setitem(app.config, "key", "test")

    async def concurrent():
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app.api),
            base_url="http://test",
            headers=client.headers,
        ) as c:
            q = (await c.get("/api/demo")).json()[0]
            options = q["options"]
            questions = [
                dict(q, options=options[i:] + options[:i]) for i in range(len(options))
            ]
            replies = await asyncio.gather(
                *(
                    c.post("/api/resolve", json=dict(bank=1, question=question))
                    for question in questions
                )
            )
            for req, r in zip(questions, replies, strict=True):
                data = r.json()
                assert data["answers"] == ["北京"] and data["ai_answers"] == ["广州"]
                assert data["answers_match"] is False
                assert data["question"]["options"] == req["options"]

    asyncio.run(concurrent())
    assert len(calls) == 1 and not app.jobs


def test_fragment_values_and_negation_boundaries():
    from server.matching import core, stem_score, same_answer

    for snippet, stored in (
        ("1000米", "1千米等于1000米。"),
        ("在标准大气压下", "在标准大气压下，水的沸点为100摄氏度。"),
        ("可再生能源", "下列哪一项不属于可再生能源？"),
        ("比较公共交通", "请举例比较公共交通和自驾的不同影响。"),
    ):
        assert stem_score(core(snippet), core(stored)) > 0
    for snippet, stored in (
        ("长度为15厘米的线段有几条", "长度为15毫米的线段有几条"),
        ("长度是150厘米", "长度是1500厘米"),
        ("正确的选项是", "不正确的选项是"),
        ("设置浮动控制面板的颜色深浅", "不能设置浮动控制面板的颜色深浅"),
        ("5kg的重物", "15kg的重物"),
        ("应当如何计算3+4的结果", "应当如何计算3-4的结果"),
        ("水温达到10", "水温达到100摄氏度"),
        ("回答这道题时选择错误的表述", "回答这道题时选择正确的表述"),
    ):
        assert stem_score(core(snippet), core(stored)) == 0, (snippet, stored)
    q = Question(type="blank", stem="甲为___，乙为___。")
    assert same_answer(q, ["１２", "３"], ["12", "3"])
    assert not same_answer(q, ["12", "3"], ["3", "12"])
    assert not same_answer(q, ["-12", "3"], ["12", "3"])


def test_legacy_prompt_upgrade_only_for_defaults(tmp_path, monkeypatch):
    monkeypatch.setattr(app, "HOME", tmp_path)
    monkeypatch.setenv("PRACTICE_ADMIN_PASSWORD", "correct-test-pw")
    monkeypatch.setattr(model, "check_url", lambda url: None)
    defaults = [app.V014_EXTRACT, app.V030_EXTRACT, app.V031_EXTRACT]
    for prompt in [*defaults, "只按此自定义说明提取练习题目。"]:
        with TestClient(app.api) as c:
            c.headers.update(auth(c, "admin", "correct-test-pw"))
            cfg = dict(app.DEFAULT, key="test", model="demo", extract=prompt)
            assert c.post("/api/config", json=cfg).status_code == 200
        with TestClient(app.api):
            assert app.config["extract"] == (
                app.EXTRACT if prompt in defaults else prompt
            )


def test_import_during_ai_solve_is_never_overwritten(client, monkeypatch):
    async def solve(c, q):
        app.save(1, q, dict(answers=["用户界面"], explanation="刚导入的原题"))
        return dict(answers=["常规"], explanation="AI解析")

    monkeypatch.setattr(model, "solve", solve)
    monkeypatch.setitem(app.config, "key", "mock")
    result = client.post("/api/resolve", json=dict(bank=1, question=PANEL)).json()
    assert result["source"] == "题库" and result["answers_match"] is False
    assert result["answers"] == ["用户界面"] and result["ai_answers"] == ["常规"]
    assert app.one("select count(*) from questions")[0] == 6
    assert app.lookup(1, Question(**PANEL)).result["answers"] == ["用户界面"]


def test_search_one_bank_of_two_hundred(client):
    client.post("/api/bank", json={"name": "设计练习"})
    app.save(2, Question(**PANEL), dict(answers=["用户界面"]))
    for i in range(199):
        question = Question(
            **dict(PANEL, stem=f"设置浮动控制面板第{i + 1}个按钮的快捷键。")
        )
        app.save(2, question, dict(answers=["性能"]))
    assert app.one("select count(*) from questions where bank=2")[0] == 200
    r = client.post(
        "/api/resolve",
        json=dict(bank=2, question=dict(stem="设置浮动控制面板的颜色深浅。")),
    )
    assert (
        r.json()["answers"] == ["用户界面"]
        and r.json()["question"]["stem"] == PANEL["stem"]
    )


def test_ai_letter_comparison_uses_the_model_input_order(client, monkeypatch):
    import_panel(client)
    answers = iter([["Ｂ"], ["B. 常规"], ["C、常规"], ["F"], ["B", "A"]])

    async def reply(*args):
        return dict(answers=next(answers))

    monkeypatch.setattr(model, "invoke", reply)
    monkeypatch.setitem(app.config, "key", "test")
    for options, expected in (
        ([], True),
        (PANEL["options"][::-1], False),
        (PANEL["options"][::-1], None),  # label and answer text disagree
        (PANEL["options"], None),  # label outside the given options
    ):
        q = dict(PANEL, options=options)
        result = client.post("/api/resolve", json=dict(bank=1, question=q)).json()
        assert result["answers"] == ["用户界面"]
        assert result.get("answers_match") is expected
        if expected is False:
            assert result["ai_answers"] == ["常规"]
        if expected is None:
            assert "ai_answers" not in result
    multi = client.get("/api/demo").json()[1]
    data = client.post("/api/resolve", json=dict(bank=1, question=multi)).json()
    assert data["answers_match"] and data["ai_answers"] == ["上海", "北京"]


@pytest.mark.parametrize("review", ["广州", "北京", None])
def test_progressive_image_answers(client, monkeypatch, review):
    import json

    calls = []

    async def fake(config, prompt, content):
        if isinstance(content, list):
            calls.append("image")
            return dict(type="stem", stem="中国的首都", options=[], complete=False)
        calls.append("solve")
        assert "answers" not in json.loads(content)
        if review is None:
            raise app.HTTPException(504, "模拟超时")
        return dict(answers=[review])

    monkeypatch.setattr(model, "invoke", fake)
    monkeypatch.setitem(app.config, "key", "test")
    monkeypatch.setitem(app.config, "vision", True)
    b = io.BytesIO()
    Image.new("RGB", (120, 80), "white").save(b, "PNG")
    data = dict(bank=1, progressive=True, image=base64.b64encode(b.getvalue()).decode())
    r = client.post("/api/resolve", json=data)
    assert r.headers["content-type"].startswith("application/x-ndjson")
    assert r.headers["x-accel-buffering"] == "no"
    first, last = map(json.loads, r.text.splitlines())
    assert first["review_pending"] and "ai_answers" not in first
    assert first["answers"] == last["answers"] == ["北京"]
    assert first["options_from_bank"] and first["question"] == last["question"]
    assert (
        first["submitted_question"]["stem"]
        == last["submitted_question"]["stem"]
        == "中国的首都"
    )
    assert 0 < first["match_score"] == last["match_score"] <= 1
    assert not last.get("review_pending")
    if review is None:
        assert "ai_answers" not in last
    else:
        assert last["answers_match"] == (review == "北京")
        assert last["ai_answers"] == [review]
    assert calls == ["image", "solve"]


def test_progressive_no_bank_answer_keeps_single_response(client, monkeypatch):
    async def answer(c, q):
        return dict(answers=["甲"], explanation="")

    monkeypatch.setattr(model, "solve", answer)
    monkeypatch.setitem(app.config, "key", "test")
    data = dict(
        bank=1,
        progressive=True,
        question=dict(type="single", stem="全新例题", options=["甲", "乙"]),
    )
    r = client.post("/api/resolve", json=data)
    assert r.json()["answers"] == ["甲"] and r.json()["source"] == "AI"
    data["question"] = dict(type="stem", stem="不存在的片段")
    assert client.post("/api/resolve", json=data).status_code == 422


def test_fetch_and_list_selectable_models(client, monkeypatch):
    monkeypatch.setattr(model, "check_url", lambda url: None)
    seen = {}

    async def fake_models(base, key, timeout=20):
        seen.update(base=base, key=key)
        return ["model-a", "model-b"]

    monkeypatch.setattr(model, "list_models", fake_models)
    r = client.post(
        "/api/admin/models",
        json={"base": "https://provider.example/v1", "key": "sk-new"},
    )
    assert r.status_code == 200 and r.json()["models"] == ["model-a", "model-b"]
    assert seen == {"base": "https://provider.example/v1", "key": "sk-new"}
    assert (
        client.post(
            "/api/admin/models",
            json={"base": "https://other.example/v1", "key": ""},
        ).status_code
        == 400
    )
    cfg = dict(
        app.DEFAULT,
        key="sk-existing",
        base="https://provider.example/v1",
        model="model-a",
        models=["model-a", "model-b"],
    )
    assert client.post("/api/config", json=cfg).status_code == 200
    assert client.get("/api/models").json() == {
        "models": ["model-a", "model-b"],
        "default": "model-a",
        "configured": True,
        "efforts": ["minimal", "low", "high", "max"],
        "default_effort": "low",
    }
    client.post(
        "/api/users",
        json=dict(name="alice", password="1234567", new=True),
    )
    h = auth(client, "alice", "1234567")
    assert client.get("/api/models", headers=h).json()["models"] == [
        "model-a",
        "model-b",
    ]
    assert client.post("/api/admin/models", headers=h, json={}).status_code == 403
    # The default model is always selectable even if omitted from models.
    cfg["model"] = "model-c"
    cfg["models"] = ["model-a"]
    assert client.post("/api/config", json=cfg).status_code == 200
    assert client.get("/api/models").json()["models"] == ["model-c", "model-a"]


def test_resolve_uses_selected_model_without_merging_across_models(
    client, monkeypatch
):
    calls = []

    async def solve(c, q):
        calls.append(c["model"])
        await asyncio.sleep(0.05)
        return dict(answers=["甲"], explanation="")

    monkeypatch.setattr(model, "solve", solve)
    monkeypatch.setitem(app.config, "key", "test")
    monkeypatch.setitem(app.config, "model", "model-a")
    monkeypatch.setitem(app.config, "models", ["model-a", "model-b"])
    q = dict(type="single", stem="跨模型并发题", options=["甲", "乙"])
    bad = client.post(
        "/api/resolve", json=dict(bank=1, question=dict(q, stem="不允许的模型"), model="unknown")
    )
    assert bad.status_code == 422

    async def concurrent():
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app.api),
            base_url="http://test",
            headers=client.headers,
        ) as c:
            replies = await asyncio.gather(
                c.post("/api/resolve", json=dict(bank=1, question=q, model="model-a")),
                c.post("/api/resolve", json=dict(bank=1, question=q, model="model-b")),
            )
            assert all(r.status_code == 200 for r in replies)
            assert all(r.json()["answers"] == ["甲"] for r in replies)

    asyncio.run(concurrent())
    assert sorted(calls) == ["model-a", "model-b"]
    # Omitting model follows the configured default.
    r = client.post("/api/resolve", json=dict(bank=1, question=q))
    assert r.status_code == 200 and calls[-1] == "model-a"


def test_resolve_reasoning_effort_default_validation_and_jobs(client, monkeypatch):
    calls = []

    async def solve(c, q):
        calls.append((c["model"], c["effort"]))
        await asyncio.sleep(0.05)
        return dict(answers=["甲"], explanation="")

    monkeypatch.setattr(model, "solve", solve)
    monkeypatch.setitem(app.config, "key", "test")
    monkeypatch.setitem(app.config, "model", "model-a")
    monkeypatch.setitem(app.config, "models", ["model-a", "model-b"])
    q = dict(type="single", stem="思考强度并发题", options=["甲", "乙"])
    for bad in ("medium", "none", "xhigh"):
        r = client.post(
            "/api/resolve", json=dict(bank=1, question=dict(q, stem="思考强度坏值"), effort=bad)
        )
        assert r.status_code == 422

    async def concurrent():
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app.api),
            base_url="http://test",
            headers=client.headers,
        ) as c:
            replies = await asyncio.gather(
                c.post("/api/resolve", json=dict(bank=1, question=q)),
                c.post("/api/resolve", json=dict(bank=1, question=q, effort="low")),
                c.post("/api/resolve", json=dict(bank=1, question=q, effort="high")),
                c.post("/api/resolve", json=dict(bank=1, question=q, effort="MAX")),
            )
            assert all(r.status_code == 200 for r in replies)
            assert all(r.json()["answers"] == ["甲"] for r in replies)

    asyncio.run(concurrent())
    # Default and explicit low share a job; high and max solve separately.
    assert sorted(calls) == [
        ("model-a", "high"),
        ("model-a", "low"),
        ("model-a", "max"),
    ]
    # The same effort set applies to every selectable model.
    r = client.post(
        "/api/resolve",
        json=dict(bank=1, question=dict(q, stem="思考强度第二模型"), model="model-b", effort="max"),
    )
    assert r.status_code == 200 and calls[-1] == ("model-b", "max")


def test_models_list_opens_efforts_for_every_model(client, monkeypatch):
    monkeypatch.setitem(app.config, "key", "sk-existing")
    monkeypatch.setitem(app.config, "model", "model-a")
    monkeypatch.setitem(app.config, "models", ["model-a", "model-b"])
    r = client.get("/api/models").json()
    assert r["models"] == ["model-a", "model-b"]
    assert r["efforts"] == ["minimal", "low", "high", "max"] and r["default_effort"] == "low"


def test_short_history_actions_are_independent_of_bank(client, monkeypatch):
    import json

    q = client.get("/api/demo").json()[4]
    before = app.rows("select * from questions order by id")
    calls = []

    async def fake(cfg, prompt, content):
        assert cfg["model"] == "study" and cfg["effort"] == "high"
        data = json.loads(content)
        calls.append(data)
        if "answer" in data:
            assert "在这个答案基础上缩写一下" in prompt and "1.xxx2.xxx" in prompt
            assert data["question"]["stem"] == q["stem"]
            assert data["answer"] == "当前显示的 AI 正文"
            assert "explanation" not in data
            return {"answers": ["1. 吸收光能\n2. 释放氧气"]}
        assert data["stem"] == q["stem"] and "answers" not in data
        return {"answers": [f"第 {len(calls)} 次作答"], "explanation": "本次解析"}

    monkeypatch.setattr(model, "invoke", fake)
    app.config.update(key="test", model="default", models=["study"])
    data = dict(bank=1, question=q, model="study", effort="HIGH", action="refresh")
    url = "/api/short-answer"
    r = client.post(url, json=dict(data, action="shorten", answer="当前显示的 AI 正文"))
    assert r.status_code == 200 and r.json()["source"] == "AI"
    assert r.json()["answers"] == ["1. 吸收光能\n2. 释放氧气"]
    for n in [2, 3]:
        r = client.post(url, json=data)
        assert r.json()["answers"] == [f"第 {n} 次作答"]
        assert r.json()["explanation"] == "本次解析"
    data["question"] = {"type": "short", "stem": "尚未入库的新简答题"}
    monkeypatch.setattr(
        model, "solve", lambda *_: asyncio.sleep(0, result={"answers": ["新回答"]})
    )
    assert client.post(url, json=data).json()["answers"] == ["新回答"]
    assert app.rows("select * from questions order by id") == before
    assert len(calls) == 3 and not app.jobs


def test_short_history_validates_access_and_input(client, monkeypatch):
    demo = client.get("/api/demo").json()
    data = dict(bank=1, question=demo[4], action="refresh")
    url = "/api/short-answer"
    assert client.post(url, headers={"Authorization": ""}, json=data).status_code == 401
    assert client.post(url, json=data).status_code == 503
    app.config.update(key="test", model="study")
    for change in [
        dict(action="other"),
        dict(question=demo[0]),
        dict(question={"type": "stem", "stem": "简述光合作用"}),
        dict(model="hidden"),
        dict(effort="other"),
        dict(prompt="自定义指令"),
        dict(answer="不应带上旧答案"),
        dict(action="shorten"),
        dict(action="shorten", answer="  "),
        dict(action="shorten", answer="字" * 8001),
    ]:
        assert client.post(url, json=data | change).status_code == 422
    assert client.post(url, json=dict(data, bank=42)).status_code == 403

    async def invalid(*_):
        return {"answers": [""]}

    monkeypatch.setattr(model, "invoke", invalid)
    assert client.post(url, json=data).status_code == 502
    r = client.post(url, json=dict(data, action="shorten", answer="原文"))
    assert r.status_code == 502 and "原文" not in r.text

    async def disable(*_):
        app.write("update banks set enabled=0 where id=1")
        return {"answers": ["不再有权查看"]}

    monkeypatch.setattr(model, "invoke", disable)
    r = client.post(url, json=data)
    assert r.status_code == 403 and "不再有权查看" not in r.text
    assert client.post(url, json=data).status_code == 403


def test_provider_chat_payload_and_image(monkeypatch):
    monkeypatch.setattr(model, "check_url", lambda u: None)
    seen = []

    async def post(self, url, json, headers):
        seen.append((url, json, headers))
        return httpx.Response(
            200,
            request=httpx.Request("POST", url),
            json={
                "choices": [
                    {"message": {"content": [{"type": "text", "text": "你好"}]}, "finish_reason": "stop"}
                ],
                "usage": {"prompt_tokens": 9, "completion_tokens": 2},
            },
        )

    monkeypatch.setattr(httpx.AsyncClient, "post", post)
    cfg = dict(
        app.DEFAULT,
        base="https://example.com/v1",
        key="test",
        model="demo",
        effort="high",
        vision=True,
    )
    png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="
    text, usage, finish = asyncio.run(
        model.chat(
            cfg,
            [
                {"role": "assistant", "text": "上一条", "images": []},
                {"role": "user", "text": "看这张图", "images": [png]},
            ],
        )
    )
    assert text == "你好" and usage["prompt_tokens"] == 9 and finish == "stop"
    url, body, headers = seen[0]
    assert url == "https://example.com/v1/chat/completions"
    assert body["max_tokens"] == 384000
    assert body["reasoning_effort"] == "high"
    assert headers["Authorization"] == "Bearer test"
    assert body["messages"][0] == {"role": "assistant", "content": "上一条"}
    assert body["messages"][1]["content"][0] == {"type": "text", "text": "看这张图"}
    assert body["messages"][1]["content"][1]["image_url"]["url"] == png


def test_chat_validation_context_and_provider_selection(client, monkeypatch):
    monkeypatch.setitem(app.config, "key", "sk-test")
    monkeypatch.setitem(app.config, "model", "model-a")
    monkeypatch.setitem(app.config, "models", ["model-a", "model-b"])
    monkeypatch.setitem(app.config, "vision", True)
    seen = []

    async def fake_chat(cfg, messages):
        seen.append((cfg, messages))
        return "模型回复", {"prompt_tokens": 12}, "stop"

    monkeypatch.setattr(model, "chat", fake_chat)
    r = client.post(
        "/api/chat",
        json={
            "messages": [
                {"role": "user", "text": "第一问", "images": []},
                {"role": "assistant", "text": "第一答", "images": []},
                {"role": "user", "text": "第二问", "images": []},
            ],
            "model": "model-b",
            "effort": "max",
        },
    )
    assert r.status_code == 200, r.text
    data = r.json()
    assert data["content"] == "模型回复"
    assert data["role"] == "assistant" and data["model"] == "model-b"
    assert data["effort"] == "max" and data["truncated"] == 0
    assert data["context_limit"] == 1000000 and data["max_output"] == 384000
    cfg, messages = seen[0]
    assert cfg["model"] == "model-b" and cfg["effort"] == "max"
    assert [m["text"] for m in messages] == ["第一问", "第一答", "第二问"]

    bad = dict(messages=[{"role": "assistant", "text": "只有回答", "images": []}])
    assert client.post("/api/chat", json=bad).status_code == 422
    empty = dict(messages=[{"role": "user", "text": "  ", "images": []}])
    assert client.post("/api/chat", json=empty).status_code == 422
    assert (
        client.post(
            "/api/chat",
            json=dict(text=None, messages=[{"role": "user", "text": "你好", "images": []}], effort="medium"),
        ).status_code
        == 422
    )
    assert (
        client.post(
            "/api/chat",
            json={
                "messages": [{"role": "user", "text": "你好", "images": []}],
                "model": "unknown",
            },
        ).status_code
        == 422
    )
    assert (
        client.post(
            "/api/chat",
            headers={"Authorization": "Bearer invalid"},
            json={"messages": [{"role": "user", "text": "你好", "images": []}]},
        ).status_code
        == 401
    )

    # Images require the vision switch and are validated/re-encoded as data URLs.
    png = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="
    client.post(
        "/api/chat",
        json={"messages": [{"role": "user", "text": "", "images": [png]}]},
    )
    assert seen[-1][1][-1]["images"] == [png]
    monkeypatch.setitem(app.config, "vision", False)
    assert (
        client.post(
            "/api/chat",
            json={"messages": [{"role": "user", "text": "", "images": [png]}]},
        ).status_code
        == 403
    )
    monkeypatch.setitem(app.config, "vision", True)
    assert (
        client.post(
            "/api/chat",
            json={
                "messages": [
                    {"role": "user", "text": "坏图", "images": ["data:text/plain;base64,aGk="]}
                ]
            },
        ).status_code
        == 422
    )

    # Older messages beyond the context limit are dropped, keeping the newest.
    monkeypatch.setattr(model, "CHAT_CONTEXT", 60)
    long_messages = [
        {"role": "user" if i % 2 == 0 else "assistant", "text": "字" * 60, "images": []}
        for i in range(4)
    ]
    long_messages.append({"role": "user", "text": "最后的问题", "images": []})
    r = client.post("/api/chat", json={"messages": long_messages})
    assert r.status_code == 200, r.text
    data = r.json()
    assert data["truncated"] == 4
    cfg, messages = seen[-1]
    assert messages == [{"role": "user", "text": "最后的问题", "images": []}]
    assert data["context_tokens"] == len("最后的问题")
    # Missing model configuration is a 503, not a provider call.
    monkeypatch.setitem(app.config, "key", "")
    assert (
        client.post(
            "/api/chat", json={"messages": [{"role": "user", "text": "你好", "images": []}]}
        ).status_code
        == 503
    )


def test_chat_stream_parses_reasoning_content(monkeypatch):
    monkeypatch.setattr(model, "check_url", lambda u: None)
    seen = {}
    sse = [
        'data: {"choices":[{"delta":{"reasoning_content":"先想"}}]}',
        'data: {"choices":[{"delta":{"reasoning_content":"一下"}}]}',
        'data: {"choices":[{"delta":{"content":"答案"}}]}',
        'data: {"choices":[{"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":3}}',
        "data: [DONE]",
    ]

    class FakeResponse:
        headers = {"content-type": "text/event-stream"}

        def raise_for_status(self):
            pass

        async def aiter_lines(self):
            for line in sse:
                yield line

    class FakeStream:
        async def __aenter__(self):
            return FakeResponse()

        async def __aexit__(self, *args):
            return False

    class FakeClient:
        def __init__(self, *args, **kwargs):
            pass

        async def __aenter__(self):
            return self

        async def __aexit__(self, *args):
            return False

        def stream(self, method, url, json, headers):
            seen.update(url=url, json=json, headers=headers)
            return FakeStream()

    monkeypatch.setattr(model.httpx, "AsyncClient", FakeClient)
    cfg = dict(
        app.DEFAULT,
        base="https://example.com/v1",
        key="test",
        model="demo",
        effort="max",
        vision=True,
    )

    async def collect():
        return [
            item
            async for item in model.chat_stream(
                cfg, [{"role": "user", "text": "问题", "images": []}]
            )
        ]

    events = asyncio.run(collect())
    assert seen["url"] == "https://example.com/v1/chat/completions"
    assert seen["json"]["stream"] is True
    assert seen["json"]["max_tokens"] == 384000
    assert seen["json"]["reasoning_effort"] == "max"
    assert [x["type"] for x in events] == ["reasoning", "reasoning", "content", "done"]
    assert events[0]["delta"] == "先想" and events[1]["delta"] == "一下"
    assert events[2]["delta"] == "答案"
    assert events[-1]["content"] == "答案"
    assert events[-1]["reasoning"] == "先想一下"
    assert events[-1]["usage"] == {"prompt_tokens": 3}
    assert events[-1]["finish_reason"] == "stop"


def test_chat_endpoint_streams_ndjson_and_errors(client, monkeypatch):
    monkeypatch.setitem(app.config, "key", "sk-test")
    monkeypatch.setitem(app.config, "model", "model-a")
    monkeypatch.setitem(app.config, "models", ["model-a", "model-b"])

    async def fake_stream(cfg, messages):
        yield {"type": "reasoning", "delta": "原始思考"}
        yield {"type": "content", "delta": "回答"}
        yield {
            "type": "done",
            "content": "回答",
            "reasoning": "原始思考",
            "usage": None,
            "finish_reason": "stop",
        }

    monkeypatch.setattr(model, "chat_stream", fake_stream)
    r = client.post(
        "/api/chat",
        json={
            "messages": [{"role": "user", "text": "你好", "images": []}],
            "model": "model-b",
            "effort": "high",
            "stream": True,
        },
    )
    assert r.status_code == 200
    assert r.headers["content-type"].startswith("application/x-ndjson")
    lines = [json.loads(x) for x in r.text.splitlines() if x.strip()]
    assert [x["type"] for x in lines] == ["meta", "reasoning", "content", "done"]
    assert lines[0]["model"] == "model-b" and lines[0]["effort"] == "high"
    assert lines[0]["context_limit"] == 1000000 and lines[0]["max_output"] == 384000
    assert lines[1]["delta"] == "原始思考" and lines[2]["delta"] == "回答"
    assert lines[3]["content"] == "回答" and lines[3]["reasoning"] == "原始思考"

    async def broken(cfg, messages):
        if False:
            yield
        raise model.HTTPException(502, "模型接口返回 500，请检查配置和额度")

    monkeypatch.setattr(model, "chat_stream", broken)
    r = client.post(
        "/api/chat",
        json={"messages": [{"role": "user", "text": "你好", "images": []}], "stream": True},
    )
    assert r.status_code == 200
    lines = [json.loads(x) for x in r.text.splitlines() if x.strip()]
    assert lines[0]["type"] == "meta"
    assert lines[-1] == {"type": "error", "detail": "模型接口返回 500，请检查配置和额度"}


def test_chat_stream_minimal_omits_effort(monkeypatch):
    monkeypatch.setattr(model, "check_url", lambda u: None)
    seen = {}

    class FakeResponse:
        headers = {"content-type": "application/json"}

        def raise_for_status(self):
            pass

        async def aread(self):
            return json.dumps(
                {"choices": [{"message": {"content": "好的"}, "finish_reason": "stop"}]}
            ).encode()

    class FakeStream:
        async def __aenter__(self):
            return FakeResponse()

        async def __aexit__(self, *args):
            return False

    class FakeClient:
        def __init__(self, *args, **kwargs):
            pass

        async def __aenter__(self):
            return self

        async def __aexit__(self, *args):
            return False

        def stream(self, method, url, json, headers):
            seen.update(json=json)
            return FakeStream()

    monkeypatch.setattr(model.httpx, "AsyncClient", FakeClient)
    cfg = dict(
        app.DEFAULT,
        base="https://example.com/v1",
        key="test",
        model="demo",
        effort="minimal",
    )
    events = asyncio.run(
        _collect(
            model.chat_stream(cfg, [{"role": "user", "text": "问题", "images": []}])
        )
    )
    assert seen["json"]["stream"] is True
    assert "reasoning_effort" not in seen["json"]
    assert [x["type"] for x in events] == ["content", "done"]
    assert events[-1]["content"] == "好的"


async def _collect(gen):
    return [item async for item in gen]


def test_global_lookup_is_scoped_and_invalidated(client):
    assert client.post("/api/bank", json=dict(name="图形设计")).is_success
    request = dict(
        bank=0,
        capture=True,
        question=dict(
            type="single",
            stem="第 16 题 设置浮动控制面板的颜色深浅。 下一题",
            options=["C. 常规"],
        ),
    )
    assert client.post("/api/resolve", json=request).status_code == 422
    index = app.load_index()
    app.save(2, Question(**PANEL), dict(answers=["用户界面"]))
    qid = app.one("select max(id) from questions")[0]
    hit = client.post("/api/resolve", json=request).json()
    assert hit["matched_bank"] == dict(id=2, name="图形设计")
    assert hit["question"]["options"] == PANEL["options"] and hit["text_only"]
    assert hit["answers"] == ["用户界面"]
    assert client.post("/api/resolve", json={**request, "bank": 1}).status_code == 422
    assert app.load_index() is not index and app.load_index() is app.question_index
    for enabled in [False, True]:
        assert client.post(
            "/api/bank", json=dict(id=2, enabled=enabled, name="工具")
        ).is_success
        result = client.post("/api/resolve", json=request)
        if enabled:
            assert result.json()["matched_bank"] == dict(id=2, name="工具")
        else:
            assert result.status_code == 422
            assert (
                client.post("/api/resolve", json={**request, "bank": 2}).status_code
                == 403
            )
    assert client.post(f"/api/remove/{qid}", json={}).is_success
    assert client.post("/api/resolve", json=request).status_code == 422


def test_global_misses_and_clipped_captures_do_not_teach_a_bank(client, monkeypatch):
    monkeypatch.setitem(app.config, "key", "fake")
    calls = []

    async def solve(cfg, q):
        calls.append(q)
        return dict(answers=["常规"])

    monkeypatch.setattr(model, "solve", solve)
    missing = dict(PANEL, options=PANEL["options"][2:])
    for bank, q in [(0, PANEL), (1, missing)]:
        r = client.post("/api/resolve", json=dict(bank=bank, capture=True, question=q))
        assert r.json()["source"] == "AI"
    partial = dict(missing, complete=False)
    for bank in (0, 1):
        r = client.post(
            "/api/resolve", json=dict(bank=bank, capture=True, question=partial)
        )
        assert r.status_code == 422
    assert len(calls) == 2 and app.one("select count(*) from questions")[0] == 5
    assert client.post(
        "/api/resolve", json=dict(bank=1, capture=True, question=PANEL)
    ).is_success
    assert app.one("select count(*) from questions")[0] == 6


def test_borderline_candidate_review_is_bounded_and_independent(client, monkeypatch):
    import_panel(client)
    monkeypatch.setitem(app.config, "key", "fake")
    monkeypatch.setitem(app.config, "model", "demo")
    calls = []
    selections = iter([1, 0, -1, 99, True, "1"])

    async def confirm(cfg, prompt, content):
        calls.append(prompt)
        data = json.loads(content)
        assert "候选" in prompt
        assert len(data["candidates"]) == 1
        assert data["candidates"][0]["question"]["stem"] == PANEL["stem"]
        assert "answers" not in content and "题库原解析" not in content
        return dict(choice=next(selections), answers=["常规"], explanation="另一种判断")

    monkeypatch.setattr(model, "invoke", confirm)
    body = dict(bank=0, question=dict(stem="软件使用基础设置浮动控制面板的颜色深浅"))
    result = client.post("/api/resolve", json=body).json()
    assert result["answers"] == ["用户界面"] and result["ai_answers"] == ["常规"]
    assert not result["answers_match"] and result["text_only"]
    assert len(calls) == 1
    for _ in range(5):
        assert client.post("/api/resolve", json=body).status_code == 422
    assert (
        client.post(
            "/api/resolve",
            json=dict(
                bank=0,
                question=dict(stem="不能设置浮动控制面板的颜色深浅"),
            ),
        ).status_code
        == 422
    )
    assert len(calls) == 6 and app.one("select count(*) from questions")[0] == 6


def tiny_image():
    buf = io.BytesIO()
    Image.new("RGB", (30, 30), "white").save(buf, "PNG")
    return base64.b64encode(buf.getvalue()).decode()


def test_joint_image_answer_and_custom_prompt_fallback(client, monkeypatch):
    import_panel(client)
    app.config.update(key="fake", model="demo", vision=True)
    calls = []
    page = dict(PANEL, options=["常规", "性能", "单位与标尺", "用户界面"])

    async def answer(cfg, prompt, content):
        calls.append(prompt)
        assert cfg["_client"] is app.provider
        if isinstance(content, list):
            assert "题库原解析" not in str(content)
            return dict(**page, complete=True, answers=["D"], explanation="看图解答")
        assert "answers" not in json.loads(content)
        return dict(answers=["A"])

    monkeypatch.setattr(model, "invoke", answer)
    body = dict(bank=0, image=tiny_image(), capture=True, progressive=True)
    first = client.post("/api/resolve", json=body)
    assert first.headers["content-type"].startswith("application/json")
    hit = first.json()
    assert hit["question"]["options"] == page["options"] and not hit["text_only"]
    assert hit["answers_match"] and hit["ai_answers"] == ["用户界面"]
    assert len(calls) == 1 and "独立作答" in calls[0]
    app.config.update(extract="自定义转录", solve="自定义解题")
    reply = client.post("/api/resolve", json=body)
    early, late = [json.loads(s) for s in reply.text.splitlines()]
    assert early["review_pending"] and early["answers"] == ["用户界面"]
    assert not late["answers_match"] and late["ai_answers"] == ["常规"]
    assert calls[1:] == ["自定义转录", "自定义解题"]


def test_clipped_image_rechecks_the_recovered_original(client, monkeypatch):
    import_panel(client)
    app.config.update(key="fake", model="demo", vision=True)
    calls = []

    async def answer(cfg, prompt, content):
        calls.append(prompt)
        if isinstance(content, list):
            return dict(
                type="single",
                stem="设置浮动控制面板的颜色深浅。",
                complete=False,
                options=["B. 常规"],
                answers=["常规"],
            )
        q = json.loads(content)
        assert q["stem"] == PANEL["stem"] and q["options"] == PANEL["options"]
        return dict(answers=["用户界面"])

    monkeypatch.setattr(model, "invoke", answer)
    hit = client.post("/api/resolve", json=dict(bank=0, image=tiny_image())).json()
    assert hit["text_only"] and hit["submitted_question"]["options"] == ["常规"]
    assert hit["answers_match"] and hit["ai_answers"] == ["用户界面"]
    assert len(calls) == 2


@pytest.mark.parametrize("case", ["same", "different", "confirm", "changed"])
def test_hint_overlaps_vision_but_cannot_override_it(client, monkeypatch, case):
    import_panel(client)
    app.config.update(key="fake", model="demo", vision=True)
    other_login = auth(client, "admin", "correct-test-pw")
    calls = []
    uncertain = case in ("confirm", "changed")
    clue = ("软件使用基础" if uncertain else "") + "设置浮动控制面板的颜色深浅"
    visible = {
        "same": "浮动控制面板",
        "different": "中国的首都",
        "confirm": clue,
        "changed": "软件练习资料设置浮动控制面板的颜色深浅",
    }[case]

    async def run():
        started, reviewed, release = asyncio.Event(), asyncio.Event(), asyncio.Event()

        async def provider(cfg, prompt, content):
            if isinstance(content, list):
                started.set()
                await release.wait()
                return dict(type="stem", stem=visible, complete=False)
            q = json.loads(content)
            if uncertain:
                assert len(q["candidates"]) == 1
                calls.append(q["visible"]["stem"])
                reviewed.set()
                return dict(
                    choice=1,
                    answers=["常规" if q["visible"]["stem"] != visible else "用户界面"],
                )
            calls.append(q["stem"])
            assert cfg["effort"] == "minimal" and cfg["model"] == "demo"
            reviewed.set()
            return dict(answers=["用户界面" if q["stem"] == PANEL["stem"] else "北京"])

        monkeypatch.setattr(model, "invoke", provider)
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app.api),
            base_url="http://test",
            headers=client.headers,
        ) as c:
            body = dict(
                bank=0, image=tiny_image(), vision_id="a" * 32, effort="minimal"
            )
            hint = dict(vision_id=body["vision_id"], question=dict(stem=clue))
            task = asyncio.create_task(c.post("/api/resolve", json=body))
            try:
                await asyncio.wait_for(started.wait(), 3)
                assert (
                    await c.post("/api/vision-hint", json=hint, headers=other_login)
                ).json() == {}
                assert not calls
                assert (await c.post("/api/vision-hint", json=hint)).json() == {}
                await asyncio.wait_for(reviewed.wait(), 3)
                assert not task.done()
                assert (await c.post("/api/vision-hint", json=hint)).json() == {}
            finally:
                release.set()
            hit = (await task).json()
            assert (
                hit["answers"]
                == hit["ai_answers"]
                == (["北京"] if case == "different" else ["用户界面"])
            )
            assert not app.active_visions and not app.jobs
            assert (await c.post("/api/vision-hint", json=hint)).json() == {}

    asyncio.run(run())
    assert (
        calls
        == {
            "same": [PANEL["stem"]],
            "different": [PANEL["stem"], "中国的首都是哪里？"],
            "confirm": [clue],
            "changed": [clue, visible],
        }[case]
    )
    assert app.one("select count(*) from questions")[0] == 6


def test_conflicting_banks_keep_only_independent_complete_image_answer(
    client, monkeypatch
):
    import_panel(client)
    client.post("/api/bank", json=dict(name="另一科目"))
    app.save(2, Question(**PANEL), dict(answers=["性能"]))
    app.config.update(key="fake", model="demo", vision=True)

    async def answer(cfg, prompt, content):
        assert isinstance(content, list)
        return dict(**PANEL, complete=True, answers=["常规"])

    monkeypatch.setattr(model, "invoke", answer)
    hit = client.post("/api/resolve", json=dict(bank=0, image=tiny_image())).json()
    assert hit["source"] == "AI" and hit["answers"] == ["常规"]
    assert "matched_bank" not in hit and "ai_answers" not in hit
    partial = client.post(
        "/api/resolve", json=dict(bank=0, question=dict(stem="浮动控制面板"))
    )
    assert partial.status_code == 422
    assert app.one("select count(*) from questions")[0] == 7


def test_vision_hint_cannot_start_work_alone_or_after_failure(client, monkeypatch):
    app.config.update(key="fake", model="demo", vision=True)
    ref = "a" * 32

    async def broken(cfg, image):
        assert len(app.active_visions) == 1
        raise app.HTTPException(422, "截图内未包含题目")

    monkeypatch.setattr(model, "read_image", broken)
    hint = dict(vision_id=ref, question=dict(stem="中国的首都"))
    assert client.post("/api/vision-hint", json=hint).json() == {}
    assert not app.jobs and not app.active_visions
    response = client.post(
        "/api/resolve", json=dict(bank=0, image="fixture", vision_id=ref)
    )
    assert response.status_code == 422
    assert client.post("/api/vision-hint", json=hint).json() == {}
    assert not app.active_visions and not app.jobs
    assert not app.one("select 1 from events where action='解题'")


def test_deactivation_during_review_blocks_a_stale_result(client, monkeypatch):
    qid = import_panel(client)
    app.config.update(key="fake", model="demo")

    async def removed(cfg, q):
        await app.remove(qid, {"name": "admin"})
        return dict(answers=["用户界面"])

    monkeypatch.setattr(model, "solve", removed)
    response = client.post(
        "/api/resolve", json=dict(bank=0, progressive=True, question=PANEL)
    )
    first, last = map(json.loads, response.text.splitlines())
    assert first["review_pending"]
    assert "detail" in last and "answers" not in last
    assert not app.lookup(0, Question(**PANEL))


def test_visible_clues_for_incomplete_fill_in_can_recover_choice(client, monkeypatch):
    import_panel(client)
    app.config.update(key="fake", model="demo", vision=True)

    async def answer(cfg, prompt, content):
        if isinstance(content, list):
            return dict(
                type="blank", stem=PANEL["stem"], options=[], blanks=1, complete=False
            )
        assert json.loads(content)["type"] == "single"
        return dict(answers=["用户界面"])

    monkeypatch.setattr(model, "invoke", answer)
    hit = client.post("/api/resolve", json=dict(bank=0, image=tiny_image())).json()
    assert hit["text_only"] and hit["answers"] == hit["ai_answers"] == ["用户界面"]
    assert hit["question"]["type"] == "single"


def test_prefetch_checks_stem_even_when_all_options_are_present(client, monkeypatch):
    import_panel(client)
    app.config.update(key="fake", model="demo", vision=True)
    started = []

    async def answer(cfg, q):
        started.append(q)
        return dict(answers=["用户界面"])

    monkeypatch.setattr(model, "solve", answer)
    token = client.headers["Authorization"].split()[1]
    ref = "c" * 32
    pending = app.VisionRequest(0, dict(app.config, effort="minimal"))
    app.active_visions[(token, ref)] = pending

    def submit(q):
        return client.post("/api/vision-hint", json=dict(vision_id=ref, question=q))

    try:
        assert submit(PANEL).is_success
        assert pending.task is None and not started
        assert submit(dict(PANEL, stem="设置浮动控制面板的颜色深浅。")).is_success
        assert pending.task and started == [Question(**PANEL)]
        assert submit(dict(PANEL, stem="设置浮动控制面板的颜色深浅。")).is_success
        assert len(started) == 1
    finally:
        app.active_visions.pop((token, ref))


def test_one_slot_never_queues_a_speculative_request(client):
    import_panel(client)
    ref = "d" * 32
    token = client.headers["Authorization"].split()[1]
    pending = app.VisionRequest(
        0, dict(app.config, model="mock", key="fake", effort="low")
    )
    app.active_visions[(token, ref)] = pending
    slots = app.gate
    try:
        # The only slot is already serving the image.
        app.gate = asyncio.Semaphore(0)
        assert (
            client.post(
                "/api/vision-hint",
                json=dict(
                    vision_id=ref,
                    question=dict(stem="浮动控制面板"),
                ),
            ).json()
            == {}
        )
        assert pending.task is None and not app.jobs
    finally:
        app.gate = slots
        app.active_visions.pop((token, ref))


def test_forced_search_preference_permissions_and_persistence(tmp_path, monkeypatch):
    monkeypatch.setattr(app, "HOME", tmp_path)
    monkeypatch.setenv("PRACTICE_ADMIN_PASSWORD", "correct-test-pw")
    monkeypatch.setattr(model, "check_url", lambda url: None)
    prompt = Question(type="short", stem="简述工作区中特效素材的归档方法。")
    other = Question(type="short", stem="简述编辑器中导出高清MP4文件的核心步骤。")
    with TestClient(app.api) as c:
        c.headers.update(auth(c, "admin", "correct-test-pw"))
        assert c.post("/api/bank", json=dict(name="剪辑基础")).is_success
        assert c.post("/api/bank", json=dict(name="设计")).is_success
        app.save(2, prompt, dict(answers=["版本甲"]))
        app.save(1, prompt, dict(answers=["版本乙"]))
        app.save(2, other, dict(answers=["导出步骤"]))
        req = dict(bank=1, question=dict(type="stem", stem=other.stem))
        assert c.post("/api/resolve", json=req).status_code == 422
        assert c.post(
            "/api/users", json=dict(name="user", password="for-test", new=True)
        ).is_success
        user = auth(c, "user", "for-test")
        toggle = "/api/all-banks"
        assert c.post(toggle, headers=user, json=dict(enabled=True)).status_code == 403
        assert not c.get("/api/admin").json()["all_banks"]
        assert c.post(toggle, json=dict(enabled=True)).json() == {"all_banks": True}
        for chosen, expected in [(1, 1), (2, 2), (3, 2), (0, 2)]:
            for kind in ("stem", "short"):
                request = dict(
                    bank=chosen, question=dict(type=kind, stem="1. " + prompt.stem)
                )
                data = c.post("/api/resolve", json=request, headers=user).json()
                assert data["matched_bank"]["id"] == expected
                assert data["answers"] == ["版本乙" if expected == 1 else "版本甲"]
        assert c.post("/api/resolve", json=req).json()["matched_bank"]["id"] == 2
        assert c.post("/api/resolve", json=dict(req, bank=99)).status_code == 403
        cfg = dict(app.DEFAULT, key="fake", model="demo", all_banks=False)
        assert c.post("/api/config", json=cfg).is_success
        assert c.get("/api/admin").json()["all_banks"]
    with TestClient(app.api) as c:
        c.headers.update(auth(c, "admin", "correct-test-pw"))
        assert app.config["all_banks"] and app.config["key"] == "fake"
        assert c.post(
            "/api/bank", json=dict(id=2, name="剪辑基础", enabled=False)
        ).is_success
        assert c.post("/api/resolve", json=req).status_code == 422
        assert c.post(
            "/api/bank", json=dict(id=2, name="剪辑基础", enabled=True)
        ).is_success
        assert c.post(toggle, json=dict(enabled=False)).is_success
        assert c.post("/api/resolve", json=req).status_code == 422
        assert app.lookup(0, other).bank == 2
        assert app.one("select count(*) from questions")[0] == 8


def test_custom_vision_short_references_keep_independent_progressive_review(
    client, monkeypatch
):
    q = Question(type="short", stem="简述剪辑软件导出高清MP4样片的核心参数。")
    client.post("/api/bank", json=dict(name="视频"))
    app.save(1, q, dict(answers=["第一个资料库的参考文本"]))
    app.save(2, q, dict(answers=["第二个资料库的不同写法"]))
    app.config.update(
        all_banks=True, key="fake", model="demo", vision=True, solve="自定义解题要求"
    )
    calls = []

    async def provider(cfg, prompt, content):
        calls.append(prompt)
        if isinstance(content, list):
            assert prompt == app.EXTRACT
            return dict(type="short", stem="尾帧合成。 4. " + q.stem, complete=True)
        assert prompt == app.config["solve"]
        assert json.loads(content) == q.model_dump()
        return dict(answers=["独立作答"])

    monkeypatch.setattr(model, "invoke", provider)
    response = client.post(
        "/api/resolve",
        json=dict(bank=2, capture=True, progressive=True, image=tiny_image()),
    )
    first, final = map(json.loads, response.text.splitlines())
    assert first["review_pending"] and first["answers"] == ["第二个资料库的不同写法"]
    assert final["answers"] == first["answers"] and final["ai_answers"] == ["独立作答"]
    assert not final["answers_match"] and final["matched_bank"]["id"] == 2
    assert len(calls) == 2 and app.one("select count(*) from questions")[0] == 7


def test_complete_short_ambiguity_can_solve_without_learning_or_guessing_fragments(
    client, monkeypatch
):
    stem = "简述片段管理器中创建文件夹的步骤。"
    for prefix in ["新版", "旧版"]:
        app.save(1, Question(type="short", stem=prefix + stem), dict(answers=[prefix]))
    app.config.update(key="fake", model="demo")
    calls = []

    async def solve(cfg, q):
        calls.append(q.stem)
        return dict(answers=["独立回答"])

    monkeypatch.setattr(model, "solve", solve)
    body = dict(type="short", stem=stem)
    data = client.post("/api/resolve", json=dict(bank=1, question=body)).json()
    assert data["source"] == "AI" and "matched_bank" not in data
    for frag in [
        dict(type="stem", stem=stem),
        dict(body, complete=False),
        dict(body, stem=stem[:-1]),
    ]:
        r = client.post("/api/resolve", json=dict(bank=1, capture=True, question=frag))
        assert r.status_code == 422
    assert calls == [stem] and app.one("select count(*) from questions")[0] == 7


@pytest.mark.parametrize(
    "mode", ["agree", "unrelated", "complete", "not_exact", "disabled"]
)
def test_exact_local_short_hint_can_support_only_a_consistent_incomplete_vision(
    client, monkeypatch, mode
):
    q = Question(type="short", stem="简述Studio编辑器导出视频的操作步骤。")
    other = Question(type="short", stem="简述Studio编辑器创建序列的操作方法。")
    assert client.post("/api/bank", json=dict(name="剪辑")).is_success
    for subject in [q, other]:
        app.save(2, subject, dict(answers=[subject.stem[11:]]))
    app.config.update(key="fake", model="mock", vision=True, all_banks=True)
    calls = []

    async def exercise():
        began, done = asyncio.Event(), asyncio.Event()

        async def provider(cfg, prompt, content):
            if isinstance(content, list):
                began.set()
                await done.wait()
                if mode == "complete":
                    return {**other.model_dump(), "answers": ["另一题的模型答案"]}
                visible = "别的程序片段" if mode == "unrelated" else "简述Studio编辑器"
                return dict(type="stem", stem=visible, complete=False)
            calls.append(json.loads(content)["stem"])
            return dict(answers=["提前复核的答案"])

        monkeypatch.setattr(model, "invoke", provider)
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app.api),
            base_url="http://test",
            headers=client.headers,
        ) as c:
            ref = "b" * 32
            payload = dict(bank=1, capture=True, vision_id=ref, image=tiny_image())
            task = asyncio.create_task(c.post("/api/resolve", json=payload))
            try:
                await asyncio.wait_for(began.wait(), 3)
                # A toggle during processing must not change this image's scope.
                assert (
                    await c.post("/api/all-banks", json=dict(enabled=False))
                ).is_success
                stem = (
                    "导出视频的操作步骤"
                    if mode == "not_exact"
                    else "渲染。4. " + q.stem
                )
                hint = dict(vision_id=ref, question=dict(type="partial", stem=stem))
                assert (await c.post("/api/vision-hint", json=hint)).json() == {}
                if mode == "disabled":
                    assert (
                        await c.post(
                            "/api/bank", json=dict(id=2, name="剪辑", enabled=False)
                        )
                    ).is_success
            finally:
                done.set()
            response = await task
            if mode in ("agree", "complete"):
                data = response.json()
                assert data["source"] == "题库" and data["matched_bank"]["id"] == 2
                assert (
                    data["question"]["stem"] == (q if mode == "agree" else other).stem
                )
                assert data["ai_answers"] == [
                    "提前复核的答案" if mode == "agree" else "另一题的模型答案"
                ]
            elif mode == "disabled":
                assert response.status_code in (403, 422)
            else:
                assert response.status_code == 422
            assert not app.active_visions

    asyncio.run(exercise())
    assert calls == [q.stem]


def test_bank_review_is_admin_only_and_read_only_on_enabled_banks(client):
    assert client.post("/api/bank", json=dict(name="视频编辑")).is_success
    assert client.post(
        "/api/users", json=dict(name="student", password="test-user", new=True)
    ).is_success
    member = auth(client, "student", "test-user")
    path = "/api/admin/bank-review"
    assert client.get(path, headers=member).status_code == 403
    assert client.get(path).json() == dict(total=5, groups=[])
    q = Question(type="short", stem="简述管理片段的主要步骤。")
    app.save(1, q, dict(answers=["方法一"]))
    app.save(2, q, dict(answers=["方法二"]))
    first = Question(**PANEL)
    second = first.model_copy(update={"stem": "3. " + first.stem})
    app.save(1, first, dict(answers=["常规"]))
    app.save(2, second, dict(answers=["性能"]))
    before = app.rows("select * from questions order by id")
    index = app.load_index()
    data = client.get(path).json()
    assert data["total"] == 9
    groups = {g["reason"]: g for g in data["groups"]}
    assert set(groups) == {"references", "conflict"}
    assert [e["answers"] for e in groups["references"]["entries"]] == [
        ["方法一"],
        ["方法二"],
    ]
    assert all(e["conflict"] for e in groups["conflict"]["entries"])
    assert app.load_index() is index
    assert app.rows("select * from questions order by id") == before
    assert client.post(
        "/api/bank", json=dict(id=2, name="视频编辑", enabled=False)
    ).is_success
    assert client.get(path).json() == dict(total=7, groups=[])
