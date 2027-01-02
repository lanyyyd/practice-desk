"""Desktop capture protocol. All providers and screenshots here are synthetic."""

import asyncio
import base64
import io
import json
import secrets

import httpx
import pytest
from fastapi import HTTPException
from fastapi.testclient import TestClient
from PIL import Image

from server import app, model
from server.questions import Question

HEADER = "X-PracticeDesk-Retry"
STEM = "简述剪辑软件中对拍摄素材进行分类管理的主要步骤。"


@pytest.fixture
def client(tmp_path, monkeypatch):
    pw = secrets.token_urlsafe(16)
    monkeypatch.setenv("PRACTICE_ADMIN_PASSWORD", pw)
    monkeypatch.setattr(app, "HOME", tmp_path)
    with TestClient(app.api) as c:
        app.config.update(key="mock", model="mock", models=["fast"], vision=True)
        login = c.post("/api/login", json=dict(name="admin", password=pw)).json()
        assert login["vision"] and login["ocr_fallback"]
        c.headers["Authorization"] = "Bearer " + login["token"]
        yield c


def capture(question=None, **kwargs):
    return (
        dict(
            bank=1,
            model="fast",
            effort="minimal",
            capture=True,
            ocr_fallback=True,
            progressive=True,
            question=question,
        )
        | kwargs
    )


def picture():
    buff = io.BytesIO()
    Image.new("RGB", (100, 44), "white").save(buff, "PNG")
    return base64.b64encode(buff.getvalue()).decode()


def test_untyped_miss_and_partial_text_are_answered_once_in_selected_model(
    client, monkeypatch
):
    app.config["solve"] = "这是我的自定义解题要求，请按序号回答。"
    calls = []

    async def respond(cfg, prompt, content):
        assert cfg["model"] == "fast" and cfg["effort"] == "minimal"
        assert prompt.startswith(app.config["solve"])
        assert json.loads(content) == {"type": "stem", "stem": STEM}
        calls.append(prompt)
        return dict(
            type="short",
            complete=True,
            answers=["1. 分类。2. 命名。"],
            stem="模型自行改写的题干",
            options=["伪造选项"],
            explanation="简短解析",
        )

    monkeypatch.setattr(model, "invoke", respond)
    for kind in ("stem", "partial"):
        body = capture(dict(type=kind, stem=STEM))
        r = client.post("/api/resolve", json=body)
        assert r.status_code == 200 and HEADER not in r.headers
        data = r.json()
        assert data["source"] == "AI" and data["answers"] == ["1. 分类。2. 命名。"]
        assert data["question"] == Question(type="short", stem=STEM).model_dump()
        assert data["submitted_question"]["type"] == kind
    assert len(calls) == 2
    assert app.one("select count(*) from questions")[0] == 5
    for field in ("capture", "ocr_fallback"):
        old = {**body, field: False}
        r = client.post("/api/resolve", json=old)
        assert r.status_code == 422 and HEADER not in r.headers
    assert len(calls) == 2


@pytest.mark.parametrize(
    ("stem", "kind", "answers"),
    [
        ("剪辑软件中的视频轨和音频轨是不同的。", "judge", ["正确"]),
        ("序列中的两种轨道分别叫____和____。", "blank", ["视频轨", "音频轨"]),
    ],
)
def test_no_invented_option_letters_or_blank_positions(
    client, monkeypatch, stem, kind, answers
):
    async def solve(*args):
        return dict(type=kind, complete=True, answers=answers)

    monkeypatch.setattr(model, "invoke", solve)
    app.config.update(vision=False, all_banks=True)
    r = client.post("/api/resolve", json=capture(dict(type="stem", stem=stem)))
    assert r.is_success and HEADER not in r.headers
    assert r.json()["question"]["type"] == kind
    assert r.json()["answers"] == answers
    assert r.json()["text_only"] == (kind == "judge")


def test_empty_clipped_or_invalid_ocr_requests_image_only_with_active_vision(
    client, monkeypatch
):
    async def never(*args):
        raise AssertionError(
            "An incomplete choice or failed read needs no text inference"
        )

    monkeypatch.setattr(model, "invoke", never)
    for question in [
        None,
        dict(type="stem", stem="序列"),
        dict(type="single", stem="以下用于本地录音的设备有哪些？", options=[]),
        dict(
            type="partial",
            kind="multi",
            stem="以下属于轨道类型的是",
            options=["音频轨"],
        ),
        dict(type="single", stem="轨道类型", options=["相同", "相同"]),
        dict(type="stem", stem="考生姓名：某甲"),
    ]:
        for on in (False, True):
            app.config["vision"] = on
            r = client.post("/api/resolve", json=capture(question))
            assert r.status_code == 422
            assert r.headers.get(HEADER) == ("vision" if on else None)
    app.config["key"] = ""
    r = client.post("/api/resolve", json=capture())
    assert HEADER not in r.headers
    for config in [dict(bank=99), dict(effort="unsupported")]:
        r = client.post("/api/resolve", json=capture(**config))
        assert HEADER not in r.headers
    r = client.post(
        "/api/resolve", json=capture(), headers={"Authorization": "invalid"}
    )
    assert r.status_code == 401 and HEADER not in r.headers


