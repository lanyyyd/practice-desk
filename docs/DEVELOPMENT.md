# 开发和验证

- server/app.py 提供 FastAPI 路由、SQLite 初始化、权限和任务合并。数据目录只存在于服务器。题目、答案、账号、活动日志和模型设置持久化。密钥使用 Fernet 加密，主密钥为数据目录中的 key。会话 8 小时有效，保存在服务端进程内。
- server/questions.py 提供题型校验、提示词、规范化与答案重排。所有选项按当前页面顺序构成字符串数组。题目指纹包含题型、题干、空数与选项集合，顺序敏感题保留原序。仅查询可使用 StemQuery，导入仍需完整题面。
- server/matching.py 在指纹未命中时遍历所选科目。比较规范化后的完整题干、连续子串与少量识别误差。片段至少保留 4 个有效字符，其中至少 2 个在套话以外。优先完整、覆盖更高的匹配，保护数值、符号和否定词。候选同分且答案或选项不同会提示补充题面。
- server/model.py 支持 OpenAI 兼容 Chat Completions 和图片 data URL。识图与解题分开调用，识图仅转录题面。图片在内存重新编码，无持久截图。自有服务不会控制外部供应商的保存策略。
- server/static 为原生 HTML、CSS、JavaScript，无打包依赖。管理接口仅对 admin 开放。脚本通过 Bearer 令牌访问，不将令牌写入本地存储。
- client 为 .NET 10 WPF，使用 WinForms 框选、Windows UI Automation 和 ONNX Runtime。题区内容变化会立即使之前的结果失效，两帧相同再读取，回显前再次检查画面、窗口和版本。首次登录后使用服务端返回的题库 ID。悬浮窗由独立文字层和状态层组成，状态层颜色跟随答案文字颜色，状态依次为“正在截图”“正在上传”“思考中..”；上传完成由自定义 HttpContent 写流回调触发。自动模式优先本地 OCR，失败后再用 UI Automation 文本；OCR 命中题库时先展示题库答案并等待 NDJSON 第二行 AI 复核结果。AI 识图返回 422「截图内未包含题目」时只显示状态提示并保持监测，不触发 Fail。暂停按钮在暂停后切换为“继续”，再次点击按原触发方式恢复。手动模式通过 RegisterHotKey 注册全局快捷键，只按需截取预设区域，不运行画面监测计时器，旧答案保留到新结果替换。v0.3.0 起自动监测同样注册快捷键：`WndProc` 在非手动且计时器运行时调用 `ManualCaptureAsync(forced: true)` 立即截图，结束后把 `previous/sent/lastQuestion` 同步为当前帧，避免计时器重复提交同一页面；运行中修改快捷键会立即重新注册，注册失败仅提示。悬浮窗字号滑块默认 12、范围 6–36。
- POST /api/login 接收 name、password。GET /api/banks 列出可用科目。GET /api/models 返回管理员预设、允许客户端切换的模型列表与默认模型，并返回所有模型开放思考强度 `efforts`（v0.2.9 起为 `minimal`、`low`、`high`、`max`）与 `default_effort`（`low`）。POST /api/resolve 接收 bank 与 question 或 image，后两者二选一；可选 model 字段须属于预设模型列表，否则返回 422；可选 effort 字段须为 minimal、low、high、max 之一（大小写不敏感），省略或留空按 low 处理，其他值返回 422。question 字段为 type、stem、options、blanks、complete。image 为 PNG 或 JPEG 的 Base64 字符串。HTTP 请求直接等待共享任务，无需单独轮询；相同题目按所选模型与思考强度分别合并，不同模型或不同强度不会互相复用答案。
- 账号注册、停用和密码修改使用 /api/users。题库编辑、检索和下架分别为 /api/bank、/api/questions 和 /api/remove/{id}。/api/config 保存配置，models 字段为客户端可选模型列表。/api/admin/models 使用表单中的 Base URL 和 API Key 请求提供商 /models，返回可选模型供后台勾选，不落库。/api/test/text 和 /api/test/vision 测试真实提供商。

## 聊天接口（v0.2.6）

