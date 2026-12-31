# 无 Docker 部署

下面以 Ubuntu 24.04、Python 3.12、单个服务进程为例。服务器 ZIP 已包含静态后台，无需构建前端。正式使用请准备一个已指向服务器的域名及 HTTPS 反向代理。不要将整个项目目录配置成网站静态根目录。

## 安装与初始化

在解压目录执行。以下假设是全新安装，已有同名账户或服务时请先核对路径。

~~~sh
sudo apt-get update
sudo apt-get install -y python3-venv
sudo useradd --system --home-dir /var/lib/practice-desk --create-home --shell /usr/sbin/nologin practice-desk
sudo install -d -m 755 /opt/practice-desk
sudo cp -R server /opt/practice-desk/
sudo install -d -m 700 -o practice-desk -g practice-desk /var/lib/practice-desk
sudo python3 -m venv /opt/practice-desk/.venv
sudo /opt/practice-desk/.venv/bin/python -m pip install -r /opt/practice-desk/server/requirements.txt
cd /opt/practice-desk
sudo -u practice-desk env PRACTICE_HOME=/var/lib/practice-desk .venv/bin/python -m server.start
~~~

首次启动时在终端输入 10–160 位管理员密码。账号固定为 admin。看到服务启动后按 Ctrl+C，改用 systemd 托管。密码只在首次创建时生效，后续启动不会重置。默认监听 127.0.0.1:8765。PRACTICE_HOME 指定持久数据目录，不设置则为 server/data。PORT 可覆盖端口。

## 开机启动

回到解压目录，将附带的服务文件安装到 systemd。

~~~sh
sudo install -m 644 docs/practice-desk.service /etc/systemd/system/practice-desk.service
sudo systemctl daemon-reload
sudo systemctl enable --now practice-desk
sudo systemctl status practice-desk
curl -f http://127.0.0.1:8765/api/demo
~~~

## 通过 HTTPS 对外提供服务

若已有 1Panel、宝塔、Nginx 或 Caddy，可直接把单独的 HTTPS 站点代理至 http://127.0.0.1:8765 ，根路径转发，保留 Authorization，关闭缓存。允许请求体 6 MB，读取超时建议 200 秒。不要公开 8765 或在日志中记录请求正文。只有受信任的本机代理可设置来源地址。Caddy 站点示例（需替换域名，合并到自己的配置，检查后重载）

~~~text
practice.example.com {
    reverse_proxy 127.0.0.1:8765
}
~~~

## 配置与试用

1. 打开站点，使用 admin 登录。在「题库」下新增科目，在「账号」中注册普通用户，密码为 7 至 160 位，允许纯数字。所有成员自动共享全部已启用科目。系统只允许管理员建号，没有公共注册入口。保存成员修改会撤销其已有会话。
2. 在「模型」中填写公网 HTTPS Base URL（含 /v1 或服务商指定前缀，勿追加 /chat/completions）和密钥，点击「获取模型列表」。接口会使用当前表单中的地址和密钥请求 `/models`，但不会自动保存。勾选允许客户端切换的模型、填写默认模型后保存配置，再点文字测试。未勾选的模型即使供应商存在也无法从客户端选择。所有勾选的模型都会向客户端开放思考强度 low、high、max（默认 low），服务端通过 OpenAI 兼容的 `reasoning_effort` 字段传递，无需额外配置；若供应商提示参数错误，请确认其支持该字段与所选的强度值。先检查供应商的图片传输政策，再开启图片能力并测试识图。测试会产生真实费用。JSON Object 开关只对支持该参数的服务启用。
3. 把站点根地址和独立账号分发给成员。不要分发管理员账号或 AI 密钥。客户端只需站点地址。
4. 限制接口用量和供应商预算。核对后台的识图数、解题数与失败数，实际费用以供应商为准。AI 结果按格式校验后即共享，不代表已人工核验。下架后下次将重新查询。
5. 服务只运行一个 worker。不要启用多进程，登录会话、限速和待处理任务在内存中。重启需重新登录。排障用 sudo journalctl -u practice-desk -n 100。

## Agent 导入

在「Agent 导入」页生成导入密钥并下载 AGENT.md。通过受信任的配置把服务器根地址和密钥提供给 Agent，另行发送指南及题目来源。每次仅有一枚有效密钥，可访问所有启用题库的名称和 ID，并向这些库新增题目。使用完可立即撤销。切勿将密钥放进可分享的文档，勿向 Agent 提供管理密码。Agent 在其运行环境解析文档，服务端只接收结构化单题，不保存整份文件。

## 备份与升级