def test_text_needs_image_then_single_vision_call_never_learns(client, monkeypatch):
    calls = []

    async def provider(cfg, prompt, content):
        calls.append("image" if isinstance(content, list) else "text")
        if isinstance(content, list):
            assert prompt == model.EXTRACT_AND_SOLVE
            return dict(type="short", stem=STEM, complete=True, answers=["完整解答"])
        return dict(complete=False, answers=[])

    monkeypatch.setattr(model, "invoke", provider)
    body = capture(dict(type="stem", stem="补充指定位置对应的名称。"))
    r = client.post("/api/resolve", json=body)
    assert r.status_code == 422 and r.headers[HEADER] == "vision"
    r = client.post("/api/resolve", json=capture(image=picture()))
    assert r.is_success and HEADER not in r.headers
    assert r.json()["answers"] == ["完整解答"]
    assert calls == ["text", "image"]
    assert app.one("select count(*) from questions")[0] == 5


def test_bank_first_including_recovered_image_and_independent_ai(client, monkeypatch):
    q = Question(type="short", stem=STEM)
    app.save(1, q, dict(answers=["题库参考版本"]))
    app.config.update(solve="自定义解题", all_banks=True)
    calls = []

    async def provider(cfg, prompt, content):
        if isinstance(content, list):
            calls.append("image")
            return q.model_dump()
        calls.append("solve")
        assert json.loads(content) == q.model_dump()
        return dict(answers=["独立解答"])

    monkeypatch.setattr(model, "invoke", provider)
    for payload in [capture(dict(type="stem", stem=STEM)), capture(image=picture())]:
        r = client.post("/api/resolve", json=payload)
        assert HEADER not in r.headers
        first, final = map(json.loads, r.text.splitlines())
        assert first["answers"] == ["题库参考版本"] and first["review_pending"]
        assert final["ai_answers"] == ["独立解答"]
    assert calls == ["solve", "image", "solve"]


def test_no_image_request_on_infrastructure_failure_or_after_vision(
    client, monkeypatch
):
    async def offline(*args):
        raise HTTPException(502, "上游不可用")

    monkeypatch.setattr(model, "invoke", offline)
    for question in (dict(type="short", stem=STEM), dict(type="stem", stem=STEM)):
        r = client.post("/api/resolve", json=capture(question))
        assert r.status_code == 502 and HEADER not in r.headers

    async def insufficient(*args):
        return dict(type="stem", stem="模糊的图像", complete=False, answers=[])

    monkeypatch.setattr(model, "invoke", insufficient)
    r = client.post("/api/resolve", json=capture(image=picture()))
    assert r.status_code == 422 and HEADER not in r.headers
    r = client.post("/api/resolve", json=capture(dict(type="short", stem=STEM)))
    assert r.status_code == 422 and r.headers[HEADER] == "vision"


def test_admin_can_disable_image_while_text_is_in_flight(client, monkeypatch):
    async def disable(*args):
        app.config = app.config | {"vision": False}
        return dict(complete=False, answers=[])

    monkeypatch.setattr(model, "invoke", disable)
    r = client.post("/api/resolve", json=capture(dict(type="stem", stem=STEM)))
    assert r.status_code == 422 and HEADER not in r.headers
    r = client.post("/api/resolve", json=capture(image=picture()))
    assert r.status_code == 403 and HEADER not in r.headers


def test_simultaneous_ocr_clues_share_one_call(client, monkeypatch):
    calls = []

    async def run():
        ready = asyncio.Event()
        release = asyncio.Event()

        async def provider(cfg, prompt, content):
            calls.append(prompt)
            ready.set()
            await release.wait()
            return dict(type="short", complete=True, answers=["独立作答"])

        monkeypatch.setattr(model, "invoke", provider)
        async with httpx.AsyncClient(
            transport=httpx.ASGITransport(app=app.api),
            base_url="http://test",
            headers=client.headers,
        ) as c:
            payload = capture(dict(type="stem", stem=STEM))
            tasks = [
                asyncio.create_task(c.post("/api/resolve", json=payload))
                for _ in range(3)
            ]
            await asyncio.wait_for(ready.wait(), timeout=3)
            release.set()
            results = [r.json() for r in await asyncio.gather(*tasks)]
            assert all(a["answers"] == ["独立作答"] for a in results)
            assert sorted(a["source"] for a in results) == ["AI", "合并", "合并"]

    asyncio.run(run())
    assert len(calls) == 1 and not app.jobs


