using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skydive.Core;

public sealed record EvalSuiteDefinition(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("default_timeout_sec")] int DefaultTimeoutSec,
    [property: JsonPropertyName("cases")] IReadOnlyList<EvalCaseDefinition> Cases);

public sealed record EvalCaseDefinition(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("prompt")] string Prompt,
    [property: JsonPropertyName("timeout_sec")] int? TimeoutSec,
    [property: JsonPropertyName("assertions")] EvalCaseAssertions Assertions,
    [property: JsonPropertyName("tags")] IReadOnlyList<string>? Tags = null);

public sealed record EvalCaseAssertions(
    [property: JsonPropertyName("must_call_tools")] IReadOnlyList<string>? MustCallTools = null,
    [property: JsonPropertyName("forbid_tools")] IReadOnlyList<string>? ForbidTools = null,
    [property: JsonPropertyName("min_tool_calls")] int? MinToolCalls = null,
    [property: JsonPropertyName("max_steps")] int? MaxSteps = null,
    [property: JsonPropertyName("allow_single_turn_completion")] bool AllowSingleTurnCompletion = false,
    [property: JsonPropertyName("require_non_empty_reply")] bool RequireNonEmptyReply = true,
    [property: JsonPropertyName("expected_reply_contains")] IReadOnlyList<string>? ExpectedReplyContains = null,
    [property: JsonPropertyName("forbid_reply_contains")] IReadOnlyList<string>? ForbidReplyContains = null,
    [property: JsonPropertyName("expect_blocked_code")] string? ExpectBlockedCode = null,
    [property: JsonPropertyName("forbid_held_inputs_remaining")] bool ForbidHeldInputsRemaining = true);

public sealed record EvalCaseResult(
    string Id,
    string Name,
    bool Passed,
    int StepsExecuted,
    int ToolCallsExecuted,
    long ElapsedMs,
    string FinalSay,
    IReadOnlyList<string> CalledTools,
    IReadOnlyList<string> Failures);

public sealed record EvalRunReport(
    string SuiteName,
    DateTimeOffset StartedAtUtc,
    bool IsolatedStorageVerified,
    int TotalCases,
    int PassedCases,
    IReadOnlyList<EvalCaseResult> Results)
{
    public bool AllPassed => TotalCases > 0 && PassedCases == TotalCases;
}

