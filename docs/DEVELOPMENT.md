# 开发和验证

- server/app.py 提供 FastAPI 路由、SQLite 初始化、权限和任务合并。数据目录只存在于服务器。题目、答案、账号、活动日志和模型设置持久化。密钥使用 Fernet 加密，主密钥为数据目录中的 key。会话 8 小时有效，保存在服务端进程内。
- server/questions.py 提供题型校验、提示词、规范化与答案重排。所有选项按当前页面顺序构成字符串数组。题目指纹包含题型、题干、空数与选项集合，顺序敏感题保留原序。StemQuery 和 PartialQuery 可检索或在截图请求明确启用 OCR 兜底时供模型判断信息是否充分，不能直接入库。导入仍需完整题面。
- server/matching.py 在服务启动时建立已启用题目的指纹、完整题干、连续双字和选项索引。先核对完整题面与题干。相同简答题可有多份参考答案，同题同选项的客观题若答案不一致则标记冲突。新增、停用、改名或下架后，下一次查询会重建索引。模糊检索时先合并同一道简答题的重复版本，再按词组稀有度和选项重合度选出最多 48 条，再核对局部题干、题型、空数、选项、否定词、数字、单位、运算符和方向。遇到可区分的相近题或文字误差，模型可在最多五个候选中选一个或放弃。若相同的可见内容无法区分冲突题目，则不选择题库答案。
- server/model.py 支持 OpenAI 兼容 Chat Completions 和图片 data URL。模型连接在服务生命周期内复用。默认提示词下，完整图片一次转录并独立答题。若只看到片段，先还原完整题目，再以该题面独立解题。核对候选时可以在同一轮独立回答选中的整题。自定义识图与解题提示词保持兼容。图片在内存中转码，服务端不保存截图。请另行确认服务商的数据保留策略。
- server/static 为原生 HTML、CSS、JavaScript，无打包依赖。管理接口仅对 admin 开放。脚本通过 Bearer 令牌访问，不将令牌写入本地存储。
- client 为 .NET 10 WPF，使用 WinForms 框选、Windows UI Automation 和 ONNX Runtime。自动监测每 125 毫秒取样，直接比较像素摘要，连续两帧稳定后开始读取。回显前再次检查窗口、画面和版本。自动识别同时读取可访问文本与本地 OCR。手动触发使用全局快捷键，预设选区后按需截图，旧答案在新结果显示后替换。自动监测期间按快捷键也能立即截图，开始识别前会更新监测基线，避免下一次取样取消请求。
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

登录响应含 `all_banks=true` 的服务端支持用 `bank=0` 搜索全部启用科目。还可以传入单科 ID。检索不会跨越所选范围。全题库未命中的完整题可由 AI 回答，但不会自动入库。

例如，向 `POST /api/resolve` 发送 `{"bank":0,"capture":true,"question":{"type":"partial","kind":"single","stem":"设置浮动控制面板的颜色深浅。","options":["常规"]}}`。只查题干时可使用 `type="stem"`。截图中的单选、多选类型未标明时，客户端可在默认单选题上附加 `inferred=true`。默认请求中，明确标为残缺的题目仅用于检索。完全没有题目或不足以区分候选时会返回 422。完整图片有独立解答，但题库答案冲突时，只返回 AI 结果。

### v0.3.2 的 OCR 请求

`POST /api/login` 响应的 `ocr_fallback` 表示服务器支持本协议，`vision` 表示登录时后台识图开关状态。新版客户端对自动监测和快捷键的本地识别请求同时指定 `capture=true`、`ocr_fallback=true`。第一轮只传文字，完全没读到时可传空的 `question` 和 `image`。老客户端和手动输入保留原协议。

服务端先按原范围检索。需要判断类型的可用文字调用一次模型，要求返回 `complete`、`type`、`answers` 和 `explanation`。题干、选项仍取原始输入，部分选项必须返回可见的选项文字。此分支和补图分支不会自动入库。

仅在本地截图信息不足且后台允许时，服务器返回 HTTP 422 和 `X-PracticeDesk-Retry: vision`。客户端检查请求版本、取消状态和登录会话后，用相同参数把 `question` 置空、`image` 设为当次选区的 PNG Base64，再 POST 一次。两轮共用客户端截止时间及同一条历史。响应正常时沿用 JSON 或两行 NDJSON。普通 422、网络错误或第二轮失败均不再次上传。

### 全题库与识图线索

管理员通过 `POST /api/all-banks` 提交 `{"enabled":true}` 可强制检索所有已启用科目。关闭时按客户端请求的 `bank` 检索，0 仍表示全部。登录结果里的 `all_banks` 是客户端能力标志，后台的 `GET /api/admin` 返回开关状态。管理员可用 `GET /api/admin/bank-review` 只读对照不同版本，该接口使用与检索相同的索引。

