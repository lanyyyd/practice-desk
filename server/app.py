import asyncio, hashlib, hmac, os, secrets, sqlite3, time, json, io, base64
from contextlib import asynccontextmanager
from pathlib import Path
from typing import Annotated, Literal
from fastapi import FastAPI, Depends, Request, HTTPException, Header
from fastapi.responses import FileResponse, JSONResponse, StreamingResponse
from fastapi.staticfiles import StaticFiles
from fastapi.exceptions import RequestValidationError
from pydantic import BaseModel, ConfigDict, Field
from cryptography.fernet import Fernet
from PIL import Image, ImageDraw
from . import model
from .matching import AmbiguousStem, Match, match_rows, same_answer
from .questions import (
    Question,
    StemQuery,
    DEMO,
    EXTRACT,
    V014_EXTRACT,
    SOLVE,
    fingerprint,
    project,
    validate,
)

ROOT = Path(__file__).parent
HOME = Path(os.getenv("PRACTICE_HOME", ROOT / "data"))
DEFAULT = dict(
    base="https://api.openai.com/v1",
    model="",
    models=[],
    key="",
    vision=False,
    json_mode=False,
    timeout=40,
    parallel=3,
    extract=EXTRACT,
    solve=SOLVE,
)
db = None
jobs = {}
sessions = {}
attempts = {}


def one(sql, *args):
    return db.execute(sql, args).fetchone()


def rows(sql, *args):
    return [dict(r) for r in db.execute(sql, args)]


def write(sql, *args):
    return db.execute(sql, args)


def secret(p, salt=None):
    salt = salt or secrets.token_hex(16)
    return (
        salt
        + ":"
        + hashlib.scrypt(
            p.encode(), salt=salt.encode(), n=2**15, r=8, p=2, maxmem=128 * 1024**2
        ).hex()
    )


def save(bank, q, r):
    write(
        "insert into questions(bank,exact,loose,question,result) values(?,?,?,?,?)",
        bank,
        fingerprint(q),
        fingerprint(q, True),
        q.model_dump_json(),
        json.dumps(validate(q, r), ensure_ascii=False),
    )


def init():
    global db, cipher, config, gate
    HOME.mkdir(mode=0o700, parents=True, exist_ok=True)
    f = HOME / "key"
    if not f.exists():
        with f.open("xb") as out:
            out.write(Fernet.generate_key())
        f.chmod(0o600)
    cipher = Fernet(f.read_bytes())
    db = sqlite3.connect(
        HOME / "desk.sqlite", isolation_level=None, check_same_thread=False
    )
    db.row_factory = sqlite3.Row
    db.executescript("""
    pragma journal_mode=WAL;
    create table if not exists users(name text primary key, password text, admin integer default 0, enabled integer default 1);
    create table if not exists agent_key(id integer primary key, digest text not null, expires integer not null);
    create table if not exists banks(id integer primary key,name text unique, enabled integer default 1);
    create table if not exists questions(id integer primary key autoincrement, bank integer,exact text,loose text,question text,result text,unique(bank,exact));
    create index if not exists fuzzy on questions(bank,loose);
    create table if not exists settings(id integer primary key, secret blob);
    create table if not exists events(id integer primary key, ts integer, name text, bank integer, action text, ms integer);
    """)
    # Keep text, answers and row ids intact. A duplicate legacy spelling
    # may coexist with the canonical key and must never overwrite its answer.
    if one("pragma user_version")[0] == 0:
        write("begin immediate")
        try:
            for item in rows(
                "select id, question from questions where question like '%blank%'"
            ):
                q = Question.model_validate_json(item["question"])
                if q.type == "blank":
                    write(
                        "update or ignore questions set exact=?, loose=? where id=?",
                        fingerprint(q),
                        fingerprint(q, True),
                        item["id"],
                    )
            write("pragma user_version=1")
            write("commit")
        except Exception:
            write("rollback")
            raise
    row = one("select secret from settings where id=1")
    config = DEFAULT | (json.loads(cipher.decrypt(row[0])) if row else {})
    config["models"] = list(config.get("models") or [])
    # Older installations persisted the then-default prompt with the key.
    # Leave custom prompts intact and upgrade only an exact default.
    if config["extract"] == V014_EXTRACT:
        config["extract"] = EXTRACT
    gate = asyncio.Semaphore(config["parallel"])
    if not one("select 1 from users where admin=1"):
        pw = os.getenv("PRACTICE_ADMIN_PASSWORD", "")
        if len(pw) < 10:
            raise RuntimeError(
                "首次启动需设置 PRACTICE_ADMIN_PASSWORD，至少 10 位。可使用 python -m server.start"
            )
        with_initial_data(pw)


