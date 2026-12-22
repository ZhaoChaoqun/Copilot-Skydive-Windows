# Copilot Skydive for Windows

[**迁移设计与上游差异**](docs/Skydive-Windows-Migration.md) · [macOS 对照版本 `3109744`](https://github.com/ZhaoChaoqun/Copilot-Skydive/tree/310974489803ec3a2b69140dca431cfe45a2db24)

**M2 预览：文字对话、单窗口图文问答和本地控件定位。** Skydive 是 Windows 11 原生 WPF 应用。配置自己的 Azure OpenAI 部署后，可以提问、追问或让助手在一张窗口图片上标出位置。不配置云服务也可使用本地定位。程序没有自动点击、键盘输入、语音采集或 MCP 控制入口。

## 助手对话

1. 解压对应架构的预览包，运行 `Skydive.Windows.exe`。需要 Windows 11 24H2 或更新版本和对应架构的 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)。
2. 在 **助手对话 → 配置 Azure OpenAI** 填写资源的 HTTPS 端点、部署名和 API 密钥，点 **使用此配置**。也可以点 **从环境变量加载**，读取当前进程的 `AZURE_OPENAI_ENDPOINT`、`SKYDIVE_TERRA_MODEL` 和 `AZURE_OPENAI_API_KEY`。不自动加载 `.env`，不把密钥写入文件。请勿将密钥粘到问题框、命令行历史或 Git 仓库。
3. 输入问题，点 **发送文字** 或按 `Ctrl+Enter`。只有发送时才连接 Azure，加载配置不验证凭据。**停止** 会取消本轮，**新对话** 清除本地上下文，**断开** 还会清除当前服务配置。

