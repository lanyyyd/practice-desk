# 练习桌 · Practice Desk

供小组在允许 AI 辅助的练习页面使用的 Windows x64 桌面工具。支持单选、多选、判断、填空和简答。服务端用 Python、FastAPI 和一份服务器 SQLite 数据库，包含中文后台、账号管理和模拟单题页面。无需 Docker、Node、Redis 或单独安装数据库。

## 先试用

1. 打开 [Releases](https://github.com/lanyyyd/practice-desk/releases)，下载服务端和 Windows 客户端两个 ZIP，各自解压。只有管理员需要运行服务端。
2. 在服务端解压目录使用 Python 3.12，运行下面的命令，按提示创建 admin 密码。

~~~sh
python -m venv .venv
# Windows 用 .venv\Scripts\python.exe 替代下面的 .venv/bin/python
.venv/bin/python -m pip install -r server/requirements.txt
.venv/bin/python -m server.start
~~~

3. 打开 http://127.0.0.1:8765 ，使用 admin 登录。先点「练习」查询默认题目，应显示 C 北京。示例题库仅含五题，无需 API Key。
4. 在「账号」里给每人注册账号，密码至少 7 位，可用纯数字。全部已启用题库自动对所有成员开放。远程部署按 [部署手册](docs/DEPLOY.md) 配置 HTTPS。
5. 解压完整 Windows 包后双击 PracticeDesk.exe，登录并打开「模拟页」。在浏览器中预留好题区，再切回客户端点击「框选并开始」。[客户端说明](docs/CLIENT.md)
6. 要解答新题，管理员需配置 OpenAI 兼容的 Chat Completions 接口并实际测试。支持自定义模型和多模态图片输入。模型可能答错，活动日志中的命中仅表示已有记录。

## 版本范围

v0.1.4 为客户端更新，增加答案最短显示时间（2 秒）并过滤轻微悬停变色和单帧变化。已部署 v0.1.3 的服务器可继续使用。

从 v0.1.2 及更早版本升级时需要更新客户端及服务端。升级前停服备份数据目录。客户端内置 PP-OCRv5 Mobile 检测与识别模型，保留可拖动悬浮窗和简答题自动复制。管理员可在「Agent 导入」下载 [AGENT.md](server/static/AGENT.md)，生成专用密钥，交给能发起 HTTP 请求的 Agent 按科目逐题上传。

- 客户端负责选区变化检测、网页可访问文本提取、本地中文 OCR、AI 图片模式和手动粘贴。答案悬浮窗可以调整字号、文字颜色和白底不透明度。
- 服务端按题库、题型和题面查找，共享答案内容。普通选择题选项顺序可变。相同新题合并解题请求，识图请求单独计费。
- 首版为单机单进程服务，定位约 5 人的小组。没有自动提交、离线题库或用户纠错投票。管理后台可以下架错误记录。
- 目标为 Windows 10 x64 的常规单列练习页。不同浏览器、屏幕缩放、系统策略和网页结构仍需现场验证。不要用于禁止 AI 的考试或未授权内容。

参阅 [开发与测试](docs/DEVELOPMENT.md) 和 [依赖说明](NOTICE.md)。