def with_initial_data(pw):
    write("begin immediate")
    try:
        write(
            "insert into users(name,password,admin) values('admin',?,1)",
            secret(pw),
        )
        write("insert into banks(name) values('示例 · 常识练习')")
        for kind, stem, opts, ans, exp in DEMO:
            save(
                1,
                Question(type=kind, stem=stem, options=opts),
                dict(answers=ans, explanation=exp),
            )
        write("commit")
    except Exception:
        write("rollback")
        raise


@asynccontextmanager
async def lifespan(app):
    init()
    yield
    for t in list(jobs.values()):
        t.cancel()
    await asyncio.gather(*list(jobs.values()), return_exceptions=True)
    db.close()
    sessions.clear()
    jobs.clear()
    attempts.clear()


api = FastAPI(lifespan=lifespan, docs_url=None, redoc_url=None, openapi_url=None)


@api.middleware("http")
async def limits(req, call_next):
    if req.method == "POST":
        n = req.headers.get("content-length", "")
        limit = 48000000 if req.url.path == "/api/chat" else 6000000
        if not n.isdecimal() or len(n) > 8 or int(n) > limit:
            return JSONResponse({"detail": "请求过大"}, status_code=413)
    r = await call_next(req)
    r.headers["Cache-Control"] = "no-store"
    r.headers["X-Content-Type-Options"] = "nosniff"
    r.headers["Content-Security-Policy"] = (
        "default-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'"
    )
    return r


@api.exception_handler(RequestValidationError)
async def invalid(req, exc):
    if req.url.path == "/api/agent/questions":
        problem = exc.errors()[0]
        field = ".".join(str(x) for x in problem["loc"][1:]) or "body"
        return JSONResponse({"detail": field + " " + problem["msg"]}, status_code=422)
    return JSONResponse({"detail": "请检查字段、题目完整性和密码长度"}, status_code=422)


@api.exception_handler(sqlite3.IntegrityError)
async def conflict(req, exc):
    return JSONResponse({"detail": "名称已存在"}, status_code=409)


def event(name, bank, action, ms=0):
    write(
        "insert into events(ts,name,bank,action,ms) values(?,?,?,?,?)",
        int(time.time()),
        name,
        bank,
        action,
        int(ms),
    )


class Login(BaseModel):
    name: str = Field(pattern=r"^[\w.-]{1,32}$")
    password: str = Field(min_length=7, max_length=160)


@api.post("/api/login")
async def login(data: Login, request: Request):
    ip = request.client.host if request.client else "-"
    now = time.time()
    attempts[ip] = [x for x in attempts.get(ip, []) if x > now - 60]
    if len(attempts[ip]) >= 20:
        raise HTTPException(429, "请稍后重试")
    attempts[ip].append(now)
    row = one("select * from users where name=?", data.name)
    check = await asyncio.to_thread(
        secret, data.password, row["password"].split(":")[0] if row else None
    )
    if (
        not row
        or not row["enabled"]
        or not hmac.compare_digest(check, row["password"])
        or not one(
            "select 1 from users where name=? and enabled and password=?",
            data.name,
            check,
        )
    ):
        raise HTTPException(401, "账号或密码错误，或账号已停用")
    for token, (_, end) in list(sessions.items()):
        if end < now:
            sessions.pop(token)
    token = secrets.token_urlsafe(32)
    sessions[token] = (data.name, now + 28800)
    event(data.name, 0, "登录")
    return dict(token=token, admin=bool(row["admin"]))


async def user(authorization: Annotated[str, Header()] = ""):
    token = authorization.removeprefix("Bearer ")
    name, end = sessions.get(token, (None, 0))
    if end > time.time():
        row = one("select * from users where name=? and enabled", name)
        if row:
            return dict(row) | {"token": token}
    raise HTTPException(401, "请重新登录")