- `POST /api/chat` 需要登录，接收 `messages`（1–500 条，每条 `role` 为 user 或 assistant，`text` 最多 900000 字，`images` 为最多 4 个 `data:image/png;base64,...` 或 `data:image/jpeg;base64,...`），可附加 `model`、`effort`，校验规则与解题接口一致。最后一条必须为 user，所有消息不能为空。
- 服务端用 `model.trim_chat` 从新到旧按 `estimate_tokens`（非 ASCII 字符按 1 token，ASCII 每 4 字符 1 token，每张图片按 1500 token）累计，保留不超过 `CHAT_CONTEXT = 1000000` token 的连续尾部消息，其余丢弃并在响应 `truncated` 返回条数。保留消息中的图片会验证格式与像素上限（600 万像素）；开启 vision 前不允许图片。响应包含 `content`、`model`、`effort`、`truncated`、`context_tokens`、`context_limit`、`max_output`、`usage`。
- 上游调用 OpenAI 兼容 `/chat/completions`，附加 `max_tokens=384000`，使用所选思考强度；v0.3.0 起 `effort=minimal` 时所有请求（解题、识图、对话与流式）都不发送 `reasoning_effort` 字段，其余档位原样传递；v0.2.7 起请求 `stream: true`，解析上游 SSE 中的 `delta.reasoning_content`（兼容 `reasoning`）和 `delta.content`，并支持供应商忽略 `stream` 直接返回 JSON 的情况。等待上限 900 秒；上游非 2xx 返回 502。`/api/chat` 的请求体上限放宽到 48 MB（其他 POST 仍为 6 MB）。
- v0.2.7 的 `POST /api/chat` 增加可选 `stream`（默认 false）。`stream=true` 时返回 `application/x-ndjson`：首行 `{"type":"meta",...}`（模型、思考强度、上下文裁剪信息），接着是若干 `{"type":"reasoning","delta":"..."}` 与 `{"type":"content","delta":"..."}`，最后 `{"type":"done","content":"完整正文","reasoning":"完整思考","usage":...,"finish_reason":...}`；连接后出错则输出 `{"type":"error","detail":"..."}`。`stream=false` 时保持 v0.2.6 的单个 JSON 响应，兼容旧客户端。
- 客户端 `AnswerFeed.Chat` 发送 `stream: true` 并按响应类型兼容 NDJSON 与旧 JSON；`reasoning/content` 增量通过 `ChatStreamHandlers` 回调实时更新 `ChatEntry`，`ChatTurn.Reasoning` 将思考内容随聊天记录加密保存。`HistoryWindow` 的助手气泡显示「原始思考」区域，v0.2.9 起为默认折叠的 `Expander`（OpenAI / DeepSeek 样式）：生成中标题为「思考中…」，完成为「原始思考」，展开后内容仍随流式刷新。窗口的取消令牌在清空或关闭时只 `Cancel` 不 `Dispose`（释放后访问 `CancellationToken` 成员会抛 `ObjectDisposedException` 导致闪退），`HistoryWindow.IsCanceled` 对令牌访问做了保护；Windows 自检在清空记录后最小化主窗口调用 `Fail`，断言窗口保持最小化、悬浮窗显示错误且监测未被停止。
- 客户端 `MainWindow.Fail` 不再恢复或激活主窗口，也不再停止计时器或手动监听，只把错误写入状态栏并通过 `ShowErrorStatus` 显示在悬浮窗（v0.2.8）；自动模式依靠画面变化重新请求，手动模式保留旧答案。框选失败与快捷键占用同样使用悬浮窗提示。Windows 自检会最小化主窗口后调用 `Fail`，断言窗口保持最小化且悬浮窗状态层显示错误文本。
- 客户端 `HistoryWindow` 底部输入框支持回车发送与 Ctrl+V：仅当剪贴板含文件列表或图片时拦截 Ctrl+V 并直接上传发送（截图/图片、常见文本文件）；纯文字不拦截，由 TextBox 普通粘贴到输入框后手动回车发送（v0.2.8）。图片经 `EncodeImage` 缩放到最长边 1280 并以 JPEG 质量 85 上传。聊天记录存于 `HistoryStore` 的 `<hash>.chat.bin`（DPAPI 加密，与答题历史的 scope 一致），`AnswerHistory` 维护聊天与答题记录合并的 `Timeline`，并在本地按相同 100 万 token 预算与 20 MB 体积上限裁剪。会话扩展开关与当前模型/思考强度复用主窗口选择。

## 查询入参和答案比较

可向 `POST /api/resolve` 发送 `{"bank":1,"question":{"type":"stem","stem":"中国的首都"}}`。省略 type 或使用无选项的 single、multi 也支持片段查询。查询片段未命中时返回 422，不直接将片段发给模型或保存为新题。图片请求若识图结果不完整、无有效题干或仅有的题干片段未命中题库，统一返回 422 且 detail 为“截图内未包含题目”，桌面端据此在悬浮窗提示并继续监测；文字片段未命中仍返回“未匹配到题库，请补充题干或完整选项”。完整题目未命中仍可按原流程解题和入库。

