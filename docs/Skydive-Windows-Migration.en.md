> 🌐 Language: **English** | [简体中文](./Skydive-Windows-Migration.md)

# Copilot Skydive: macOS Source Analysis & Windows Migration Design

**Design baseline:** 2026-12-22 · [Original dual-stack snapshot `836b813`][base] · [Current protocol reference `1e46cd8`][current] · [Windows Run Guide](../README.md)

**Current delivery: M2.3 floating assistant, cascaded voice, and offline rehearsal.** [HUD](../src/Skydive.Windows/HudWindow.xaml.cs) and the full pane share the same [voice session](../src/Skydive.Windows/AssistantPane.Voice.cs), with the microphone off by default. Finalized voice transcripts submit automatically to Responses independently from typed drafts. Manual image+text turns still require per-image confirmation; voice screen viewing is authorized separately per session and per single foreground window. Cloud requests reuse Azure CLI credentials; local grounding, preview, and rehearsal require no sign-in.

**Upstream evolution:** Over [78 commits of delta][delta], macOS removed Python, the legacy `RealtimeClient`, and the AX locator, moving to [standalone transcription + Responses][transport], [line-oriented Wire commands][wire], and [34 executor tools][registry]. M2 is therefore no longer built around the legacy function-calling protocol. Windows retains local UIA, OCR, window verification, and explicit per-window authorization rather than copying the simplified [input gate][gate], screenshot archive, or eager window switching.

**Protocol evolution:** [573aa9a][move] unified pointer motion onto `move`; coordinate-bearing clicks in [3109744][click] were replaced by separate move-then-click in [a09e158][pointer]; [1e46cd8][current] separated text entry from submission. Although still called Wire v1, it is not backward-compatible with earlier syntax. Image+text mode produces static annotations only and never grants or consumes list-scroll permission.

Section 1 is a historical source analysis tracing design origins. Section 2 onward defines the updated Windows target rather than everything already shipped; see the [branch README](../README.md) for the currently runnable scope.