async def admin(u=Depends(user)):
    if not u["admin"]:
        raise HTTPException(403, "需管理员权限")
    return u


@api.post("/api/logout")
async def logout(u=Depends(user)):
    sessions.pop(u["token"], None)
    return {}


def enabled(bank):
    return one("select 1 from banks where id=? and enabled", bank)


def shared_banks():
    return rows("select id,name from banks where enabled order by id")


@api.get("/api/banks")
async def banks(u=Depends(user)):
    return shared_banks()


def lookup(bank, q):
    if isinstance(q, Question):
        row = one(
            "select result from questions where bank=? and exact=?",
            bank,
            fingerprint(q),
        )
        if row:
            return Match(q, project(q, json.loads(row[0])), 1.0)
    # A fragment may begin anywhere. Search the whole selected bank, including
    # rows with different fingerprints or a different layout of the blanks.
    return match_rows(
        q,
        db.execute(
            "select question,result from questions where bank=? order by id", (bank,)
        ),
    )


async def work(bank, q, name, compare, cfg):
    async with gate:
        event(name, bank, "解题")
        result = await model.solve(cfg, q)
        # Only complete new questions can be stored. An import made while AI
        # was answering takes precedence and is compared like any other hit.
        imported = False
        if not compare and enabled(bank):
            imported = lookup(bank, q) is not None
            if not imported:
                save(bank, q, result)
        return result, imported


def finished(k, t):
    jobs.pop(k, None)
    if not t.cancelled():
        t.exception()


def bank_response(hit, ai=None, submitted=None):
    out = dict(
        question=hit.question,
        source="题库",
        match_score=hit.score,
        options_from_bank=hit.options_from_bank,
        **hit.result,
    )
    # An image may contain only a fragment. Preserve its transcription for
    # the conversation without sending back or saving the screenshot.
    if submitted is not None and submitted != hit.question:
        out["submitted_question"] = submitted
    if ai:
        out.update(
            ai_answers=ai["answers"],
            ai_explanation=ai.get("explanation", ""),
            answers_match=same_answer(hit.question, out["answers"], ai["answers"]),
        )
    return out


async def review_stream(hit, task, u, bank, submitted=None):
    # Only the desktop client requests two newline-delimited JSON messages.
    # Keep one OCR pass and the same shared solver task as ordinary requests.
    def line(data):
        return (
            json.dumps(data, default=lambda q: q.model_dump(), ensure_ascii=False)
            + "\n"
        )

    yield line(dict(bank_response(hit, submitted=submitted), review_pending=True))
    try:
        result, _ = await asyncio.shield(task)
        ai = project(hit.question, result)
    except (ValueError, HTTPException, TimeoutError):
        event(u["name"], bank, "AI 复核失败")
        ai = None
    try:
        await user("Bearer " + u["token"])
        if not enabled(bank):
            raise HTTPException(403, "题库已停用")
    except HTTPException as exc:
        yield line({"detail": exc.detail})
        return
    yield line(bank_response(hit, ai, submitted))


def allowed_models():
    if not config.get("key"):
        return []
    models = []
    for name in config.get("models") or []:
        name = str(name).strip()
        if name and name not in models:
            models.append(name)
    name = (config.get("model") or "").strip()
    if name and name not in models:
        models.insert(0, name)
    return models


@api.get("/api/models")
async def list_models(u=Depends(user)):
    return dict(
        models=allowed_models(),
        default=config.get("model") or "",
        configured=bool(config.get("key")),
        efforts=list(model.EFFORTS),
        default_effort=model.DEFAULT_EFFORT,
    )


class ModelLookup(BaseModel):
    base: str = Field("", max_length=500)
    key: str = Field("", max_length=4096)


@api.post("/api/admin/models")
async def fetch_models(d: ModelLookup, u=Depends(admin)):
    base = d.base.strip() or config["base"]
    key = d.key.strip()
    if not key:
        if base != config["base"]:
            raise HTTPException(400, "更改地址时请填写 API Key")
        key = config.get("key") or ""
    if not key:
        raise HTTPException(400, "请填写 API Key")
    try:
        await asyncio.to_thread(model.check_url, base)
    except (ValueError, OSError):
        raise HTTPException(400, "请填写有效的 HTTPS 公网接口地址")
    return {
        "models": await model.list_models(
            base, key, max(5, min(int(config.get("timeout", 40)), 25))
        )
    }


