"""Loopback benchmark of a captured frame to a rendered answer, no external API."""

import asyncio
import io
import json
import os
import secrets
import socket
import statistics
import subprocess
import tempfile
import time
from pathlib import Path

import uvicorn
from PIL import Image
from playwright.sync_api import sync_playwright
from server import app, model
from server.questions import Question


PANEL = Question(
    type="single",
    stem="执行___命令，可以设置浮动控制面板的颜色深浅。",
    options=["单位与标尺", "用户界面", "常规", "性能"],
)


def render(folder):
    cases = []
    with sync_playwright() as p:
        browser = p.chromium.launch(executable_path=os.getenv("CHROMIUM"))
        page = browser.new_page()
        for size in [16, 20, 24]:
            for kind in ["full", "clip", "noisy"]:
                clip = kind != "full"
                stem = "设置浮动控制面板的颜色深浅。" if clip else PANEL.stem
                if kind == "noisy":
                    stem = "软件使用基础" + stem
                opts = (
                    ""
                    if clip
                    else "<br>A. 常规<br>B. 单位与标尺<br>C. 性能<br>D. 用户界面"
                )
                page.set_content(f"""<style>
                    body{{font:{size}px/1.55 'Noto Sans CJK SC','Microsoft YaHei',sans-serif;color:#24384b}}
                    article{{width:{dict(clip=550, noisy=580, full=600)[kind]}px;padding:10px}}
                    </style><article>章节练习<br>第 12 题 {stem}{opts}<br>下一题</article>""")
                name = f"{kind}-{size}"
                png = page.locator("article").screenshot()
                im = Image.open(io.BytesIO(png)).convert("RGB")
                (folder / f"{name}.raw").write_bytes(im.tobytes("raw", "BGRX"))
                (folder / f"{name}.png").write_bytes(png)
                cases.append(dict(file=name, w=im.width, h=im.height))
        browser.close()
    (folder / "cases.json").write_text(json.dumps(cases))


async def mock_provider(cfg, prompt, content):
    # One second per call. A crop requires a separate review of the recovered
    # question; the client can start it before the vision response arrives.
    await asyncio.sleep(1)
    result = dict(answers=["用户界面"], explanation="测试解析")
    if isinstance(content, list):
        import base64

        data = content[1]["image_url"]["url"].split(",", 1)[1]
        width = Image.open(io.BytesIO(base64.b64decode(data))).width
        if width in (570, 600):
            header = "软件使用基础" if width == 600 else ""
            return dict(
                type="stem",
                stem=header + "设置浮动控制面板的颜色深浅。",
                options=[],
                complete=False,
            )
        result.update(PANEL.model_dump())
        result["options"] = ["常规", "单位与标尺", "性能", "用户界面"]
    elif "candidates" in json.loads(content):
        data = json.loads(content)
        assert len(data["candidates"]) == 1
        assert data["candidates"][0]["question"]["stem"] == PANEL.stem
        result["choice"] = 1
    return result


async def run(folder):
    app.HOME = folder / "test-data"
    os.environ["PRACTICE_ADMIN_PASSWORD"] = secrets.token_hex(16)
    model.invoke = mock_provider
    async with app.lifespan(app.api):
        app.config.update(vision=True, key="mock", model="probe")
        app.write("begin")
        for i in range(2, 7):
            app.write("insert into banks(name) values(?)", f"练习{i}")
        app.save(2, PANEL, dict(answers=["用户界面"]))
        for i in range(1294):
            q = PANEL.model_copy(
                update={"stem": f"设置浮动控制面板第{i + 1}个按钮的快捷键。"}
            )
            app.save(i % 6 + 1, q, dict(answers=["性能"]))
        app.write("commit")
        assert len(app.load_index().entries) == 1300
        token = secrets.token_urlsafe(32)
        app.sessions[token] = ("admin", time.time() + 300)
        sock = socket.socket()
        sock.bind(("127.0.0.1", 0))
        sock.listen()
        config = uvicorn.Config(app.api, lifespan="off", log_level="error")
        server = uvicorn.Server(config)
        task = asyncio.create_task(server.serve(sockets=[sock]))
        try:
            proc = await asyncio.create_subprocess_exec(
                "dotnet",
                "run",
                "--no-build",
                "--project",
                "tests/Ocr",
                "-c",
                "Release",
                "--",
                str(folder),
                "--latency",
                stdout=asyncio.subprocess.PIPE,
                env=dict(
                    os.environ, PROBE_TOKEN=token, PROBE_PORT=str(sock.getsockname()[1])
                ),
            )
            output, _ = await asyncio.wait_for(proc.communicate(), 150)
            if proc.returncode:
                raise RuntimeError(output.decode())
            measurements = [
                json.loads(line)
                for line in output.splitlines()
                if line.startswith(b"{")
            ]
            assert len(measurements) == 18
            for m in measurements:
                print(m)
            for mode in ("ocr", "vision"):
                for kind in ("full", "clip", "noisy"):
                    group = [
                        x
                        for x in measurements
                        if x["path"] == mode and x["file"].startswith(kind)
                    ]
                    print(
                        mode,
                        kind,
                        "median ms",
                        {
                            k: statistics.median(x[k] for x in group)
                            for k in ("first", "final")
                        },
                    )
        finally:
            server.should_exit = True
            await task


if __name__ == "__main__":
    subprocess.run(["dotnet", "build", "tests/Ocr", "-c", "Release"], check=True)
    with tempfile.TemporaryDirectory() as tmp:
        render(Path(tmp))
        asyncio.run(run(Path(tmp)))