### 从 v0.2.3 升级到 v0.2.4

停服并备份原数据目录后，按下方通用步骤替换服务端代码，再更新 Windows 便携客户端。无需迁移数据库、重导题库或改动已有模型配置。若代理限制了 API 路由，请允许登录用户向 `/api/short-answer` 发送 POST 请求。旧服务端不支持历史中的缩写与重新作答。

历史仅保存在客户端。缩写会把原题和当前正文交给所选模型，重新作答只发送原题。这两种操作都会产生独立的模型调用，计入后台「AI 解题」统计，不写入共享题库。管理员可以在「近期活动」中查看「简答缩写」和「简答重答」事件。

### 从 v0.2.2 升级到 v0.2.3

v0.2.3 修复本地识别失败时仍弹出主窗口并停止监测的问题，识别不完整统一在悬浮窗提示「截图内未包含题目」并继续监测；需要同时更新服务端和 Windows 客户端。题库、账号、密钥、模型与思考强度配置保持兼容，无需重新配置。升级前仍建议停服备份数据目录。

### 从 v0.2.1 升级到 v0.2.2

v0.2.2 调整客户端自动识别为 OCR 优先、暂停/继续按钮、悬浮窗提示颜色和识图失败处理，并统一服务端图片识图失败提示；需要同时更新服务端和 Windows 客户端。题库、账号、密钥、模型与思考强度配置保持兼容，无需重新配置。升级前仍建议停服备份数据目录。

### 从 v0.2.0 升级到 v0.2.1

v0.2.1 增加客户端思考强度选择（low / high / max，默认 low），需要同时更新服务端和 Windows 客户端。题库、账号、密钥和模型配置保持兼容，无需重新获取模型列表或重新框选。升级前仍建议按下方步骤停服备份数据目录。

### 从 v0.1.x 升级到 v0.2.0

v0.2.0 增加客户端模型切换、悬浮窗状态提示与手动快捷键模式，需要同时更新服务端和 Windows 客户端。题库结构、账号、密钥和模型配置保持兼容，原有配置自动把默认模型作为唯一可选模型，管理员可在「模型」页重新获取并勾选更多模型。升级前仍建议按下方步骤停服备份数据目录。

### 从原版 v0.1.4 升级到题库更新版

1. 停止服务，完整备份 `PRACTICE_HOME` 和现有代码。若没有设置该变量，数据在 `server/data`，替换代码前先将它移出目录。保留 `desk.sqlite`、可能存在的 WAL 文件及 `key`。
2. 解压本次服务端包，替换整个 `server` 代码目录，确认有 `server/matching.py` 与新的 `server/static`。恢复原数据目录、服务用户权限和环境变量。沿用原虚拟环境、依赖和启动方式（例如 `.venv/bin/python -m server.start` 或原 systemd 服务）。本次未变更题库结构、导入格式和题目指纹。
3. 使用本次的 Windows x64 便携包，单独解压到新目录。若原来使用 `server.txt`，将其复制到新目录。重新登录并确认各科题目数量。浏览器后台若显示旧界面，请强制刷新。
4. 选「示例 · 常识练习」，在「练习」中选「只查题干」并输入「中国的首都」，应查到「北京」。验证后再换到实际科目。需要回滚时，停服后恢复旧代码、备份数据和旧客户端。

配置 AI 后，即使命中题库也会发送完整题面供模型独立解题，每次通常增加一次解题调用。相同题目同时请求可合并。图片识别另计，建议先检查预算和题面传输授权。原版默认识图提示词会自动支持题干片段，自定义提示词保持原样。自定义识图要支持该功能时，请要求模型只对一段清晰、无选项的单题题干返回 `type="stem"` 和空选项。

### 更早的版本和通用备份

v0.1.3 启动时会建立导入密钥表，并为旧填空题更新匹配索引。原有按用户选择的题库范围将不再生效。若有不希望全员使用的科目，请在升级前先在「题库」页全局停用。旧用户的账号和原密码保留。

停服后备份整个 PRACTICE_HOME 目录，包括 desk.sqlite、可能存在的 WAL 文件及 key，存放到受限、加密的备份位置。无法恢复 key 时不能解密配置。数据库与密钥同机，需限制系统账户权限。备份不要提交 Git。恢复时停服并恢复到同一路径，确认服务用户拥有权限，再启动并核对题数、账号和模型。建议每日执行备份并定期测试恢复。

升级先停服并备份，用新版本 server 代码替换旧代码，保留独立的数据目录，重新安装依赖再启动。保留上个版本的代码与备份以便回滚。若使用默认 server/data 路径，替换目录前必须先移出数据。