class ModelRequest(BaseModel):
    bank: int
    model: str | None = Field(None, max_length=200)
    effort: str | None = Field(None, max_length=20)


def request_config(d: ModelRequest):
    if not enabled(d.bank):
        raise HTTPException(403, "题库不存在或已停用")
    chosen = (d.model or "").strip()
    if config["key"] and chosen and chosen not in allowed_models():
        raise HTTPException(422, "所选模型不可用，请刷新模型列表")
    effort = (d.effort or "").strip().lower() or model.DEFAULT_EFFORT
    if effort not in model.EFFORTS:
        raise HTTPException(422, "思考强度不可用，仅支持 minimal、low、high、max")
    return config | {"model": chosen or config["model"], "effort": effort}


class ShortAction(ModelRequest):
    model_config = ConfigDict(extra="forbid")
    question: Question
    action: Literal["shorten", "refresh"]
    answer: str | None = Field(None, max_length=8000)


@api.post("/api/short-answer")
async def short_answer(d: ShortAction, u=Depends(user)):
    """A deliberate new generation, never a lookup, shared job or bank edit."""
    q = d.question
    if q.type != "short":
        raise HTTPException(422, "仅支持简答题")
    if d.action == "shorten" and not (d.answer or "").strip():
        raise HTTPException(422, "请提供要缩写的答案正文")
    if d.action == "refresh" and d.answer is not None:
        raise HTTPException(422, "重新作答只需提供原题")
    async with gate:
        await user("Bearer " + u["token"])
        cfg = request_config(d)
        if not cfg["key"] or not cfg["model"]:
            raise HTTPException(503, "请管理员先配置 AI 模型")
        event(u["name"], d.bank, "简答缩写" if d.action == "shorten" else "简答重答")
        try:
            if d.action == "shorten":
                result = await model.shorten(cfg, q, d.answer.strip())
            else:
                result = await model.solve(cfg, q)
        except ValueError:
            raise HTTPException(502, "AI 未返回有效的简答题答案，请重试") from None
    await user("Bearer " + u["token"])
    if not enabled(d.bank):
        raise HTTPException(403, "题库已停用")
    return dict(question=q, source="AI", **result)


class ChatMessage(BaseModel):
    role: Literal["user", "assistant"]
    text: str = Field("", max_length=900000)
    images: list[Annotated[str, Field(max_length=6000000)]] = Field(
        default_factory=list, max_length=4
    )


class ChatRequest(BaseModel):
    messages: list[ChatMessage] = Field(min_length=1, max_length=500)
    model: str | None = Field(None, max_length=200)
    effort: str | None = Field(None, max_length=20)
    stream: bool = False


