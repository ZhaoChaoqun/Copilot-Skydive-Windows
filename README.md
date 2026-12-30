# Copilot Skydive for Windows

[**迁移设计与上游差异**](docs/Skydive-Windows-Migration.md) · [macOS 原版同步基准 `v1.15` (PR #44–#53, `skydive_31` + TTFT-1..4)](https://github.com/ZhaoChaoqun/Copilot-Skydive)

**Windows 11 原生全功能桌面视觉与语音 Agent（.NET 10 + WPF + WinRT/Win32）。** 启动时默认只显示屏幕顶部的纯悬浮晶体球 / 紧凑悬浮条（HUD）与系统托盘图标；配置遵循确定性 3 层优先级（进程环境变量 > `SKYDIVE_ENV_FILE` 或 `%LocalAppData%\CopilotSkydive\.env` > 程序同目录 `.env`，不再自动读取 `cwd/.env` 或 `../.env`；高层覆盖不同资源端点时自动清除低层继承 API 密钥以防跨资源拼接），云端推理（Responses API）与流式语音转写（Voice Live v1）默认复用本机 Microsoft Entra ID 登录凭据（亦支持可选 `AZURE_OPENAI_API_KEY`）。

---

## 核心能力（对齐 macOS 原版 v1.15）

| 模块 | 实现能力 |
|---|---|
| **多步 Agent 闭环 (`skydive_31`)** (`AgentSession` + `SessionCaptureCoordinator` + `AdaptiveWaitController` + `DesktopOverlayProjector`) | 流式解析完整 `Skydive-Wire v1` (`skydive_31`) 正交指令集（支持 `sleep [MS] [hard]`、未执行语音片段合并与全套手势笔迹 `ink pen..pen7`/`eraser`/`bg`/`selection`/`text1`，已退役 `wait`/`open_app`/`open_url`/`drag`）→ 串行 FIFO 执行 → 动作后自动 WGC 截屏与序列感知 32×20 运动趋稳捕获 → 原始截图与落点坐标提示 → `[WIRE_RESULTS]` 自动续答（默认最多 150 步 `SKYDIVE_MAX_CONTINUATION_TURNS`、`0` 不限 / 单批 100 步安全上限），内置防提前 `say`/`done`、被中断外部动作摘要回注与 Windows 搜索焦点双快照校验（`Win+S`） |
| **TTFT-1..4 全链路低延迟引擎** (`HybridVoiceActivityDetector` + `ModelPrewarmCoordinator` + `TerraResponsesClient` + `AgentSession`) | **TTFT-1** 220ms 阶梯式高置信 Smart-Turn 提前截停与零成本 Partial Shadow 遥测；**TTFT-2** 隔离式 1-token Tier-1 KV Prompt Cache 预热与结果门控 HTTP/2 池预热（`SKYDIVE_KV_WARMUP`）；**TTFT-3** 冒号起流式 `ink text1` 胶囊（严格 FIFO 屏障、重叠正式标签暂存/恢复、早期 `<265ms` 取消淡出、用户关闭不复活）、前置流式自然语言旁白与 `<200ms` 独立点击穿透伴随反馈条（`TranscriptFeedbackWindow`，零快照扇出）+ 单调 `turn.ttf_acknowledge`/`meaningful`/`action` 里程碑；**TTFT-4** 160ms 稳定 Partial 隔离式投机推理与上下文优先 Final 严格验证门控（`SKYDIVE_SPECULATIVE_PARTIAL_ASR`、确定性 `ResponseGeneration`、`item_id` 取消隔离与 `response.incomplete` 截断缓冲丢弃） |
| **跨会话长期记忆闭环** (`VFSMemoryStore` + `ApplyPatchProcessor` + `MemoryConsolidator` + `MemoryNotesWindow`) | Turn 1 注入只读 `<user_memory>` 长期事实/偏好，会话中经由 `*** Begin Patch` 与后台 `MemoryConsolidator` 异步整理并通过 Tier-2 `[Memory updated]` 追加通知保持 Tier-1 Prompt Cache 0 失效；支持独立记忆/历史管理窗口与 Clear-All 防复活取消 |
| **高速连续控制引擎** (`RapidPressBurstWatchdog` + `MotionStabilizationDetector` + `DesktopActions`) | 连续无修饰常规按键去重节拍 ~25ms/键（10ms 按下 + 15ms 回稳），保留边界键（`return`/`tab`/`escape`）与组合热键安全节拍；3 步以上连续按键微批次双层看门狗（前台 PID 切换 1 步即停 + 4×4 局部最大块亮度差连续 2 次无变化即停） |
| **高速看屏捕获** (`ScreenCaptureService`) | 常驻 WGC + D3D11 热帧池（支持整屏、单窗与多显示器切换原子同步），默认标准图宽 `1056px`（`SKYDIVE_CAPTURE_MAX_WIDTH` 640–1600 可调）与单次 JPEG 编码瘦身、未合成主屏底图保留（暗/亮背景自适应对比度），支持 `1600px` 详图与 ROI 局部放大，覆盖多显示器负坐标与混合 DPI |
| **实机桌面控制** (`DesktopActions` + `ActionGate`) | 虚拟桌面归一化鼠标 `move`/`click`/`hold`/`release` + 8 段插值拖拽、严格持键表与队列外强制释放；Unicode `text` 直输（保护 Windows 路径反斜杠、双空格、中英文与 emoji，不碰剪贴板）；`press`/`hotkey`（含 `show_desktop`/`task_view`/`desktop_left`/`desktop_right`/`search`）；滚轮 `scroll`、`list_windows`/`focus_window`、STA 剪贴板读写。<br>**定向安全护栏**：允许日常应用，自动拦截密码框（`ES_PASSWORD` + UIA `IsPassword`）、密码管理器（1Password/Bitwarden/KeePass 等）、UAC/锁屏/提权窗与自身进程；用户接管时停止冲突操作，释放代理按住的键和鼠标按钮 |
| **全双工级联语音与双缓冲流式转写** (`AudioCaptureEngine` + `StreamingPartialTranscriptBuffer` + `ActiveTurnBargeInGuard` + `PersistentVoiceClient`) | 任意设备原生格式 WASAPI 采集 → 多声道安全下混 + 重采样至 24kHz 单声道 PCM16；Voice Live v1 `delta`/`intermediate` 双缓冲模型（防跨轮次覆写）；0.004 线性 RMS 预门控 + 远场人声峰值 RMS 过滤（`SKYDIVE_VAD_MIN_UTTERANCE_PEAK_RMS=0.015`）+ 活跃轮次中英文打断守卫（`SKYDIVE_VAD_ACTIVE_TURN_MIN_PEAK_RMS=0.024`）；停止语音即刻关闭转写 WebSocket；60s 空闲静默休眠与 500ms 预卷防截首音 |
| **多轮上下文与水位裁剪** (`TerraResponsesClient`) | `store: true` + `previous_response_id` 增量续链（失效自动 1 次重放回退）；24→8 批量图片水位裁剪与 160→80 条目水位裁剪 + `SKYDIVE_IMAGE_DETAIL`（`auto|low|high`）；中断轮次孤儿帧回滚且保持 Prompt Cache 链不失效 |
| **穿透桌面画布、旁白胶囊、伴随反馈与极光点击特效** (`DesktopCanvasWindow` + `NarrationCapsuleWindow` + `TranscriptFeedbackWindow` + `AuroraClickEffectCanvas` + `AgentCursorWindow`) | 全虚拟桌面点击穿透、不抢焦点、可配置捕获可见性（`SKYDIVE_OVERLAY_CAPTURABLE` 默认 `1`，托盘可实时切换）的 WPF 浮层：按显示器隔离与零复活投影、按组悬停关闭（`×`）、极光/星火/简约点击波纹、高亮 `highlight`、流式 `ink text1` 自动对比度胶囊、自由画笔 `pen`/`pen2..7`、毛玻璃底板 `platter`、连续圆角白板 `canvas`、底部流式旁白胶囊、`<200ms` 伴随转写反馈胶囊与发光代理光标 |
| **全局热键与系统托盘** (`GlobalHotKeyManager` + `TrayController`) | 全局热键：`Ctrl+Alt+Space`（开关语音）、`Ctrl+Alt+K`（快速提问）、`Ctrl+Alt+Escape`（全局急停，冲突自动回退 `Ctrl+Alt+Backspace`）；原生 Win32 托盘常驻、点击特效预览与切换、多显示器切换与光标速度预设 |
| **完整日志、历史回溯与自动化契约** (`TelemetryLogger` + `ScreenHistoryArchive` + `EvalRunner` + `ArchitectureContractTests`) | 异步 JSONL 遥测日志 + 每步截图存档 + 自包含暗色 HTML 会话回放报告（`%LOCALAPPDATA%\CopilotSkydive\telemetry`）；6 大 Windows 核心场景回归 + 5 大架构契约锁定（含全部 4 个非输入浮层窗口穿透与捕获亲和性、多屏零复活、`skydive_31` 语义不变量、零 Terra 强转） |

---

## 快速上手

**v1.65 可配置动作与旁白顺序开关 `SKYDIVE_REPLY_ACTION_ORDER` 及全链路 Prompt Cache 前缀一致（#175）**：
- **双模式配置与兼容别名**：新增 `ReplyActionOrder`（`action_before_reply` 默认 / `reply_before_action`）与 `SKYDIVE_REPLY_ACTION_ORDER`，完整支持 10 个别名及空白/大小写容错（未知值安全回退 `action_before_reply`），默认提示词与此前逐字节一致，不破坏既有 Prompt Cache；并在 `session.start` 与 `voice_session_started` 遥测记录规范蛇形 `reply_action_order`。
- **全链路 Prompt Cache 前缀一致与截断保护**：Host 冻结单次解析值共享给 `TerraClientOptions`（初始化、记忆刷新、`SyncPictureGeometry`）与 `AgentSessionOptions`（正式回合、视觉 KV 预热、投机推理、预算摘要），确保同上下文下 Tier-1 预热、起声视觉 KV 预热与真实回合前缀逐字节一致；`response.incomplete` 在仅输出前置旁白且首条动作被截断时不再误判为任务完成，而是自动续轮或以 `incomplete_response` 收敛。

**v1.64 三态焦点覆盖层分类、系统覆盖层恢复隔离与有界短暂覆盖层复核（#142）**：
- **纯 Win32 三态 `FocusDisposition`（零 UIA、零空闲轮询）**：新增 `FocusDisposition`（`PassiveOverlay` / `InteractiveOrSensitive` / `Unknown`）与 `FocusDispositionClassifier`（与 `ActionGate.IsProcessForbidden` 共享唯一安全进程黑名单）。UAC（`consent`）、凭据/锁屏（`CredentialUIBroker`/`LogonUI`/`LockApp`）、开始菜单、Windows Search、输入法候选窗（`TextInputHost`/`InputApp`）、`SystemSettingsBroker` 与密码管理器一律强制归类 `InteractiveOrSensitive`；仅 `ShellExperienceHost` 配合已确认 OSD/Toast 窗口类在 Win32 证据同时证实非交互且原应用窗口有效未变时归类 `PassiveOverlay`，证据缺失或矛盾一律降级 `Unknown`。
- **统一 `ExternalAppTracker` 恢复缓存过滤**：合并 `_lastExternal` 三处写入为单一入口，任何原始 HWND 变更仍推进 `_focusGeneration`，实时 `GetCurrentForegroundInfo()` 保留 `SearchHost` 等真实前台身份，同时禁止系统覆盖层写入 `_lastExternal` 以防 `RestoreExternalFocusAsync` 误激活系统弹窗或后台覆盖层。
- **共享有界复核器（25ms/250ms 单调截止时间）**：`AdaptiveWaitController.WaitForTransientOverlayClearIfNeededAsync` 统一服务自适应睡眠（被动覆盖层闪烁不再误判为切换应用）、连按看门狗 `RapidPressBurstWatchdog`（补齐首步与同进程异 HWND 切换保护）及 `AgentSession` 键盘预检（敏感覆盖层 0ms 失败关闭；被动覆盖层消退后强制重新采集含 `KeyboardControl` 的完整焦点并完整重跑全部既有门控，Search 精确焦点与审批/物理接管零豁免）。

**v1.63 默认关闭语音提交阻塞并解耦待决打断语句追踪（#150 / #146）**：
- **默认关闭盲目语音提交屏障**：新增 `SKYDIVE_VOICE_HOLD_ENABLED`（默认 `false`），与原版 Skydive 和 macOS `#150` 对齐，避免执行中出现环境噪声或短语时冻结提交敏感动作 3.5–5.0 秒；`<40ms` 部分快速刹车、独立高风险操作审批、物理输入接管、协作式 Steering、`#170` 续说边界合并（`ActiveFollowUpSpeechUids`）及双按 `Esc` 急停仍全部无条件生效。
- **单一 `_pendingBargeIns` 统一注册表与原子终态清理**：将待决打断语句追踪与可选 `ExecutionPermit` 提交阻塞（`HoldTimer`）解耦；默认关闭时零计时器、零 `Permit.Hold()`、零焦点基线冻结；语音传输故障且无真实提交阻塞时保留正在执行的桌面回合及其完整记忆轨迹，仅终止语音并原子退休待决语句；显式设置 `SKYDIVE_VOICE_HOLD_ENABLED=1` 可按需恢复严格提交阻塞屏障。

**v1.62 软标记说话人准入策略、三模式切换、15s 内存环境缓冲与可选双轨云端说话人分离（#139）**：
- **默认 `shadow` 观察与 Soft-Tag-Only 准入策略**：新增 `SKYDIVE_SPEAKER_ADMISSION_MODE`（`off` / `shadow` 默认 / `active`）与 `SKYDIVE_VOICE_INTERACTION_MODE`（`personal` 默认 / `meeting_assist` / `push_to_talk`）；默认 `shadow` 纯观察仅记录无原始音频、无非机主原文的 `voice.speaker_shadow` 结构化遥测（不丢句、不注入 Tier-2、不写声纹文件）。显式开启 `active` 后启用 `VoiceAdmissionPolicy`（急停短语恒定 `BrakeBypass`；`Personal` 模式下未校准/短句 `<1000ms`/低置信/混说永不硬丢；`MeetingAssist` 仅放行显式唤醒词或明确桌面指令；`Active` 下关闭 Final 前文本投机与 CloudDecision partial 外发），并在真实消费 `BuildTurnHeader` 时注入 `[Voice admission]` 及经克隆窗口 `store: false` 单次发送的 15s 内存 `[Recent ambient]`（绝不写入 `VFSMemoryStore` 或服务端响应链，保持 Tier-1 静态提示词 KV 缓存稳定）。
- **非阻塞 24kHz PCM 旁路与热插拔路由隔离**：`VoiceSpeakerAudioTap` 通过有界 `Channel` 非阻塞旁路接收 40ms 24kHz PCM，结合 `AudioCaptureEngine.ActiveRouteEpoch` 与 `PersistentVoiceClient.LocalSpeechEnded` 精准冻结每句音频、起声即捕获 `ProfileGenerationAtOnset`；句中发生 WASAPI 热插拔换代或队列溢出时自动重置近场底噪并禁止错误评分/注册/双轨上传。
- **托盘三模式受控切换、无轮询会议提示与单飞清除声纹**：系统托盘新增「语音模式」（个人模式 / 会议助手 / 按键说话，动态切换走受控重启并保留 v1.44 按键说话独立门控与热键冲突校验；展开菜单时按需触发非强迫的 `ActiveCallHintDetector` 会议提示，`AutoSwitch` 恒为 `false`）及「清除本机声纹」（单飞离 UI 线程执行 `ClearAllProfilesAsync` 并同步清空环境缓冲/旁路/取消双轨，诚实反馈成败）。
- **可选双轨云端说话人分离**：新增纯 BCL `DualRailDiarizationClient`（`SKYDIVE_DUAL_RAIL_DIARIZATION_ENABLED` 默认 `false`，支持 `SKYDIVE_DUAL_RAIL_MODEL` / `SKYDIVE_DUAL_RAIL_ENDPOINT` / `SKYDIVE_DUAL_RAIL_KEYWORDS`），复用 `IVoiceSocketAdapter` 单飞运行，严格遵守 `DualRailTriggerPolicy`、`CrossRequestSpeakerTracking == false` 隐私豁免及 4 类服务端错误码会话级自动降级。

**v1.61 本地说话人嵌入基础设施、动态近场估算与 WASAPI 分设备声纹库（#136 + #143）**：
- **纯 .NET 10 声纹数学与 Kaldi int16 缩放（#143）**：新增 `SpeakerEmbeddingMath`（支持非零偏移 `ReadOnlySpan<byte>` PCM16 解码与奇尾截断、精确 3:2 24kHz→16kHz 线性重采样、`BuildPreprocessorWaveform16k` 严格按 `* 32768.0` 缩放 CAM++ v2 预处理器输入而不影响 ASR/近场计算、逐频带 80-bin FBank 均值归一化、双精度 L2/余弦与嵌入均值）及可注入 `ISpeakerEmbeddingBackend`（无模型时默认 `UnavailableSpeakerEmbeddingBackend` 安全退化 `IsAvailable == false`，保持 `Skydive.Core` 零 NuGet 依赖，线上语音行为零变更）。
- **动态近场估算与长句滑窗混说检测**：新增 `AcousticProximityEstimator`（非语音环境底噪双速 EMA `0.20/0.04`、动态有声 SNR 与直达混响比代理 `DrrProxyDb`，输出 `Near`/`Mid`/`Far`/`Unknown`）与 `SpeakerEmbeddingEngine`（`>=2000ms` 激活 1.5s/0.75s/0.35s 尾窗滑窗混说检测，失败窗不跨空比较、`HasCompleteWindowCoverage` 与真实 VAD `HasVerifiedVoicedDuration` 严格门控，后台串行异步队列隔离音频采集）。
- **WASAPI 正向设备分桶与 NTFS 独占 ACL 原子声纹库**：新增 `AudioDeviceBucket`（`Unknown` 为零值，键格式与 macOS 1:1 对齐，长端点 ID 经 SHA-256 稳定摘要）+ `WasapiAudioDeviceBucketResolver`（仅凭 `MMDevice` 属性/`DeviceTopology` 连接器类型/CfgMgr32 PnP 父链正向分类，COM 异常或证据不足一律 fail-closed 为 `Unknown`，不靠友好名称误判内置麦）；`SpeakerProfileStore` 维护每设备 `K=5` Owner 原型、RAM-only 匿名 `other_N` 集群、不可弱化安全底线（`>=1000ms`/`>=1500ms` & `>=15.0 dB`）、旁观者防污染门槛、`CurrentProfileGeneration` 防复活围栏，以及 `WindowsPrivateSpeakerProfileStorage`（创建即生效的当前用户独占受保护 NTFS DACL、`WriteThrough + Flush(true)`、禁止重解析点与原子 `Move`/`Replace`，`Score()` 永不阻塞于磁盘 I/O）；新增 `SKYDIVE_SPEAKER_EMBEDDING*` 环境变量配置。

**v1.60 Windows Search 4 态焦点护栏、跨轮安全自愈与物理接管细粒度遥测（#173）**：
- **4 态搜索覆盖层分类与外部可编辑焦点红线**：新增 `SearchOverlayState`（`QueryReady` / `ResultReady` / `ActionOnly` / `Closed`）与 `SearchReadinessRequirement`（`QueryReady` vs `QueryOrResultReady`）；实时 Win32 前台只要属于非 Search 外部应用即标 `ExternalEditableFocusDetected = true` 并在首道红线拦截，杜绝向微信/记事本/浏览器泄漏按键；`StartMenuExperienceHost` 普通面板保持 `ActionOnly`，每次有界重探返回最新完整快照（彻底修复粘性 `ActionOnly` / 旧 `QueryFocus` 合并问题）。
- **动作分级与受限跨轮自愈**：输入/编辑命令（`text`、`backspace`/`delete`、`ctrl+a/v/x/z`、`shift+insert`）严格要求 `QueryReady`；无修饰单次 `return`/`enter`/`up`/`down`/`tab` 接受 `QueryReady` 或 `ResultReady` 且强制绑定非零全尺寸面板 HWND；新增 `ExternalAppTracker.FocusGeneration` 单调焦点代次与类型化 `KeyboardDeliveryState` 枚举，仅对完整投递非空查询的同回合原面板在 `NotStarted`/`FullyDelivered` 下允许跨轮 `ResultReady` 自愈（严禁对 `PartiallyDelivered`/`SubmissionUncertain`/`Submitted`、外部焦点或焦点离返漂移自愈）。
- **物理接管原因遥测与卸钩修饰键归零**：`PhysicalYieldFence` 与 `input.physical_yield` 遥测新增精确 `reason`（`mouse_motion`/`mouse_button`/`mouse_scroll`/`key_down`/`modifier_hold`/`reconciled_release`），`PhysicalMouseHookMonitor` 在工作线程卸钩后自动调用 `PhysicalInputGate.ResetActiveInputs()` 清空在途修饰键与按压态（不破坏既有 fence/急停状态）。

**v1.59 首帧视觉 KV 缓存预热与静态截图精确复用（#168 + #173）**：
- **无 Caption 首帧图像前置与字节级前缀对齐**：`TerraConversationWindow.AppendUserTurn` 对全无 Caption 的单/首轮与投机截图将 `input_image` 置于动态 `input_text` 之前（带 Caption 多图与 `recall_screen`/`sleep` 续轮保持既有顺序），首轮 `[Screen #seq | ...]` 元数据并入动态文本并共享同一套 `BuildTurnSystemInstructions`，使外带视觉预热与真实首轮在 `model` / `instructions` / `reasoning` / `prompt_cache_key` / `previous_response_id` 及完整 `input_image` 上字节级完全一致。
- **外带非变异视觉 KV 预热与投机共存**：新增 `SKYDIVE_VISUAL_KV_WARMUP`（默认开启，`0/false/off/no/disabled` 关闭），空闲 `voice.speech_started` 在桌面静态（含 `#173` 1px 任务栏/光标微闪容忍）时发起 `store: false`、`stream: false`、`max_output_tokens: 16` 外带预热，内置 30s 精确去重、仅成功完成时武装的 3s 闪烁冷却与 429 限流门控；短气口停顿触发投机或良性短噪/空转写丢弃时保留在途与已暖视觉缓存，正式回合准入、换屏、撤权、静音、断连与外部 OS 动作时即时取消。
- **WGC 零损伤序列号与全分辨率 BGRA PixelHash 精确复用**：`ScreenCaptureService` 排空新 WGC 帧即刻失效旧像素缓存并在编码时生成全分辨率 BGRA SHA-256 `PixelHash`；8s TTL 内复用前主动按需排空 WGC 核验零损伤 `StreamSequence`、原生 `DesktopRevision`、待发布 Overlay 与 `_screenAccessRevision`，序列前进/微闪/无流样本一律强制新帧采集并以精确 `PixelHash`/JPEG SHA-256 核验（绝不退回粗糙 32×20 缩略图 MAD），确保 0% 脏图风险与零重复编码漂移。

**v1.58 续轮活跃语音合并与同窗局部静默睡眠加速（#170 + #173 2800ms 默认）**：
- **同窗自适应睡眠局部静默加速**：扩展 `EarlyExitWaitDetector` 与 `PerformAdaptiveSleepAsync`，基于 WGC 帧池按需采样（`SampleMotionThumbnailAsync`）与 4×4 分块最大亮度差（`localJumpThreshold = 6.0`、`localSettleThreshold = 2.5`、`localMinFloorMs = 240ms`、`pollIntervalMs = 88ms`、同序号 84ms 静默与跨屏重置）及一次性的外部动作前基线（`SeedStartState`），在防止慢淡入锁存前误早退的同时加速同窗标签切换/新消息出现后的 `sleep` 退出；严格保留 `sleep MS hard` 与 `<500ms` 字面等待，新增 `exit_trigger` 遥测字段。
- **续轮边界活跃后续语音合并**：新增 `SKYDIVE_CONTINUATION_SPEECH_HOLD_MS`（沿用 `#173` 最新默认 `2800ms`，范围 `[0, 5000]`，`0` 禁用），在应用切换、`hotkey search` 启动或首轮 1–4 步短外部预处理后的续轮抓图前短暂等待在途后续语音 Final，合并为单轮单新图 Steering（避免浪费一轮空转请求），严格排除持键/拖拽、快速无修饰键盘连发、错误批次、强制新观察及转换复核；丢弃/忽略/静音/断连/ASR 超时/物理接管/刹车均即时唤醒，已超时 UID 不重复等待。

**v1.57 多行 `ink text1` 卡片视觉对齐、阅读时长自动消失与动作优先提示词（#167）**：
- **多行 `ink text1` 视觉与动画对齐**：单/多行回复与列表统一采用转义 `\n` 单条 `ink text1` 胶囊，20pt 基线单行 16/7pt、多行 16/11pt 对称内边距，20pt 连续圆角（随大字号按 `0.50 × baseH` 等比缩放）实现单行到多行无缝变形；流式尾点与液态桥接右端帽严格锚定至多行卡片末行中心（显式 `platter` 尺寸保持不变）。
- **内容自适应自动消失（6–24s）**：新增 `InkTextAutoDismissPolicy`（`clamp(5.5 + 0.05×字数 + 额外行, 6, 24)`），采用单 `DispatcherTimer` 最近期限唤醒（空闲 0 轮询），严格仅对已终稿的匿名桌面临时 `ink text1` 生效，同步清理主列表、流式暂存与 `InkLayerEngine` 防复活与幽灵占位；命名持久 `id NAME`、浮动画布内标签、流式中胶囊及显式矢量绘图/底板均免疫。
- **Action-Before-Reply 输出契约**：执行桌面动作时优先输出可执行动作行（禁止在首条动作前前置自然语言旁白），旁白可省略或仅在动作批次之后单行输出；`platter` + `label` 仅保留给图示/画布布局。

**v1.56 跨响应键盘焦点租约与退出快捷键封口（#165）**：
- **跨响应键盘焦点租约**：一旦键盘输入发生焦点漂移、搜索框校验失败、部分/未知投递或语音保持期焦点变化，失焦状态将贯穿当前回合的后续续答，强制拦截后续 `text`、`Return`/`Enter` 与粘贴快捷键（`Ctrl+V` / `Shift+Insert`，含拆分持键），直至通过有效左键点击、`focus_window` 或重新验证的 `hotkey search` 显式恢复焦点；`text` 与 `Return` 跨两轮拆分时继续核对原输入控件。
- **退出快捷键双阶段封口与强制新图**：识别 `Alt+F4` / `Ctrl+Q`（含拆分持键），拒绝重复或多键退出组合，在流式解析与执行双阶段截断尾随命令与 `stop`，清空焦点/搜索状态并强制捕获新整屏截图确认应用退出或保存对话框。

**v1.55 临时桌面 `ink text1` 胶囊智能避让答案卡底板（#151）**：
- **纯确定性避让求解器**：在 `Skydive.Core` `InkTextLayout.ResolvePlatterAvoidingText1Anchor` 实现与 macOS `#151` 对齐的多级避让（优先答案卡下方、触及任务栏 `MONITORINFO.rcWork` 时翻至上方、满高卡片退至右/左侧、垂直/侧边受限时在底/顶行探测水平相邻槽、最后按底板与障碍最小重叠兜底），自动绕开已提交的临时胶囊与浮动画布，避免多个回复胶囊叠压或误附着至白板。
- **三路径统一同步与流式稳态**：流式预览、流式终稿与非流式直出 `ink text1` 在写入 `InkLayerEngine`、`DesktopCanvasWindow` 和背景对比度采样前统一求解锚点；生长中的流式胶囊保持同侧稳定不抖动，仅对匿名桌面临时胶囊生效（不影响普通 `label`、具名 `ink text1 id=...`、浮动画布或不同应用 PID 的标注）。

**v1.54 画布定位钳制、填充闭合折线、自然色诊断与命令尾随乱码守卫（#149）**：
- **画布 2/4 参数定位与目标屏工作区钳制**：`canvas move` / `resize` / `open` 在文本 DSL 与 JSON `appAction` 中统一支持 2 参数（`X,Y` 或 `W,H`）与 4 参数对角坐标（`X1,Y1,X2,Y2`），严格校验 JSON 画布 ID（`id`/`canvas`/`canvas_id`/`canvasID` 拒绝 null/空白/非字符串/冲突值），并在保留尺寸与标题的前提下钳制至画面与目标显示器工作区（`MONITORINFO.rcWork`，避开任务栏），所有附属图形/标签/底板与笔迹统一按实际钳制后的坐标变换。
- **填充闭合折线与自然色诊断**：`polyline` 支持 `fill` 自动闭合渲染与擦除边校验，在文本 DSL、JSON `appAction` 与绘制入口统一以 Shoelace 有符号面积（`|area| > 1e-3`）拒绝不足 3 点、共线及零面积折返折线；补齐 16 项自然色别名（保留精确 148 项 CSS 表与校准主题色），形状/标签/底板未知颜色统一抛出明确 `Unknown color '<token>'` 错误。
- **流式命令尾随乱码守卫**：在 PR #140 多行文本溢出锁之后拦截命令/`sleep`/终结控制之后的异常控制字符、EOS 标记、混用文字与孤立乱码，同时保留中文旁白、带标点短状态句（`HTTP 404.`、`not sent.`）与非 `sleep` 后的首字母大写短完成提示（`Ready`、`All set`、`Opened Teams`），仅记录无原文的隐私安全元数据。

**v1.53 语音决策时效、裁决保序与停说补救硬化**：
- **单调时钟语音链 TTL 与裁决保序（#162）**：`CloudDecisionSidecar` 延迟前序片段改用与未执行语音缓冲一致的单调时钟过期策略（15 秒无活动 / 30 秒总上限 / 最多 4 片），并为每次决策请求分配严格递增的 `eval_seq`，防止乱序或过期裁决在取消/新语句后落盘。
- **停说后在途裁决安全补救与双语判据（#159）**：停说后不再发起新的决策请求，但若停说前已在途的单次决策响应返回正向且当前仍在等待同一 `utterance_id` 的 Final，会在保持既有前景、焦点、权限、未撤回转写与单次投机约束的前提下补救一次隔离提前规划，不提前执行动作，不绕过审批与物理接管；同步丰富中英双语首步判据（云端默认阈值保持 0.85，未配置默认关闭、仅配部署默认 `shadow`）。

**v1.52 中文输入、限流恢复与登录体验修复**：
- **Qt 应用中文输入兼容（#5）**：向微信（`Weixin.exe`/`WeChat.exe`）与 Telegram 等 Qt5/Qt6 窗口输入单行文字时，改由焦点窗口直接投递 `WM_CHAR`（非阻塞、不读写剪贴板），绕开 Windows 中文 TSF 输入法在全角标点后吞掉 `VK_PACKET` 抬起事件导致的标点重复与吞字问题；记事本、浏览器、终端及受保护多行文档路径不变。
- **监听中随时弹出登录（#2）**：后台模型预热改用已缓存凭据、不再阻塞或触发交互登录；语音连接先完成鉴权再开始 15 秒 WebSocket 握手计时，并在鉴权失败时直接提示；显式“登录 / 切换微软账号”（现已同时提供托盘与悬浮球右键菜单入口）会立即抢占后台等待锁并在登录成功后自动刷新当前语音连接；401/403 后跳过重复的本地 CLI 令牌循环。
- **模型 TPM 限流自动退避（#4）**：HTTP 429 与 SSE `rate_limit_exceeded` 统一支持最多 3 次有界指数退避重试（无服务端提示时 6/12/24 秒，有提示时按提示等待上限 30 秒且预留响应预算），期间在 HUD 显示等待与重试次数、保持任务上下文，支持随时急停或语音打断；耗尽后输出清晰的中文提示而非原始英文报错。
- **快捷静音/暂停监听（#7）**：托盘与悬浮球右键菜单新增「暂停语音监听（静音）」开关，方便与旁人交谈时一键静音而不中断当前会话。

**v1.51 语音冷启动与连续说话**：开启麦克风后即可说话。首次登录和连接语音服务期间，默认麦克风通路可在内存中暂存最多 15 秒音频（含预卷），与连接超时一致。连接成功后按原顺序上传，随积压排空恢复常规上限。连接失败时不把旧指令重放到下一次连接；如提示本句未完成识别，请重新说完整指令。静音和急停仍会清掉未提交的音频。

如果上一个任务在说话期间结束，继续说下一句时，已合并或被新指令取代的语句不再让后续点击和回车等待 90 秒。仍在处理的打断、操作审批、焦点检查和用户接管继续生效。

**v1.50 可选的 CloudDecisionSidecar 提前规划**：未配置 `SKYDIVE_DECISION_DEPLOYMENT` 时关闭。填入自己的 Microsoft Decision 部署名后默认 `shadow`，只观察。只有再设置 `SKYDIVE_CLOUD_DECISION_MODE=active` 才允许在说话时提前请求主模型；`SKYDIVE_SPECULATIVE_PARTIAL_ASR=off` 禁止提前规划。请先阅读下方的数据说明并重启应用。默认判断条件是可以开始的分数至少 0.85，取消或改口的分数至多 0.15。

`active` 要求能确认转写片段属于当前这句话、已允许屏幕访问和桌面控制，且当前没有执行中的任务。短暂停顿（最多 1.2 秒）后接着说时，会等前一段最终转写到齐再判断。每条语音链最多提前规划一次。主模型可能提前收到转写片段和已授权的截图，但结果先隔离，不显示、不执行、不写入正式对话。最终转写和上下文通过复核后才采用；补充或改口按完整指令重新规划，喊停则丢弃。不会提前启动应用、代替人工确认或绕过用户接管。

**v1.49 手动语音提交**：使用 `ManualCommit` 直连接口时，开头不足 100 毫秒的音频只暂存在本地。此时提交会丢弃这段音频，不占用识别回执，也不会拼到下一句。连接建立期间最多暂存 4.8 秒音频，超限时按整句丢弃。发送失败后需重新连接，不会自动重放。这不改变桌面端默认的自动断句模式。

**v1.48 断线后不执行半句话**：使用混合语音检测时，如果识别连接在说话或续说期间中断，Skydive 会丢弃这句话，不把剩下的几个字当作新指令。例如，“不要发送”断在“不要”之后，重连也不会单独提交“发送”。请停顿后再完整说一遍；Smart-Turn 默认需要连续安静 1.2 秒，期间再次断线不会提前恢复。此更新不启用新的语音服务，也不改变默认麦克风通路或操作审批。

**v1.47 同一窗口内的输入保护**：发送每段文字、计算器按键和同批后续提交前，Skydive 会核对实际接收键盘输入的 Windows 控件。如果焦点意外换到另一个控件、菜单接管输入或目标无法确认，剩余内容和提交指令会停止，已经发出的部分不会自动重放。明确使用 `Tab`、`Shift+Tab`、`Ctrl+L` 等指令导航时，只能在原窗口和控件所属进程内更新目标。

这项检查识别原生窗口和控件句柄，不能区分共用同一原生控件的网页输入框。多行输入仍只允许已核实的记事本编辑区，操作审批和用户接管规则不变。

**v1.46 一次关闭整幅手绘**：在桌面上画一朵花，把鼠标移到花瓣、花茎或手绘的叶子上，点击 `×` 就能一起移除。未显式分组的图形和笔迹会按相邻距离（不超过 36 DIP）连成一组。空心圆和矩形按轮廓判断距离，不会仅因圈住另一幅画就把它带走。

不同屏幕、应用和白板上的内容不会混在一起。若悬停后图形被替换或组内成员变化，旧按钮不会删除新内容。要只删一项，仍可用 `clear id <名称>`。

**v1.45 按名称清除标注**：`clear id ring` 只删除当前屏幕上名为 `ring` 的桌面标注，不按组名匹配，也不删除其他应用绑定的标注。`clear id all` 中的 `all` 是名称，不是全清。名称可用 1–64 个英文字母、数字、下划线或连字符，不区分大小写。未找到目标时不做改动。

要从白板 `board` 上单独删除 `ring`，用 `clear id ring canvas board` 或 `canvas board clear id ring`。注意 `canvas clear id board` 仍会清空整张白板。删除答案卡底板时会一起移除专属文字，其他底板共用的文字会保留。

**v1.44 可选按住说话**：在 `.env` 设置 `SKYDIVE_VOICE_INTERACTION_MODE=push_to_talk` 后重启。桌面 Agent 模式下，先按住 `Ctrl+Alt+Space`，看到「识别中」后再开口。每句话在本地检测到语音开始时判断一次；说完松键不影响迟到的终稿，先说话再按键不会补授权。未按住时可以喊「停」「别发」中断当前任务，但不能批准操作、改派任务或执行后半句。快捷键冲突时请使用文字输入。此模式不会回退到完整面板的自动语音提交。

**松键不等于关麦。** 为了随时听到紧急停止，开启语音后，麦克风和云端 ASR 仍在工作。点击悬浮条的停止按钮或从托盘关闭语音才能结束识别。按键只控制指令准入，不识别说话人，也不会代替操作审批。删去此配置或设为 `personal` 后重启，可恢复默认的语音开关。

**v1.43 本机权限检查**：任务和语音结束后，右键顶部悬浮条，选择「权限与设备 → 本机检查」。桌面 Agent 模式下会用 Windows Graphics Capture 获取并立即丢弃一帧，不保存、不上传；仅对话模式不截屏。检查只确认是否找到默认麦克风，不录音、不登录，也不会启动云端服务。真正的录音权限在开启语音时验证，没有麦克风也可以打字。

如果 Windows 明确拒绝截图，Skydive 会停止当前桌面任务和语音，不改用其他方式截图。可从同一菜单打开 Windows 截图或麦克风隐私设置。恢复截图权限后，请在桌面 Agent 模式下重新做本机检查，成功后手动发起新任务；旧任务不会自动重放。暂时取不到画面不等于拒绝权限，也不能解除之前的拒绝状态。

**v1.42 任务中补充语音**：执行任务时，先说「然后帮我」，紧接着说「发给小林」，Skydive 会把两段最终转写合成一条指令。第一段就会打断旧步骤，只在话没说完时等待，从第一段起最多 650 毫秒、最多 3 段。完整指令不用等；「停」「别发」立即制动，「别发，改给小林」则保留改口后的指令。静音或断开语音会取消等待中的内容，语音合并不能代替操作审批。

`SKYDIVE_JEV_MODE` 默认为 `active`。设为 `shadow` 只记录合并判断、不等待，设为 `off` 关闭合并。此开关只控制本地语音补充，不会启用云端决策或根据临时转写提前操作桌面。

**v1.41 语音唤醒与重连**：常规发送与休眠唤醒时最多暂存 4.8 秒待发送音频（含预卷），不是限制每句话的时长。连接恢复太慢时，按整句丢弃最早的积压内容，不会只发送剩下的半句话。静音会撤销尚未提交的音频。每句话必须在同一连接成功发送至少 100 毫秒音频才会提交；清空残余音频失败时先断开旧连接。重复回执不会占用下一句的识别结果。

**v1.40 多行输入保护**：单行 `text` 保留路径和尾部空格，不解释 `\n`。多行正文使用单行 JSON `{"command":"text","text":"第一行\n第二行"}`，或用 `text <<END_TEXT` 单独起行，以顶格的 `END_TEXT` 单独收尾。上限为 4096 个 UTF-16 单元。块里的命令、代码围栏和空行都是正文。正文溢出、格式错误或文本响应被截断时，Skydive 不会把残缺文字当作旁白或继续执行后面的保存、提交指令。

含换行或制表符的正文只发送到已核实的 Windows 记事本原生多行编辑区，不借用剪贴板，不模拟回车或 Tab 快捷键。找不到合适的编辑区时拒绝输入；分块输入中途切换控件或被用户接管时停止，不重放已发部分。

**v1.39 多屏标注与答案卡**：同一屏幕上，新答案卡与旧卡大幅重叠时，会一起替换旧底板和专属文字。更改同一张卡的颜色或圆角不会删除文字。不同应用的卡片不会仅因位置相同而互相替换。每块屏幕和每个白板独立计算标注上限。新一轮提问会清理临时回复，保留具名 `ink text1`。

模型发出 `clear` 只清当前屏的桌面标注。旧语法 `clear <名称>` 也会匹配组名或清除范围，删除单项请用 `clear id <名称>`。清除白板内容请用 `canvas clear`，关闭白板用 `canvas close`。空闲时双击 `Esc` 清除所有屏幕的桌面标注，保留白板；显式 `clear all` 连白板一起清除。

**v1.38 输入与截图**：输入长文本时，Skydive 会在每个 Unicode 分块、计算器按键及同批后续提交前核对目标窗口。焦点丢失时停止后续输入，不自动重放已发出的部分。Windows 搜索必须取得查询焦点后才允许输入。模型收到的截图不再绘制红十字，旧的 `SKYDIVE_POINTER_MARKER` 配置不再生效；实际落点通过 `Last pointer` 文本提示传递，不影响本地点击特效。快速按键后只在等待期间读取 WGC 缩略图：无明显动作时至少观察 95 毫秒，出现动作后可在下一张稳定帧提前结束，快速检测上限为 120 毫秒。

**v1.37 语音续说与锁屏**：连续讲话时最多合并前 4 段尚未执行的内容。超过 15 秒没有有效语音就丢弃，每段最多保留 30 秒；仅检测到声音不会延长时间。后一句已提交时，迟到的前一句不会再单独执行。锁屏或切断会话时，Skydive 停止语音和当前任务，丢弃待处理的语音和截图缓存；解锁后需手动重新打开麦克风。已在运行的任务仍保留语音打断、操作确认和物理接管保护。

**单轨 5 类语义语音路由与外置本地 Gemma（v1.76–v1.80）**：支持云端决策资源（`SKYDIVE_DECISION_BACKEND=cloud`）与**本地外置 `llama-server` Gemma 4 E2B 路由器**（`SKYDIVE_DECISION_BACKEND=local`，默认 `http://127.0.0.1:8088`，严格仅限本机回环、禁代理与重定向、不发云端凭据且不可达时绝不自动回退云端）。未配置或 `SKYDIVE_CLOUD_DECISION_MODE=off/shadow` 时始终执行 0ms 确定性回退路由，不请求远程或本地语义路由器；仅显式设置 `SKYDIVE_CLOUD_DECISION_MODE=active` 时调用单轨 5 类语义路由（`wait` / `chat` / `run` / `change` / `stop`），且未确认 Partial 轮次全程受不可逆动作门禁、Tier-2 隔离、独立审批与物理接管保护。Skydive 绝不自动下载权重或静默拉起 `llama-server.exe`，可按需手动运行 `scripts\start-local-gemma-decision.ps1 -LlamaServerPath <exe> -ModelPath <gguf> -Port 8088`。权限引导支持首次启动向导与运行时拒权恢复（零后台轮询，可通过 `SKYDIVE_SKIP_ONBOARDING=1` 旁路，并在 HUD / 托盘「权限与设备」中随时重开或重置）。本地 CAM++ v2 声纹验证复用了 Windows 11 系统内置 `C:\Windows\System32\onnxruntime.dll`（纯 CPU、零自动下载），缺模型时静默安全降级；按需运行 `scripts\fetch-speaker-embedding-model.ps1` 手工校验 SHA-256 并安装权重。

默认从 `SKYDIVE_RESPONSES_ENDPOINT` 或 `AZURE_OPENAI_ENDPOINT` 的 Azure 资源名推导 Foundry 地址，也可设置 `SKYDIVE_DECISION_ENDPOINT=https://<资源名>.services.ai.azure.com`。只接受可信 HTTPS 地址，不跟随重定向。认证使用已缓存的 Entra 登录或单独的 `SKYDIVE_DECISION_API_KEY`，不复用 ASR/LLM 密钥，也不会为观察功能弹出登录窗口。转写中损坏的替换字符会被移除，修复过的最终转写不能用于语音批准。

**v1.34 操作确认**：`confirm 毫秒 X,Y`（1–60000 毫秒，绝对画面坐标）仅显示空心倒计时环。按 `Tab` 或点击「继续」可提前结束等待。倒计时结束后会重新截屏判断，不会自动点击，也不会执行同批后续指令。`confirm.cancel`（或 `confirm cancel`）只能取消，不能批准。

**高风险审批默认关闭**。在 `.env` 中设置 `SKYDIVE_ENTERPRISE_GUARDRAIL=1` 并重启，可对 Outlook 发送、Teams/Slack 组合发送键、资源管理器删除快捷键及 UI Automation 识别出的发送、提交、删除和支付按钮启用本地审批。它是针对已识别操作的额外保护，并不覆盖所有应用或自绘控件。点击「确认执行」或按 `Ctrl+Enter` 仅批准当前目标的一次操作；`Esc` 取消，普通回车不能批准。语音仅接受在确认框出现后开始、动作匹配的近场最终语句（例如「确认发送」「确认删除」），笼统的「确认」不批准高风险操作，付款和购买不能语音批准。15 秒超时、目标改变或权限撤销时不执行。

**v1.35 用户接管**：鼠标在 300 毫秒内累计移动 16 DIP 会暂停代理的点击和拖拽，不打断纯键盘操作。你在其他应用中打字时，代理也会暂停键盘输入；点击、拖拽或滚轮则暂停所有交互输入。暂停时顶部显示 `You're in control`，仍可语音纠正或急停。Skydive 释放自己按住的键和鼠标按钮，丢弃本批剩余指令，不重放已部分执行的操作。审批高风险点击时，圆环标出操作目标，确认条出现在你的鼠标附近。审批期间的冲突会使审批失效。

松开按键后，代理要等到操作结束后的新截图随下一轮请求发给模型，才会重新判断是否继续。移动、键盘和点击的额外等待时间分别由 `SKYDIVE_POINTER_QUIET_MS`（300）、`SKYDIVE_KEYBOARD_QUIET_MS`（500）和 `SKYDIVE_CLICK_QUIET_MS`（600）配置，单位为毫秒。设为 `0` 仍需新截图。在 Skydive 输入框打字或操作其可交互窗口不算接管，操作穿透浮层下的应用仍算。仅桌面控制回合内监听，不保存按键历史。

**语音续说**：开启投机推理时，正常补充后半句仍会丢弃不完整的推理结果、按完整语句重新处理，但不再累计触发 35 秒冷却。改口、否定和取消仍按修正处理。

1. 需要 **Windows 11 24H2+**，并提前登录有权访问目标 Azure AI Foundry / OpenAI 资源的 Microsoft Entra 账号（或在 `%LocalAppData%\CopilotSkydive\.env` / `SKYDIVE_ENV_FILE` / 程序同目录 `.env` 中配置 `AZURE_OPENAI_ENDPOINT`，详见 `.env.example`；工作目录 `cwd/.env` 与 `../.env` 不再自动加载）。
2. 解压对应架构的自包含便携发布包（`dist\Copilot-Skydive-Windows-v1.56.0-win-arm64.zip` 或 `dist\Copilot-Skydive-Windows-v1.56.0-win-x64.zip`），直接运行 `Skydive.Windows.exe`。
3. 常用操作：
   - 按 **`Ctrl+Alt+Space`** 或点击悬浮条麦克风开启全双工语音对话（支持随时开口打断）。
   - 按 **`Ctrl+Alt+K`** 或点击 **Skydive** 输入文字任务（`Enter` 发送、`Shift+Enter` 换行，提交后自动还焦给上一个外部应用）。
   - 按 **`Ctrl+Alt+Escape`** 紧急停止，或在桌面控制回合中连按两次 `Esc` 中断任务。确认框中单按 `Esc` 取消审批。
   - 右键系统托盘图标或点击 HUD 上的 **`…`**：切换「桌面 Agent 模式（看屏+控制）」、一键清除桌面标注、**打开日志与 HTML 回放报告**、或打开完整面板（含只读本地 UIA/OCR 定位与离线输入演练）。

---

## 本地构建与测试

需要 .NET 10 SDK：

```powershell
# 编译 Release
dotnet build .\Skydive.slnx -c Release

# 运行全部离线单元测试 + 6 场景 Eval 干跑回归
dotnet run --project .\tests\Skydive.Core.Tests -c Release --no-build

# 运行 Windows 平台专项测试
dotnet run --project .\tests\Skydive.Windows.Tests -c Release --no-build -- --scroll-offline
dotnet run --project .\tests\Skydive.Windows.Tests -c Release --no-build -- --voice-ui
dotnet run --project .\tests\Skydive.Windows.Tests -c Release --no-build -- --desktop-agent
dotnet run --project .\tests\Skydive.Windows.Tests -c Release --no-build -- --interactive

# 启动应用
dotnet run --project .\src\Skydive.Windows -c Release --no-build
```

### 发布自包含便携包（ARM64 / x64）

```powershell
dotnet publish .\src\Skydive.Windows -c Release -r win-arm64 --self-contained -o .\dist\publish-v1.56.0-win-arm64
dotnet publish .\src\Skydive.Windows -c Release -r win-x64   --self-contained -o .\dist\publish-v1.56.0-win-x64
```