响应继续提供 question、answers、source 和 explanation，命中时是题库内容。若 options_from_bank 为 true，返回的选项为题库顺序。配置模型后，服务端只发送完整题面供 AI 复核。成功时增加 ai_answers、ai_explanation 和 answers_match。复核不会写入或纠正题库。选择题先按选项原文映射到页面顺序，判断题统一真值，填空按空位逐项比对，简答仅忽略排版与句末标点的部分差异。没有有效的复核结果时不返回这些 AI 字段。

v0.2.6 起桌面端在答题历史窗口提供 `/api/chat` 对话，并通过主窗口单独的 20 分钟超时客户端发送，避免长回复受 195 秒解题超时影响。客户端聊天请求包含当前模型、思考强度与完整消息上下文（含图片 data URL）。

桌面端请求包含 `progressive: true`。命中并启用复核时，服务端以 `application/x-ndjson` 发送两行 JSON，首行有 `review_pending: true`，第二行包含最终结果。复核失败时保留题库答案，权限失效时返回 detail。其余情况和旧客户端继续使用单个 JSON 响应。桌面端同时兼容两种响应。v0.2.0 起桌面端可附加可选 `model` 字段，服务端按该模型创建或复用该模型对应的解题任务。v0.2.1 起可再附加可选 `effort` 字段（minimal、low、high、max，默认 low；v0.2.9 起支持 minimal），服务端将该值作为 `reasoning_effort` 传给 OpenAI 兼容接口，并按“模型 + 思考强度”隔离解题任务；桌面端登录后读取 `efforts` 与 `default_effort`，在本机保存上次选择。

## 答题历史与简答题（v0.2.4）

- 题库命中响应增加 `match_score`，取值为 0 到 1。图片转录结果和完整匹配题目不同时，两阶段响应都附加 `submitted_question`。文字查询直接使用客户端发出的题面。
- `POST /api/short-answer` 需要登录，传入 `bank`、完整的 `question`（仅 `short`）和 `action`，可附加 `model`、`effort`。选择 `shorten` 时携带 `answer` 正文（1～8000 字），选择 `refresh` 时省略该字段。两者使用相同的模型白名单、并发限制和输出校验，绕过查库、共享解题任务和入库逻辑，成功后返回 `source="AI"` 的普通回答。
- Windows 端把同一次查询的两个阶段合并为一条记录。剪贴板仅接受已确认有效的 AI 简答题正文。题库命中取 `ai_answers`，来源为 AI 或合并时取 `answers`。每次查询至多复制一次。
- 历史按服务地址和账号隔离，使用 Windows DPAPI 当前用户范围加密。CI 的 Windows 自检通过本地模拟响应验证历史窗口、实际剪贴板、两个按钮和加密记录回读。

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
python -m tests.Ocr.fragments
~~~

最后一条命令渲染 40 张题干截图，覆盖 15、18、20、24 像素字号、有无题型、完整题面及换序选项。它调用客户端 OCR 和解析器，用临时数据库验证 /api/resolve 返回的原题、答案和选项顺序。未调用外部模型。

测试直接运行客户端的 C# OCR 引擎和题目解析器。核对题型、题干、每个选项及顺序，只统一中英文问号和填空标记。只要有一道未匹配，命令就返回非零。v0.2.5 升级为 PP-OCRv6 Small（RapidOCR 3.10.0 ONNX）后，在 Linux Chromium 环境下开发样本 20 题共 60 张全部匹配、独立样本 30 张全部匹配、题干片段与选项换序 40/40 全部匹配；同一客户端引擎下 PP-OCRv5 Mobile 在开发样本为 59/60，平均每张识别约 100 ms，v6 Small 约 140 ms。此结果不等于实际网站准确率，系统字体和缩放也会影响结果。

## 实机验收

1. 先用普通账号验证五道示例题。打开模拟页，测试默认顺序、打乱题序、选项变换、点击勾选、快速翻页和返回上一题。
2. 选同一科目，五个独立会话同时发送同一新题，检查解题事件只出现一次。切换科目后必须重新查询。实际识图费用另算。
3. 对比否定词、单位、数字及多选内容不同的相似题。断网、关闭模型、错误密钥和超时时不得缓存失败结果。
4. 在目标电脑检查 100% 与 125% 缩放、系统运行策略、普通权限、网络代理及浏览器无障碍支持。检查移动窗口或切换标签页后是否停止读取。使用 AI 识图前检查选区不含隐私信息。
