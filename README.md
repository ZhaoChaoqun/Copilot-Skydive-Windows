# Copilot Skydive for Windows

[**迁移设计与上游差异**](docs/Skydive-Windows-Migration.md) · [macOS 对照版本 `26dfda9`](https://github.com/ZhaoChaoqun/Copilot-Skydive/tree/26dfda9cdb2d67f2902bdfe3a4bda8d3b7e3627a)

**M1 预览：选一个窗口，输入控件名称，用蓝框标出位置。** 这是 Windows 11 的原生 WPF 应用。查询在本机完成，不点击、不输入、不启用麦克风、不保存画面或日志、不向云端发送数据。当前没有模型会话、语音、MCP 或桌面控制功能。

## 先试练习窗口

1. 打开 **Skydive.Windows.exe**，点击 **打开练习窗口**。程序会准备两个同名按钮，并填入“高亮右侧的设置”。
2. 点击 **允许本次定位并高亮**。目标窗口会切到前台，蓝框显示约 3 秒，不会替你按下按钮。
3. 试试只输入 `设置`（有歧义，不标记）或 `21`（不匹配 `121` 和 `10:21`）。切换、移动、缩放或关闭目标会使本次定位失效。**停止并清除**会撤销当前请求并清掉窗口列表、选择和查询。

要在其他应用中使用，点击 **列出窗口**，再从下拉框选择一个窗口。列出时只查询顶层窗口的标题、进程和可用性等元数据，不读控件。每次查找仍须单独确认；同名窗口之间不转移授权。

### 能找到什么

- 默认只通过 **UI Automation** 读取所选窗口内可见、可用的按钮、复选框、单选框、选项卡、菜单项、链接、列表项和树节点等控件的名称与位置。不读取输入框的值。名称按完整文本匹配，可用 `左侧的`、`右侧的`、`上方的`、`下方的` 限定半区。
- 目标最小化、窗口身份不符、已知受限进程、控件歧义、读取超时或无法确认位置时不高亮。程序会检查目标区域的中心和四角是否被其他窗口挡住；这不是对所有像素的遮挡证明。自绘控件、跨进程子树和无法提供辅助功能信息的应用可能找不到。
- **未打包版本只能用 UI Automation。** 有包身份和本地 OCR 语言包时，可单次勾选 OCR。仅当 UIA 完整查找无匹配且未发现密码框、编辑区、文档区或跨进程子树时，才使用 Windows Graphics Capture 读取该窗口一帧，在内存中识别词或整行。不会退到全屏捕获。敏感界面请不要授权。

## 本地运行

目标系统为 Windows 11 24H2 或更新版。运行框架依赖型预览包需要对应架构的 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)；从源码构建需要 .NET 10 SDK。首次构建需还原 Windows SDK 投影，之后程序运行不需要网络或 Azure 凭据。在仓库根目录执行：

```powershell
dotnet build .\Skydive.slnx -c Release
dotnet run --project .\tests\Skydive.Core.Tests -c Release --no-build
dotnet run --project .\src\Skydive.Windows -c Release --no-build
```

第二条命令只用合成数据，不读桌面。第三条命令启动应用。以下**可选**检查需要可交互桌面，会短暂打开自建练习窗；不要在无桌面的 CI 上运行。附加 `--capture-sample` 才会用 WGC 捕获另一扇仅含合成文字的测试窗，不会抓取显示器或测试真实用户数据。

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

- [`Skydive.Core`](src/Skydive.Core)：图像点与矩形到物理像素的映射、名称和方位匹配。
- [`Skydive.Windows`](src/Skydive.Windows)：选窗与身份确认、限时 UIA 遍历、可选单窗 OCR、非激活穿透浮层和练习窗。
- [`Skydive.Core.Tests`](tests/Skydive.Core.Tests/Program.cs) 和 [`Skydive.Windows.Tests`](tests/Skydive.Windows.Tests/Program.cs)：分别覆盖离线规则与显式启用的 Windows 交互检查。

M1 仍需验证已签名 MSIX 中的实际 OCR 与混合 DPI 多屏。下一阶段先用离线回放对齐上游的 [Responses SSE 与 Wire 会话](docs/Skydive-Windows-Migration.md#session)，语音转写按需另连。后续控制仍须经过 Windows 自己的授权与目标复核；旧 Python 的 7 个 MCP 工具仅作可选兼容目标。
