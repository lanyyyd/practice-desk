# 开发和验证

- server/app.py 提供 FastAPI 路由、SQLite 初始化、权限和任务合并。数据目录只存在于服务器。题目、答案、账号、活动日志和模型设置持久化。密钥使用 Fernet 加密，主密钥为数据目录中的 key。会话 8 小时有效，保存在服务端进程内。
- server/questions.py 提供题型校验、提示词、规范化与答案重排。所有选项按当前页面顺序构成字符串数组。题目指纹包含题型、题干、空数与选项集合，顺序敏感题保留原序。相似匹配只放宽排版差异，并且要求题干序列相似度至少 0.98。不会用语义近似直接复用。
- server/model.py 支持 OpenAI 兼容 Chat Completions 和图片 data URL。识图与解题分开调用，识图仅转录题面。图片在内存重新编码，无持久截图。自有服务不会控制外部供应商的保存策略。
- server/static 为原生 HTML、CSS、JavaScript，无打包依赖。管理接口仅对 admin 开放。脚本通过 Bearer 令牌访问，不将令牌写入本地存储。
- client 为 .NET 10 WPF，使用 WinForms 框选、Windows UI Automation 和 ONNX Runtime。题区内容变化会立即使之前的结果失效，两帧相同再读取，回显前再次检查画面、窗口和版本。首次登录后使用服务端返回的题库 ID。
- POST /api/login 接收 name、password。GET /api/banks 列出可用科目。POST /api/resolve 接收 bank 与 question 或 image，后两者二选一。question 字段为 type、stem、options、blanks、complete。image 为 PNG 或 JPEG 的 Base64 字符串。返回 question、answers、source、explanation。HTTP 请求直接等待共享任务，无需单独轮询。
- 账号注册、停用和密码修改使用 /api/users。题库编辑、检索和下架分别为 /api/bank、/api/questions 和 /api/remove/{id}。/api/config 保存配置。/api/test/text 和 /api/test/vision 测试真实提供商。

## 本地测试和构建

安装 Python 3.12 和 .NET 10 SDK，在仓库根目录执行

~~~sh
python -m pip install -r server/requirements.txt pytest
python -m pytest -q
python tools/model.py
dotnet run --project tests/Core -c Release
dotnet publish client -c Release -r win-x64 --self-contained -o dist/PracticeDesk
~~~

在 Windows 上运行 dist/PracticeDesk/PracticeDesk.exe --smoke，退出码应为 0。该检查加载 OCR、执行简单识别、检查选项映射并初始化 WPF 窗口。实际网页另测。更新 VERSION 为新版本号（例如 v0.1.1）并推送 main，GitHub Actions 会自动测试、打包并创建 Release。不要复用已发布的标签。

## 中文 OCR 回归

本地准备 Noto Sans CJK SC 字体、Pillow 和带 Chromium 的 Python Playwright。可设置 CHROMIUM 指向已安装的浏览器可执行文件。先执行 python tools/model.py，再从仓库根目录运行以下命令。只渲染脚本内的合成练习题，数据保存在被忽略的 dist 下。

~~~sh
python tests/Ocr/samples.py dist/samples
dotnet run --project tests/Ocr -c Release -- dist/samples
python tests/Ocr/samples.py dist/holdout --holdout
dotnet run --project tests/Ocr -c Release -- dist/holdout
~~~

测试直接运行客户端的 C# OCR 引擎和题目解析器。核对题型、题干、每个选项及顺序，只统一中英文问号和填空标记。只要有一道未匹配，命令就返回非零。v0.1.3 在 Linux Chromium 131 环境下用 15、18、20 像素三种版式，开发样本 20 题共 60 张全部匹配，另 10 题共 30 张独立样本匹配 29 张。“旧报纸”曾被多识别出一个 I。此结果不等于实际网站准确率，系统字体和缩放也会影响结果。

## 实机验收

1. 先用普通账号验证五道示例题。打开模拟页，测试默认顺序、打乱题序、选项变换、点击勾选、快速翻页和返回上一题。
2. 选同一科目，五个独立会话同时发送同一新题，检查解题事件只出现一次。切换科目后必须重新查询。实际识图费用另算。
3. 对比否定词、单位、数字及多选内容不同的相似题。断网、关闭模型、错误密钥和超时时不得缓存失败结果。
4. 在目标电脑检查 100% 与 125% 缩放、系统运行策略、普通权限、网络代理及浏览器无障碍支持。检查移动窗口或切换标签页后是否停止读取。使用 AI 识图前检查选区不含隐私信息。
