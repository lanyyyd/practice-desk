import os, getpass
import uvicorn
from .app import HOME

if __name__ == "__main__":
    import sqlite3

    path = HOME / "desk.sqlite"
    need = True
    if path.is_file():
        with sqlite3.connect(path) as con:
            if con.execute("select 1 from sqlite_master where name='users'").fetchone():
                need = not con.execute("select 1 from users where admin=1").fetchone()
        con.close()
    if need and not os.getenv("PRACTICE_ADMIN_PASSWORD"):
        while True:
            pw = getpass.getpass("首次启动，请设置 admin 密码（10 到 160 位）: ")
            if 10 <= len(pw) <= 160:
                os.environ["PRACTICE_ADMIN_PASSWORD"] = pw
                break
    print("管理后台 http://127.0.0.1:" + os.getenv("PORT", "8765"))
    uvicorn.run(
        "server.app:api",
        host="127.0.0.1",
        port=int(os.getenv("PORT", "8765")),
        workers=1,
        access_log=False,
    )