**Reading order:** [Source Baseline](#source) · [Architecture Decisions](#architecture) · [Session & Protocol](#session) · [Windows Platform Layer](#platform) · [Tool Matrix](#tools) · [Permissions & Data](#privacy) · [Delivery & Acceptance](#delivery)

<a id="source"></a>
## 1. Historical Baseline `836b813`: Two Products in One Repository

Prior to this snapshot, `9a7951a`, `eeb6ef1`, and `836b813` introduced the native Swift app, fixed floating panel layout and contrast, and fixed screenshot eviction dropping user questions and accidental Dock clicks. The root README at that time did not fully reflect the native app's interaction and turn semantics.

| Dimension | Native Swift App | Python Toolchain |
|---|---|---|
| Entry & dependencies | [SwiftPM][package] single executable target, macOS 15+, AppKit/SwiftUI, Metal, AVFoundation, ScreenCaptureKit, Vision, AX; [build script][build] assembles & signs `.app`. Python only optionally used for icon generation | [pyproject.toml][pyproject] requires Python 3.11+ with direct PyObjC and MLX dependencies; [CLI][cli] exposes `voice/task/status/screenshot/probe/telemetry`, [FastMCP][mcp] exposes a standalone server entry |
| Task lifecycle | One `AgentSession` holds a reused connection, voice, queue, and UI; 17 realtime tools converged by final text without requiring `finish` | [Text task][pytask] opens a fresh connection per run, max 40 steps by default, terminates on `finish(success, summary)`; [voice session][pyvoice] is a separate long-lived loop that also accepts text |
| Observation | Single display under cursor, max width 1280; both background stream and single-shot exclude self PID. `read_text(full)` combines front-window AX + screen OCR | Defaults to foreground window's display, falling back to cursor then main display; max width 960. Keeps higher-res OCR image; structured calendar read preferred; `scan=full` may actually scroll the page |
| Grounding | Control ID, AX, Vision, optional cloud VLM. `CloudGrounder` **skips** `holo:` rather than embedding a Python model | [Local matcher][pylocal] reuses completed OCR, then queries AX and OCR; [backend chain][pyground] supports configurable MLX Holo, Chat, or Realtime refinement |
| Outcome | A click may return `ok:true` alongside `no_effect:true` or `app_switched_unexpectedly:true` | `actions.enrich_feedback` marks unchanged actions `status:no_effect`; misdirected Holo clicks may re-ground once, skipping re-click if within 8 image pixels |
| Test assets | `swift/Tests`: 4 files, 37 `test…` methods covering mock transport, cancellation, focus, visual grounding, and layout | `tests`: 5 files, 93 `test_…` definitions covering MCP/CLI, permissions, loop, caching, voice, and layout. Both columns are static counts, not pass counts |

### 1.1 Native Call Chain & Invariants Not to Lose

1. **Startup & focus.** [main.swift][entry] wires `AppState`, composer panel, canvas, animated pointer, menu bar, notes, and permissions window into one session. Launching the app does not enable the mic; capture pre-warms only if screen-recording permission is already granted. The composer takes focus transiently, [releases focus before submission][text], and `ExternalAppTracker` excludes self while restoring the prior external app so screenshots do not capture the assistant and typing never loops back into the composer.
2. **Separate text and image items.** [RealtimeClient.sendUserText][items] sends `usr_` text first, then `img_` metadata + JPEG, then explicitly triggers a response. The image ring keeps the latest 2 frames by default (minimum 1). Pruning old images must never delete original user text, tool outputs, or voice items — the exact root cause of the earlier "text amnesia" regression.
3. **Voice.** [AudioEngine][audio] resamples hardware audio to mono 24 kHz PCM16, sending 4,800 bytes every 100 ms while computing RMS/peak levels for UI. [Swift][voice] pre-captures on `speech_started`, reuses a `< 2s` pre-captured frame or re-captures on `speech_stopped`, attaches foreground context, and manually triggers a reply; [Python][pyvoice] starts turns on `input_audio_buffer.committed`. Both must never trigger the same utterance twice. Transcripts are visual display, not a second prompt; responses default to text.
4. **Execution.** The [native FIFO queue][queue] enqueues tool calls once arguments complete and executes strictly one at a time, returning a per-`call_id` JSON string plus optional fresh screenshot. If the queue drains first it waits for `response.done`; if the model finishes first it waits for the queue, then continues at most once. Native budget is 16 tools per turn; exceeding it currently returns errors without guaranteeing hard turn termination.
5. **Screen & settling.** [ScreenCapture][capture] runs a resident 6 fps, depth-2 stream with `< 450 ms` warm-frame freshness, falling back to single-shot when fresh frames are forced or cache is stale. JPEG quality is 0.72; [settle detection][settle] compares 32×20 luma thumbnails every ~90 ms (`MAD >= 1.6` = changed, two consecutive `< 0.8` = settled). Timeout reports "whether pixels changed", not "whether the action succeeded".
6. **Grounding & feedback.** [AXInspector][ax] builds front-window trees cached per PID; [ElementGrounder][locate] resolves `element_id`/`#id` first, allows raw coordinates only when no description is given, and otherwise resolves via AX, OCR, then cloud vision. Short numerals enforce word boundaries; duplicates rank by spatial hint and active window; [CloudGrounder][cloud] supports a 100 px ruler and 2.5× local crop refinement. [Post-click][outcome] compares foreground app, hit control, and post-frame, recording failed coordinates per target rather than equating dispatch with success.

### 1.2 Reconciling Code vs. Documentation Discrepancies

| Common Misconception | Behavior in Pinned Commit | Windows Decision |
|---|---|---|
| "README's safe defaults are already enforced" | [Python policy][safety] defaults to non-strict; [Swift config][config] defaults `strictSafety` off and [typing][type] only checks secure input when enabled. Prompt text is not an enforcement boundary | Enforce permissions strictly in local code; sensitive windows are invisible and non-actionable with no config override. Legacy permissive flags are never imported |
| "Capture excludes all sensitive apps" | [Swift stream][stream] excludes self; [Python exclude list][pyexclude] defaults to specific hosts while others depend on toggles. External screen recording differs from assistant capture filtering | Default to capturing only a single user-selected window. Assistant overlays are excluded separately; sensitive windows never enter capture, OCR, or upload paths |
| "Speaking or moving the mouse always stops execution" | [Cancel logic][cancel] bumps `turnEpoch` and clears the queue, yet Swift only resets the local turn when speech stops; the [mouse guard][guard] checks displacement without covering all async phases, and inbound events do not always carry response IDs | Stop the local turn immediately, isolate stale connections/responses, and re-verify before every action dispatch. Stop listening, mute, and interrupt response are three separate intents |
| "`inspect_ui` coordinates can be passed verbatim to `click`" | [AX listing][ax] formats global coordinates while raw clicks use screenshot pixels; enumeration checks per-PID freshness, whereas direct ID cache lookups lack equivalent checks | Expose unified `frameId`-scoped image coordinates externally; convert to physical desktop pixels only at the platform boundary and require re-resolution for stale IDs |
| "Changing URL supports all Realtime variants" | [Swift handshake][handshake] marks connected after sending flat session fields; [event parsing][events] covers only a subset of names. [Python][pyconfig] already distinguishes Voice Live vs. GA Realtime audio fields | Build two explicitly versioned codecs gated by handshake confirmation and transcript replay rather than guessing protocol from URL |
| "Model latency & hit-rate benchmarks transfer directly" | [README][readme] numbers came from a specific Mac, model, image, and task; Swift and Python do not even share a local model stack | Keep synthetic tasks, fixtures, and scoring criteria, benchmarking Windows x64 and ARM64 independently without reusing Apple Silicon numbers |

<a id="architecture"></a>
## 2. Technical Decisions & Engineering Boundaries

**Recommended v1 target: supported Windows 11 24H2 or newer, x64 and ARM64, active interactive desktop of the signed-in standard user.** No discrete GPU, NPU, or elevated background service required. Windows 10, Session 0, lock screen, Secure Desktop, and unattended remote control are out of v1 scope.

| Option | Trade-off |
|---|---|
| **C# / .NET 10 LTS + WPF + WinRT/Win32** | **Chosen.** WPF handles input, cards, and accessibility; HWND supports non-activating windows, hotkeys, and DPI messages; one process integrates UIA, WGC, and WASAPI. Trade-off is rewriting platform/session layers and validating parity via contract replays rather than line-by-line translation |
| Python + PySide + Windows bindings | Fast only for CLI/MCP prototypes, but `desktop.py` loads Quartz/AppKit and macOS dylibs at import time while `voice.py` and `actions.py` mix platform side effects with orchestration; keeping Python cannot reuse Swift UI or MLX models |
| WinUI 3 / hybrid processes | WinUI 3 visuals are attractive, yet multi-window focus, click-through hit-testing, and capture still need HWND interop; avoid Windows App SDK or a Python daemon initially. Replace only the rendering layer if WPF animation misses targets |

### 2.1 Logical Modules (Incremental Delivery, No Empty Project Scaffolding)

```mermaid
flowchart LR
    UI["WPF Input Pane / Tray"] --> Session["Session Coordinator"]
    Mic["WASAPI"] --> STT["On-Demand Transcription WebSocket"]
    STT --> Session
    Session <--> Wire["Responses SSE / Wire Parser"]
    Session --> Queue["Serial Tool Queue"]
    Client["Future CLI / MCP"] --> Queue
    Queue --> Policy["Auth, Window & Turn Re-check"]
    Policy --> Read["UIA / WGC / OCR"]
    Read --> Locate["Grounding & Ambiguity Check"]
    Locate --> Check["Pre-Action Verification"]
    Check --> Input["UIA Pattern / Guarded Input"]
    Input --> Observe["Re-Observe & Verify"]
    Observe --> Session
    Session --> UI
```

| Boundary | Responsibility & Dependency Rule |
|---|---|
| `Core` | Pure .NET frame geometry, target matching, and Wire decoding with zero HWND, COM, network, or WPF dependencies. `AzureResponses` in the same assembly handles inference transport with injectable offline HTTP stubs |
| `Windows` | WPF host, permission panels, and platform adapters. UI thread handles presentation/interaction only; UIA runs on a dedicated windowless MTA thread; audio and capture copy data on callback threads and return buffers immediately. Cross-thread data passes only immutable snapshots — never live UIA elements |
| Transport | `HttpClient` for Responses SSE; `ClientWebSocket` for transcription. Text does not depend on voice connectivity. Only policy-approved content enters bounded queues; disconnects drop stale pending items |
| `ToolRouter` | Enforces unified schema validation, capability checks, authorization, single-executor serialization, call deduplication, and structured feedback across all callers. Neither the model nor MCP calls platform APIs directly |
| `CLI/MCP` | Follow-on adapter. Prefer official C# MCP SDK over stdio (protocol on stdout, diagnostics on stderr). Screen read and control require a visible interactive authorization UI; refuse headless execution and never spawn hidden control daemons |

**Reuse behavior, fixtures, and acceptance suites.** Convert pinned-commit event sequences, tool JSON, negative-origin coordinates, duplicate labels, and concurrent clipboard mutations into sanitized fixtures. Never copy `.env`, model weights, real screenshots, telemetry, signatures, or machine paths. Both repos evolve independently: upstream changes update baseline commit SHAs and behavior diff tables before adapting wrappers and replay tests — never full-tree merges.

<a id="session"></a>
## 3. Session & Protocol: Define When Execution Must Never Happen First

**Runnable path in this delivery.** [AssistantPane](../src/Skydive.Windows/AssistantPane.xaml.cs) creates an isolated cancellation source per operation; clear, page leave, disconnect, and stop invalidate stale callbacks. [AzureResponses](../src/Skydive.Core/AzureResponses.cs) validates SSE deltas, full text, and terminal states by response ID. Plain text retains at most the last 4 successful Q&A pairs; manually confirmed images or voice-authorized fresh frames accompany only the current question and are never persisted into history. `store` is fixed to `false` (no server-side continuation chain).

**Image+text output.** [WirePreview](../src/Skydive.Core/WirePreview.cs) accepts only `say "JSON string"`, `done`, and up to 16 location hints. `move X,Y [SPEED]` or `move X Y [SPEED]` requires finite speed `>= 1`. Signed relative offsets adjust from the previous move on the same image and reject out-of-bounds coordinates. `click [left|right|middle]` uses the same image's current anchor (default left). Consecutive clicks are preserved per line; clicks with coordinates, `click double`, unknown commands, and unanchored clicks fail. Manual image+text turns render suggested sequences and final points only after a complete successful response; plain-text replies are never parsed as commands.

**Offline rehearsal.** [InputRehearsal](../src/Skydive.Core/InputRehearsal.cs) accepts local plans from an isolated editor only. It shares pointer syntax with image+text preview but shares no anchors, images, outcomes, or authorization. Every line is pre-validated before simulation, checking window, frame, and size at each step; focus loss, edits, page changes, stop, cancel, or failures clear the queue and release only left-button holds acquired by that rehearsal. Drags require `move → hold left → move → release` with only moves in between. Never wired to `SendInput`, clipboard, UIA writes, or model outputs.

### 3.1 Target State & Ordering for Future Multi-Step Sessions

Manage state with a single-reader event loop. **Transcription connection** (disconnected, negotiating, ready, dormant), **microphone** (off, starting, listening, muted), and **reasoning turn** (idle, preparing, waiting for model, executing, verifying, interrupted) are orthogonal. Each turn increments `epoch` and binds a local request ID + provider response ID; Wire command keys combine turn, request, and line index — never deduplicate by command text or legitimate repeated user actions will be dropped.

```mermaid
sequenceDiagram
    participant U as User
    participant S as Session
    participant W as Windows
    participant R as Responses Service
    U->>S: Submit text or auto-start from final voice transcript
    opt Desktop access needed & separately authorized
        S->>W: Verify window identity & shareable bounds
        W-->>S: Target identity & authorized frame
    end
    S->>R: POST text + optional image
    R-->>S: SSE deltas -> Wire lines -> terminal event
    loop Confirmed commands, strictly in order
        S->>W: Verify, ground, re-verify before action
        W-->>S: Execution evidence, visual diff, optional fresh frame
    end
    opt Further observation needed
        S->>R: Single WIRE_RESULTS + optional fresh image
        R-->>S: Follow-up commands or final answer
    end
    S-->>U: Result, remaining items, or handoff reason
```

- **Text & images.** Plain text never opens the mic or captures the screen. Images are not retained across requests today. If multi-image observation is added later, enforce independent authorization and frame budgets; pruning replaces only image payloads and invalidates stale server chains without deleting the original prompt. Never request server persistence by default, and never confuse model context trimming with deleting conversation history.
- **Cascaded voice.** Half-duplex turns with fresh per-turn handshake. Client computes DC-removed energy and zero-crossing rate over 20 ms frames; upload begins only after `>= 240 ms` voiced within 300 ms, retaining up to 500 ms pre-roll. Continuous 800 ms silence or 60 s total seals the utterance, releases the mic, and commits once. Empty finals resume listening; errors stop the session. Mic stays off during response generation and renegotiates only after success. Never deduplicate by transcript string.
- **Voice window authorization.** Cancel prior turns first; window, viewing, and control default to unselected. Sessions bind to one foreground window — switching windows, focus loss, bounds/DPI change immediately revoke permission. Viewing runs `WindowLocator.PreviewAsync` only after final transcript and auth, checks UIA before/after, and re-verifies frame + cancellation token before upload (no pre-capture, no reusing manual images). Control requires separate authorization and binds to the current frame only on complete directional commands; model text and images never grant authority. Report explicitly when no executor is enabled.
- **Tool parsing.** Decode full SSE events before line-wise Wire parsing, handling UTF-8 chunk splits, escapes, split CRLFs, and trailing lines. Reject unknown commands or invalid parameters without guessing coordinates. Side-effect-free text may stream; actions execute only after `response.completed`, active authorization, and window re-verification pass. `response.failed`, `response.incomplete`, cancellation, or premature EOF never trigger writes.
- **Closed loop.** Suppress premature `say`/`done` after observations, UI changes, failures, or truncation, sending one `[WIRE_RESULTS]` after the queue drains; pure annotations need no extra continuation. Switching windows invalidates prior coordinates and rejects stale `type_submit`. At budget exhaustion, allow summary only and reject new actions.
- **Budgets & faults.** Cap at 16 tool calls per turn (including observation); return explicit incomplete status on exhaustion. Enforce independent timeouts for connect, ASR, tools, and full turn; reconnect restores only user-permitted text context and never replays actions, stale frames, or queued audio. Surface content filtering, permission denial, and unknown terminal outcomes explicitly without silently switching backends or retrying identical writes.
- **Interruption.** Stop button, dedicated emergency-stop hotkey, user takeover, new turn, disconnect, or revocation immediately invalidate the execution token and cancel local tasks before notifying the server. Re-check identity and token at queue dequeue, post-grounding, pre-input, and pre-upload. Dispatched OS inputs cannot be undone; release only keys/buttons held by this turn and report the last confirmed step. Stopping voice also releases the audio device, flushes buffers, and cancels in-flight startup.

### 3.2 Provider Boundaries

| Endpoint | Pinned Deployment & Windows Constraints |
|---|---|
| Azure OpenAI Responses | POST to `https://voice-live-tip-resource.openai.azure.com/openai/v1/responses` (`gpt-6.1-terra`, SSE). Typed plain text may retry once on specific pre-first-event connection errors; voice and image+text never auto-retry. Does not use `previous_response_id` |
| Azure Voice Live Transcription | [VoiceLive](../src/Skydive.Core/VoiceLive.cs) connects separately to `wss://voice-live-tip-resource.cognitiveservices.azure.com/voice-live/realtime?api-version=v1&intent=transcription` with `mai-transcribe-2-streaming` and `turn_detection: null`. Captures 24 kHz mono PCM16 only after config ACK. [Local VAD](../src/Skydive.Core/VoiceActivity.cs) endpoints speech; `delta`/`intermediate` are display-only. Accepts only the first `completed` for the committed item on the active connection and starts a turn only when non-empty |
| Legacy Realtime / Cloud Grounding | Not on the M2 primary path. Any cloud grounding request requires separate authorization and cannot inherit local OCR consent or bypass window limits |

Upstream [image watermark pruning][watermark] trims 40 → 15 frames by default (and down to 12 with chain reset on image-limit errors). Windows currently allows one preview image per turn with no screenshot archive. Capabilities follow actual service contracts and authorized testing; local grounding works even without cloud config.

<a id="platform"></a>
## 4. Platform Layer: From "Seeing" to "Proving"

### 4.1 Windows, Overlays & Focus

- Single standard taskbar entry + system tray menu. The composer acquires focus only while editing and preserves a fixed collapsed anchor; each display gets a non-activating click-through annotation layer while interactive cards/answers use separate windows. Prioritize collapsed orb, input, transcript, stop, active status, and results ahead of materials, glow, or chimes. High contrast, keyboard navigation, screen-reader names, and reduced motion must never depend on shaders.
- Register configurable wake, text, and emergency-stop combinations via `RegisterHotKey`; never map macOS Option+Space onto Windows' system menu Alt+Space. Report hotkey conflicts clearly while keeping tray/button controls; refuse continuous control mode if emergency stop is unavailable.
- Snapshot the last non-self `HWND + PID + process start identity` and bounds before editing. Before dispatching post-submit actions, confirm the target is alive, foreground, visible, and unminimized. `SetForegroundWindow` may be denied by Windows — ask the user to refocus rather than simulating focus-stealing keystrokes. Display switches, moves, resizes, lock screen, close, process restart, or user window switches invalidate prior snapshots.

### 4.2 Screen Capture, Coordinates & Multi-Monitor

**Authorize one explicit window by default, never the entire desktop.** Confirm the target locally and bind capture to that exact HWND via `IGraphicsCaptureItemInterop::CreateForWindow`. If using `GraphicsCapturePicker`, never infer a controllable HWND from display title alone; unverified identity permits preview only. Window close, capture denial, black frames, or protected content halt immediately without falling back to full-screen capture.

Use `Windows.Graphics.Capture` (WGC) with a D3D11 frame pool. Callbacks retain only the latest complete frame, copy required surfaces, and release originals promptly; resize or device loss rebuilds the pool and bumps the geometry version. Crop invalid margins via `ContentSize`, and validate HDR color conversion before OCR/JPEG encoding. Own top-level windows may apply `WDA_EXCLUDEFROMCAPTURE` (note: cannot exclude third-party windows and is not a security boundary). Never upload images if capture or redaction fails.

| Data Type | Coordinate Convention |
|---|---|
| `FrameSnapshot` | Holds `frameId`, monotonic time, target identity, physical capture rect, image dimensions, crop/padding, display topology version, masks, and auth version. Full-res stays local briefly for OCR; model thumbnails are scaled separately |
| `ImagePoint` | Exact pixels of the image sent to the model, top-left origin, right/bottom exclusive. Reject non-finite, out-of-bounds, and padded points before inverting crop and per-axis scale. Never clamp invalid coordinates onto nearby buttons |
| `DesktopPixel` | Virtual desktop physical pixels (origin may be negative). UIA bounds and click points are already physical pixels — never multiply by DPI again. Cross-calibrate DWM visible bounds with frame content instead of trusting `GetWindowRect`'s invisible drop-shadow margins |
| `OverlayPoint` | Convert to target-display WPF DIPs only at render time. Declare Per-Monitor V2 DPI awareness at startup and recompute on `WM_DPICHANGED`, monitor hot-plug, or resolution changes. Split highlights per display when a window spans monitors |

**Hand-calculated regression fixture:** The offline suite intentionally maps a `960 × 720` synthetic image onto physical bounds `(-1920, -240, 1920, 1080)` to catch bugs that reuse horizontal scale vertically (`scaleX = 2.0`, `scaleY = 1.5`, floor per axis + origin). Image center `(480, 360)` maps to `(-960, 300)`; `X = 960` is out of bounds. Production tests also cover top secondary monitors, 1-pixel borders, and inverse zoomed-crop transforms. Results enter the input layer only when every transform inverts cleanly and the point still lands inside the authorized window.

### 4.3 UI Automation, OCR & Grounding

1. Traverse from the authorized window root on demand in a dedicated UIA MTA thread, batch-caching Name, ControlType, IsEnabled/Visible, physical BoundingRectangle, and supported Patterns. Enforce node, depth, and time limits; isolate late results after slow-provider timeouts and never block the UI thread synchronously. If COM hangs prove uncontainable in practice, move UIA reads into a restartable low-privilege worker process.
2. `inspect_ui` emits per-turn short IDs bound to window identity, snapshot generation, and short TTL. Invalidate after every action and return `target.stale` on expiry — never "click item #12 of the new list when #12 disappeared". Rank unique IDs first, then visible name, role, spatial hint, and window containment. Numeral `21` must never match `10:21` or `121`; ask for clarification on near-ties rather than guessing.
3. When UIA is sparse, run `Windows.Media.Ocr` on authorized regions using installed Chinese/English language packs; respect `MaxImageDimension` and preserve tile offsets. **Microsoft requires package identity on desktop**, so validate early via a test MSIX. In unpackaged builds or when language packs are missing, explicitly report OCR unavailable while keeping UIA — never silently upload screenshots.
4. Only with explicit separate authorization may minimal redacted crops go to a cloud VLM; validate finite outputs, bounds, valid regions, and excluded points, allowing at most one local refinement pass and stopping if no safe candidate exists. Bind failed coordinates to target + geometry generation and drop them on window switch. Exclude taskbar, Start Menu, and notification area by window identity rather than hardcoding a bottom-12% Dock strip.
5. `holo:mlx-community/…` is not a Windows format. Benchmark UIA, OCR, and optional cloud paths first on 32 ground-truth synthetic targets (16 text, 16 icon-only); evaluate ONNX Runtime or other local inference only if a concrete gap remains and licensing, format, and x64/ARM64 performance are verified. Never auto-download weights in v1.

### 4.4 Actions & Verification

Prefer UIA Patterns (`Invoke`, `SelectionItem`, `Toggle`, `Scroll`) whose **semantics match the request**. If the user specifies "mouse only", never substitute hotkeys or direct ValuePattern writes. Physical inputs use `SendInput` with return-count validation; UIPI blocks input to elevated targets (though failure codes alone do not prove UIPI). Never auto-elevate or cross Secure Desktop.

- **Pointer.** Normalize absolute coordinates over the full virtual desktop physical bounds (including negative origins); verify foreground window, occlusion, window under cursor, and target control identity before injection. Stop moving or "restoring" the cursor once user takeover is detected. Support cancellation mid-drag and release held buttons on cleanup.
- **Text.** Rehearsal's `text <literal>` preserves backslashes, internal spaces, and valid surrogate pairs verbatim without JSON unescaping. Limit to 4,096 UTF-16 code units, rejecting empty strings, control characters, unpaired surrogates, and legacy `type` verbs. Only a trailing `press return` immediately after text may simulate submission after explicit confirmation. Future live text entry will also avoid mutating the clipboard and enforce independent target verification and consent.
- **Closed loop.** Capture pre-action focus, UIA state, and thumbnail; await a post-action frame or UIA event and separately report `dispatched`, `visualChange`, and `goalVerified` (preferring semantic checks like toggle state, active tab, or Calculator readout). Animation is not proof of success, nor is an unchanged frame license to blindly retry. Unverified writes must never auto-replay.

<a id="tools"></a>
## 5. Tool Compatibility Matrix

This matrix maps Windows product capabilities using selected semantics from the [legacy 17 schemas][tools] rather than copying upstream's 34 commands verbatim. M1 currently exposes user-triggered name grounding and highlighting rather than a model tool endpoint. Only implemented, authorized capabilities are registered; UIA stays a local verification mechanism and never exposes arbitrary windows to the model.

| Tool | Windows Contract | Phase |
|---|---|---|
| `see_screen` | Fresh frame, dimensions, and `frameId` for the single authorized window; never silently falls back to primary monitor | M1 |
| `inspect_ui` | Bounded `limit`; returns visible candidates, `element_id`, image coordinates, and snapshot ID | M1 |
| `read_text` | `viewport` reads visible area only; `full` adds structured window text with truncation markers, never scrolls implicitly | M1 |
| `highlight`, `clear_highlights` | Draws or clears overlays on the matching display; never triggers clicks | M1 |
| `show_card`, `clear_cards` | `title/body/badge`, safe local rendering; no scripts, no remote Markdown images | M2 |
| `wait` | Explicit bounded, cancellable `seconds`; Python adapter converts `ms` once at entry | M2 |
| `move`, `click` | M2 draws circles only on a user-previewed image. M3 live pointer control must re-verify active window & authorized frame; never convert stale screenshot coordinates into input | M2 annotate / M3 control |
| `text`, `press return`, `hold left`, `release` | Offline rehearsal only, disabled in image+text replies. Text and submit stay separate; hold and release strictly paired | M3 offline |
| `scroll`, `drag` | External convention positive `dy` = down, converted to Windows wheel direction/units; validate start & end points, disallow cross-window drags by default | M3 |
| `manage_windows` | `list` restricted to authorized scope with minimized titles; `focus` re-verifies identity; never guesses the first of multiple same-title windows | M3 |
| `open_app`, `open_url` | Resolves allow-listed app IDs and validated HTTP(S) targets only; rejects shell commands, arbitrary args, and custom schemes. New windows do not inherit prior window authorization | M3 |
| `menu_action` | `path[]` array targeting active window menus/Ribbon; explicitly returns unsupported on miss without guessing shortcuts | M3 |

**Python compatibility is not a second executor.** Legacy [MCP][mcp] tools (`skydive_task`, `screenshot`, `click`, `scroll`, `type_text`, `press_keys`, `open_app`) were retired upstream in [Python retirement][python-retired]; M5 treats them as an optional compatibility facade only (`screenshot` → `see_screen`, `skydive_task` → unified coordinator). `finish` is a batch terminal state, not a native conversation tool. Video capture, file clipboard, and camera are excluded from v1.

Unify internal action results under a single contract; legacy clients translate fields only at the boundary:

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

When no post-frame exists, `visualChange` must be `null` (never fabricated as `true`). `target.stale` requires re-grounding; `focus.lost` and `user.interrupted` halt the turn; `permission.denied` and `target.protected` forbid alternate-channel retries; `transport.unknown_outcome` forbids automatic replay.

<a id="privacy"></a>
## 6. Permissions, Configuration & Data

| Data / Capability | Default Behavior | On Expiry or Failure |
|---|---|---|
| Window read / UIA / local OCR | User selects one explicit window; excludes self, password managers, login, and system auth dialogs. `IsPassword`, uncertain masking, and protected content are treated as sensitive | Focus loss, lock screen, window recreation, or revocation discards frames, element IDs, and pending observations |
| Upload to model | Discloses service, destination, and data types explicitly. Separate consent for text, pixels, OCR/control text, and audio; zero desktop upload by default. Redact before scaling, encoding, or logging; refuse upload if reliable redaction fails | Consent change clears pending payloads; UI clarifies already-transmitted data cannot be recalled locally |
| Desktop control | Read-only by default. User authorizes per turn, window, and action class; screen text and model outputs can never escalate permissions. Passwords, OS consent prompts, shell execution, payments, external sends, and destructive actions stay manual in v1 | Target mismatch, unknown privilege, or user takeover halts immediately without switching apps to continue |
| Microphone | Off by default. Clicking **Voice** runs turn-based capture with auto-submit finals; window permissions are granted separately | Stop or page leave releases device, revokes permissions, and drops late events (cannot recall already-sent data) |
| Diagnostics | Off for bodies, images, and audio by default. Opt-in logs only allow-listed event names, anonymous session IDs, timings, counts, and error codes under `%LOCALAPPDATA%\CopilotSkydive\Logs` | Daily rotation, 7-day retention recommended, one-click purge. Raw exceptions, headers, window titles, and tool arguments are never logged |

**Identity & sign-in.** Both deployments use `voice-live-tip-resource`. The app authenticates via [AzureCliCredential](../src/Skydive.Windows/AzureCliSignIn.cs) using the signed-in Azure CLI account, requesting Microsoft Entra Bearer tokens for `https://ai.azure.com/.default` on both HTTPS and WebSocket handshakes. Unauthenticated users click **Sign in again** or run `az login`; the account must have access to the target deployments. The app does not accept API keys or custom endpoint env overrides, does not fall back directly to Windows Web Account Manager, and disables redirects on both channels. Local grounding requires no tokens. [Voice preflight](../src/Skydive.Windows/Microphone.cs) checks the default input device before requesting tokens, distinguishing missing device, denied access, exclusive lock, and format errors, and starts recording only after server session confirmation.

<a id="delivery"></a>
## 7. Delivery Plan & Acceptance Criteria

**Sequence: M0 → M1 → M2 → M2.2 → M2.3 → M3/M4 → M5.** Cascaded voice does not grant desktop control by itself. Currently only small scroll steps on an explicitly authorized focused list are allowed; click, drag, text, and enter remain offline rehearsal only. Estimates below assume one experienced Windows desktop engineer, excluding deployment approvals, enterprise signing, and test hardware procurement.

| Milestone | Deliverable Slice | Exit Criteria | Est. Days |
|---|---|---|---|
| M0 Baseline | Offline WPF shell, geometry core, synthetic fixtures; isolated from cloud & desktop permissions | Launches without credentials; negative-origin, mixed-DPI, and out-of-bounds rejection are reproducible | 1–2 |
| M1 Read-Only Grounding | Target authorization, WGC, UIA, packaged OCR identity, non-activating highlight, DPI invalidation | Locates controls by label in self-hosted test window; never mis-highlights, uploads, or clicks on same-title switch, high-DPI secondary monitor, or revocation | 5–8 |
| M2 Text Session | Responses SSE + Wire, streaming text, single image+text Q&A & preview annotation | Plain text never opens mic; image+text is single-shot with no history; cancel/EOF produces no annotations | 4–6 |
| M2.2 Cascaded Voice | HUD + pane, Azure CLI, WASAPI, local endpointing, Voice Live | Mic stays off until handshake; two consecutive turns send once each; stop prevents further sends; window consent stays independent and revocable | — |
| M2.3 Input Protocol | Read-only image+text annotations, offline rehearsal, separately authorized voice list scroll | Clicks take no coordinates and preserve per-line count; rehearsal releases on blur and confirms Enter separately; model annotations never trigger control | — |
| M3 Controlled Actions | Input permits, semantic actions, pointer/keyboard, verification & failure attribution, emergency stop | Under an isolated test account, mouse-clicks `123 × 45 =` in Calculator and independently reads back `5535`; types Chinese + multiline into Notepad without submitting; zero post-switch/protected/takeover actions | 5–8 |
| M4 Continuous Voice | VAD, mute, barge-in, device hot-swap | Fixed audio clip starts exactly one turn; stop-during-start never opens mic; barge-in suppresses stale tool dispatches; device loss falls back to text | 3–5 |
| M5 Compatibility & Packaging | 7 MCP tools, CLI, diagnostics, hotkeys, accessibility, signed MSIX, x64/ARM64 | CLI/MCP share UI policy enforcement; clean install, upgrade, uninstall, and rollback are reproducible without silently widening prior grants | 4–7 |

### 7.1 Key Regression Scenarios

| Scenario | Stimulus | Required Observation | Upstream Reference |
|---|---|---|---|
| Prompt retention | Send a Chinese question, append 5 distinct synthetic images, retain 2 | Evicts only the first 3 images while keeping prompt and tool outputs; does not reuse stale server chains | [Early regression][stability], [Image watermark][watermark] |
| Concurrency & late events | Split SSE frames, duplicate full text, inject stale response post-cancel, EOF before terminal event | Normal batches stay ordered, at-most-once per item, single continuation; incomplete/stale streams trigger zero actions | [Early queue tests][upgrade], [Current Wire][wire] |
| Focus restoration | Switch, close, or recreate original window while typing in composer | Never types into self or a new same-title window; prompts user to refocus when identity cannot be confirmed | [UpgradeTests:379–418][focus] |
| Misclick prevention | Two identical buttons + matching taskbar icon; co-located `21`, `121`, `10:21` | Refuses ambiguous clicks without directional disambiguation; hits exact in-window control when disambiguated; never blindly retries failed coordinates | [Ranking tests][rank], [Dock regression][dock] |
| No-effect & timeout | Button starts background work only, unrelated region animates, or no valid post-frame | Never treats animation as goal completion or auto-retriggers; timeout reports unknown outcome | [Click feedback][outcome], [Python loop tests][pyloop] |
| Focus & multi-DPI layout | Monitors at 100%/150%/200%, left/top/portrait layouts; 100 expand/collapse cycles | Control centers stay within ground truth; zero cumulative drift, out-of-bounds clicks, or wrong-screen highlights; DPI change forces re-grounding | [Geometry tests][geometry], [Layout tests][layout] |
| User takeover | Trigger stop while awaiting consent, grounding, pre-upload, mid-drag, or starting voice | Zero new inputs once stopped; paired release of own held buttons; preserves newer user clipboard; mic never opens later | [Python cancel tests][pycancel], [Swift voice tests][mic] |
| Escalation & redaction | Synthetic password fields, unauthorized windows, prompt-injected UI text, marked errors/OCR | Outbound payloads, logs, caches, and MCP responses contain zero canary tokens; on-screen text never grants new permissions | [Python safety][pysafetytest], [Log tests][logs]; Windows enforces stricter defaults |

### 7.2 Quantitative & Release Gates

- **Offline on every commit:** Fixed clock, synthetic UI trees/frames, fake transports, and action recorders. Replay every out-of-order critical scenario at least 100 times with **0** wrong-window actions, duplicate deliveries, post-revocation reads/uploads, or post-stop actions. Standard CI must never touch real mics, live user desktops, or cloud credentials.
- **Authorized lab machines:** Record OS, DPI, display topology, app version, language packs, GPU, and model deployment separately on x64 and ARM64. Warm up 10× then sample 100× (report cold starts separately). Initial p95 budgets: warm frame → JPEG `<= 150 ms`; unique local UIA lookup `<= 300 ms`; stop event → local permit revocation `<= 100 ms`. Any wrong-window or post-revocation action blocks release regardless of latency.
- **Accuracy & cloud latency:** Report text/icon hit rate, ambiguity abstention, misclick rate, time-to-first-effective-action, speech-end-to-first-token, and end-to-end turn latency separately. Score all 32 targets individually (bounding box, source, abstention) — never hide failures behind success-only latency averages. Live service tests use approved synthetic windows and audio only; untested models are never listed as supported.
- **Rollout & rollback:** Ship read-only first, then single-confirmed actions, then multi-step & voice. Keep a local read-only kill switch; disable control/upload, drain queues, and roll back to the previous signed package on wrong-target, data-egress, or interrupt failures. Version settings so rollback never revives expired grants.

**Shipped M1 path:** [Window auth & identity](../src/Skydive.Windows/WindowAccess.cs) → [bounded UIA lookup](../src/Skydive.Windows/WindowLocator.cs) → [optional single-window OCR](../src/Skydive.Windows/WindowOcr.cs) → [matching & ambiguity check](../src/Skydive.Core/ControlLocator.cs) → [non-activating highlight](../src/Skydive.Windows/HighlightWindow.cs). One cancellable permit per request validating HWND, process start time, title, DWM physical rect, DPI, and display. UIA caps at 1,200 nodes, depth 32, and 4 s total timeout. Highlights verify center + four corners, re-check every 100 ms while visible, and auto-revoke after 3 s. See [self-hosted window tests](../tests/Skydive.Windows.Tests/Program.cs).

**Remaining M1 physical acceptance:** Run signed MSIX on devices with target OCR language packs; move the practice window across left/top mixed-DPI monitors and verify re-grounding after cancellation. Cross-request element ID caching, arbitrary region capture, full-screen capture, and autonomous actions remain off; multi-step execution will add cross-request `frameId` tracking and crop transforms.

**M2 / M2.2 verification boundary:** [Assistant replay tests](../tests/Skydive.Core.Tests/AssistantTests.cs) and [Voice replay tests](../tests/Skydive.Core.Tests/VoiceTests.cs) cover synthetic PCM, pre-roll, noise, pauses, caps, handshakes, terminal states, mic release, window revocation, and no-retry rules; [App checks](../tests/Skydive.Windows.Tests/AssistantChecks.cs) test HUD, two-turn cascades, draft/image isolation, failures, stop, and stale callbacks using doubles and self-hosted windows. They do not replace live integration with Azure deployments, real microphones, and input executors.

### 7.3 Rules for Tracking Ongoing Upstream Changes

Use the last **fully reviewed commit SHA** as the cursor rather than wall-clock windows ("last 10 minutes"). Pin source and target `main` SHAs each cycle, check ancestry, per-commit patches, call sites, and tests, then collapse merges/reverts/superseded advice by net range diff. Keep shipped Windows implementations strictly separate from planned modules.

| Verdict | Criteria | Example from `836b813` |
|---|---|---|
| Must migrate | Prevents data loss, wrong-window actions, uninterruptible loops, or protocol breaks; document as a release prerequisite if component is not yet built | Decouple user text items from image eviction ring; verify authorized window pre-click and detect unexpected app switches post-click |
| Recommend | Measurable cross-platform UX or performance win with no Windows equivalent yet | Collapse composer when starting voice from editing; share live mic state between tray and panel |
| Defer | Valuable but dependencies are not ready; record exact re-evaluation trigger | High-order orb shaders wait until core interaction, frame budgets, and low-power dormancy stabilize |
| No migration needed | Apple-specific internals, reverted changes, or already equivalently covered with zero missing tests | Do not port `LSUIElement` or macOS Dock activation directly; keep the product requirement to reopen the window |

Report evidence, blast radius, minimal change, and acceptance criteria per item, listing still-active action items separately. Never advance the cursor on network/permission errors, rewritten history, missing commits, or incomplete reviews. **Completing a review does not mean code has been ported**; review jobs never mutate branches, push commits, or publish releases automatically.

## Windows & Service API References

- [Calling WinRT from WPF][winrt] · [.NET Support Policy][dotnet] · [MSIX & Package Identity][identity] · [Desktop Limits of Windows.Media.Ocr][ocr]
- [Windows.Graphics.Capture & Frame Lifecycle][wgc] · [Creating Capture Items from HWND][hwnd] · [SetWindowDisplayAffinity Boundaries][affinity]
- [UIA Threading Model][mta] · [UIA Physical Coordinates][dpi] · [Window Rects & Invisible Borders][rect] · [UIA Control Patterns][patterns]
- [Foreground Window Restrictions][foreground] · [Hotkey Conflicts][hotkey] · [SendInput & UIPI][sendinput] · [Full Virtual Desktop Coordinates][mouse] · [Clipboard Sequence Number][clipboard] · [WASAPI Capture][wasapi]
- [Azure OpenAI Responses][responses] · [Voice Live Baseline Version][vlold] · [Voice Live Versioned Endpoint][vlnew] · [Legacy Realtime GA WebSocket][ga]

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
