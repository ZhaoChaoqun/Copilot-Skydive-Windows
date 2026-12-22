# Copilot Skydive for Windows

[**迁移设计与上游差异**](docs/Skydive-Windows-Migration.md) · [macOS 原版协议基准 `a09e158` / `1e46cd8` / `cd380d0`](https://github.com/ZhaoChaoqun/Copilot-Skydive/commit/a09e158)

**Windows 11 原生全功能桌面视觉与语音 Agent（.NET 10 + WPF + WinRT/Win32）。** 启动时默认只显示屏幕顶部的紧凑悬浮条（HUD）与系统托盘图标；云端推理（`gpt-6.1-terra` Responses API）与流式语音转写（`mai-transcribe-2-streaming` Voice Live v1）均复用本机 Azure CLI 的 Entra ID 登录凭据，免配置密钥。

---

## 核心能力（对齐 macOS 原版）

| 模块 | 实现能力 |
|---|---|
| **多步 Agent 闭环** (`AgentSession`) | 流式解析完整 `Skydive-Wire v1`（34+ 指令）→ 串行 FIFO 执行 → 动作后自动 WGC 截屏与画面趋稳判断（32×20 亮度差分）→ 红十字落点校准 → `[WIRE_RESULTS]` 自动续答（最多 40 步），内置防提前 `say`/`done` 规则与步数耗尽总结 |
| **高速看屏捕获** (`ScreenCaptureService`) | 常驻 WGC + D3D11 热帧池（支持整屏与单窗模式），`WDA_EXCLUDEFROMCAPTURE` 自动排除自身 HUD 与画布，支持 1280px 标准图 / 1600px 详图 / 非叠加 `zoom` ROI 局部放大，覆盖多显示器负坐标与混合 DPI |
| **实机桌面控制** (`DesktopActions` + `ActionGate`) | 虚拟桌面归一化鼠标 `move`/`click`/`hold`/`release` + 8 段插值拖拽、严格持键表与队列外强制释放；Unicode `text` 直输（保护 Windows 路径反斜杠、双空格、中英文与 emoji，不碰剪贴板）；`press`/`hotkey`（含 `show_desktop`/`task_view`/`desktop_left`/`desktop_right`/`search`）；滚轮 `scroll`、`open_app`/`open_url`、`list_windows`/`focus_window`、STA 剪贴板读写。<br>**定向安全护栏**：允许 Edge/Chrome/VS Code/记事本/计算器/Office 等日常应用，自动拦截密码框（`ES_PASSWORD` + UIA `IsPassword`）、密码管理器（1Password/Bitwarden/KeePass 等）、UAC/锁屏/提权窗与自身进程；检测用户键鼠接管即刻中止并释放全部按键 |
| **全双工级联语音** (`AudioCaptureEngine` + `AcousticTurnDetector` + `PersistentVoiceClient`) | 任意设备原生格式 WASAPI 采集 → 多声道安全下混 + 重采样至 24kHz 单声道 40ms PCM16；自适应环境噪声底 + 敲键瞬态抑制 VAD；持久 WebSocket 空闲休眠与静默复连；500ms 预卷防截首音；**支持开口预取屏幕帧与中途插话（barge-in）** |
| **多轮上下文与水位裁剪** (`TerraResponsesClient`) | `store: true` + `previous_response_id` 增量续链（失效自动 1 次重放回退）；40→15→12 图片水位自动裁剪，仅替换最旧图片部分，绝不丢失用户文字问题 |
| **穿透桌面画布与光标** (`DesktopCanvasWindow` + `AgentCursorWindow`) | 全虚拟桌面点击穿透、不抢焦点、捕获排除的 WPF 浮层：支持高亮 `highlight`、玻璃卡片 `show_card`、多样式标签 `label`、自由画笔 `pen`/`polyline`、图形 `rect`/`box`/`fill`/`circle`/`arc`/`line`/`arrow`、毛玻璃底板 `platter`、白板 `canvas open/close/list`、橡皮擦 `eraser`、移动/缩放/复制/粘贴/撤销/清除与发光蓝色代理光标 |
| **全局热键与系统托盘** (`GlobalHotKeyManager` + `TrayController`) | 全局热键：`Ctrl+Alt+Space`（开关语音）、`Ctrl+Alt+K`（快速提问）、`Ctrl+Alt+Escape`（全局急停，冲突自动回退 `Ctrl+Alt+Backspace`）；原生 Win32 托盘常驻与 8 项快捷菜单 |
| **完整日志、历史回溯与 VFS 记忆** (`TelemetryLogger` + `ScreenHistoryArchive` + `VFSMemoryStore`) | 异步 JSONL 6 时钟遥测日志 + 每步截图存档 + **自包含暗色 HTML 会话回放报告**（`%LOCALAPPDATA%\CopilotSkydive\telemetry`）；`recall_screen` 历史画面检索（`list`/`#n`/`last`/`HH:MM:SS`）；沙箱 Markdown 长期记忆（`%LOCALAPPDATA%\CopilotSkydive\memory`） |
| **自动化评测套件** (`EvalRunner` + `evals/windows_core_cases.json`) | 6 大 Windows 核心场景回归（计算器鼠标运算、记事本 Unicode/路径输入、屏幕画圆与标签、切窗与滚动、记忆与回溯、密码框安全拦截），强制隔离临时目录，禁止触碰生产数据 |

---

## 快速上手

1. 需要 **Windows 11 24H2+** 与对应架构的 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)（ARM64 或 x64），并提前通过 `az login` 登录有权访问 `voice-live-tip-resource` 的 Microsoft Entra 账号。
2. 解压发布包（`dist\Skydive-v1.0-win-arm64.zip` 或 `dist\Skydive-v1.0-win-x64.zip`），运行 `Skydive.Windows.exe`。
3. 常用操作：
   - 按 **`Ctrl+Alt+Space`** 或点击悬浮条麦克风开启全双工语音对话（支持随时开口打断）。
   - 按 **`Ctrl+Alt+K`** 或点击 **Skydive** 输入文字任务（`Enter` 发送、`Shift+Enter` 换行，提交后自动还焦给上一个外部应用）。
   - 按 **`Ctrl+Alt+Escape`** 或 `Esc` 立即紧急停止并释放所有按键。
   - 右键系统托盘图标或点击 HUD 上的 **`…`**：切换「桌面 Agent 模式（看屏+控制）」、一键清除桌面标注、**打开日志与 HTML 回放报告**、或打开完整面板（含只读本地 UIA/OCR 定位与离线输入演练）。

---

## 本地构建与测试

需要 .NET 10 SDK：

```powershell
# 编译 Release
dotnet build .\Skydive.slnx -c Release

# 运行全部离线单元测试 + 6 场景 Eval 干跑回归（530 项断言）
dotnet run --project .\tests\Skydive.Core.Tests -c Release --no-build

# 运行 Windows 平台专项测试
dotnet run --project .\tests\Skydive.Windows.Tests -c Release --no-build -- --scroll-offline
dotnet run --project .\tests\Skydive.Windows.Tests -c Release --no-build -- --voice-ui
dotnet run --project .\tests\Skydive.Windows.Tests -c Release --no-build -- --desktop-agent
dotnet run --project .\tests\Skydive.Windows.Tests -c Release --no-build -- --interactive

# 启动应用
dotnet run --project .\src\Skydive.Windows -c Release --no-build
```

### 发布便携包（ARM64 / x64）

```powershell
dotnet publish .\src\Skydive.Windows -c Release -r win-arm64 --no-self-contained -o .\dist\Skydive-v1.0-win-arm64
dotnet publish .\src\Skydive.Windows -c Release -r win-x64   --no-self-contained -o .\dist\Skydive-v1.0-win-x64
```
