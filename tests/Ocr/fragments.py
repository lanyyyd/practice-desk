"""Run from the repo root with python -m tests.Ocr.fragments after tools/model.py."""

import io
import json
import os
import secrets
import subprocess
import tempfile
from html import escape
from pathlib import Path

from fastapi.testclient import TestClient
from PIL import Image
from playwright.sync_api import sync_playwright

from server import app
from server.questions import Question


def render(folder, question):
    tail = "设置浮动控制面板的颜色深浅。"
    stem = question.stem
    opts = question.options
    swapped = [opts[1], opts[3], opts[0], opts[2]]

    def labeled(values):
        return [f"{chr(65 + i)}. {v}" for i, v in enumerate(values)]

    screens = [
        [tail],
        [stem.replace("___", "什么")],
        ["浮动控制面板"],
        ["单选题", tail],
        ["单选题", stem],
        [stem],
        ["浮动控制面板的颜色"],
        ["执行___命令，可以设置浮动"],
    ]
    cases, expected = [], {}
    examples = [(lines, opts) for lines in screens] + [
        (["单选题", stem, *labeled(opts)], opts),
        (["单选题", tail, *labeled(swapped)], swapped),
        (["章节练习", "第 12 题 " + tail, "下一题"], opts),
        (["单选题", "13. " + tail + "（2分）", "B. 常规", "D. 用户界面"], opts),
        (["图形图像处理", "第 3 题 " + tail, "A. 单位与标尺"], opts),
        (["单选题", tail, "B. 性能", "C. 常规", "下一题"], opts),
        (["第 5 题", "设置浮动控制面板的颜色深"], opts),
    ]
    with sync_playwright() as p:
        browser = p.chromium.launch(executable_path=os.getenv("CHROMIUM"))
        page = browser.new_page()
        for size, width in [(15, 340), (18, 540), (20, 620), (24, 380)]:
            for i, (lines, answer_order) in enumerate(examples):
                content = "".join(f"<div>{escape(line)}</div>" for line in lines)
                page.set_content(f"""<style>
                    body{{font:{size}px/1.65 'Noto Sans CJK SC',sans-serif;color:#24384b}}
                    article{{width:{width}px;padding:10px}}
                    </style><article>{content}</article>""")
                png = page.locator("article").screenshot()
                im = Image.open(io.BytesIO(png)).convert("RGB")
                name = f"{size}-{i}"
                (folder / f"{name}.raw").write_bytes(im.tobytes("raw", "BGRX"))
                cases.append(dict(file=name, w=im.width, h=im.height))
                expected[name] = answer_order
        browser.close()
    (folder / "cases.json").write_text(json.dumps(cases), encoding="utf-8")
    return expected


def main(folder):
    original = Question(
        type="single",
        stem="执行___命令，可以设置浮动控制面板的颜色深浅。",
        options=["单位与标尺", "用户界面", "常规", "性能"],
    )
    expected = render(folder, original)
    test = subprocess.run(
        [
            "dotnet",
            "run",
            "--project",
            "tests/Ocr",
            "-c",
            "Release",
            "--",
            str(folder),
            "--queries",
        ],
        stdout=subprocess.PIPE,
    )
    if test.returncode:
        raise SystemExit(test.stdout.decode(errors="replace"))
    app.HOME = folder / "database"
    password = os.environ["PRACTICE_ADMIN_PASSWORD"] = secrets.token_hex(16)
    with TestClient(app.api) as c:
        token = c.post(
            "/api/login", json={"name": "admin", "password": password}
        ).json()["token"]
        c.headers["Authorization"] = "Bearer " + token
        app.save(1, original, dict(answers=["用户界面"]))
        total = len(expected)
        for row in test.stdout.splitlines():
            if not row.startswith(b"{"):
                continue
            sample = json.loads(row)
            payload = dict(bank=0, capture=True, question=sample["question"])
            result = c.post("/api/resolve", json=payload)
            assert result.status_code == 200, (sample, result.text)
            data = result.json()
            assert data["source"] == "题库" and data["answers"] == ["用户界面"], sample
            assert data["question"]["stem"] == original.stem, sample
            assert data["question"]["options"] == expected.pop(sample["file"]), sample
            assert data["text_only"] == (len(sample["question"]["options"]) != 4), (
                sample
            )
        assert not expected, expected
        print(
            f"Local OCR through /api/resolve: {total}/{total} matched with correct option order"
        )


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as tmp:
        main(Path(tmp))