@api.post("/api/chat")
async def chat(d: ChatRequest, u=Depends(user)):
    start = time.monotonic()
    messages = [m.model_dump() for m in d.messages]
    if messages[-1]["role"] != "user":
        raise HTTPException(422, "最后一条消息须为用户消息")
    if any(not (m["text"].strip() or m["images"]) for m in messages):
        raise HTTPException(422, "消息不能为空")
    chosen = (d.model or "").strip()
    if config["key"] and chosen and chosen not in allowed_models():
        raise HTTPException(422, "所选模型不可用，请刷新模型列表")
    effort = (d.effort or "").strip().lower() or model.DEFAULT_EFFORT
    if effort not in model.EFFORTS:
        raise HTTPException(422, "思考强度不可用，仅支持 minimal、low、high、max")
    cfg = config | {"model": chosen or config["model"], "effort": effort}
    if not cfg["key"] or not cfg["model"]:
        raise HTTPException(503, "请管理员先配置 AI 模型")
    kept, truncated, context_tokens = model.trim_chat(messages)
    if any(m["images"] for m in kept) and not config.get("vision"):
        raise HTTPException(403, "管理员未启用图片识别")
    for m in kept:
        if m["images"]:
            m["images"] = await asyncio.to_thread(
                lambda items: [model.check_chat_image(x) for x in items], m["images"]
            )
    meta = dict(
        type="meta",
        model=cfg["model"],
        effort=effort,
        truncated=truncated,
        context_tokens=context_tokens,
        context_limit=model.CHAT_CONTEXT,
        max_output=model.CHAT_OUTPUT,
    )
    if d.stream:
        def line(payload):
            return json.dumps(payload, ensure_ascii=False) + "\n"

        async def stream():
            try:
                async with gate:
                    await user("Bearer " + u["token"])
                    yield line(meta)
                    try:
                        async for item in model.chat_stream(cfg, kept):
                            yield line(item)
                    except HTTPException as exc:
                        event(u["name"], 0, "对话失败")
                        yield line({"type": "error", "detail": exc.detail})
                        return
                    except asyncio.CancelledError:
                        raise
                    except Exception:
                        event(u["name"], 0, "对话失败")
                        yield line({"type": "error", "detail": "AI 回复中断，请重试"})
                        return
                    event(u["name"], 0, "对话", (time.monotonic() - start) * 1000)
            except HTTPException as exc:
                yield line({"type": "error", "detail": exc.detail})

        return StreamingResponse(
            stream(),
            media_type="application/x-ndjson",
            headers={"X-Accel-Buffering": "no"},
        )
    async with gate:
        await user("Bearer " + u["token"])
        try:
            text, usage, finish = await model.chat(cfg, kept)
        except HTTPException:
            event(u["name"], 0, "对话失败")
            raise
    if not text:
        raise HTTPException(502, "AI 未返回有效回复，请重试")
    await user("Bearer " + u["token"])
    event(u["name"], 0, "对话", (time.monotonic() - start) * 1000)
    return dict(
        role="assistant",
        content=text,
        model=cfg["model"],
        effort=effort,
        truncated=truncated,
        context_tokens=context_tokens,
        context_limit=model.CHAT_CONTEXT,
        max_output=model.CHAT_OUTPUT,
        usage=usage,
        finish_reason=finish,
    )


class Query(ModelRequest):
    progressive: bool = False
    question: Question | StemQuery | None = None
    image: str | None = Field(None, max_length=5800000)


@api.post("/api/resolve")
async def resolve(d: Query, u=Depends(user)):
    bank = d.bank
    cfg = request_config(d)
    if bool(d.image) == bool(d.question):
        raise HTTPException(422, "须提供图片或题目中的一种")
    start = time.monotonic()
    name = u["name"]
    try:
        q = d.question
        if d.image:
            async with gate:
                event(name, bank, "识图")
                q = await model.extract(cfg, d.image)
        hit = lookup(bank, q)
        if not hit and isinstance(q, StemQuery):
            raise HTTPException(
                422,
                "截图内未包含题目" if d.image else "未匹配到题库，请补充题干或完整选项",
            )
        if not hit and not config["key"]:
            raise HTTPException(503, "题库未命中，请管理员配置模型")

        target = hit.question if hit else q
        source = "题库" if hit else "AI"
        ai = None
        if config["key"]:
            k = (bank, fingerprint(target), cfg["model"], cfg["effort"])
            if k in jobs:
                if not hit:
                    source = "合并"
            else:
                t = jobs[k] = asyncio.create_task(
                    work(bank, target, name, bool(hit), cfg)
                )
                t.add_done_callback(lambda t: finished(k, t))
            if d.progressive and hit:
                await user("Bearer " + u["token"])
                if not enabled(bank):
                    raise HTTPException(403, "题库已停用")
                event(name, bank, source, (time.monotonic() - start) * 1000)
                return StreamingResponse(
                    review_stream(hit, jobs[k], u, bank, q if d.image else None),
                    media_type="application/x-ndjson",
                    headers={"X-Accel-Buffering": "no"},
                )
            try:
                result, imported = await asyncio.shield(jobs[k])
                if not hit and imported:
                    hit = lookup(bank, q)
                    if hit:
                        target, source = hit.question, "题库"
                ai = project(target, result)
            except (ValueError, HTTPException, TimeoutError):
                if not hit:
                    raise
                event(name, bank, "AI 复核失败")

        await user("Bearer " + u["token"])
        if not enabled(bank):
            raise HTTPException(403, "题库已停用")
        event(name, bank, source, (time.monotonic() - start) * 1000)
        if hit:
            return bank_response(hit, ai, q if d.image else None)
        return dict(question=target, source=source, **ai)
    except AmbiguousStem as e:
        event(name, bank, "失败")
        raise HTTPException(
            422, "截图内未包含题目" if d.image else str(e)
        ) from None
    except (ValueError, HTTPException) as e:
        event(name, bank, "失败")
        if isinstance(e, HTTPException):
            raise
        raise HTTPException(422, "题目或回答格式不完整，请重试") from None


