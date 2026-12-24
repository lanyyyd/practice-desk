import asyncio, io, base64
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
