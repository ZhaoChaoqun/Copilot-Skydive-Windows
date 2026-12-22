# Copilot Skydive for Windows

[**macOS 源码分析与 Windows 迁移设计**](docs/Skydive-Windows-Migration.md) · [原版基线 `836b8135`](https://github.com/ZhaoChaoqun/Copilot-Skydive/tree/836b81358a80f23d4dfc578dfc1c888323f03332)

面向 Windows 11 的独立原生工程。以 Swift 版的桌面交互为主，以 Python 版的 CLI/MCP 为兼容目标，使用 C#、.NET 10 LTS 和 WPF，不依赖 macOS、Python 或 MLX。

**当前阶段：M0，离线坐标预览，不是完整的桌面 Agent。** 可以在窗口中修改模拟截图的 X、Y，查看它们对应的虚拟桌面物理像素。程序不截屏、不开麦、不联网、不控制键鼠，也不需要 Azure 凭据。

## 本地运行

在 Windows 上安装 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（仅 Desktop Runtime 不含编译工具），然后在仓库根目录用 PowerShell 执行：

```powershell
dotnet build .\Skydive.slnx -c Release
dotnet run --project .\tests\Skydive.Core.Tests -c Release --no-build
dotnet run --project .\src\Skydive.Windows -c Release --no-build
```

第二条命令运行独立的控制台回归用例，失败时退出码非零，不需要测试框架。第三条命令打开 WPF 窗口。

**为什么先做坐标。** 模型看到的是缩小后的图像，不是 Windows 的物理桌面。副屏可以处在主屏的左侧或上方，产生负坐标，而且两个轴的缩放不一定相等。离线示例将 `960 × 720` 图像映射到左上角为 `(-1920, -240)` 的 `1920 × 1080` 区域：

| 输入 | 预期 |
|---|---|
| `480, 360` | `(-960, 300)`，两个轴分别缩放 |
| `0, 0` | `(-1920, -240)`，保留负原点 |
| `960, 0` | 拒绝越界，不自动夹到边缘 |

## 工程与迁移路线

- [`Skydive.Core`](src/Skydive.Core/ScreenshotMap.cs)：纯 .NET 坐标契约，不持有窗口和设备。
- [`Skydive.Windows`](src/Skydive.Windows)：普通权限的 WPF 宿主，只展示合成数据。
- [`Skydive.Core.Tests`](tests/Skydive.Core.Tests/Program.cs)：负原点、独立缩放、小数、边界及非法尺寸等回归场景。

下一步是**用户授权单窗口 → UI Automation / 本地 OCR 定位 → 只读高亮**。确认焦点、遮挡、混合 DPI 和撤销授权都能正确处理后，再接入文字会话、受控操作、语音、CLI/MCP 与 MSIX。详见[工具映射](docs/Skydive-Windows-Migration.md#tools)和[分期验收](docs/Skydive-Windows-Migration.md#delivery)。