AI 直接识图可附带随机的 32 位小写十六进制 `vision_id`。同一登录会话可在图像请求期间向 `POST /api/vision-hint` 发送同一 ID 和 `question`。该接口不接收图片或答案，不返回题库内容。并发有空位时最多提前启动一次只读复核。只有最终匹配同一科目与题目时才能复用解题结果。若正式识图只返回未完成的简答题片段且有多解，同一次上传中完整命中的本地简答题可用于消歧。片段必须能在原题中逐字定位，不能覆盖完整识图结果、明确冲突或已被拒绝的候选。核对候选还要求相同的可见文字、选项和有序候选 ID。图片请求结束后，线索不再有效。

命中时返回 `question`、`answers`、`source`、`explanation`、`match_score` 和 `matched_bank`。若 `options_from_bank` 为 true，选项按题库顺序返回。若 `text_only` 为 true，悬浮窗和历史答案不显示字母。AI 答案通过校验后增加 `ai_answers`、`ai_explanation` 和 `answers_match`。选择题按内容映射，判断题统一真值，填空按空位逐项比对，简答仅忽略排版与句末标点的部分差异。复核不改写题库。客户端发送 `progressive=true` 时，需单独等待的复核使用 NDJSON，先显示题库答案，再更新同一条记录。若两份结果已经齐全，则直接返回 JSON。

v0.2.6 起桌面端在答题历史窗口提供 `/api/chat` 对话，并通过主窗口单独的 20 分钟超时客户端发送，避免长回复受 195 秒解题超时影响。客户端聊天请求包含当前模型、思考强度与完整消息上下文（含图片 data URL）。

桌面端请求包含 `progressive: true`。命中并需要等待单独复核时，服务端以 `application/x-ndjson` 发送两行 JSON，首行有 `review_pending: true`，第二行包含最终结果。复核失败时保留题库答案，权限失效时返回 detail。其余情况和旧客户端继续使用单个 JSON 响应。桌面端同时兼容两种响应。v0.2.0 起桌面端可附加可选 `model` 字段，服务端按该模型创建或复用该模型对应的解题任务。v0.2.1 起可再附加可选 `effort` 字段（minimal、low、high、max，默认 low；v0.2.9 起支持 minimal），除 minimal 以外，服务端将所选值作为 `reasoning_effort` 传给 OpenAI 兼容接口。不同模型或强度使用独立任务。桌面端登录后读取 `efforts` 与 `default_effort`，在本机保存上次选择。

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
python -m tests.Ocr.latency
~~~

`fragments` 渲染 60 张截图，覆盖 15、18、20、24 像素字号、标题和序号、截断题干、部分选项、完整题面与选项换序。它调用客户端 OCR 和解析器，用临时数据库验证 /api/resolve 返回的原题、答案、选项顺序和字母显示条件。

`latency` 在临时单进程服务里创建 1,300 道题。用 16、20、24 像素字号渲染完整题、片段和需要核对的带干扰题面，分别测试本地 OCR 与直接识图。客户端实际运行 ONNX、HTTP、NDJSON 和答案格式化，每次模型调用以固定 1 秒延迟和预设响应代替。输出从已有截图到第一份可显示答案和最终答案的毫秒数。该测试不含屏幕取样与 PNG 编码、真实公网与模型、窗口状态检查或 WPF 绘制，不能用于承诺实机延迟。

测试直接运行客户端的 C# OCR 引擎和题目解析器。核对题型、题干、每个选项及顺序，只统一中英文问号和填空标记。只要有一道未匹配，命令就返回非零。v0.2.5 升级为 PP-OCRv6 Small（RapidOCR 3.10.0 ONNX）后，在 Linux Chromium 环境下开发样本 20 题共 60 张全部匹配、独立样本 30 张全部匹配、题干片段与选项换序 40/40 全部匹配；同一客户端引擎下 PP-OCRv5 Mobile 在开发样本为 59/60，平均每张识别约 100 ms，v6 Small 约 140 ms。此结果不等于实际网站准确率，系统字体和缩放也会影响结果。

## 实机验收

1. 先用普通账号验证五道示例题。打开模拟页，测试默认顺序、打乱题序、选项变换、点击勾选、快速翻页和返回上一题。
2. 选同一科目，五个独立会话同时发送同一新题，检查解题事件只出现一次。切换科目后必须重新查询。实际识图费用另算。
3. 对比否定词、单位、数字及多选内容不同的相似题。断网、关闭模型、错误密钥和超时时不得缓存失败结果。
4. 在目标电脑检查 100% 与 125% 缩放、系统运行策略、普通权限、网络代理及浏览器无障碍支持。检查移动窗口或切换标签页后是否停止读取。使用 AI 识图前检查选区不含隐私信息。
