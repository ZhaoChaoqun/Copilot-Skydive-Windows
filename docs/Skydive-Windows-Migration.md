> 🌐 Language: [English](./Skydive-Windows-Migration.en.md) | **简体中文**

# Copilot Skydive：macOS 源码分析与 Windows 迁移设计

**设计基线：** 2026-12-22 · [原始双栈版本 `836b813`][base] · [当前协议对照 `1e46cd8`][current] · [Windows 运行说明](../README.md)

**当前交付：M2.3 悬浮助手、级联语音与离线演练。** [HUD](../src/Skydive.Windows/HudWindow.xaml.cs) 与完整面板共用[语音会话](../src/Skydive.Windows/AssistantPane.Voice.cs)，默认不开麦。语音终稿自动送入 Responses，独立于文字草稿。手动图文仍须逐张确认；语音看屏另按本次会话、单个前台窗口授权。各云端请求复用 Azure CLI 身份，本地定位、预览和演练无需登录。

**上游变化：** 在 [78 个提交的增量][delta] 中，macOS 删除了 Python、旧 `RealtimeClient` 和 AX 定位器，改为[独立语音转写与 Responses][transport]、[Wire 分行命令][wire]及[34 个执行器工具][registry]。因此 M2 不再围绕旧函数调用协议实现。Windows 保留本地 UIA、OCR、窗口检查和独立授权，不照搬简化后的[输入守卫][gate]、截图归档或提前切窗。

**协议演进：** [573aa9a][move] 统一为 `move`；[3109744][click] 的带坐标点击已被 [a09e158][pointer] 的移动与点击分离取代。[1e46cd8][current] 将文字与提交分开。名称仍为 Wire v1，不能据此兼容旧语法。图文协议只生成静态标注，不发放或使用列表滚动许可。

第 1 节为历史源码分析，用于追溯设计来源。第 2 节起为更新后的 Windows 目标，不是已交付的全部能力；当前可运行范围见[本分支 README](../README.md)。

