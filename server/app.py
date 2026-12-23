import asyncio, hashlib, hmac, os, secrets, sqlite3, time, json, io, base64
from contextlib import asynccontextmanager
from pathlib import Path
from difflib import SequenceMatcher
from typing import Annotated
from fastapi import FastAPI, Depends, Request, HTTPException, Header
from fastapi.responses import FileResponse, JSONResponse
from fastapi.staticfiles import StaticFiles
from fastapi.exceptions import RequestValidationError
from pydantic import BaseModel, Field
from cryptography.fernet import Fernet
from PIL import Image, ImageDraw
from . import model
from .questions import (
    Question,
    DEMO,
    EXTRACT,
    SOLVE,
    fingerprint,
    key,
    project,
    validate,
)

ROOT = Path(__file__).parent
HOME = Path(os.getenv("PRACTICE_HOME", ROOT / "data"))
DEFAULT = dict(
    base="https://api.openai.com/v1",
    model="",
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
        "insert or replace into questions(bank,exact,loose,question,result) values(?,?,?,?,?)",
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
    create table if not exists users(name text primary key, password text, admin integer default 0, enabled integer default 1,banks text);
    create table if not exists banks(id integer primary key,name text unique, enabled integer default 1);
    create table if not exists questions(id integer primary key autoincrement, bank integer,exact text,loose text,question text,result text,unique(bank,exact));
    create index if not exists fuzzy on questions(bank,loose);
    create table if not exists settings(id integer primary key, secret blob);
    create table if not exists events(id integer primary key, ts integer, name text, bank integer, action text, ms integer);
    """)
    row = one("select secret from settings where id=1")
    config = DEFAULT | (json.loads(cipher.decrypt(row[0])) if row else {})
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
            "insert into users(name,password,admin,banks) values('admin',?,1,'[]')",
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
        if not n.isdecimal() or len(n) > 8 or int(n) > 6000000:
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
    password: str = Field(min_length=10, max_length=160)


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


def access(u, b):
    return (u["admin"] or b in json.loads(u["banks"])) and one(
        "select 1 from banks where id=? and enabled", b
    )


@api.get("/api/banks")
async def banks(u=Depends(user)):
    return [
        r for r in rows("select id,name from banks where enabled") if access(u, r["id"])
    ]


def lookup(bank, q):
    row = one(
        "select result from questions where bank=? and exact=?", bank, fingerprint(q)
    )
    if row:
        return json.loads(row[0])
    for r in rows(
        "select question,result from questions where bank=? and loose=? limit 8",
        bank,
        fingerprint(q, True),
    ):
        old = Question.model_validate_json(r["question"])
        a, b = key(old, True), key(q, True)
        if (
            a != b
            or SequenceMatcher(None, old.stem, q.stem, autojunk=False).ratio() < 0.98
        ):
            continue
        try:
            return project(q, json.loads(r["result"]))
        except ValueError:
            continue


async def work(bank, q, name):
    async with gate:
        result = lookup(bank, q)
        if result:
            return result
        if not config["key"]:
            raise HTTPException(503, "题库未命中，请管理员配置模型")
        event(name, bank, "解题")
        result = await model.solve(config, q)
        save(bank, q, result)
        return result


def finished(k, t):
    jobs.pop(k, None)
    if not t.cancelled():
        t.exception()


class Query(BaseModel):
    bank: int
    question: Question | None = None
    image: str | None = Field(None, max_length=5800000)


@api.post("/api/resolve")
async def resolve(d: Query, u=Depends(user)):
    bank = d.bank
    if not access(u, bank):
        raise HTTPException(403, "无权使用此题库")
    if bool(d.image) == bool(d.question):
        raise HTTPException(422, "须提供图片或题目中的一种")
    start = time.monotonic()
    name = u["name"]
    try:
        q = d.question
        if d.image:
            async with gate:
                event(name, bank, "识图")
                q = await model.extract(config, d.image)
        result = lookup(bank, q)
        source = "题库"
        if not result:
            k = (bank, fingerprint(q))
            if k in jobs:
                source = "合并"
            else:
                source = "AI"
                t = jobs[k] = asyncio.create_task(work(bank, q, name))
                t.add_done_callback(lambda t: finished(k, t))
            result = await asyncio.shield(jobs[k])
        active = await user("Bearer " + u["token"])
        if not access(active, bank):
            raise HTTPException(403, "题库已停用")
        out = project(q, result)
        event(name, bank, source, (time.monotonic() - start) * 1000)
        return dict(question=q, source=source, **out)
    except (ValueError, HTTPException) as e:
        event(name, bank, "失败")
        if isinstance(e, HTTPException):
            raise
        raise HTTPException(422, "题目或回答格式不完整，请重试") from None


class Account(Login):
    password: str = Field(default="", max_length=160)
    enabled: bool = True
    banks: list[int]
    new: bool = False


@api.post("/api/users")
async def users(d: Account, u=Depends(admin)):
    if d.name == u["name"]:
        raise HTTPException(400, "不能修改管理员")
    old = one("select * from users where name=?", d.name)
    if d.new == bool(old):
        raise HTTPException(409, "用户已存在或状态改变，请刷新")
    if (not old or d.password) and len(d.password) < 10:
        raise HTTPException(400, "密码至少 10 位")
    pw = await asyncio.to_thread(secret, d.password) if d.password else old["password"]
    if d.new:
        write(
            "insert into users(password,enabled,banks,name) values(?,?,?,?)",
            pw,
            d.enabled,
            json.dumps(d.banks),
            d.name,
        )
    else:
        write(
            "update users set password=?,enabled=?,banks=? where name=? and admin=0",
            pw,
            d.enabled,
            json.dumps(d.banks),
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
        users=rows("select name,enabled,banks from users where admin=0"),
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


@api.get("/api/demo")
async def demo():
    return [Question(type=t, stem=s, options=o) for t, s, o, *_ in DEMO]


@api.get("/")
async def index():
    return FileResponse(ROOT / "static/index.html")


api.mount("/static", StaticFiles(directory=ROOT / "static"))