class Account(Login):
    password: str = Field(default="", max_length=160)
    enabled: bool = True
    new: bool = False


@api.post("/api/users")
async def users(d: Account, u=Depends(admin)):
    if d.name == u["name"]:
        raise HTTPException(400, "不能修改管理员")
    old = one("select * from users where name=?", d.name)
    if d.new == bool(old):
        raise HTTPException(409, "用户已存在或状态改变，请刷新")
    if (not old or d.password) and len(d.password) < 7:
        raise HTTPException(400, "密码至少 7 位")
    pw = await asyncio.to_thread(secret, d.password) if d.password else old["password"]
    if d.new:
        write(
            "insert into users(password,enabled,name) values(?,?,?)",
            pw,
            d.enabled,
            d.name,
        )
    else:
        write(
            "update users set password=?,enabled=? where name=? and admin=0",
            pw,
            d.enabled,
            d.name,
        )
    for k, v in list(sessions.items()):
        if v[0] == d.name:
            sessions.pop(k)
    event(u["name"], 0, "更新用户 " + d.name)
    return {}


class Bank(BaseModel):
    id: int = 0
    name: str = Field(min_length=1, max_length=50)
    enabled: bool = True


@api.post("/api/bank")
async def edit_bank(d: Bank, u=Depends(admin)):
    if not d.name.strip():
        raise HTTPException(422, "请填写名称")
    if d.id:
        write(
            "update banks set name=?,enabled=? where id=?",
            d.name.strip(),
            d.enabled,
            d.id,
        )
    else:
        write("insert into banks(name) values(?)", d.name.strip())
    event(u["name"], d.id, "修改题库")
    return {}


class Settings(BaseModel):
    key: str = Field("", max_length=4096)
    base: str = Field(max_length=500)
    model: str = Field(min_length=1, max_length=200)
    models: list[str] = Field(default_factory=list, max_length=60)
    vision: bool
    json_mode: bool
    timeout: int = Field(ge=5, le=90)
    parallel: int = Field(ge=1, le=8)
    extract: str = Field(min_length=10, max_length=4000)
    solve: str = Field(min_length=10, max_length=4000)


@api.post("/api/config")
async def settings(d: Settings, u=Depends(admin)):
    global config, gate
    try:
        await asyncio.to_thread(model.check_url, d.base)
    except (ValueError, OSError):
        raise HTTPException(400, "请填写有效的 HTTPS 公网接口地址")
    if not d.key and d.base != config["base"]:
        raise HTTPException(400, "更改地址时请重新输入密钥")
    c = d.model_dump()
    models = []
    for name in c.get("models") or []:
        name = str(name).strip()
        if not name or len(name) > 200:
            raise HTTPException(422, "模型名无效")
        if name not in models:
            models.append(name)
    if c["model"] not in models:
        models.insert(0, c["model"])
    c["models"] = models
    c["key"] = c["key"] or config["key"]
    write(
        "insert or replace into settings values (1,?)",
        cipher.encrypt(json.dumps(c).encode()),
    )
    config = c
    gate = asyncio.Semaphore(config["parallel"])
    event(u["name"], 0, "更新模型")
    return {}


@api.post("/api/test/{mode}")
async def test_model(mode: str, u=Depends(admin)):
    try:
        if mode == "vision":
            im = Image.new("RGB", (600, 150), "white")
            ImageDraw.Draw(im).multiline_text(
                (10, 5),
                "Single choice: What is 2 + 2?\nA. 3\nB. 4",
                fill="black",
                font_size=26,
            )
            buf = io.BytesIO()
            im.save(buf, "PNG")
            q = await model.extract(config, base64.b64encode(buf.getvalue()))
            return {"message": q.stem + " / " + " / ".join(q.options)}
        r = await model.solve(
            config, Question(type="single", stem=DEMO[0][1], options=DEMO[0][2])
        )
        return {"message": "返回答案 " + "、".join(r["answers"])}
    except ValueError:
        raise HTTPException(422, "模型返回格式不正确")