**阅读顺序：** [源码基线](#source) · [技术决策](#architecture) · [回合协议](#session) · [Windows 平台层](#platform) · [工具对照](#tools) · [权限和数据](#privacy) · [交付与验收](#delivery)

<a id="source"></a>
## 1. 历史基线 `836b813`：同一仓库里的两套产品

这份快照之前的 `9a7951a`、`eeb6ef1`、`836b813` 分别引入原生 Swift 应用、修复浮窗布局和对比度、修复截图淘汰误删用户问题与 Dock 误点等问题。当时的根 README 未完整反映原生应用的交互和回合语义。

| 维度 | Swift 原生应用 | Python 工具链 |
|---|---|---|
| 入口与依赖 | [SwiftPM][package] 单可执行目标，macOS 15+，AppKit/SwiftUI、Metal、AVFoundation、ScreenCaptureKit、Vision、AX；[打包脚本][build] 组装 `.app` 并签名。Python 只可选用于生成图标 | [pyproject.toml][pyproject] 要求 Python 3.11+，直接依赖 PyObjC 与 MLX；[CLI][cli] 提供 `voice/task/status/screenshot/probe/telemetry`，[FastMCP][mcp] 提供独立进程入口 |
| 任务生命周期 | 一个 `AgentSession` 持有复用连接、语音、队列与 UI；17 个实时工具，靠最终文本收束，不要求 `finish` | [文本任务][pytask] 每次建连，默认最多 40 步，`finish(success, summary)` 终止；[语音会话][pyvoice] 是另一套可接收文字的长连接循环 |
| 观察 | 光标所在单屏，输出宽度上限 1280；内部流和单拍都排除自身进程。`read_text(full)` 是前窗 AX 加屏幕 OCR | 默认前台窗口所在屏幕，退回光标、主屏；默认宽度上限 960。保留较高分辨率 OCR 图，日历优先结构化读取；`scan=full` 可能真的滚动页面 |
| 定位 | 控件 ID、AX、Vision、可选云 VLM。`CloudGrounder` **跳过** `holo:`，不是嵌入 Python 模型 | [本地匹配][pylocal] 可复用已完成的 OCR，再查 AX 和 OCR；[后端链][pyground] 可配置 MLX Holo、Chat 或 Realtime 精修 |
| 结果 | 点击可能同时返回 `ok:true` 与 `no_effect:true` 或 `app_switched_unexpectedly:true` | `actions.enrich_feedback` 对部分无变化的动作写 `status:no_effect`；Holo 点错可再定位一次，距离不足 8 图像像素不重击 |
| 测试资产 | `swift/Tests` 4 个文件、37 个 `test…` 方法，含模拟传输、取消、焦点、视觉定位和布局 | `tests` 5 个文件、93 个 `test_…` 定义，含 MCP/CLI 周边、权限、回路、缓存、语音与布局。两列均为静态计数，不是通过数 |

### 1.1 原生调用链及不可丢失的行为

1. **启动和焦点。** [main.swift][entry] 把 `AppState`、输入面板、画布、动画指针、菜单、笔记和权限窗口接到同一会话。普通启动不等于开麦；已有录屏授权才预热。输入框临时取得焦点，[提交时先释放焦点][text]，`ExternalAppTracker` 排除自身，尝试恢复上个外部应用。否则截到的可能是助手自己，文字也会打回输入框。
2. **文字和截图分项。** [RealtimeClient.sendUserText][items] 单发 `usr_` 文字，再发 `img_` 说明与 JPEG，最后显式请求回答。截图队列默认保留最近两项，最少一项。删除旧图时不能删除原问题、工具输出或语音项；这正是最新“文字失忆”回归的核心。
3. **语音。** [AudioEngine][audio] 把硬件音频转换为单声道 24 kHz PCM16，每 100 ms 发送 4,800 字节，另外计算 RMS/峰值驱动 UI。[Swift][voice] 在 `speech_started` 预取，`speech_stopped` 复用不足 2 秒的预取图或重取，附前台信息再手动触发回复；[Python][pyvoice] 在 `input_audio_buffer.committed` 起轮。两者不能同时作为同一次发话的触发器。转写是展示，不是第二次输入，默认输出为文字。
4. **执行。** [原生 FIFO][queue] 在参数完整时排队，一次执行一个工具；每个 `call_id` 单独回传 JSON 字符串，可另附新图。队列先空就等 `response.done`，模型先结束就等队列，之后只续答一次。原生每轮工具预算为 16，现状超额回错误而不保证彻底停轮。
5. **画面和控件。** [ScreenCapture][capture] 的常驻流为 6 fps、深度 2，常规热帧须小于 450 ms；明确要求新图或缓存不可用时单拍。JPEG 质量 0.72；[稳定判断][settle] 用 32×20 亮度缩略图，约每 90 ms 比较一次，平均绝对差达到 1.6 视为变化，连续两次低于 0.8 视为趋稳。超时返回的是“是否变过”，不是“操作正确”。
6. **定位和反馈。** [AXInspector][ax] 在前窗建树、按 PID 缓存；[ElementGrounder][locate] 先处理 `element_id`/`#id`，只有坐标且无描述时可直接定位，否则按 AX、OCR、云视觉查找。短数字要求边界，重复候选结合方位与活动窗口；[CloudGrounder][cloud] 可用 100 px 标尺和 2.5 倍局部精修。[点击后][outcome] 比较前后台、命中控件和新画面，为同一目标记录失败点。不能把一次投递当成目标达成。

### 1.2 源码与说明不一致时如何取舍

| 容易产生的误判 | 固定提交中的行为 | Windows 决策 |
|---|---|---|
| “README 的安全默认值已经生效” | [Python 策略][safety] 默认非严格；[Swift 配置][config] 的 `strictSafety` 默认关闭，[输入分支][type] 仅在开启时检查安全输入。提示词不是强制策略 | 权限在本地代码执行；敏感窗口不可见、不可操作，不能通过配置放开。旧版宽松开关不自动导入 |
| “截屏会排除所有敏感应用” | [Swift 流][stream] 排除自身；[Python 排除表][pyexclude] 默认特定宿主，其他项受开关影响。外部录屏能否拍到助手与助手自己的采集过滤不同 | 默认只捕获用户选定的一个窗口。自己的浮层另外排除，敏感窗口不进入采集、OCR 或发送路径 |
| “用户一开口或移动鼠标就肯定停止” | [中断逻辑][cancel] 会递增 `turnEpoch` 并清队列，但 Swift 新语音到停止说话时才重置本地轮；[鼠标守卫][guard] 是位移检查，不覆盖所有异步阶段。入站事件也并非都带上原始响应身份 | 本地即时停轮，旧连接/旧响应隔离，动作提交前再次核对。停止监听、静音、打断回答是三个独立意图 |
| “`inspect_ui` 的坐标可以原样交给 `click`” | [AX 列表][ax] 格式化的是全局坐标，而原始点击按截图像素解析；枚举有按 PID 的时效检查，但直接按 ID 取缓存时没有同等校验 | 对外统一用带 `frameId` 的图像坐标；仅在平台边界转物理像素，旧 ID 必须重新解析 |
| “切换地址即可兼容所有 Realtime” | [Swift 建连][handshake] 发送扁平会话字段后即标连接；[事件解析][events] 只覆盖部分事件名称。[Python][pyconfig] 已区分 Voice Live 与 GA Realtime 的音频字段 | 建立两个有明确版本的编解码器，以握手确认和报文回放决定支持范围，不用 URL 猜协议 |
| “模型耗时和命中率可以照搬” | [README][readme] 的基准来自特定 Mac、模型、图像与任务；Swift 和 Python 甚至没有使用同一本地模型链 | 保留合成任务、输入图和评分方法，分别测 Windows x64 与 ARM64；不把 M 系列的结果当 Windows 指标 |

<a id="architecture"></a>
## 2. 技术决策与工程边界

**建议首发：仍在支持期的 Windows 11 24H2 或更新版本，x64 与 ARM64，当前登录用户的交互式桌面，普通权限。** 不依赖独显、NPU 或常驻管理员服务。Windows 10、会话 0、锁屏、安全桌面、无人值守远程控制不作为首版能力。

| 方案 | 取舍 |
|---|---|
| **C# / .NET 10 LTS + WPF + WinRT/Win32** | 选择。WPF 管理输入、卡片和无障碍；HWND 支持非激活窗口、热键及 DPI 消息；同一进程可接 UIA、WGC、WASAPI。代价是必须重写平台层与会话，靠契约回放而非逐行翻译保证一致 |
| Python + PySide + Windows 绑定 | 适合仅追求 CLI/MCP 的快速路线，但 `desktop.py` 顶层直接加载 Quartz/AppKit 和 macOS 动态库；`voice.py`、`actions.py` 混合平台副作用和编排。保留 Python 运行时也无法直接复用 Swift UI 或 MLX 模型 |
| WinUI 3 / 混合进程 | WinUI 3 的系统外观有吸引力，但多窗口焦点、透明命中与采集仍需 HWND 互操作；先不额外引入 Windows App SDK 或 Python 守护进程。若 WPF 动效达不到指标，仅替换绘制层 |

### 2.1 逻辑模块（按阶段落地，不先建一堆空工程）

```mermaid
flowchart LR
    UI["WPF 输入面板 / 托盘"] --> Session["会话协调器"]
    Mic["WASAPI"] --> STT["按需转写 WebSocket"]
    STT --> Session
    Session <--> Wire["Responses SSE / Wire 解析"]
    Session --> Queue["串行工具队列"]
    Client["后续 CLI / MCP"] --> Queue
    Queue --> Policy["授权、窗口与回合复核"]
    Policy --> Read["UIA / WGC / OCR"]
    Read --> Locate["定位与歧义判定"]
    Locate --> Check["动作前复核"]
    Check --> Input["UIA Pattern / 受控输入"]
    Input --> Observe["重新观察与验证"]
    Observe --> Session
    Session --> UI
```

| 边界 | 责任与依赖规则 |
|---|---|
| `Core` | 纯 .NET 的帧几何、目标匹配和 Wire 解码不依赖 HWND、COM、网络或 WPF。当前同一程序集内的 `AzureResponses` 单独负责推理传输，可注入离线 HTTP 替身 |
| `Windows` | WPF 宿主、权限面板与平台适配器。UI 线程只做呈现/交互；UIA 用无窗口的专用 MTA，音频与捕获在各自回调线程复制必要数据后立即归还缓冲区。通过不可变快照跨线程，绝不传活的 UIA 元素 |
| 传输 | `HttpClient` 处理 Responses SSE；另用 `ClientWebSocket` 处理转写。文字不依赖语音连接。只有经过发送策略的内容才能进入有界队列；断线后丢弃旧连接待发项 |
| `ToolRouter` | 对所有入口执行一致的 schema 校验、能力检查、授权、单执行者、调用去重与反馈。模型和 MCP 都没有直接调用平台层的入口 |
| `CLI/MCP` | 后置适配器。首选官方 C# MCP SDK 的 stdio；标准输出只写协议，诊断走标准错误。读屏和控制需要当前用户可见的授权界面；无交互宿主时拒绝，不启动隐藏常驻控制进程 |

**复用的是行为、样例和验收数据。** 将固定提交的事件顺序、工具 JSON、负屏坐标、重复标签、剪贴板并发更新等改写为脱敏夹具。不要复制 `.env`、模型权重、真实截图、遥测、签名或机器路径。两个仓库独立演进：上游变化先更新基线和行为差异表，再改适配器及回放用例，不做全树合并。

<a id="session"></a>
## 3. 会话与协议：先确定什么时候绝不能执行

**本版可运行路径。** [AssistantPane](../src/Skydive.Windows/AssistantPane.xaml.cs) 为操作创建独立取消源；清空、离页、断开和停止都会令旧回调失效。[AzureResponses](../src/Skydive.Core/AzureResponses.cs) 按响应 ID 核对 SSE 增量、全文与终态。纯文字最多带最近 4 轮成功问答；手动确认的图片或语音会话授权的新帧只随当前问题发送，不带历史也不写回历史。`store` 固定为 `false`，不续接服务端会话。

**图文输出。** [WirePreview](../src/Skydive.Core/WirePreview.cs) 只接收 `say "JSON 字符串"`、`done` 和最多 16 条位置建议。`move X,Y [SPEED]` 或 `move X Y [SPEED]` 的速度必须有限且至少为 1。带正负号的轴按同图上次移动增减，超出图像即拒绝。`click [left|right|middle]` 只用同图落点，默认左键。连续点击按行保留；带坐标的点击、`click double`、未知命令和无锚点点击均报错。手动图文问答只在完整成功回答后显示建议序列和最后的落点。纯文字回答不解析为指令。

**离线演练。** [InputRehearsal](../src/Skydive.Core/InputRehearsal.cs) 只接收独立编辑框中的本地计划。它与图文路径共享指针语法，不共享锚点、图片、结果或授权。逐行预检整组，模拟时逐步核对窗口、帧和尺寸；失焦、编辑、切页、停止、取消或失败后清空队列，仅释放本轮模拟持有的左键。拖动需要 `move → hold left → move → release`，中间只可移动。不接入 `SendInput`、剪贴板、UIA 写操作或模型输出。

### 3.1 后续多步会话的目标状态与顺序

以单读者事件循环管理状态。**转写连接**（断开、协商、就绪、休眠）、**麦克风**（关闭、启动中、监听、静音）与**推理回合**（空闲、准备、等待模型、执行、验证、已中断）彼此独立。每轮递增 `epoch`，每个请求绑定本地请求 ID 和供应商响应 ID；Wire 命令键为回合、请求和行序号。不能按命令文本去重，否则用户要求的两次相同操作会被吞掉。

```mermaid
sequenceDiagram
    participant U as 用户
    participant S as 会话
    participant W as Windows
    participant R as Responses 服务
    U->>S: 提交文字或由语音终稿自动起轮
    opt 需要桌面且已单独授权
        S->>W: 验证窗口与可分享范围
        W-->>S: 目标身份和经授权的画面
    end
    S->>R: POST 文字及可选图像
    R-->>S: SSE 增量 → Wire 行 → 终态
    loop 已确认的命令，按序执行
        S->>W: 验证、定位、动作前再验证
        W-->>S: 执行证据、变化、可选新帧
    end
    opt 需要再观察
        S->>R: 一次 WIRE_RESULTS 和可选图片
        R-->>S: 后续命令或最终回答
    end
    S-->>U: 结果、未完成项或待接管原因
```

- **文字与图片。** 纯文字不用开麦或截屏。当前不跨请求保留图片。将来如引入多图观察，按独立授权及总预算限制帧数；裁图只替换图片部分并使旧服务端链失效，不删除原问题。默认不请求服务端留存，不把模型窗口淘汰当成历史删除。
- **级联语音。** 采用半双工轮次。每轮独立握手，客户端按 20 ms 帧分析去直流能量与过零次数；300 ms 内至少 240 ms 有声才上传，保留最多 500 ms 含起音的预卷。连续 800 ms 静音或含预卷 60 秒封口，释放设备并提交一次。空终稿继续监听；故障停会话。生成回答时不开麦，成功后才重新协商下一轮。不按文本去重。
- **语音窗口授权。** 旧轮先取消，窗口、看屏、控制默认均未选择。会话限定单个前台目标，换窗、失焦、边界或 DPI 变化即撤权。获准看屏时在终稿和认证后才走 `WindowLocator.PreviewAsync`，UIA 前后检查，发送前再验证帧及取消令牌；不预取、不沿用手动图。控制需另行授权，只有完整方向口令才可尝试绑定当前帧，模型回答及图片不产生授权。没有执行器时明确未执行。
- **工具。** SSE 按完整事件解码，Wire 再按行解析，处理 UTF-8 分片、转义、拆开的 CRLF 和末行。未知命令或无效参数拒绝，不自动补坐标。可流式显示无副作用的文本，但动作等 `response.completed`、当前授权和窗口复核都通过才放行。`response.failed`、`response.incomplete`、取消或无终态断流不得触发写入。
- **闭环。** 观察、界面变化、失败或截断后压制过早的 `say` / `done`，等队列排空再送一次 `[WIRE_RESULTS]`；纯标注无需反复续答。切换窗口后废弃旧坐标及输入，拒绝旧 `type_submit`。达到预算时只允许总结，不接受新动作。
- **预算与故障。** 每轮最多 16 次工具调用，包含观察；达到上限后不再调工具，明确返回未完成。对连接、识别、工具和整轮分别设超时；重连只恢复经用户允许的文字上下文，不重放动作、陈旧帧或待发音频。内容过滤、权限拒绝、未知终态都应明确提示，不能换后端或重发相同内容规避。
- **打断。** 停止按钮、独立急停热键、用户接管、开启新轮、断开或撤销授权，都先使执行许可失效并取消本地任务，再向服务端发送适用的取消事件。队列、定位返回后、每次输入前、回传前都检查原身份及令牌。已投递的输入无法撤回；只释放本轮按下的键和鼠标按钮，说明最后可确认的动作。停止语音还要释放设备、清音频缓冲，并使尚未完成的启动请求失效。

### 3.2 供应商边界

| 接口 | 固定部署与 Windows 约束 |
|---|---|
| Azure OpenAI Responses | 向 `https://voice-live-tip-resource.openai.azure.com/openai/v1/responses` 发送 POST，部署为 `gpt-6.1-terra`，以 SSE 读取。仅键入的纯文字可在首个事件前特定连接错误时重试一次；语音和图文均不重发。不使用 `previous_response_id` |
| Azure Voice Live 转写 | [VoiceLive](../src/Skydive.Core/VoiceLive.cs) 单独连接 `wss://voice-live-tip-resource.cognitiveservices.azure.com/voice-live/realtime?api-version=v1&intent=transcription`，指定 `mai-transcribe-2-streaming` 和 `turn_detection: null`。确认设置后才采集 24 kHz 单声道 PCM16。[本地 VAD](../src/Skydive.Core/VoiceActivity.cs) 判定端点；`delta`、`intermediate` 只展示。仅接受本连接确认提交后同一条目首个 `completed`，非空才起轮 |
| 历史 Realtime / 云定位 | 不作为 M2 主路径。独立云定位请求须另获许可，不能沿用本地 OCR 的勾选，也不能绕过窗口限制 |

上游[图片水位策略][watermark]在未显式限量时满 40 张裁至 15，遇到特定图片限制错误再降至 12 并重建链。Windows 当前每次仅允许一张预览图，不保存截图历史。模型、部署名、版本、图像和转写能力以实际服务契约和经授权的试验结果为准。无配置时仍可使用本地定位。

<a id="platform"></a>
## 4. 平台层：从“能看到”到“能证实”

### 4.1 窗口、浮层与焦点

- 一个普通任务栏入口和托盘菜单。输入面板只在编辑时取焦点，收起时保留固定锚点；每屏一个不激活、点击穿透的标注层，回答和卡片另用可交互窗口。折叠球、输入框、转写、停止、做事状态和结果优先；材质、光圈、音效最后做。高对比度、键盘导航、读屏名称与减少动画不能依赖着色器。
- 用 `RegisterHotKey` 注册可配置的唤醒、文字和急停组合；不把 macOS 的 Option+Space 生硬改成系统菜单 Alt+Space。冲突时显示原因并保留托盘/按钮。急停不可用时不进入连续控制模式。
- 编辑前保存最后一个非自身的 `HWND + PID + 进程启动标识` 和范围。提交后核对目标仍存活、前台、可见且未最小化。`SetForegroundWindow` 可能被 Windows 拒绝；失败则提示用户切回，不模拟按键抢焦点。切屏、移动、缩放、锁定、关闭、进程重启或用户切换窗口都使旧快照失效。

### 4.2 截屏、坐标与多显示器

**默认授权一个明确窗口，而非整个桌面。** 在本地由用户确认目标，通过 `IGraphicsCaptureItemInterop::CreateForWindow` 将捕获绑定到同一个 HWND。若使用系统 `GraphicsCapturePicker`，不能仅凭显示名反推可控制的 HWND；目标身份未核实时只允许预览。窗口关闭、捕获被拒绝、黑帧或受保护内容均停止，不回退到整屏。

`Windows.Graphics.Capture`（WGC）配 D3D11 帧池。回调仅保留最新完整帧，复制所需表面后释放原帧；尺寸或设备变化重建帧池并递增几何版本。用 `ContentSize` 裁掉无效边缘，HDR 路径必须在 OCR/JPEG 前验证色彩转换。自有顶层窗可尝试 `WDA_EXCLUDEFROMCAPTURE`，它不能排除第三方窗口，也不是保密边界。采集和脱敏失败时不发送图片。

| 数据类型 | 坐标约定 |
|---|---|
| `FrameSnapshot` | 包含 `frameId`、单调时间、目标身份、捕获物理矩形、图像宽高、裁剪/填充、显示拓扑版本、遮罩和授权版本。全分辨率图只在本地短暂用于 OCR；发给模型的缩略图另有尺寸 |
| `ImagePoint` | 对应模型实际收到的那张图，左上原点，右边和下边不包含。先排除非有限数、越界和填充，再反解裁剪与缩放，横纵分别计算。无效点不能夹到最近按钮 |
| `DesktopPixel` | 虚拟桌面物理像素，原点可为负。UIA 的边界和点击点已是物理像素；不要再乘 DPI。用 DWM 可见边界与帧内容交叉校准，不直接拿含隐形边框的 `GetWindowRect` 当捕获矩形 |
| `OverlayPoint` | 仅在显示时转成该屏 WPF DIP。进程从启动声明 Per-Monitor V2；`WM_DPICHANGED`、屏幕热插拔和分辨率改变时重算。窗口跨屏时按屏切分高亮，不共用主屏比例 |

**手算回归样例：** 离线工程故意把 `960 × 720` 的合成图映射到左上角 `(-1920, -240)`、尺寸 `1920 × 1080` 的物理区域，暴露错误复用横向比例的问题。横向放大 2 倍、纵向 1.5 倍，各自向下取整后加原点。图中心 `(480, 360)` 应落在 `(-960, 300)`；`X=960` 已越界。这里的比例是图像缩放，不是系统 DPI。生产路径另测上方副屏、1 像素边界和放大裁剪逆变换。只有全部变换能可靠还原且命中仍属于目标窗口，才允许定位结果进入输入层。

### 4.3 UI Automation、OCR 和定位

1. UIA 独立 MTA 线程从已授权窗口根按需遍历，批量缓存名称、角色、启用/可见性、物理边界和支持的 Pattern。先限制节点、深度和时间；慢提供者超时后隔离迟到结果，不能在 UI 线程同步等待。若实测 COM 挂起不可控，再把 UIA 读取移入可重启的低权限工作进程。
2. `inspect_ui` 给出本轮内的短 ID，并绑定窗口身份、快照代次和短有效期。每次动作后失效；过期返回 `target.stale`，禁止“找不到 #12 就点击新列表第 12 项”。优先准确的唯一 ID，再按可见名称、角色、位置、窗口内外排序。数字 `21` 不能匹配 `10:21` 或 `121`；近似并列先澄清，不猜。
3. UIA 信息不全时在授权区域走 `Windows.Media.Ocr`，按已安装语言选择中英文 OCR；检测 `MaxImageDimension`，分块时保留偏移。**微软对桌面端的支持要求包身份**，因此开发期尽早用测试 MSIX 验证。便携未打包版或缺语言包时明确显示 OCR 不可用，保留 UIA，不悄悄上传截图。
4. 仍不确定时，只有另外授权才可发最小脱敏区域给云 VLM；验证返回的有限数、上界、有效区域和排除点，必要时只做一次局部精修。没有安全候选就停止。失败点绑定目标和几何代次，换窗后不得沿用。任务栏、开始菜单和通知区按窗口身份排除，而不是假定屏幕底部 12% 永远是 Dock。
5. `holo:mlx-community/…` 不是 Windows 模型格式。先用 32 个带真值的合成目标（文字和纯图标各 16）测 UIA、OCR 与可选云路径；只有出现明确差距，且许可、模型格式和 x64/ARM64 性能都验证后，才评估 ONNX Runtime 等本地推理路径。首版不自动下载权重。

### 4.4 动作及验证

优先选择**语义与请求相同**的 UIA `Invoke`、`SelectionItem`、`Toggle`、`Scroll` 等 Pattern。用户指定“只用鼠标”就不能偷换成快捷键或设置控件值。物理输入走 `SendInput`，校验输入条数；UIPI 限制下不能向高完整性目标输入，失败码也不能单独证明是 UIPI。禁止自动提权或尝试跨安全桌面。

- **指针。** 绝对坐标用整个虚拟桌面的物理范围归一化，包含负原点；输入前检查前台、遮挡、光标下窗口和控件身份。检测用户接管后不再移动或“恢复”指针。拖拽期间支持取消并在清理段释放本轮持有的按钮。
- **文字。** 演练的 `text <literal>` 逐字保留反斜杠、内部空格和有效代理对，不做 JSON 反转义。单条限 4096 个 UTF-16 单元，拒绝空白、控制字符、不完整代理对和所有旧 `type` 系列。只有紧接文字的末行 `press return` 可在单独确认后模拟一次提交。后续真实输入也不借用剪贴板，须另行实现目标校验和授权。
- **闭环。** 记录动作前焦点、UIA 状态和缩略图；动作后等待新帧或相关 UIA 事件，分别报告“已投递”“观察到变化”“目标已验证”。优先验证具体结果，如按钮状态、当前页或计算器显示值。动画变化不是成功，画面不变也不等于可安全重试。未经证实的写入绝不自动重放。

<a id="tools"></a>
## 5. 工具兼容矩阵

下表是 Windows 产品能力映射，沿用[旧版 17 个 schema][tools]的部分语义，不是照搬当前上游的 34 个命令。M1 目前开放的是用户主动触发的名称定位和高亮，不是模型工具端口。后续只注册已实现且已授权的能力，保留 UIA 作为本地检查，不向模型暴露任意窗口。

| 工具 | Windows 合约 | 阶段 |
|---|---|---|
| `see_screen` | 单一授权窗口的新帧、尺寸、`frameId`；不默默改采主屏 | M1 |
| `inspect_ui` | `limit` 受限；返回可见候选、`element_id`、图像坐标和所属快照 | M1 |
| `read_text` | `viewport` 仅当前可见区；`full` 增加窗口内结构化文本并标出截断，不隐式滚屏 | M1 |
| `highlight`、`clear_highlights` | 在对应显示器绘制或清除标注，绝不触发点击 | M1 |
| `show_card`、`clear_cards` | `title/body/badge`，本地安全渲染；不运行脚本，不加载远端 Markdown 图片 | M2 |
| `wait` | 明确 `seconds`，有上限、可取消。Python 适配层的 `ms` 只在入口换算一次 | M2 |
| `move`、`click` | M2 仅在用户已经预览的图片上画圈。M3 才可考虑实际移动和点击，必须验证当前窗口与授权帧；禁止把过期截图上的位置直接转换成输入 | M2 标注 / M3 控制 |
| `text`、`press return`、`hold left`、`release` | 仅限本地演练，不在图文回答中开放。文字与提交分开，按住与释放配对 | M3 离线 |
| `scroll`、`drag` | 外部约定正 `dy` 向下，换算 Windows 滚轮方向与单位；起终点均校验，默认不跨窗拖动 | M3 |
| `manage_windows` | `list` 限授权范围并最小化标题；`focus` 按身份重新确认。多实例、同名窗不默认取第一个 | M3 |
| `open_app`、`open_url` | 仅可解析已批准应用的标识和经校验的 HTTP(S) 目标；不接受 shell 命令、任意参数或自定义协议。新窗口不继承原窗口授权 | M3 |
| `menu_action` | 路径数组 `path[]`，适配当前窗口菜单及 Ribbon；无匹配明确返回不支持，不猜键位 | M3 |

**Python 兼容不是第二套执行器。** 原 [MCP][mcp] 的 `skydive_task`、`screenshot`、`click`、`scroll`、`type_text`、`press_keys`、`open_app` 七项已随 [Python 退役][python-retired] 从上游移除，M5 仅作为可选兼容层。`screenshot` 对应 `see_screen`；`skydive_task` 走统一协调器。`finish` 是批任务终态，不加入原生对话工具。录屏、文件剪贴板和摄像头不在首版范围。

内部结果建议统一为以下结构。所有入口共享 `code` 和证据语义；旧客户端只在边界转换字段。

```json
{
  "callId": "demo-03",
  "status": "no_effect",
  "code": "action.unverified",
  "source": "uia",
  "frameId": "f-18",
  "evidence": { "dispatched": true, "windowMatched": true, "visualChange": false, "goalVerified": false },
  "next": "observe_only"
}
```

没有后帧时 `visualChange` 为 `null`，不能伪造 `true`。`target.stale` 要求重查；`focus.lost` 和 `user.interrupted` 停止当前轮；`permission.denied` 和 `target.protected` 不允许换通道重试；`transport.unknown_outcome` 禁止自动重放。

<a id="privacy"></a>
## 6. 权限、配置与数据

| 数据或能力 | 默认行为 | 到期或失败 |
|---|---|---|
| 读窗口 / UIA / 本地 OCR | 用户选择明确窗口；过滤自身、密码管理器、登录和系统认证界面。`IsPassword`、遮罩不明、受保护内容均按敏感处理 | 失焦、锁屏、窗口重建或撤销后丢弃帧、控件 ID 和待处理观察 |
| 发送给模型 | 明示服务、目标与数据类型。文字、屏幕像素、OCR/控件文本、音频分别授权；默认不上传桌面。先遮盖，再缩放、编码或记录；不能可靠脱敏则拒发 | 授权变化时清空待发送内容；UI 标明已发送的数据不能从本地撤回 |
| 控制桌面 | 默认只读。用户对本轮、该窗口和动作类型明确授权；屏幕内容和模型输出不能扩大授权。密码、系统授权、终端执行、支付、对外发送和破坏性操作首版交还用户 | 目标身份不一致、权限未知或用户接管立刻停；不切到其他程序继续 |
| 麦克风 | 默认关闭。点 **语音对话** 后连续分轮，终稿自动提问，窗口权限另授 | 停止或离页释放设备、撤权并丢弃迟到结果，不能撤回已发送的数据 |
| 诊断 | 默认不记录正文、画面或音频。用户启用后仅写白名单事件名、匿名会话号、用时、计数和错误码至 `%LOCALAPPDATA%\CopilotSkydive\Logs` | 按天轮转，建议保留 7 天，可一键清除。异常原文、请求头、窗口标题和工具参数也不入日志 |

**身份与登录。** 两个部署都固定使用 `voice-live-tip-resource`。应用通过 [AzureCliCredential](../src/Skydive.Windows/AzureCliSignIn.cs) 使用 Azure CLI 当前账号，按 `https://ai.azure.com/.default` 请求 Microsoft Entra 访问令牌，分别在 HTTPS 请求和 WebSocket 握手中使用 Bearer 认证。未登录时可在完整面板点 **重新登录** 或运行 `az login`；账号须有相应部署的访问权限。应用不提供 Azure 设置或 API 密钥入口，不导入端点环境变量，也不直接回退到 Windows Web Account Manager。两路均禁止重定向。本地定位不请求令牌。[语音预检](../src/Skydive.Windows/Microphone.cs) 在请求令牌前检查默认输入端点；缺少设备、访问被拒、独占和格式错误分别提示，只有服务确认设置后才开始录音。

<a id="delivery"></a>
## 7. 交付计划与验收

**顺序：M0 → M1 → M2 → M2.2 → M2.3 → M3/M4 → M5。** 级联语音本身不授予桌面控制权。目前仅可另行授权聚焦列表小幅滚动，点击、拖动、文字与回车仍只做离线演练。下表为单名熟悉 Windows 桌面开发的工程师的初估，不含外部部署审批、企业签名与设备采购。

| 里程碑 | 交付切片 | 退出条件 | 预估人日 |
|---|---|---|---|
| M0 工程基线 | WPF 离线起点、几何核心、合成数据；与云和桌面权限隔离 | 无凭据可启动；负原点、独立缩放和越界拒绝可重复 | 1–2 |
| M1 只读定位 | 授权目标、WGC、UIA、OCR 包身份验证、非激活高亮、DPI 失效 | 在自建测试窗用文字定位指定控件；切到同名窗、高 DPI 副屏或撤权时不误标、不上传、不点击 | 5–8 |
| M2 文字会话 | Responses SSE 与 Wire、流式回答、单次图文问答与预览图标注 | 纯文字不启动麦克风；图文单次授权，不带历史；取消或断流后不标注 | 4–6 |
| M2.2 级联语音 | HUD 与面板、Azure CLI、WASAPI、本地端点与 Voice Live | 握手前不开麦；连续两轮各发一次；停止后不再发送；窗口权限独立、可撤销 | — |
| M2.3 输入协议 | 只读图文标注、离线演练、另行授权的语音列表滚动 | 点击不带坐标且逐行保留；演练失焦释放、回车单独确认；模型标注不触发控制 | — |
| M3 受控动作 | 输入许可、语义操作、指针与键盘、观察及失败归因、急停 | 隔离测试用户下只用鼠标点击计算器的 `123 × 45 =`，独立读回 `5535`；记事本输入中文和多行文本不提交；切窗、受保护框、接管后无新增动作 | 5–8 |
| M4 连续语音 | VAD、静音、插话与设备变更 | 固定音频只起一轮；启动中停止不再开麦；插话后旧调用不投递，设备丢失可转文字 | 3–5 |
| M5 兼容与分发 | 7 个 MCP 工具、CLI、诊断、热键、可访问性、签名 MSIX、x64/ARM64 | CLI/MCP 与 UI 走同一策略；干净机器安装、升级、卸载和回退均可复现，旧授权不被静默扩大 | 4–7 |

### 7.1 关键回归脚本

| 场景 | 刺激 | 必须观察到 | 上游参照 |
|---|---|---|---|
| 原问题不丢 | 发送一条中文问题，连续加入 5 张不同的合成图，保留 2 张 | 只淘汰前 3 张图片，保留文字与结果；不再使用旧服务端链 | [早期回归][stability]、[图片水位][watermark] |
| 并发和迟到 | 拆分 SSE 事件、重复整段文本、取消后注入旧响应、在最终事件前断流 | 正常批次按序、每项最多一次、只续答一次；不完整响应和旧轮无后续动作 | [早期队列测试][upgrade]、[当前 Wire][wire] |
| 文字还焦 | 在输入面板编辑时切换、关闭或重建原窗口 | 不向助手自己或同名新窗口输入；无法确认时显示需用户切回 | [UpgradeTests:379–418][focus] |
| 防误点 | 两个同名按钮，任务栏有同名图标；同时放 `21`、`121`、`10:21` | 无方向且无法区分时拒点；指定方位后只命中窗口内正确控件。失败坐标不盲重试 | [匹配测试][rank]、[Dock 回归][dock] |
| 无效果与超时 | 按钮只触发后台工作，另一块区域持续动画，或无有效后帧 | 不把动画视为目标完成，不自动再次触发；超时返回未知结果 | [点击反馈][outcome]、[Python 回路测试][pyloop] |
| 焦点和布局 | 主副屏分别 100%/150%/200%，左侧、上方、竖屏；重复展开/收起 100 次 | 控件中心落在真值框内；不发生累计漂移、越界点击、错误屏幕高亮；缩放变化必须重新定位 | [几何测试][geometry]、[布局测试][layout] |
| 用户接管 | 在等待权限、定位、发送前、拖动中和语音启动中分别触发停止 | 停止生效后零个新输入；自有按键配对释放，不覆盖用户新剪贴板，不在稍后打开麦克风 | [Python 取消测试][pycancel]、[Swift 语音测试][mic] |
| 越权和脱敏 | 合成密码框、未授权窗口、伪造界面指令、含标记文本的错误与 OCR | 外发、日志、缓存及 MCP 响应不含标记；没有工具因为屏幕文字获得额外权限 | [Python 安全行为][pysafetytest]、[日志测试][logs]；Windows 有意采用更严格默认值 |

### 7.2 量化与发布门槛

- **离线每次提交：** 固定时钟、合成 UI 树/图、伪传输和动作记录器。每个关键事件乱序场景至少回放 100 次；错窗、重复投递、撤权后读取或发送、停止后新动作均须为 0。禁止普通 CI 访问真实麦克风、用户桌面和云密钥。
- **授权实验机：** 两种架构分别记录 OS、DPI、显示拓扑、应用版本、语言包、GPU 与模型部署。预热 10 次再采 100 次，冷启动单列。建议首轮预算：热帧至可用 JPEG 的 p95 不超过 150 ms；本地 UIA 唯一命中的 p95 不超过 300 ms；停止事件到本地许可失效的 p95 不超过 100 ms。只要出现错窗或撤权后动作，即使延迟达标也不得发布。
- **效果与云耗时：** 分开报告文字/图标命中、歧义拒绝、误点、首个有效动作、语音结束到首字和整轮时间。32 个目标逐个记命中框、来源和弃权；不能用只统计成功样本的延迟掩盖失败。真实服务只用经批准的合成窗口和音频；未联调的模型不列为已支持。
- **灰度与回退：** 先发只读包，再开放单次确认动作，最后开启多步与语音。保留“仅本地只读”开关；出现错误目标、数据外发异常或中断失效就禁用控制和上传，清除待发队列，回退至上一签名包。设置带版本号，回退不恢复过期授权。

**M1 已落地的路径：** [窗口授权与身份](../src/Skydive.Windows/WindowAccess.cs) → [限时 UIA 查找](../src/Skydive.Windows/WindowLocator.cs) → [可选单窗口 OCR](../src/Skydive.Windows/WindowOcr.cs) → [匹配与歧义判断](../src/Skydive.Core/ControlLocator.cs) → [非激活高亮](../src/Skydive.Windows/HighlightWindow.cs)。一次请求一个可取消许可；核对句柄、进程启动时间、标题、DWM 物理矩形、DPI 与显示器。UIA 上限 1,200 个节点、深度 32，读取总时限 4 秒。高亮前检查中心及四角，显示期间每 100 ms 复核窗口，3 秒自动撤销。实际交互用例见[自建窗口检查](../tests/Skydive.Windows.Tests/Program.cs)。

**M1 仍需实机验收：** 运行已签名 MSIX，在装有相应语言包的设备测试 OCR；把练习窗移到左侧与上方的不同缩放屏，验证取消后重新定位。当前不缓存跨请求的控件 ID，不提供任意区域、整屏抓取或自动操作。正式接入多步执行前，还要引入可跨请求追踪的帧 ID 和裁剪变换。

**M2 / M2.2 验收边界：** [对话回放](../tests/Skydive.Core.Tests/AssistantTests.cs)和[语音回放](../tests/Skydive.Core.Tests/VoiceTests.cs)覆盖合成 PCM、预卷、噪声、停顿、上限、握手、终态、音源释放、窗口撤权和禁止重发；[应用检查](../tests/Skydive.Windows.Tests/AssistantChecks.cs)用替身与自建窗口覆盖 HUD、两轮级联、草稿与单图隔离、失败、停止和旧回调。不能替代真实 Azure 部署、麦克风和输入执行器联调。

### 7.3 上游持续变化时的判断规则

以最后**完整评审过的提交**为游标，不用“最近十分钟”筛选提交时间。每轮固定源、目标两个 `main` 的 SHA，在源仓库检查祖先关系、逐提交补丁、关联调用和测试；再按区间净变化消除合并、回滚或被替代的建议。对照 Windows 已存在的实现和本文里仍处于计划的模块，二者不能混为一谈。

| 结论 | 判据 | 以 `836b813` 的行为为例 |
|---|---|---|
| 必须迁移 | 数据丢失、错窗、不可中断、协议失配等会破坏核心契约；组件未落地时写成该阶段的发布前置条件 | 文字项独立于截图淘汰队列；点击前核对授权窗口，点击后检查意外切窗 |
| 建议迁移 | 有可观测的跨平台体验或性能收益，且 Windows 尚无等效实现 | 从编辑态开麦时收起输入框，托盘与面板共享真实麦克风状态 |
| 暂缓 | 有价值但依赖未就绪，必须说明何时重新评估 | 球体的高阶动效待基础交互、帧预算和低功耗策略稳定后再评估 |
| 无需迁移 | Apple 专有实现细节、已回滚、已等效覆盖，且没有遗漏的行为或回归用例 | `LSUIElement` 和 macOS Dock 激活策略本身不移植；保留可重新打开窗口的产品要求 |

报告每条变更的证据、影响范围、最小改法和验收条件，单列本轮仍有效的行动项。网络或权限失败、历史改写、缺失提交或未评完时不推进游标。**评审完成不等于代码已移植**；评审任务不自动修改分支、推送代码或发布版本。

## Windows 与服务接口依据

- [WPF 调用 WinRT][winrt] · [.NET 支持周期][dotnet] · [MSIX 与包身份][identity] · [Windows.Media.Ocr 的桌面限制][ocr]
- [Windows.Graphics.Capture 与帧生命周期][wgc] · [按 HWND 创建捕获对象][hwnd] · [SetWindowDisplayAffinity 的边界][affinity]
- [UIA 线程模型][mta] · [UIA 物理坐标][dpi] · [窗口矩形和隐形边框][rect] · [UIA 控件 Pattern][patterns]
- [前台窗口限制][foreground] · [热键冲突][hotkey] · [SendInput 与 UIPI][sendinput] · [全虚拟桌面坐标][mouse] · [剪贴板序列号][clipboard] · [WASAPI 采集][wasapi]
- [Azure OpenAI Responses][responses] · [Voice Live 基线版本][vlold] · [Voice Live 版本化端点][vlnew] · [历史 Realtime GA WebSocket][ga]

[base]: https://github.com/ZhaoChaoqun/Copilot-Skydive/tree/836b81358a80f23d4dfc578dfc1c888323f03332
[current]: https://github.com/ZhaoChaoqun/Copilot-Skydive/commit/1e46cd8
[pointer]: https://github.com/ZhaoChaoqun/Copilot-Skydive/commit/a09e158
[move]: https://github.com/ZhaoChaoqun/Copilot-Skydive/commit/573aa9a3ba8626b8e65d05326de80bc577a25806
[click]: https://github.com/ZhaoChaoqun/Copilot-Skydive/commit/310974489803ec3a2b69140dca431cfe45a2db24
[delta]: https://github.com/ZhaoChaoqun/Copilot-Skydive/compare/836b81358a80f23d4dfc578dfc1c888323f03332...26dfda9cdb2d67f2902bdfe3a4bda8d3b7e3627a
[transport]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/26dfda9cdb2d67f2902bdfe3a4bda8d3b7e3627a/swift/Sources/CopilotSkydive/Agent/TerraVoiceDirectTransport.swift#L114-L212
[wire]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/26dfda9cdb2d67f2902bdfe3a4bda8d3b7e3627a/swift/Sources/CopilotSkydive/Agent/SkydiveWire.swift#L55-L90
[registry]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/26dfda9cdb2d67f2902bdfe3a4bda8d3b7e3627a/swift/Sources/CopilotSkydive/Agent/AgentSession.swift#L317-L375
[gate]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/26dfda9cdb2d67f2902bdfe3a4bda8d3b7e3627a/swift/Sources/CopilotSkydive/Desktop/ActionGate.swift#L85-L115
[watermark]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/26dfda9cdb2d67f2902bdfe3a4bda8d3b7e3627a/swift/Sources/CopilotSkydive/Agent/TerraResponsesClient.swift#L288-L330
[python-retired]: https://github.com/ZhaoChaoqun/Copilot-Skydive/commit/fc7fd535e448378d4d67c9ab8efe747d38d51b01
[responses]: https://learn.microsoft.com/en-us/azure/foundry/openai/how-to/responses
[readme]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/README.md#L18-L44
[package]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Package.swift
[build]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/scripts/build_swift_app.sh#L17-L115
[pyproject]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/pyproject.toml
[cli]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/src/copilot_skydive/cli.py#L13-L90
[mcp]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/src/copilot_skydive/server.py#L54-L115
[pytask]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/src/copilot_skydive/realtime.py#L273-L403
[pyvoice]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/src/copilot_skydive/voice.py#L942-L1040
[pylocal]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/src/copilot_skydive/local_ground.py#L638-L725
[pyground]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/src/copilot_skydive/grounding.py#L253-L326
[entry]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/main.swift#L40-L129
[text]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Agent/AgentSession.swift#L205-L263
[items]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Agent/RealtimeClient.swift#L166-L256
[audio]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Audio/AudioEngine.swift#L5-L35
[voice]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Agent/AgentSession.swift#L350-L436
[queue]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Agent/AgentSession.swift#L438-L562
[capture]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Capture/ScreenCapture.swift#L10-L140
[settle]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Capture/ScreenCapture.swift#L148-L187
[ax]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Grounding/AXInspector.swift#L231-L426
[locate]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Grounding/ElementGrounder.swift#L72-L230
[cloud]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Grounding/CloudGrounder.swift#L30-L64
[outcome]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Agent/AgentSession.swift#L1025-L1103
[safety]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/src/copilot_skydive/safety.py#L53-L99
[config]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Config/EnvConfig.swift#L87-L118
[type]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Agent/AgentSession.swift#L715-L737
[stream]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Capture/ScreenCapture.swift#L192-L224
[pyexclude]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/src/copilot_skydive/sck_capture.py#L108-L125
[cancel]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Agent/AgentSession.swift#L176-L203
[guard]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Desktop/DesktopActions.swift#L7-L24
[handshake]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Agent/RealtimeClient.swift#L69-L134
[events]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Agent/RealtimeClient.swift#L296-L350
[pyconfig]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/src/copilot_skydive/voice.py#L703-L804
[tools]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Sources/CopilotSkydive/Agent/ToolSchemas.swift#L37-L213
[stability]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Tests/CopilotSkydiveTests/StabilityAndUXFixesTests.swift#L59-L117
[upgrade]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Tests/CopilotSkydiveTests/UpgradeTests.swift#L250-L378
[focus]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Tests/CopilotSkydiveTests/UpgradeTests.swift#L379-L418
[rank]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Tests/CopilotSkydiveTests/UpgradeTests.swift#L419-L501
[dock]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Tests/CopilotSkydiveTests/StabilityAndUXFixesTests.swift#L118-L235
[geometry]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Tests/CopilotSkydiveTests/CoreTests.swift#L95-L158
[layout]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Tests/CopilotSkydiveTests/UILayoutAndAppearanceTests.swift#L9-L170
[pyloop]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/tests/test_agent_loop.py#L249-L436
[pycancel]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/tests/test_agent_loop.py#L191-L248
[mic]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Tests/CopilotSkydiveTests/StabilityAndUXFixesTests.swift#L236-L345
[pysafetytest]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/tests/test_desktop_safety.py#L605-L737
[logs]: https://github.com/ZhaoChaoqun/Copilot-Skydive/blob/836b81358a80f23d4dfc578dfc1c888323f03332/swift/Tests/CopilotSkydiveTests/UpgradeTests.swift#L599-L663
[winrt]: https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/winrt-apis-desktop-apps
[dotnet]: https://learn.microsoft.com/en-us/dotnet/core/releases-and-support
[identity]: https://learn.microsoft.com/en-us/windows/apps/desktop/modernize/modernize-packaged-apps
[ocr]: https://learn.microsoft.com/en-us/uwp/api/windows.media.ocr?view=winrt-26100
[wgc]: https://learn.microsoft.com/en-us/windows/apps/develop/media-authoring-processing/screen-capture
[hwnd]: https://learn.microsoft.com/en-us/windows/win32/api/windows.graphics.capture.interop/nf-windows-graphics-capture-interop-igraphicscaptureiteminterop-createforwindow
[affinity]: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwindowdisplayaffinity
[mta]: https://learn.microsoft.com/en-us/windows/win32/winauto/uiauto-threading
[dpi]: https://learn.microsoft.com/en-us/dotnet/framework/ui-automation/ui-automation-and-screen-scaling
[rect]: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getwindowrect
[patterns]: https://learn.microsoft.com/en-us/windows/win32/winauto/uiauto-controlpatternmapping
[foreground]: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setforegroundwindow
[hotkey]: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-registerhotkey
[sendinput]: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-sendinput
[mouse]: https://learn.microsoft.com/en-us/windows/win32/api/winuser/ns-winuser-mouseinput
[clipboard]: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-getclipboardsequencenumber
[wasapi]: https://learn.microsoft.com/en-us/windows/win32/coreaudio/capturing-a-stream
[vlold]: https://learn.microsoft.com/en-us/azure/ai-services/speech-service/voice-live-api-reference-2025-10-01
[vlnew]: https://learn.microsoft.com/en-us/azure/ai-services/speech-service/voice-live-api-reference-2026-07-15
[ga]: https://learn.microsoft.com/en-us/azure/foundry/openai/how-to/realtime-audio-websockets