def test_partial_options_accept_only_a_visible_answer_and_never_a_letter(
    client, monkeypatch
):
    values = iter(["所选图层", "B", "不存在的选项"])
    question = dict(
        type="partial",
        kind="single",
        stem="编辑操作将应用于哪个图层？",
        options=["当前图层", "所选图层", "锁定图层"],
    )

    async def provider(cfg, prompt, content):
        assert json.loads(content)["options"] == question["options"]
        return dict(complete=True, type="single", answers=[next(values)])

    monkeypatch.setattr(model, "invoke", provider)
    r = client.post("/api/resolve", json=capture(question))
    data = r.json()
    assert data["text_only"] and data["answers"] == ["所选图层"]
    for _ in range(2):
        r = client.post("/api/resolve", json=capture(question))
        assert r.status_code == 422 and r.headers[HEADER] == "vision"
    assert app.one("select count(*) from events where action='OCR 转识图'")[0] == 2
    assert app.one("select count(*) from events where action='失败'")[0] == 0
    assert app.one("select count(*) from questions")[0] == 5


def test_ambiguous_untyped_prompt_can_get_independent_answer_without_learning(
    client, monkeypatch
):
    for name in ["甲软件", "乙软件"]:
        q = Question(type="short", stem=name + STEM)
        app.save(1, q, dict(answers=[name + "的参考答案"]))

    async def provider(cfg, prompt, content):
        assert "候选" not in prompt and "参考答案" not in content
        return dict(complete=True, type="short", answers=["独立说明"])

    monkeypatch.setattr(model, "invoke", provider)
    r = client.post("/api/resolve", json=capture(dict(type="stem", stem=STEM)))
    assert r.is_success and r.json()["source"] == "AI"
    assert r.json()["answers"] == ["独立说明"] and "matched_bank" not in r.json()
    assert app.one("select count(*) from questions")[0] == 7


def test_mixed_invalid_question_and_image_cannot_bypass_validation(client, monkeypatch):
    async def never(*args):
        raise AssertionError("Invalid payload reached provider")

    monkeypatch.setattr(model, "invoke", never)
    for q in [{"type": "broken"}, {"type": "stem", "stem": STEM}]:
        r = client.post("/api/resolve", json=capture(q, image=picture()))
        assert r.status_code == 422 and HEADER not in r.headers


def test_visual_references_skip_unnecessary_inference_only_after_bank_miss(
    client, monkeypatch
):
    calls = []

    async def provider(cfg, prompt, content):
        value = json.loads(content)
        calls.append(value["stem"])
        return dict(type="short", complete=True, answers=["独立说明"])

    monkeypatch.setattr(model, "invoke", provider)
    diagram = "请看图中两条线段的相交关系。"
    bank_prompt = "根据下图所示，简述创建曲线路径的步骤。"
    app.save(1, Question(type="short", stem=bank_prompt), dict(answers=["参考"]))
    for kind in ("stem", "short"):
        r = client.post("/api/resolve", json=capture(dict(type=kind, stem=diagram)))
        assert r.status_code == 422 and r.headers.get(HEADER) == "vision"
    assert not calls
    r = client.post("/api/resolve", json=capture(dict(type="stem", stem=bank_prompt)))
    assert r.is_success and HEADER not in r.headers
    normal = "简述图层中插入图片的主要步骤。"
    r = client.post("/api/resolve", json=capture(dict(type="stem", stem=normal)))
    assert r.is_success and r.json()["source"] == "AI"
    app.config["vision"] = False
    r = client.post("/api/resolve", json=capture(dict(type="stem", stem=diagram)))
    assert HEADER not in r.headers
    assert calls == [bank_prompt, normal, diagram]


def test_legacy_solve_schema_accepts_only_complete_short_instructions(
    client, monkeypatch
):
    app.config.update(solve="请按我的自定义协议，只输出答案和解析。")
    result = {"answers": ["归类并命名。"], "explanation": "复核"}

    async def provider(cfg, prompt, content):
        return result

    monkeypatch.setattr(model, "invoke", provider)
    prompt = dict(type="stem", stem="1. " + STEM)
    r = client.post("/api/resolve", json=capture(prompt))
    assert r.is_success and r.json()["question"]["type"] == "short"
    assert r.json()["answers"] == result["answers"]
    for text in [STEM[:-1], "以下关于录音设备的说法正确的是？"]:
        r = client.post("/api/resolve", json=capture(dict(type="stem", stem=text)))
        assert r.status_code == 422 and r.headers[HEADER] == "vision"
    result["complete"] = False
    r = client.post("/api/resolve", json=capture(prompt))
    assert r.status_code == 422 and r.headers[HEADER] == "vision"
    assert app.one("select count(*) from questions")[0] == 5