只接受 `https://<资源>.openai.azure.com` 或 `https://<资源>.services.ai.azure.com`，也可包含 `/openai/v1` 或 `/openai/v1/responses` 路径。使用 [Azure Responses API](https://learn.microsoft.com/en-us/azure/foundry/openai/how-to/responses) 的 **部署名**，不是资源名；图文问答还要求部署支持图像输入。未启用重定向或跨服务回退。

### 问“应该点哪里”

展开 **附加单窗口画面** → **列出窗口** → 选一个普通应用 → **截取并预览**。程序会将目标切到前台，只在内存里生成一张 JPEG。先用 **查看大图** 确认画面中没有敏感内容，再勾选本次授权并点 **发送图文**。例如：“请指出右侧的设置按钮在哪里”。如果模型返回合法位置，助手只在预览图上标注，不会移动真实鼠标。

| 操作 | 发给 Azure 的内容 |
|---|---|
| 本地定位、列出窗口、截取预览 | 无。没有后台截屏或录音 |
| 发送文字 | 当前问题和最近最多 4 轮成功的纯文字问答，不读取屏幕 |
| 发送图文 | 仅本次问题和已确认的这一张图；不带历史，不自动重试，图片和该轮回答不纳入后续请求 |

每次请求都设置 `store: false`，不使用 `previous_response_id`。这不等于承诺云服务没有合规留存；已发送的内容不能通过本地清除撤回。图片预览闲置 2 分钟、切换到本地定位、停止或清除时会失效。程序不主动将图片、对话和密钥写盘。

**分享限制：** 捕获前后都通过 UI Automation 检查窗口。遇到密码标记、编辑区、文档区、跨进程子树或遍历不完整时拒绝分享，因此浏览器、编辑器等窗口可能不可用。该检查不能识别所有自绘敏感内容，仍须人工核对。捕获失败不会改抓整个显示器。

## 本地定位（无需云服务）

1. 在 **本地定位** 页点击 **打开练习窗口**。程序会准备两个同名按钮，并填入“高亮右侧的设置”。
2. 点击 **允许本次定位并高亮**。目标窗口会切到前台，蓝框显示约 3 秒，不会替你按下按钮。
3. 试试只输入 `设置`（有歧义，不标记）或 `21`（不匹配 `121` 和 `10:21`）。切换、移动、缩放或关闭目标会使本次定位失效。**停止并清除**会撤销当前请求并清掉窗口列表、选择和查询。

要在其他应用中使用，点击 **列出窗口**，再从下拉框选择一个窗口。列出时只查询顶层窗口的标题、进程和可用性等元数据，不读控件。每次查找仍须单独确认；同名窗口之间不转移授权。

**前台限制：** 定位或截图时只请求一次窗口切换。如果 Windows 拒绝自动切换，请在提示后的 5 秒内手动切到所选窗口；超时或取消就不会读取控件或画面。已经开始读取后切换窗口会使本次授权失效。

### 能找到什么

- 默认只通过 **UI Automation** 读取所选窗口内可见、可用的按钮、复选框、单选框、选项卡、菜单项、链接、列表项和树节点等控件的名称与位置。不读取输入框的值。名称按完整文本匹配，可用 `左侧的`、`右侧的`、`上方的`、`下方的` 限定半区。
- 目标最小化、窗口身份不符、已知受限进程、控件歧义、读取超时或无法确认位置时不高亮。程序会检查目标区域的中心和四角是否被其他窗口挡住；这不是对所有像素的遮挡证明。自绘控件、跨进程子树和无法提供辅助功能信息的应用可能找不到。
- **未打包版本的本地定位只使用 UI Automation。** 有包身份和本地 OCR 语言包时，可单次勾选 OCR。仅当 UIA 完整查找无匹配且未发现敏感或无法核实的区域时，才使用 Windows Graphics Capture 读取该窗口一帧，在内存中识别词或整行。这不影响独立的图文预览；本地 OCR 授权不等于云端分享授权。

## 本地运行

从源码构建需要 .NET 10 SDK。首次构建需还原 Windows SDK 投影。在仓库根目录执行：

```powershell
dotnet build .\Skydive.slnx -c Release
dotnet run --project .\tests\Skydive.Core.Tests -c Release --no-build
dotnet run --project .\src\Skydive.Windows -c Release --no-build
```

第二条命令回放合成的 SSE 流和几何数据。第三条命令启动应用。以下**可选**检查需要可交互桌面，会短暂打开自建练习窗；不要在无桌面的 CI 上运行。附加 `--capture-sample` 才会用 WGC 捕获另一扇仅含合成文字的测试窗。测试使用进程内 HTTP 替身，不需要云端密钥或真实 Azure 请求。

```powershell
dotnet run --project .\tests\Skydive.Windows.Tests -c Release --no-build -- --interactive
dotnet run --project .\tests\Skydive.Windows.Tests -c Release --no-build -- --interactive --capture-sample
```

## 离线坐标预览

**为什么先做坐标。** 模型看到的是缩小后的图像，不是 Windows 的物理桌面。副屏可以处在主屏的左侧或上方，产生负坐标，而且两个轴的缩放不一定相等。离线示例将 `960 × 720` 图像映射到左上角为 `(-1920, -240)` 的 `1920 × 1080` 区域：

| 输入 | 预期 |
|---|---|
| `480, 360` | `(-960, 300)`，两个轴分别缩放 |
| `0, 0` | `(-1920, -240)`，保留负原点 |
| `960, 0` | 拒绝越界，不自动夹到边缘 |

## 工程与迁移路线

- [`Skydive.Core`](src/Skydive.Core)：Responses 流式客户端、只读 Wire 子集、坐标映射、名称和方位匹配。
- [`Skydive.Windows`](src/Skydive.Windows)：对话、单次分享确认、选窗与身份确认、限时 UIA 遍历、可选单窗 OCR、非激活穿透浮层和练习窗。
- [`Skydive.Core.Tests`](tests/Skydive.Core.Tests/Program.cs) 和 [`Skydive.Windows.Tests`](tests/Skydive.Windows.Tests/Program.cs)：分别覆盖离线规则与显式启用的 Windows 交互检查。

尚待实机验收：真实 Azure 部署、已签名 MSIX 的 OCR 和混合 DPI 多屏。后续控制仍须经过 Windows 自己的授权与目标复核；旧 Python 的 7 个 MCP 工具仅作可选兼容目标。