@api.get("/api/admin")
async def overview(u=Depends(admin)):
    stats = rows(
        "select action,count(*) as n,round(avg(ms)) as ms from events where ts>? group by action",
        int(time.time()) - 86400,
    )
    return dict(
        users=rows("select name,enabled from users where admin=0"),
        agent_expires=one("select coalesce(max(expires),0) from agent_key")[0],
        banks=rows(
            "select b.*,count(q.id) as n from banks b left join questions q on q.bank=b.id group by b.id"
        ),
        settings={k: v for k, v in config.items() if k != "key"},
        configured=bool(config["key"]),
        stats=stats,
        events=rows("select * from events order by id desc limit 60"),
    )


@api.get("/api/questions")
async def listing(bank: int, search: str = "", skip: int = 0, u=Depends(admin)):
    return rows(
        "select * from questions where bank=? and instr(question,?) order by id desc limit 50 offset ?",
        bank,
        search,
        skip,
    )


@api.post("/api/remove/{qid}")
async def remove(qid: int, u=Depends(admin)):
    write("delete from questions where id=?", qid)
    event(u["name"], 0, "下架题目 " + str(qid))
    return {}


@api.post("/api/admin/agent-key")
async def issue_key(u=Depends(admin)):
    token = "pd_import_" + secrets.token_urlsafe(32)
    expires = int(time.time()) + 30 * 86400
    write(
        "insert or replace into agent_key values(1,?,?)",
        hashlib.sha256(token.encode()).hexdigest(),
        expires,
    )
    event(u["name"], 0, "生成导入密钥")
    return dict(token=token, expires=expires)


@api.post("/api/admin/agent-key/revoke")
async def revoke_key(u=Depends(admin)):
    write("delete from agent_key")
    event(u["name"], 0, "撤销导入密钥")
    return {}


async def importer(authorization: Annotated[str, Header()] = ""):
    row = one("select digest,expires from agent_key where id=1")
    prefix = "Bearer "
    if (
        not authorization.startswith(prefix + "pd_import_")
        or not row
        or row["expires"] <= time.time()
        or not hmac.compare_digest(
            hashlib.sha256(authorization[len(prefix) :].encode()).hexdigest(),
            row["digest"],
        )
    ):
        raise HTTPException(401, "导入密钥无效或已过期")


@api.get("/api/agent/banks")
async def agent_banks(_=Depends(importer)):
    return shared_banks()


class ImportQuestion(Question):
    model_config = ConfigDict(extra="forbid", strict=True)


class ImportItem(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True)
    bank: int = Field(ge=1, le=2**63 - 1)
    question: ImportQuestion
    answers: list[str] = Field(min_length=1, max_length=30)
    explanation: str = Field(default="", max_length=2500)


@api.post("/api/agent/questions")
async def agent_question(d: ImportItem, _=Depends(importer)):
    if not enabled(d.bank):
        raise HTTPException(403, "题库不存在或已停用")
    q = d.question
    try:
        result = validate(q, dict(answers=d.answers, explanation=d.explanation))
        project(q, result)
    except ValueError as exc:
        raise HTTPException(422, str(exc)) from None
    # Same deduplication key as normal queries. Never replace an existing record.
    old = one(
        "select id,result from questions where bank=? and exact=?",
        d.bank,
        fingerprint(q),
    )
    if old:
        previous = json.loads(old["result"])["answers"]
        same = (
            set(previous) == set(result["answers"])
            if q.type == "multi"
            else previous == result["answers"]
        )
        if not same:
            raise HTTPException(409, "已有不同答案，未覆盖，请管理员核对")
        return dict(status="duplicate", bank=d.bank, id=old["id"])
    save(d.bank, q, result)
    qid = one("select last_insert_rowid()")[0]
    event("Agent", d.bank, "导入题目 " + str(qid))
    return dict(status="created", bank=d.bank, id=qid)


@api.get("/api/demo")
async def demo():
    return [Question(type=t, stem=s, options=o) for t, s, o, *_ in DEMO]


@api.get("/")
async def index():
    return FileResponse(ROOT / "static/index.html")


api.mount("/static", StaticFiles(directory=ROOT / "static"))