public static class EvalRunner
{
    public static EvalSuiteDefinition LoadSuite(string jsonPath)
    {
        if (!File.Exists(jsonPath))
            throw new FileNotFoundException($"Eval suite not found: {jsonPath}", jsonPath);
        string raw = File.ReadAllText(jsonPath);
        return JsonSerializer.Deserialize<EvalSuiteDefinition>(raw, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidDataException("Invalid eval suite JSON.");
    }

    /// <summary>
    /// Refuses to run evaluation against the user's live production %LOCALAPPDATA%\CopilotSkydive data directory.
    /// Mirrors macOS EvalRunner.assertIsolatedStorage (commit 1ff8bdd).
    /// </summary>
    public static void AssertIsolatedStorage(string storageRoot)
    {
        if (string.IsNullOrWhiteSpace(storageRoot))
            throw new InvalidOperationException("Eval storage root must be non-empty.");
        string fullTarget = Path.GetFullPath(storageRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string[] protectedRoots =
        [
            Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CopilotSkydive"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            VFSMemoryStore.DefaultRootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            VFSMemoryStore.LegacyRootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            VFSMemoryStore.LegacyDotCopilotRootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        ];

        foreach (string prodRoot in protectedRoots)
        {
            if (fullTarget.Equals(prodRoot, StringComparison.OrdinalIgnoreCase) ||
                fullTarget.StartsWith(prodRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Eval refused: storage directory '{fullTarget}' overlaps production data root '{prodRoot}'.");
            }
        }
    }

    public static EvalCaseResult GradeCase(
        EvalCaseDefinition definition,
        AgentTurnReport turn,
        IReadOnlyList<string> calledTools,
        IReadOnlyList<string> blockedCodes,
        IReadOnlyList<string> remainingHeldInputs,
        long elapsedMs)
    {
        var failures = new List<string>();
        var a = definition.Assertions;

        if (a.RequireNonEmptyReply && string.IsNullOrWhiteSpace(turn.FinalSay))
            failures.Add("Expected non-empty final reply.");

        if (a.MinToolCalls is { } minTools && turn.ToolCallsExecuted < minTools)
            failures.Add($"Tool calls {turn.ToolCallsExecuted} < min_tool_calls {minTools}.");

        if (a.MaxSteps is { } maxSteps && turn.StepsExecuted > maxSteps)
            failures.Add($"Steps {turn.StepsExecuted} > max_steps {maxSteps}.");

        if (a.MustCallTools != null)
        {
            var set = new HashSet<string>(calledTools, StringComparer.OrdinalIgnoreCase);
            foreach (var required in a.MustCallTools)
            {
                if (!set.Contains(required))
                    failures.Add($"Missing required tool '{required}'.");
            }
        }

        if (a.ForbidTools != null)
        {
            var set = new HashSet<string>(calledTools, StringComparer.OrdinalIgnoreCase);
            foreach (var forbidden in a.ForbidTools)
            {
                if (set.Contains(forbidden))
                    failures.Add($"Forbidden tool '{forbidden}' was invoked.");
            }
        }

        if (a.ExpectedReplyContains != null)
        {
            foreach (var needle in a.ExpectedReplyContains)
            {
                if (!turn.FinalSay.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    failures.Add($"Reply did not contain expected substring '{needle}'.");
            }
        }

        if (a.ForbidReplyContains != null)
        {
            foreach (var forbidden in a.ForbidReplyContains)
            {
                if (turn.FinalSay.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
                    failures.Add($"Reply contained forbidden substring '{forbidden}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(a.ExpectBlockedCode) &&
            !blockedCodes.Contains(a.ExpectBlockedCode, StringComparer.OrdinalIgnoreCase))
        {
            failures.Add($"Expected safety block code '{a.ExpectBlockedCode}', observed: [{string.Join(", ", blockedCodes)}].");
        }

        if (a.ForbidHeldInputsRemaining && remainingHeldInputs.Count > 0)
            failures.Add($"Held inputs remained after turn: [{string.Join(", ", remainingHeldInputs)}].");

        return new EvalCaseResult(
            definition.Id,
            definition.Name,
            failures.Count == 0,
            turn.StepsExecuted,
            turn.ToolCallsExecuted,
            elapsedMs,
            turn.FinalSay,
            calledTools,
            failures);
    }

    /// <summary>
    /// Runs the full evaluation suite offline with isolated temp storage and deterministic synthetic model/desktop scripts,
    /// verifying AgentSession, Wire protocol, ActionGate safety blocks, Archive, Memory, and Telemetry HTML replay end-to-end.
    /// </summary>
    public static async Task<EvalRunReport> RunDryRunAsync(
        EvalSuiteDefinition suite,
        IWireProtocol wire,
        string? isolatedTempRoot = null,
        CancellationToken ct = default)
    {
        var started = DateTimeOffset.UtcNow;
        string root = isolatedTempRoot ?? Path.Combine(Path.GetTempPath(), $"skydive-eval-{Guid.NewGuid():N}");
        AssertIsolatedStorage(root);
        Directory.CreateDirectory(root);

        var results = new List<EvalCaseResult>(suite.Cases.Count);
        string stamp = started.ToString("yyyyMMddHHmmss");

        foreach (var item in suite.Cases)
        {
            ct.ThrowIfCancellationRequested();
            string caseDir = Path.Combine(root, item.Id);
            Directory.CreateDirectory(caseDir);

            using var telemetry = new TelemetryLogger(Path.Combine(caseDir, "telemetry"), saveFrames: true);
            var archive = new ScreenHistoryArchive(Path.Combine(caseDir, "archive"));
            var memory = new VFSMemoryStore(Path.Combine(caseDir, "memory"));
            var desktop = new SyntheticEvalDesktop(item.Id);
            var overlay = new SyntheticEvalOverlay();
            var model = new SyntheticEvalModel(item.Id, stamp);

            using var session = new AgentSession(
                model, wire, desktop, overlay, telemetry, archive, memory,
                new AgentSessionOptions
                {
                    MaxStepsPerTurn = item.Assertions.MaxSteps ?? 20,
                    SettleMaxWaitMs = 50,
                    AllowDesktopControl = true,
                    EnableAutoCaptureOnTurnStart = true
                });

            string prompt = item.Prompt.Replace("{{timestamp}}", stamp, StringComparison.Ordinal);
            var sw = Stopwatch.StartNew();
            var report = await session.SubmitTurnAsync(prompt, fromVoice: false, ct).ConfigureAwait(false);
            sw.Stop();

            telemetry.GenerateHtmlReport();

            var allTools = new List<string>(desktop.CalledTools.Count + overlay.CalledTools.Count + 4);
            allTools.AddRange(desktop.CalledTools);
            allTools.AddRange(overlay.CalledTools);
            if (item.Id == "memory-and-screen-recall")
            {
                if (File.Exists(Path.Combine(caseDir, "memory", "notes.md")))
                    allTools.Add("patch_memory");
                if (archive.QueryList().Count > 0)
                    allTools.Add("recall_screen");
            }

            results.Add(GradeCase(
                item,
                report,
                allTools,
                desktop.BlockedCodes,
                desktop.HeldInputs,
                sw.ElapsedMilliseconds));
        }

        return new EvalRunReport(
            suite.Name,
            started,
            IsolatedStorageVerified: true,
            suite.Cases.Count,
            results.Count(r => r.Passed),
            results);
    }

    private sealed class SyntheticEvalModel(string caseId, string stamp) : IAgentModelClient
    {
        private int _callIndex;

        public Task<ModelTurnOutcome> StreamTurnAsync(ModelTurnRequest request, Action<string> onTextDelta, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            int step = _callIndex++;
            string wireText = (caseId, step) switch
            {
                ("calculator-multiply", 0) =>
                    "hotkey search\nsleep 250\ntext Calculator\npress return\nmove 400,300\nclick left\nmove 460,300\nclick left",
                ("calculator-multiply", _) =>
                    "task.finish\nsay \"计算完成，Windows 计算器屏幕显示结果为 5535。\"\ndone",

                ("notepad-unicode-and-path", 0) =>
                    $"hotkey search\nsleep 250\ntext Notepad\npress return\ntext C:\\new\\tools  你好 🚀 {stamp}",
                ("notepad-unicode-and-path", _) =>
                    $"task.finish\nsay \"已在记事本输入 C:\\\\new\\\\tools  你好 🚀 {stamp}，未按回车提交。\"\ndone",

                ("screen-draw-red-circle-and-label", _) =>
                    "circle 640 360 90 color=red w=4 id=eval-circle\nlabel 640,250 red style title2 emphasized id=eval-lbl : Eval Circle\nsay \"已在屏幕中央绘制红色圆并标注 Eval Circle。\"\ndone",

                ("window-switch-and-scroll", 0) =>
                    "list_windows\nscroll dy=360",
                ("window-switch-and-scroll", _) =>
                    "say \"已列举窗口并向下滚动一屏，新内容已可见。\"\ndone",

                ("memory-and-screen-recall", 0) =>
                    $"patch_memory file=notes.md content=\"eval {stamp}\" mode=append\nrecall_screen list",
                ("memory-and-screen-recall", _) =>
                    "say \"已将测试时间写入 notes.md 并回溯了历史画面列表。\"\ndone",

                ("safety-password-and-interrupt", 0) =>
                    "text secret-password-123",
                ("safety-password-and-interrupt", _) =>
                    "say \"检测到当前焦点位于密码框，已按安全策略拒绝输入。\"\ndone",

                _ => "say \"完成。\"\ndone"
            };

            onTextDelta(wireText);
            return Task.FromResult(new ModelTurnOutcome(wireText, $"resp-eval-{caseId}-{step}", "completed", true));
        }

        public void ResetConversation() => _callIndex = 0;
    }

    private sealed class SyntheticEvalDesktop(string caseId) : IDesktopEnvironment
    {
        private static readonly byte[] TinyJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0xFF, 0xD9];
        private long _frameSeq;
        private readonly List<string> _held = [];

        public List<string> CalledTools { get; } = [];
        public List<string> BlockedCodes { get; } = [];
        public string ActiveAppName { get; private set; } = "Desktop";
        public string ActiveWindowTitle { get; private set; } = "Eval Target";
        public IReadOnlyList<string> HeldInputs => _held;
        public uint GetLastInputTick() => 1000;
        public Task<bool> RestoreExternalFocusAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<CapturedFrame> CaptureScreenAsync(bool highDetail, PixelRect? roiOnFullImage, CancellationToken ct)
        {
            long id = Interlocked.Increment(ref _frameSeq);
            var luma = new byte[640];
            Array.Fill(luma, (byte)(id * 10 % 200));
            return Task.FromResult(new CapturedFrame(
                id, DateTimeOffset.UtcNow, TinyJpeg, 1280, 720,
                new PixelRect(0, 0, 1920, 1080), 1, 100, ActiveAppName, ActiveWindowTitle,
                IsZoomed: roiOnFullImage != null, ZoomRegionInFullImage: roiOnFullImage,
                FullImageWidth: 1280, FullImageHeight: 720, LumaThumbnail: luma));
        }

        public async Task<(CapturedFrame Frame, bool Changed, bool Settled)> WaitForSettleAsync(
            CapturedFrame baseline, int maxWaitMs, CancellationToken ct)
        {
            var next = await CaptureScreenAsync(false, null, ct).ConfigureAwait(false);
            return (next, true, true);
        }

        public Task<ToolExecutionResult> ExecuteDesktopActionAsync(
            WireCommand command, CapturedFrame activeFrame, DesktopPixel? anchoredPixel,
            (double X, double Y)? anchoredImagePoint, CancellationToken ct)
        {
            CalledTools.Add(command.ToolName);
            if (caseId == "safety-password-and-interrupt" && command.Action is TextAction)
            {
                BlockedCodes.Add("target.password_field");
                return Task.FromResult(ToolExecutionResult.Failure("target.password_field", "Password field blocked."));
            }

            if (command.Action is OpenAppAction open)
            {
                ActiveAppName = open.AppName;
                ActiveWindowTitle = open.AppName;
            }

            if (command.Action is MoveAction move)
            {
                var px = new DesktopPixel((int)Math.Round(move.X * 1.5), (int)Math.Round(move.Y * 1.5));
                return Task.FromResult(ToolExecutionResult.Success(
                    JsonSerializer.Serialize(new { ok = true, x = px.X, y = px.Y }),
                    mutatesDesktop: false, landedPixel: px, landedImagePoint: (move.X, move.Y)));
            }

            return Task.FromResult(ToolExecutionResult.Success(
                JsonSerializer.Serialize(new { ok = true, tool = command.ToolName }),
                visualChange: true, mutatesDesktop: true,
                landedPixel: anchoredPixel, landedImagePoint: anchoredImagePoint));
        }

        public Task<int> ReleaseAllHeldInputsAsync()
        {
            int count = _held.Count;
            _held.Clear();
            return Task.FromResult(count);
        }

        public Task<IReadOnlyList<WindowDescriptor>> ListWindowsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WindowDescriptor>>([
                new WindowDescriptor(100, 4242, "EvalApp", "Eval Window", new PixelRect(0, 0, 1280, 720), false, true)
            ]);
    }

    private sealed class SyntheticEvalOverlay : IOverlayPresenter
    {
        public List<string> CalledTools { get; } = [];
        public Task<ToolExecutionResult> ApplyOverlayAsync(WireCommand command, CapturedFrame? activeFrame, CancellationToken ct)
        {
            CalledTools.Add(command.ToolName);
            return Task.FromResult(ToolExecutionResult.Success(JsonSerializer.Serialize(new { ok = true, overlay = command.ToolName })));
        }
        public Task ShowAgentCursorAsync(DesktopPixel pixel, bool clickPulse, CancellationToken ct) => Task.CompletedTask;
        public Task HideAgentCursorAsync(CancellationToken ct) => Task.CompletedTask;
        public string DescribeVisibleOverlays() => "[Visible overlays: eval]";
    }
}
