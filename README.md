# Copilot Skydive for Windows

[**迁移设计与上游差异**](docs/Skydive-Windows-Migration.md) · [macOS 原版同步基准 `v1.14` (PR #32–#42)](https://github.com/ZhaoChaoqun/Copilot-Skydive)

**Windows 11 原生全功能桌面视觉与语音 Agent（.NET 10 + WPF + WinRT/Win32）。** 启动时默认只显示屏幕顶部的纯悬浮晶体球 / 紧凑悬浮条（HUD）与系统托盘图标；云端推理（`gpt-6.1-terra` Responses API）与流式语音转写（`mai-transcribe-2-streaming` Voice Live v1）均复用本机 Azure CLI 的 Entra ID 登录凭据，免配置密钥。

---

## 核心能力（对齐 macOS 原版）

| 模块 | 实现能力 |
|---|---|
| **多步 Agent 闭环** (`AgentSession` + `SessionCaptureCoordinator` + `AdaptiveWaitController` + `DesktopOverlayProjector`) | 流式解析完整 `Skydive-Wire v1` 正交指令集（已退役 `open_app`/`open_url`/`drag`）→ 串行 FIFO 执行 → 动作后自动 WGC 截屏与序列感知 32×20 运动趋稳捕获 → 红十字落点校准（`SKYDIVE_POINTER_MARKER` 默认 `1`）→ `[WIRE_RESULTS]` 自动续答（最多 60 步 / 单批 100 步安全上限），内置防提前 `say`/`done`、被中断外部动作摘要回注与 Windows 搜索焦点校验（`Win+S`） |
| **高速连续控制引擎** (`RapidPressBurstWatchdog` + `MotionStabilizationDetector` + `DesktopActions`) | 连续无修饰常规按键去重节拍 ~25ms/键（10ms 按下 + 15ms 回稳），保留边界键（`return`/`tab`/`escape`）与组合热键安全节拍；3 步以上连续按键微批次双层看门狗（前台 PID 切换 1 步即停 + 4×4 局部最大块亮度差连续 2 次无变化即停） |
| **高速看屏捕获** (`ScreenCaptureService`) | 常驻 WGC + D3D11 热帧池（支持整屏、单窗与多显示器切换原子同步），默认标准图宽 `1056px`（`SKYDIVE_CAPTURE_MAX_WIDTH` 640–1600 可调）与单次 JPEG 编码瘦身、未合成主屏底图保留（暗/亮背景自适应对比度），支持 `1600px` 详图与 ROI 局部放大，覆盖多显示器负坐标与混合 DPI |
| **实机桌面控制** (`DesktopActions` + `ActionGate`) | 虚拟桌面归一化鼠标 `move`/`click`/`hold`/`release` + 8 段插值拖拽、严格持键表与队列外强制释放；Unicode `text` 直输（保护 Windows 路径反斜杠、双空格、中英文与 emoji，不碰剪贴板）；`press`/`hotkey`（含 `show_desktop`/`task_view`/`desktop_left`/`desktop_right`/`search`）；滚轮 `scroll`、`list_windows`/`focus_window`、STA 剪贴板读写。<br>**定向安全护栏**：允许日常应用，自动拦截密码框（`ES_PASSWORD` + UIA `IsPassword`）、密码管理器（1Password/Bitwarden/KeePass 等）、UAC/锁屏/提权窗与自身进程；检测用户键鼠接管即刻中止并释放全部按键 |
| **全双工级联语音与远场防护** (`AudioCaptureEngine` + `HybridVoiceActivityDetector` + `AcousticTurnDetector` + `ActiveTurnBargeInGuard` + `PersistentVoiceClient`) | 任意设备原生格式 WASAPI 采集 → 多声道安全下混 + 重采样至 24kHz 单声道 PCM16；0.004 线性 RMS 预门控 + 远场人声峰值 RMS 过滤（`SKYDIVE_VAD_MIN_UTTERANCE_PEAK_RMS=0.015`）+ 活跃轮次中英文打断守卫（`SKYDIVE_VAD_ACTIVE_TURN_MIN_PEAK_RMS=0.024`）；停止语音即刻关闭转写 WebSocket（不影响推理上下文）；60s 空闲静默休眠与 500ms 预卷防截首音 |
| **多轮上下文与水位裁剪** (`TerraResponsesClient`) | `store: true` + `previous_response_id` 增量续链（失效自动 1 次重放回退）；24→8 批量图片水位裁剪（`SKYDIVE_TERRA_IMAGE_WATERMARK_THRESHOLD`/`RETAIN`）+ `SKYDIVE_IMAGE_DETAIL`（`auto|low|high`）；中断轮次孤儿帧回滚且保持 Prompt Cache 链不失效 |
| **穿透桌面画布、旁白胶囊与光标** (`DesktopCanvasWindow` + `NarrationCapsuleWindow` + `AgentCursorWindow`) | 全虚拟桌面点击穿透、不抢焦点、可配置捕获可见性（`SKYDIVE_OVERLAY_CAPTURABLE` 默认 `1`，托盘可实时切换）的 WPF 浮层：按显示器隔离与零复活投影、高亮 `highlight`、标签 `label` / `ink text1` 自动对比度胶囊、自由画笔 `pen`/`polyline`、图形与毛玻璃底板 `platter`、白板 `canvas`、底部流式旁白胶囊与发光代理光标 |
| **全局热键与系统托盘** (`GlobalHotKeyManager` + `TrayController`) | 全局热键：`Ctrl+Alt+Space`（开关语音）、`Ctrl+Alt+K`（快速提问）、`Ctrl+Alt+Escape`（全局急停，冲突自动回退 `Ctrl+Alt+Backspace`）；原生 Win32 托盘常驻、多显示器切换与光标速度预设 |
| **完整日志、历史回溯与 VFS 记忆** (`TelemetryLogger` + `ScreenHistoryArchive` + `VFSMemoryStore`) | 异步 JSONL 遥测日志 + 每步截图存档 + **自包含暗色 HTML 会话回放报告**（`%LOCALAPPDATA%\CopilotSkydive\telemetry`）；`recall_screen` 历史画面检索；沙箱 Markdown 长期记忆（`%LOCALAPPDATA%\CopilotSkydive\memory`） |
| **自动化评测与架构契约套件** (`EvalRunner` + `ArchitectureContractTests`) | 6 大 Windows 核心场景回归 + 5 大架构契约锁定（浮层穿透/捕获策略、多屏零复活、Prompt 原则化批处理/零 TTS、2x DPI 缩放与 0.002 麦底噪 VAD、显示器切换原子同步与零 Terra 强转） |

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
