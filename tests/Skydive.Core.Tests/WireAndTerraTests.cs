using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Skydive.Core;

namespace Skydive.Core.Tests;

public static class WireAndTerraTests
{
    private static readonly AzureConnection FakeConnection = new(_ => ValueTask.FromResult("offline-entra-token"));
    private static readonly byte[] FakeJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0xFF, 0xD9];
    private static readonly JsonSerializerOptions UnsafeJson = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    public static async Task RunAsync(Action<bool, string> check)
    {
        TestWireVerbs(check);
        TestWireStreaming(check);
        TestDocumentText(check);
        TestV154DslCanvasColorAndEosGuard(check);
        TestWirePolicyAndFormatting(check);
        TestCoordinateResolver(check);
        TestConversationWindow(check);
        await TestTerraResponsesClientAsync(check);
    }

    private static void TestDocumentText(Action<bool, string> check)
    {
        static (List<WireCommand> Commands, bool Previewed) Parse(string wire, int chunk = 1, bool resilient = true)
        {
            var parser = new SkydiveWireStreamParser(resilient);
            var items = new List<WireCommand>();
            bool previewed = false;
            for (int i = 0; i < wire.Length; i += chunk)
            {
                items.AddRange(parser.Feed(wire.Substring(i, Math.Min(chunk, wire.Length - i))));
                previewed |= parser.GetCurrentPartialPreview().Kind != PartialLinePreviewKind.None;
            }
            items.AddRange(parser.Finish());
            return (items, previewed);
        }

        const string path = @"C:\new\notes\tab\中文 🚀  ";
        var pending = new SkydiveWireStreamParser(resilient: true);
        var first = pending.Feed("text " + path + "\r");
        var second = pending.Feed("\npress enter\n");
        check(first.Count == 0 && second is [{ Action: TextAction { Literal: path } }, { Action: PressKeysAction }] &&
              pending.Finish().Count == 0 && !VoiceCommitRisk.RequiresBarrier(second[0].Action),
            "Streamed single-line input waits for a boundary and preserves Windows paths, emoji and trailing spaces");

        const string body = "\n# A  \n\n\tEND_TEXT\n  END_TEXT\n*** Begin Patch\n```wire\npress enter\nink text1 100,100:literal\n" + path + "\n";
        string block = "text <<END_TEXT\r\n" + body.Replace("\n", "\r\n") + "\r\nEND_TEXT \t\r\nhotkey ctrl+s";
        foreach (int size in new[] { 1, 3, 19, block.Length })
        {
            var (commands, leaked) = Parse(block, size);
            check(!leaked && commands is [{ LineIndex: 0, Action: TextAction { Literal: body } },
                    { LineIndex: 1, Action: HotkeyAction { Chord: "ctrl+s" } }] &&
                  VoiceCommitRisk.RequiresBarrier(commands[0].Action) && !commands[0].RawLine.Contains("Begin Patch"),
                $"Text block treats commands, fences and whitespace as data without preview (SSE chunk {size})");
        }

        string exact = new string('x', 4093) + "\n🚀";
        var eof = Parse($"text <<END_TEXT\n{exact}\nEND_TEXT", 7, resilient: false);
        check(eof.Commands is [{ Action: TextAction t }] && t.Literal == exact,
            "An EOF terminator commits exactly 4096 UTF-16 units without splitting a surrogate");

        string json = JsonSerializer.Serialize(new { command = "text", text = body });
        var structured = new SkydiveWireStreamParser(resilient: true);
        var immediate = structured.Feed(json + "\n");
        check(immediate is [{ Action: TextAction { Literal: body } }] &&
              structured.Feed("press enter\n") is [{ Action: PressKeysAction }] &&
              SkydiveWireProtocol.ParseAppActionJson(json).Action is TextAction { Literal: body },
            "A complete one-line JSON text payload needs no lookahead and decodes JSON escapes only once");

        string[] invalid =
        [
            "text\nA private paragraph.", "text # Notes\n\n- press enter", "text # Notes\n1. click",
            "text Draft\nSecond line", "text Draft\n\nThis is body.", "text Notes\nSection:",
            "text x\nA paragraph.\nAnother sentence.", "text x\n    indented code.",
            "text # Notes\n```csharp\nclick\n```", "text # Notes\nFinished. press enter",
            "text # Schema\n{\"type\":\"object\"}", "text # Draft\n{\"command\":\"clear\",\"id\":\"all\"}",
            "text x\n- a bullet", "text x\n*** invalid",
            "text<<END_TEXT\npress enter", "text <<EOF\npress enter\nEOF", "text <<END_TEXT title",
            "text <<END_TEXT\nEND_TEXT", "text <<END_TEXT\n  \n\t\nEND_TEXT",
            "text <<END_TEXT\nDraft\n    END_TEXT", "text <<END_TEXT\nx\0y\nEND_TEXT",
            "text # Draft\ntext <<END_TEXT\nprivate body", "text Draft\ntext <<END_TEXT\nEND_TEXT",
            "text Draft\ntext <<END_TEXT\n" + new string('x', 4097) + "\nEND_TEXT",
            "text <<END_TEXT\n" + exact + "x\nEND_TEXT", "text " + new string('x', 4097),
            "{\"command\":\"text\",\"text\":\"broken\nline\"}", "{\"kind\":\"text", "{\"command\":\"text\"}",
            "{\"command\":\"text\",\"text\":\"\"}", "{\"command\":\"text\",\"text\":1}",
            "{\"command\":\"text\",\"text\":\"a\",\"text\":\"b\"}", "{\"command\":\"text\",\"text\":\"\\uD800\"}"
        ];
        foreach (string invalidWire in invalid)
        {
            var (commands, leaked) = Parse(invalidWire + "\nhotkey ctrl+s\npress return\nink text1 100,100:late\nsay \"late\"\ndone\n", 3);
            check(!leaked && commands is [{ Action: InvalidCommandAction error }] &&
                  error.UsageHint.Contains("<<END_TEXT", StringComparison.Ordinal),
                $"Malformed or spilled document produces one error and locks the rest of the reply: {invalidWire[..Math.Min(28, invalidWire.Length)].Replace('\n', ' ')}");
        }

        var valid = Parse("text title\nChecking the window.\npress enter\ntext Guide\n- press enter\ntext # Topic\nhotkey ctrl+s\n");
        check(valid.Commands.Select(c => c.ToolName).SequenceEqual(["text", "prose", "press", "text", "press", "text", "hotkey"]) &&
              valid.Commands.Select(c => c.LineIndex).SequenceEqual(Enumerable.Range(0, 7)),
            "One short status, recovered command bullets and explicit heading-only saves retain FIFO order");

        foreach (string attempted in new[] { "Ready. text", "- Ready. text " + new string('x', 4096) + " ", "Checking. text\tbroken",
            "Canvas ready. text\tbroken", "clear id bad! text\tbroken", "Ready. canvas board：clear id ring。text\tbroken" })
        {
            var commands = Parse(attempted + "\nhotkey ctrl+s\ndone\n", 17).Commands;
            check(commands is [{ Action: InvalidCommandAction { RejectsText: true } }],
                $"Malformed inline text locks narration, input and trailing saves even when decorated: {attempted[..Math.Min(32, attempted.Length)]}");
        }
        foreach (string opener in new[] { "Ready: text <<END_TEXT", "Ready; text\t<<EOF", "输入 text<<END_TEXT", "Here is text <<END_TEXT", "Ready: text", "`text unclosed" })
        {
            var commands = Parse(opener + "\nprivate body\nEND_TEXT\nhotkey ctrl+s\n", 1).Commands;
            check(commands is [{ Action: InvalidCommandAction { RejectsText: true } }],
                $"A misplaced block header cannot expose its body or save: {opener}");
        }
        check(Parse("Checking: text field is empty.\nThe context << marker is ordinary prose.\n").Commands
            is [{ Action: ProseNarrationAction }, { Action: ProseNarrationAction }],
            "Block detection does not claim prose mentioning a text field or the end of a longer word");
        var decorated = Parse("- Ready. text " + path + "\npress enter\n", 5);
        check(decorated.Commands is [{ Action: ProseNarrationAction }, { Action: TextAction { Literal: path } }, { Action: PressKeysAction }],
            "Decorated inline text validates the exact suffix including significant trailing spaces");
        var adjacent = Parse("text Title\ntext <<END_TEXT\nParagraph\nEND_TEXT\nhotkey ctrl+s", 1);
        check(adjacent.Commands is [{ Action: TextAction { Literal: "Title" } }, { Action: TextAction { Literal: "Paragraph" } }, { Action: HotkeyAction }],
            "An adjacent text block releases a held title only after the complete body is valid");
    }

    private static void TestWireVerbs(Action<bool, string> check)
    {
        static void Reject(string line, Action<bool, string> check, string label)
        {
            bool rejected = false;
            try
            {
                SkydiveWireProtocol.ParseLine(line);
            }
            catch (AssistantException)
            {
                rejected = true;
            }
            check(rejected && !SkydiveWireProtocol.TryParseLine(line, out _, out var err) && !string.IsNullOrEmpty(err),
                $"wire reject: {label}");
        }

        // 1. move: comma, space, speed, relative, normalized
        var mvComma = (MoveAction)SkydiveWireProtocol.ParseLine("move 120,340 2.5").Action;
        check(mvComma is { X: 120, Y: 340, RelativeX: false, RelativeY: false, Normalized: false, Speed: 2.5 },
            "wire move comma + speed");

        var mvSpace = (MoveAction)SkydiveWireProtocol.ParseLine("move 10 20 1").Action;
        check(mvSpace is { X: 10, Y: 20, RelativeX: false, RelativeY: false, Normalized: false, Speed: 1 },
            "wire move space + min speed 1");

        var mvNorm = (MoveAction)SkydiveWireProtocol.ParseLine("move 0.5,0.25").Action;
        check(mvNorm is { X: 0.5, Y: 0.25, RelativeX: false, RelativeY: false, Normalized: true, Speed: null },
            "wire move normalized 0..1");

        var mvRel = (MoveAction)SkydiveWireProtocol.ParseLine("move +15 -8").Action;
        check(mvRel is { X: 15, Y: -8, RelativeX: true, RelativeY: true, Normalized: false },
            "wire move signed relative +dx -dy");

        var mvMixed = (MoveAction)SkydiveWireProtocol.ParseLine("move +0.5,100").Action;
        check(mvMixed is { X: 0.5, Y: 100, RelativeX: true, RelativeY: false, Normalized: false },
            "wire move mixed relative axis is not normalized");

        var mvOrigin = (MoveAction)SkydiveWireProtocol.ParseLine("move 1,1").Action;
        check(!mvOrigin.Normalized, "wire move 1,1 stays pixel coordinate");

        foreach (string badMove in new[]
        {
            "move", "move 100", "move 100,200 0", "move 100,200 0.99", "move 100 200 -2",
            "move 100,200 NaN", "move 100 200 Infinity", "move 1,2 3 4", "move ,3", "move 1,,2", "move 1,2,3"
        })
            Reject(badMove, check, badMove);

        check(SkydiveWireProtocol.ParseLine("confirm 750 16,20").Action is ConfirmAction(750, 16, 20) &&
              SkydiveWireProtocol.ParseLine("confirm.cancel").Action is CancelReviewAction &&
              SkydiveWireProtocol.ParseLine("confirm cancel").Action is CancelReviewAction &&
              SkydiveWireProtocol.ParseAppActionJson("""{"command":"confirm","ms":1500,"point":{"x":20,"y":30}}""").Action
                  is ConfirmAction(1500, 20, 30),
            "Wire confirmation is a bounded absolute-point pause with cancel-only aliases");
        foreach (string invalidReview in new[] { "confirm", "confirm 0 10,20", "confirm 60001 1,2", "confirm NaN 1,2",
                     "confirm 20 +1,3", "confirm 20 1,-3", "confirm 20 1,NaN", "confirm 100 1,2 hard", "confirm approve", "confirm.cancel now" })
            Reject(invalidReview, check, invalidReview);
        check(!SkydiveEnvConfig.ResolveEnterpriseGuardrail(_ => null) &&
              !SkydiveEnvConfig.ResolveEnterpriseGuardrail(_ => "maybe") &&
              SkydiveEnvConfig.ResolveEnterpriseGuardrail(key => key == "SKYDIVE_ENTERPRISE_GUARDRAIL" ? "true" : null),
            "Enterprise guardrail requires affirmative opt-in");

        // 2. click: anchor-only left|right|middle, no dedup
        check(((ClickAction)SkydiveWireProtocol.ParseLine("click").Action).Button == "left", "wire click default left");
        check(((ClickAction)SkydiveWireProtocol.ParseLine("click left").Action).Button == "left", "wire click left");
        check(((ClickAction)SkydiveWireProtocol.ParseLine("click right").Action).Button == "right", "wire click right");
        check(((ClickAction)SkydiveWireProtocol.ParseLine("click middle").Action).Button == "middle", "wire click middle");

        var clickParser = SkydiveWireProtocol.Default.CreateStreamParser();
        var doubleClicks = clickParser.Feed("move 10,20\nclick\nclick\n");
        check(doubleClicks.Count == 3 &&
              doubleClicks[1].Action is ClickAction { Button: "left" } &&
              doubleClicks[2].Action is ClickAction { Button: "left" } &&
              doubleClicks[1].LineIndex != doubleClicks[2].LineIndex,
            "wire consecutive clicks are never deduplicated");

        foreach (string badClick in new[]
        {
            "click 100 200", "click 100,200", "click double", "click button=left",
            "click mod=shift", "click triple", "click left right", "double_click 10 20", "hover 10 20"
        })
            Reject(badClick, check, badClick);

        // 3. hold & release
        var holdShift = (HoldAction)SkydiveWireProtocol.ParseLine("hold shift").Action;
        var holdCtrl = (HoldAction)SkydiveWireProtocol.ParseLine("hold control").Action;
        var holdLeftLegacy = (HoldAction)SkydiveWireProtocol.ParseLine("hold left 100 200").Action;
        check(holdShift is { Target: "shift", X: null, Y: null } &&
              holdCtrl.Target == "ctrl" &&
              holdLeftLegacy is { Target: "left", X: 100, Y: 200 },
            "wire hold targets and optional legacy coords");
        Reject("hold", check, "hold empty target");
        Reject("hold button=left", check, "hold key=val rejected");

        check(SkydiveWireProtocol.ParseLine("release").Action is ReleaseAction, "wire release argument-free");
        Reject("release left", check, "release with arg rejected");
        Reject("release all", check, "release all rejected");

        // 4. text <literal> verbatim + 4096 boundary + deprecated rejection
        const string winPath = @"C:\new\tools\notes\tab\t  中文 🚀  ";
        var txt = (TextAction)SkydiveWireProtocol.ParseLine("text " + winPath).Action;
        check(txt.Literal == winPath, "wire text preserves backslashes, double/trailing spaces and emoji verbatim");

        string exact4096 = new string('a', 4094) + "🚀";
        check(((TextAction)SkydiveWireProtocol.ParseLine("text " + exact4096).Action).Literal.Length == 4096,
            "wire text accepts exact 4096 UTF-16 code units");

        foreach (string badText in new[]
        {
            "text", "text ", "text    ", "text " + exact4096 + "x",
            "text a\0b", "text a\tb", "text a\u2028b", "text \uD83D", "text \uDE80", "text \uD83Dx",
            "type hello", "type_text hello", "type_submit hello", "type_and_submit hello"
        })
            Reject(badText, check, badText.Length > 40 ? "text 4097 overflow" : badText);

        // 5. press & hotkey
        var pressDefault = (PressKeysAction)SkydiveWireProtocol.ParseLine("press return").Action;
        var pressRepeat = (PressKeysAction)SkydiveWireProtocol.ParseLine("press Tab 50").Action;
        check(pressDefault is { Key: "return", Repeat: 1 } && pressRepeat is { Key: "tab", Repeat: 50 },
            "wire press key and bounded repeat");
        foreach (string badPress in new[] { "press", "press tab 0", "press tab 51", "press tab -1", "press tab abc" })
            Reject(badPress, check, badPress);

        foreach (string chord in new[]
        {
            "ctrl+c", "alt+tab", "win+d", "ctrl++", "show_desktop", "task_view", "desktop_left", "desktop_right", "search"
        })
        {
            var hk = (HotkeyAction)SkydiveWireProtocol.ParseLine("hotkey " + chord).Action;
            check(hk.Chord == chord, $"wire hotkey {chord}");
        }
        Reject("hotkey", check, "hotkey empty");
        Reject("hotkey ctrl+c extra", check, "hotkey extra arg");

        // 6. scroll
        var scrFull = (ScrollAction)SkydiveWireProtocol.ParseLine("scroll dy=-3 dx=2 at=120,240").Action;
        var scrShort = (ScrollAction)SkydiveWireProtocol.ParseLine("scroll 5").Action;
        check(scrFull is { Dy: -3, Dx: 2, AtX: 120, AtY: 240 } && scrShort is { Dy: 5, Dx: 0, AtX: null },
            "wire scroll full and shorthand");
        foreach (string badScroll in new[] { "scroll", "scroll down", "scroll at=10,20" })
            Reject(badScroll, check, badScroll);

        // 7. open_app / open_url retired for orthogonal human-like DSL (Win+S search); list_windows, focus_window, task.*
        Reject("open_app \"Microsoft Edge\"", check, "open_app retired as deprecated verb");
        Reject("open_app Notepad", check, "open_app bare retired");
        Reject("open_url \"https://example.com/a?b=1\"", check, "open_url retired as deprecated verb");
        var retiredRes = SkydiveWireProtocol.Default.CreateResilientStreamParser();
        var retiredCmds = retiredRes.Feed("open_app \"Camera\"\n").Concat(retiredRes.Finish()).ToList();
        check(retiredCmds.Count == 1 && retiredCmds[0].Action is InvalidCommandAction invOpen &&
              invOpen.UsageHint.Contains("hotkey search", StringComparison.Ordinal),
            "resilient parser gives human Win+S search hint when deprecated open_app is emitted");

        check(((TaskActivateAction)SkydiveWireProtocol.ParseLine("task.activate task-1").Action).TaskId == "task-1" &&
              ((TaskDismissAction)SkydiveWireProtocol.ParseLine("task.dismiss task_2").Action).TaskId == "task_2" &&
              ((TaskFinishAction)SkydiveWireProtocol.ParseLine("task.finish").Action).TaskId is null &&
              ((TaskFinishAction)SkydiveWireProtocol.ParseLine("task.finish task-1").Action).TaskId == "task-1",
            "wire task.activate, task.dismiss, and task.finish parse cleanly");
        foreach (string badTask in new[] { "task.activate", "task.activate bad/id", "task.dismiss", "task.finish a b", "task.finish ../x" })
            Reject(badTask, check, badTask);

        // TaskQueueState state-machine regression (queued / active / finished / dismissed + barge-in preservation)
        var tq = new TaskQueueState();
        string t1 = tq.EnqueueAndActivate("打开计算器");
        string t2 = tq.EnqueueAndActivate("关弹窗");
        check(t1 == "task-1" && t2 == "task-2" && tq.ActiveTask?.Id == "task-2" &&
              tq.FormatSummaryLine().Contains("active=task-2") && tq.FormatSummaryLine().Contains("queued=[task-1"),
            "TaskQueueState demotes interrupted active task to queued and reports both in summary");
        check(tq.Finish() == "task-2" && tq.Activate("task-1") == "task-1" && tq.ActiveTask?.Id == "task-1",
            "TaskQueueState finishes active task and reactivates queued task-1");
        check(tq.Dismiss("task-1") == "task-1" && tq.ActiveTask is null && tq.FormatSummaryLine() == string.Empty,
            "TaskQueueState dismisses task-1 and clears active summary");

        check(SkydiveWireProtocol.ParseLine("list_windows").Action is ListWindowsAction, "wire list_windows");
        Reject("list_windows extra", check, "list_windows rejects args");

        var fw = (FocusWindowAction)SkydiveWireProtocol.ParseLine("focus_window \"Edge\" \"GitHub\" 2").Action;
        check(fw is { AppName: "Edge", TitleFilter: "GitHub", Index: 2 }, "wire focus_window positional");

        // 8. see_screen, zoom, recall_screen, wait
        check(!((SeeScreenAction)SkydiveWireProtocol.ParseLine("see_screen").Action).HighDetail &&
              ((SeeScreenAction)SkydiveWireProtocol.ParseLine("see_screen high").Action).HighDetail &&
              ((SeeScreenAction)SkydiveWireProtocol.ParseLine("see_screen detail").Action).HighDetail,
            "wire see_screen modes");

        var zm1 = (ZoomAction)SkydiveWireProtocol.ParseLine("zoom 10 20 300 400").Action;
        var zm2 = (ZoomAction)SkydiveWireProtocol.ParseLine("zoom 10,20,300,400").Action;
        check(zm1 == zm2 && zm1 is { X1: 10, Y1: 20, X2: 300, Y2: 400 }, "wire zoom space and comma forms");
        Reject("zoom 300 20 10 400", check, "zoom rejects inverted bounds");

        var rcList = (RecallScreenAction)SkydiveWireProtocol.ParseLine("recall_screen list Edge").Action;
        var rcFrames = (RecallScreenAction)SkydiveWireProtocol.ParseLine("recall_screen #2 #5 #11").Action;
        var rcLastM = (RecallScreenAction)SkydiveWireProtocol.ParseLine("recall_screen last 5m Code").Action;
        var rcLastS = (RecallScreenAction)SkydiveWireProtocol.ParseLine("recall_screen last 45s").Action;
        var rcRange = (RecallScreenAction)SkydiveWireProtocol.ParseLine("recall_screen 09:30:00-10:15:45 Terminal").Action;
        check(rcList is { Mode: "list", Filter: "Edge" } &&
              rcFrames.Mode == "frames" && rcFrames.FrameNumbers is [2, 5, 11] &&
              rcLastM is { Mode: "last", LastSeconds: 300, Filter: "Code" } &&
              rcLastS is { Mode: "last", LastSeconds: 45, Filter: null } &&
              rcRange is { Mode: "range", StartTime: "09:30:00", EndTime: "10:15:45", Filter: "Terminal" },
            "wire recall_screen all 4 modes");
        foreach (string badRecall in new[] { "recall_screen", "recall_screen #0", "recall_screen last 0s", "recall_screen 25:00:00-26:00:00" })
            Reject(badRecall, check, badRecall);

        check(((SleepAction)SkydiveWireProtocol.ParseLine("sleep 500").Action) is { Milliseconds: 500, Hard: false } &&
              ((SleepAction)SkydiveWireProtocol.ParseLine("sleep 2.5s").Action) is { Milliseconds: 2500, Hard: false } &&
              ((SleepAction)SkydiveWireProtocol.ParseLine("sleep 60000").Action) is { Milliseconds: 60000, Hard: false } &&
              ((SleepAction)SkydiveWireProtocol.ParseLine("sleep 1000 hard").Action) is { Milliseconds: 1000, Hard: true } &&
              ((SleepAction)SkydiveWireProtocol.ParseLine("sleep").Action) is { Milliseconds: 0, Hard: false },
            "wire sleep ms, seconds, bare, and hard mode (skydive_31)");
        foreach (string badSleep in new[] { "sleep 60001", "sleep 61s", "sleep -5", "sleep hard", "sleep 1000 foo", "wait 500" })
            Reject(badSleep, check, badSleep);

        // 9. clipboard & memory
        check(SkydiveWireProtocol.ParseLine("read_clipboard").Action is ReadClipboardAction, "wire read_clipboard");
        check(((WriteClipboardAction)SkydiveWireProtocol.ParseLine("write_clipboard \"line1\\nline2\"").Action).Text == "line1\nline2",
            "wire write_clipboard JSON string");
        check(((ReadMemoryAction)SkydiveWireProtocol.ParseLine("read_memory").Action).FileName is null &&
              ((ReadMemoryAction)SkydiveWireProtocol.ParseLine("read_memory prefs.md").Action).FileName == "prefs.md",
            "wire read_memory");
        var pm = (PatchMemoryAction)SkydiveWireProtocol.ParseLine("patch_memory file=prefs.md content=\"dark mode\\n\" mode=replace").Action;
        check(pm is { FileName: "prefs.md", Content: "dark mode\n", Mode: "replace" }, "wire patch_memory");
        Reject("read_memory ../secret.txt", check, "read_memory rejects path traversal");
        Reject("patch_memory file=a.md content=\"x\" mode=delete", check, "patch_memory rejects invalid mode");

        // 10. overlays & canvas
        var card = (ShowCardAction)SkydiveWireProtocol.ParseLine("show_card title=\"Summary\" body=\"Line 1\\nLine 2\" badge=\"OK\" id=c1").Action;
        check(card is { Title: "Summary", Body: "Line 1\nLine 2", Badge: "OK", Id: "c1" } &&
              SkydiveWireProtocol.ParseLine("clear_cards").Action is ClearCardsAction,
            "wire show_card and clear_cards");

        var hl = (HighlightAction)SkydiveWireProtocol.ParseLine("highlight 10 20 110 220 label=\"Submit Button\" color=#00ff00 id=h1").Action;
        check(hl is { X1: 10, Y1: 20, X2: 110, Y2: 220, Label: "Submit Button", Color: "#00ff00", Id: "h1" } &&
              SkydiveWireProtocol.ParseLine("clear_highlights").Action is ClearHighlightsAction,
            "wire highlight and clear_highlights");

        var lbl = (LabelAction)SkydiveWireProtocol.ParseLine("label 100,200 color #ff0000 style pill size 16 emphasized bg=dark id l1 canvas cv1 : Step 1: Click here").Action;
        check(lbl is { X: 100, Y: 200, Text: "Step 1: Click here", Color: "#ff0000", Style: "pill", Size: 16, Emphasized: true, Background: "dark", Id: "l1", CanvasId: "cv1" } &&
              SkydiveWireProtocol.ParseLine("clear_labels").Action is ClearLabelsAction,
            "wire label with bare/kv options and colon in text + clear_labels");

        var pen = (DrawShapeAction)SkydiveWireProtocol.ParseLine("pen3 color=#3366ff w=4 group=g1 id=s1 canvas=cv1 10,20 30,40 50,60").Action;
        var penBare = (DrawShapeAction)SkydiveWireProtocol.ParseLine("pen color red w 5 1,2 3,4").Action;
        var penMacStyle = (DrawShapeAction)SkydiveWireProtocol.ParseLine("pen hotpink 4 line smooth closed group=flower 640,360 660,330 680,360").Action;
        var penLineAttr = (DrawShapeAction)SkydiveWireProtocol.ParseLine("pen stroke_color=forestgreen line_width=5 line=5 fill_opacity=0.6 shape_id=stem canvas_id=c1 points=640,420;640,560").Action;
        var penLiveBug = (DrawShapeAction)SkydiveWireProtocol.ParseLine("pen color=forestgreen w=8 polyline 895,452 895,650").Action;
        var penInk = (DrawShapeAction)SkydiveWireProtocol.ParseLine("ink pen down pink 4 @500 100,200 120,210 140,200").Action;
        check(pen is { Kind: "pen3", Color: "#3366ff", StrokeWidth: 4, Group: "g1", Id: "s1", CanvasId: "cv1" } &&
              pen.Points.Count == 3 && penBare is { Kind: "pen", Color: "red", StrokeWidth: 5 } && penBare.Points.Count == 2 &&
              penMacStyle is { Kind: "pen", Color: "hotpink", StrokeWidth: 4, Group: "flower" } &&
              penMacStyle.Points.Count == 4 && penMacStyle.Points[0] == penMacStyle.Points[^1] &&
              penLineAttr is { Kind: "pen", Color: "forestgreen", StrokeWidth: 5, Id: "stem", CanvasId: "c1" } &&
              penLineAttr.Points.Count == 2 &&
              penLiveBug is { Kind: "pen", Color: "forestgreen", StrokeWidth: 8, Speed: null } && penLiveBug.Points.Count == 2 &&
              penInk is { Kind: "pen", Color: "pink", StrokeWidth: 4, Speed: 500 } && penInk.Points.Count == 3,
            "wire pen/pen3 kv, bare color/width, live 'pen ... polyline' tolerance, ink @SPEED prefix, and macOS attribute aliases");
        Reject("pen red @0 10,20 30,40", check, "pen rejects @0 speed");
        Reject("pen red @10001 10,20 30,40", check, "pen rejects @10001 speed");

        // Compact prefixes, sleep, inspect, annotations.clear, resilient stream parser & Tier-2 Turn Header (macOS 3430ada/58397de)
        var compactMove = (MoveAction)SkydiveWireProtocol.ParseLine("move640,420 500").Action;
        var compactScroll = (ScrollAction)SkydiveWireProtocol.ParseLine("scroll400,-50").Action;
        var compactSleep = (SleepAction)SkydiveWireProtocol.ParseLine("sleep250").Action;
        var compactHardSleep = (SleepAction)SkydiveWireProtocol.ParseLine("sleep1000 hard").Action;
        var inspectCmd = SkydiveWireProtocol.ParseLine("inspect");
        var clearAnno = (ClearOverlayAction)SkydiveWireProtocol.ParseLine("annotations.clear").Action;
        check(compactMove is { X: 640, Y: 420, Speed: 500 } &&
              compactScroll is { Dy: 400, Dx: -50 } &&
              compactSleep is { Milliseconds: 250, Hard: false } &&
              compactHardSleep is { Milliseconds: 1000, Hard: true } &&
              inspectCmd.Action is InspectAction &&
              clearAnno.Scope == "all",
            "compact prefixes (move640,420 / scroll400,-50 / sleep250 / sleep1000 hard), inspect, and annotations.clear");

        var resilient = SkydiveWireProtocol.Default.CreateResilientStreamParser();
        var rCmds = new List<WireCommand>();
        rCmds.AddRange(resilient.Feed("```wire\n- `move 100,200`\n2. click\nbogus_verb foo\npen color=forestgreen w=8 polyline 895,452 895,650\n```"));
        rCmds.AddRange(resilient.Finish());
        check(rCmds.Count == 4 &&
              rCmds[0].Action is MoveAction { X: 100, Y: 200 } &&
              rCmds[1].Action is ClickAction { Button: "left" } &&
              rCmds[2].Action is InvalidCommandAction inv && inv.UsageHint.StartsWith("Use ", StringComparison.Ordinal) &&
              rCmds[3].Action is DrawShapeAction { Kind: "pen", Color: "forestgreen" },
            "resilient stream parser strips fences/backticks/bullets and converts bad lines into self-correctable InvalidCommandAction");

        string header = SkydiveWireProtocol.Default.BuildTurnHeader(
            DateTimeOffset.UtcNow, 12.345, 1.85, 1280, 853, ["shift"], "App: Notepad | Focused: Edit");
        check(header.Contains("Picture: 1280x853 px") &&
              header.Contains("Round-trip time: 1.850s") &&
              header.Contains("Held inputs: shift") &&
              header.Contains("Focused UI:") && header.Contains("App: Notepad"),
            "Tier-2 BuildTurnHeader formats picture, RTT, held inputs, and focused UI summary");

        var erPts = (EraserAction)SkydiveWireProtocol.ParseLine("eraser w=24 10,20 30,40").Action;
        var erGrp = (EraserAction)SkydiveWireProtocol.ParseLine("eraser g1").Action;
        check(erPts is { Width: 24, TargetIdOrGroup: null } && erPts.Points.Count == 2 &&
              erGrp is { TargetIdOrGroup: "g1" } && erGrp.Points.Count == 0,
            "wire eraser path and target id/group");

        var rect = (DrawShapeAction)SkydiveWireProtocol.ParseLine("rect 10,20,100,200 color=#fff fill=#222 w=2 group=g1").Action;
        var box = (DrawShapeAction)SkydiveWireProtocol.ParseLine("box 1 2 30 40").Action;
        var fill = (DrawShapeAction)SkydiveWireProtocol.ParseLine("fill 5,6,50,60 color=blue").Action;
        var circ = (DrawShapeAction)SkydiveWireProtocol.ParseLine("circle 100 120 45 fill=yellow").Action;
        var arc = (DrawShapeAction)SkydiveWireProtocol.ParseLine("arc 100 120 45 0 180 color=green").Action;
        var arrow = (DrawShapeAction)SkydiveWireProtocol.ParseLine("arrow 10 20 80 90 color=orange w=3").Action;
        var poly = (DrawShapeAction)SkydiveWireProtocol.ParseLine("polyline 0,0 10,20 30,10 color=cyan").Action;
        check(rect is { Kind: "rect", Color: "#fff", Fill: "#222", StrokeWidth: 2, Group: "g1" } &&
              box.Kind == "box" && fill is { Kind: "fill", Fill: "blue" } &&
              circ is { Kind: "circle", Radius: 45, Fill: "yellow" } &&
              arc is { Kind: "arc", Radius: 45, StartAngle: 0, EndAngle: 180 } &&
              arrow is { Kind: "arrow", Color: "orange" } && arrow.Points.Count == 2 &&
              poly is { Kind: "polyline" } && poly.Points.Count == 3,
            "wire rect, box, fill, circle, arc, arrow, polyline");

        var platter = (PlatterAction)SkydiveWireProtocol.ParseLine("platter 10 20 300 200 tint=#00000080 r=20 id=p1 canvas=cv1").Action;
        check(platter is { X1: 10, Y1: 20, X2: 300, Y2: 200, Tint: "#00000080", CornerRadius: 20, Id: "p1", CanvasId: "cv1" },
            "wire platter");

        var cvOpen = SkydiveWireProtocol.ParseLine("canvas open cv1 \"Scratchpad\" 50 60 800 600");
        var cvClose = SkydiveWireProtocol.ParseLine("canvas close cv1");
        var cvList = SkydiveWireProtocol.ParseLine("canvas.list");
        check(cvOpen.ToolName == "canvas" && cvOpen.Action is CanvasAction { Operation: "open", Id: "cv1", Title: "Scratchpad", X: 50, Y: 60, Width: 800, Height: 600 } &&
              cvClose.ToolName == "canvas" && cvClose.Action is CanvasAction { Operation: "close", Id: "cv1" } &&
              cvList.ToolName == "canvas_list" && cvList.Action is CanvasAction { Operation: "list" },
            "wire canvas open, close, canvas.list");

        check(SkydiveWireProtocol.ParseLine("move_shapes 10 -20 g1").Action is MoveShapesAction { Dx: 10, Dy: -20, Group: "g1" } &&
              SkydiveWireProtocol.ParseLine("scale_shapes 1.5 100 200 g1").Action is ScaleShapesAction { Factor: 1.5, Dx: 100, Dy: 200, Group: "g1" } &&
              SkydiveWireProtocol.ParseLine("copy_shapes g1").Action is CopyShapesAction { Group: "g1" } &&
              SkydiveWireProtocol.ParseLine("paste_shapes 50 60").Action is PasteShapesAction { X: 50, Y: 60 } &&
              SkydiveWireProtocol.ParseLine("undo_shape").Action is UndoShapeAction &&
              SkydiveWireProtocol.ParseLine("clear").Action is ClearOverlayAction { Scope: "all" } &&
              SkydiveWireProtocol.ParseLine("clear shapes").Action is ClearOverlayAction { Scope: "shapes" } &&
              SkydiveWireProtocol.ParseLine("clear_annotations").Action is ClearOverlayAction { Scope: "annotations" } &&
              SkydiveWireProtocol.ParseLine("clear_shapes").Action is ClearOverlayAction { Scope: "shapes" } &&
              SkydiveWireProtocol.ParseLine("style_answer color=#fff size=20 scale=1.2 bold").Action is StyleAnswerAction { Color: "#fff", Size: 20, Scale: 1.2, Bold: true, Reset: false },
            "wire shape transforms, clear scopes, and style_answer");

        // 11. say & done & unknown/markdown rejection
        var say = (SayAction)SkydiveWireProtocol.ParseLine("say \"He said \\\"Hi\\\"\\n第二行\" at=200,300 color=#fff size=18 bold bg=glass").Action;
        check(say is { Text: "He said \"Hi\"\n第二行", AtX: 200, AtY: 300, Color: "#fff", Size: 18, Bold: true, Background: "glass" },
            "wire say JSON escapes and options");
        check(SkydiveWireProtocol.ParseLine("done").Action is DoneAction, "wire done");

        foreach (string badOther in new[] { "say \"\"", "say \"ok\" bg=neon", "done extra", "```wire", "unknown_verb 123" })
            Reject(badOther, check, badOther);
    }

    private static void TestWireStreaming(Action<bool, string> check)
    {
        // Split across surrogate pair, split \r\n, escaped JSON quote, and trailing line without newline
        var parser = SkydiveWireProtocol.Default.CreateStreamParser();
        var collected = new List<WireCommand>();

        string[] chunks =
        [
            "move 10", ",20\r",
            "\nclick\r\ntext hi \uD83D", "\uDE80  \n",
            "say \"Quote: \\\"ok\\\"\\n", "next\"\r",
            "\ndone"
        ];
        foreach (string chunk in chunks)
            collected.AddRange(parser.Feed(chunk));

        check(collected.Count == 4, "wire stream emits complete lines before Finish()");
        collected.AddRange(parser.Finish());
        check(collected.Count == 5 &&
              collected[0].Action is MoveAction { X: 10, Y: 20 } &&
              collected[1].Action is ClickAction { Button: "left" } &&
              collected[2].Action is TextAction { Literal: "hi 🚀  " } &&
              collected[3].Action is SayAction { Text: "Quote: \"ok\"\nnext" } &&
              collected[4].Action is DoneAction,
            "wire stream handles split surrogate pairs, split CRLF, split JSON escapes, and Finish() without newline");

        // Reject commands emitted after done
        var afterDone = SkydiveWireProtocol.Default.CreateStreamParser();
        bool rejectedAfterDone = false;
        try
        {
            afterDone.Feed("say \"bye\"\ndone\nmove 10,20\n");
        }
        catch (AssistantException)
        {
            rejectedAfterDone = true;
        }
        check(rejectedAfterDone, "wire stream rejects commands after done");
    }

    private static void TestV154DslCanvasColorAndEosGuard(Action<bool, string> check)
    {
        // 1. Natural color aliases (keeping exact 148 CSS table + calibrated theme swatches) & explicit Unknown color diagnostics.
        string[] naturalNames =
        [
            "peach", "apricot", "cream", "mint", "lilac", "charcoal", "burgundy", "mustard",
            "ochre", "sage", "rust", "terracotta", "blush", "sky", "slate", "sand"
        ];
        bool allNaturalOk = SkydiveNamedColors.CssNamedColorNames.Count == 148 &&
                            naturalNames.All(n => SkydiveNamedColors.Resolve(n) is not null && SkydiveNamedColors.AcceptedNames.Contains(n)) &&
                            SkydiveNamedColors.Resolve("peach") is { Canonical: "peachpuff", Red: 255, Green: 218, Blue: 185 } &&
                            SkydiveNamedColors.Resolve("sky") is { Canonical: "sky", Red: 0x38, Green: 0xBD, Blue: 0xF8 };

        bool unknownRect = !SkydiveWireProtocol.TryParseLine("rect 10,10,80,80 color=unicorn", out _, out string? rectErr) &&
                           rectErr?.Contains("Unknown color 'unicorn'", StringComparison.Ordinal) == true;
        bool unknownBarePoly = !SkydiveWireProtocol.TryParseLine("polyline 10,10 20,20 10,30 unicorn", out _, out string? polyErr) &&
                               polyErr?.Contains("Unknown color 'unicorn'", StringComparison.Ordinal) == true;
        bool unknownLabel = !SkydiveWireProtocol.TryParseLine("label 10,10 unicorn : Hi", out _, out string? lblErr) &&
                            lblErr?.Contains("Unknown color 'unicorn'", StringComparison.Ordinal) == true;
        bool unknownPlatter = !SkydiveWireProtocol.TryParseLine("platter 10,10,100,100 tint=unicorn", out _, out string? platErr) &&
                              platErr?.Contains("Unknown color 'unicorn'", StringComparison.Ordinal) == true;
        static bool TryParseAppJson(string json, out WireCommand? cmd, out string? err)
        {
            try { cmd = SkydiveWireProtocol.ParseAppActionJson(json); err = null; return true; }
            catch (AssistantException ex) { cmd = null; err = ex.Message; return false; }
        }
        bool unknownJsonCircle = !TryParseAppJson("""{"command":"circle","cx":50,"cy":50,"r":20,"fill":"unicorn"}""", out _, out string? circErr) &&
                                 circErr?.Contains("Unknown color 'unicorn'", StringComparison.Ordinal) == true;
        check(allNaturalOk && unknownRect && unknownBarePoly && unknownLabel && unknownPlatter && unknownJsonCircle,
            "v1.54 #149: 16 natural color aliases resolve with 148 CSS intact and invalid shape/label/platter/JSON colors report Unknown color");

        // 2. Filled polylines with exact Shoelace non-zero polygon area (text + JSON).
        var validFilledPoly = SkydiveWireProtocol.ParseLine("polyline 10,10 100,10 55,90 fill=peach").Action as DrawShapeAction;
        var validJsonPoly = SkydiveWireProtocol.ParseAppActionJson(
            """{"command":"polyline","points":[{"x":10,"y":10},{"x":100,"y":10},{"x":55,"y":90}],"fillColor":"apricot","canvas":"notes"}""").Action as DrawShapeAction;
        bool rejectedTwoPointFill = !SkydiveWireProtocol.TryParseLine("polyline 10,10 20,20 fill=peach", out _, out _);
        bool rejectedCollinearFill = !SkydiveWireProtocol.TryParseLine("polyline 10,10 20,10 30,10 fill=peach", out _, out _);
        bool rejectedRetraceFill = !SkydiveWireProtocol.TryParseLine("polyline 10,10 20,10 20,20 20,10 fill=peach", out _, out _);
        bool rejectedJsonRetrace = !TryParseAppJson(
            """{"command":"polyline","points":[{"x":10,"y":10},{"x":20,"y":10},{"x":20,"y":20},{"x":20,"y":10}],"fill":"peach"}""", out _, out _);
        bool openCollinearAllowed = SkydiveWireProtocol.TryParseLine("polyline 10,10 20,10 30,10 color=peach", out _, out _);
        check(validFilledPoly is { Kind: "polyline", Fill: "peach", Color: null } &&
              validJsonPoly is { Kind: "polyline", Fill: "apricot", CanvasId: "notes" } &&
              rejectedTwoPointFill && rejectedCollinearFill && rejectedRetraceFill && rejectedJsonRetrace && openCollinearAllowed,
            "v1.54 #149: filled polyline enforces exact Shoelace non-zero area across text DSL and JSON while keeping open polylines valid");

        // 3. Canvas 2-arg/4-arg open/move/resize, malformed coordinate rejection, and strict JSON canvas IDs.
        var openOrigin = SkydiveWireProtocol.ParseLine("canvas open notes 120,240").Action as CanvasAction;
        var move4 = SkydiveWireProtocol.ParseLine("canvas move id notes 100,120,500,420").Action as CanvasAction;
        var resize4 = SkydiveWireProtocol.ParseLine("canvas resize id notes 50,60,450,360").Action as CanvasAction;
        var jsonCanvasMove = SkydiveWireProtocol.ParseAppActionJson("""{"command":"canvas","operation":"move","canvas":"feedback","x":200,"y":150}""").Action as CanvasAction;
        bool rejectBadCoords = !SkydiveWireProtocol.TryParseLine("canvas open notes 10,abc", out _, out _) &&
                               !SkydiveWireProtocol.TryParseLine("canvas move notes +10,20", out _, out _) &&
                               !SkydiveWireProtocol.TryParseLine("canvas move notes 10,20,30", out _, out _);
        bool rejectBadJsonIds = !TryParseAppJson("""{"command":"canvas","operation":"move","id":null,"x":10,"y":20}""", out _, out _) &&
                                !TryParseAppJson("""{"command":"canvas","operation":"move","canvas":"  ","x":10,"y":20}""", out _, out _) &&
                                !TryParseAppJson("""{"command":"canvas","operation":"move","id":123,"x":10,"y":20}""", out _, out _) &&
                                !TryParseAppJson("""{"command":"canvas","operation":"move","id":"a","canvas_id":"b","x":10,"y":20}""", out _, out _);
        check(openOrigin is { Operation: "open", Id: "notes", X: 120, Y: 240, Width: null, Height: null } &&
              move4 is { Operation: "move", Id: "notes", X: 100, Y: 120, Width: 400, Height: 300 } &&
              resize4 is { Operation: "resize", Id: "notes", X: 50, Y: 60, Width: 400, Height: 300 } &&
              jsonCanvasMove is { Operation: "move", Id: "feedback", X: 200, Y: 150, ExplicitId: true } &&
              rejectBadCoords && rejectBadJsonIds,
            "v1.54 #149: canvas open/move/resize support 2-arg and 4-arg geometry and reject malformed coords or null/blank/conflicting JSON IDs");

        // 4. Stray post-command EOS gibberish guard (preserving CJK, punctuated status, capitalized completions, and PR #140 spill lock).
        var p = new SkydiveWireStreamParser(resilient: true);
        var items = new List<WireCommand>();
        items.AddRange(p.Feed("sleep 800\n"));
        items.AddRange(p.Feed("waswo he"));
        bool previewHeldAfterSleep = p.GetCurrentPartialPreview().Kind == PartialLinePreviewKind.None;
        items.AddRange(p.Feed("\nHTTP 404.\nnot sent.\nmove 100,200\nclick\n"));
        items.AddRange(p.Feed("THOOK misava\n<|endoftext|>\nReady\nAll set\nOpened Teams\n好的，继续下一步。\n"));
        items.AddRange(p.Finish());
        var proseLines = items.Where(i => i.Action is ProseNarrationAction).Select(i => ((ProseNarrationAction)i.Action).Text).ToArray();
        bool eosFilteringOk = previewHeldAfterSleep &&
                              proseLines.SequenceEqual(["HTTP 404.", "not sent.", "Ready", "All set", "Opened Teams", "好的，继续下一步。"]) &&
                              p.SuppressedPostCommandCount == 3 &&
                              p.SuppressedPostCommandEvents.All(e => e.CharCount > 0 && !string.IsNullOrEmpty(e.Reason));

        // Verify PR #140 multiline spill-lock STILL runs before EOS gibberish suppression AND rejects placeholder CSV coords!
        var spill = new SkydiveWireStreamParser(resilient: true);
        var spillItems = new List<WireCommand>();
        spillItems.AddRange(spill.Feed("text Line one\nwaswo he\npress ctrl+s\n"));
        spillItems.AddRange(spill.Finish());
        bool pr140PriorityOk = spillItems.Any(i => i.Action is InvalidCommandAction) &&
                               !spillItems.Any(i => i.Action is PressKeysAction);

        var placeholderSpill = new SkydiveWireStreamParser(resilient: true);
        var phItems = new List<WireCommand>();
        phItems.AddRange(placeholderSpill.Feed("text # Heading\ncanvas open notes X1,Y1,X2,Y2\npress ctrl+s\n"));
        phItems.AddRange(placeholderSpill.Finish());
        bool placeholderBlockedSave = phItems.Any(i => i.Action is InvalidCommandAction) &&
                                      !phItems.Any(i => i.Action is PressKeysAction) &&
                                      !phItems.Any(i => i.Action is CanvasAction);
        bool zeroAlphaRgbaNotVisible = !SkydiveWireProtocol.IsVisibleFillToken("#FF000000") &&
                                       !SkydiveWireProtocol.IsVisibleFillToken("rgba(255,0,0,0)") &&
                                       SkydiveWireProtocol.IsVisibleFillToken("rgba(255,0,0,0.5)");

        check(eosFilteringOk && pr140PriorityOk && placeholderBlockedSave && zeroAlphaRgbaNotVisible,
            $"v1.54 #149: EOS guard suppresses stray post-command/sleep gibberish while preserving status, Ready, CJK, PR #140 spill lock (including placeholder CSV), and zero-alpha fill parity (prose={string.Join('|', proseLines)}, suppressed={p.SuppressedPostCommandCount})");
    }

    private static void TestWirePolicyAndFormatting(Action<bool, string> check)
    {
        var wire = SkydiveWireProtocol.Default;

        string[] overlayTools =
        [
            "show_card", "clear_cards", "highlight", "clear_highlights", "label", "clear_labels",
            "draw_shape", "eraser", "platter", "canvas", "canvas_list", "move_shapes", "scale_shapes",
            "copy_shapes", "paste_shapes", "undo_shape", "clear", "clear_annotations", "clear_shapes", "style_answer"
        ];
        string[] desktopTools =
        [
            "move", "click", "hold", "release", "text", "press", "hotkey", "scroll",
            "list_windows", "focus_window", "see_screen", "zoom",
            "recall_screen", "sleep", "read_clipboard", "write_clipboard", "read_memory", "patch_memory"
        ];

        check(overlayTools.All(t => wire.IsOverlayTool(t) && !wire.RequiresPostActionObservation(t)),
            "all 20 overlay tools are overlay and never require observation");
        check(!wire.IsOverlayTool("say") && !wire.RequiresPostActionObservation("say") &&
              !wire.IsOverlayTool("done") && !wire.RequiresPostActionObservation("done"),
            "say and done are non-overlay and do not require observation");
        check(desktopTools.All(t => !wire.IsOverlayTool(t) && wire.RequiresPostActionObservation(t)),
            "all 20 desktop/read/capture/memory/clipboard/app tools require post-action observation");

        var pureOverlayBatch = new[]
        {
            SkydiveWireProtocol.ParseLine("show_card title=\"A\" body=\"B\""),
            SkydiveWireProtocol.ParseLine("highlight 10 10 50 50"),
            SkydiveWireProtocol.ParseLine("say \"Done\"")
        };
        var mixedDesktopBatch = new[]
        {
            SkydiveWireProtocol.ParseLine("move 50,50"),
            SkydiveWireProtocol.ParseLine("click"),
            SkydiveWireProtocol.ParseLine("say \"Clicked\"")
        };
        check(wire.IsTerminalDoneAllowedInBatch(pureOverlayBatch, anyFailed: false, batchTruncated: false),
            "terminal done allowed for pure overlay + say batch");
        check(!wire.IsTerminalDoneAllowedInBatch(pureOverlayBatch, anyFailed: true, batchTruncated: false),
            "terminal done blocked when anyFailed is true");
        check(!wire.IsTerminalDoneAllowedInBatch(pureOverlayBatch, anyFailed: false, batchTruncated: true),
            "terminal done blocked when batchTruncated is true");
        check(!wire.IsTerminalDoneAllowedInBatch(mixedDesktopBatch, anyFailed: false, batchTruncated: false),
            "terminal done blocked when desktop command executed in batch");

        string prompt = wire.BuildSystemPrompt(["move", "click", "hotkey", "show_card"], 1280, 720, "1 card active");
        check(!prompt.Contains("1280x720") && prompt.Contains("ctrl+c") && prompt.Contains("show_card") &&
              !prompt.Contains("patch_memory") && !prompt.Contains("1 card active"),
            "BuildSystemPrompt lists enabled tools and Windows hotkeys while keeping Tier-1 free of dynamic dimensions and overlays");

        string wireRes = wire.FormatWireResults(
            [
                new WireLineResult("move 10,20", "move", true, """{"ok":true}"""),
                new WireLineResult("hold shift", "hold", true, """{"ok":true}""")
            ],
            hasScreenshot: true,
            screenshotCaption: "Notepad (1280x720)",
            screenshotCount: 1,
            recalledOnly: false,
            heldInputs: ["shift", "left"]);
        check(wireRes.StartsWith("[WIRE_RESULTS]", StringComparison.Ordinal) &&
              wireRes.Contains("OK move 10,20 => {\"ok\":true}") &&
              wireRes.Contains("[Held inputs active: shift, left — call release when done]") &&
              wireRes.Contains("Notepad (1280x720)"),
            "FormatWireResults includes [WIRE_RESULTS], statuses, held inputs reminder, and caption");
    }

    private static void TestCoordinateResolver(Action<bool, string> check)
    {
        var resolver = CoordinateResolver.Default;
        var fullFrame = new CapturedFrame(
            FrameId: 1,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Jpeg: FakeJpeg,
            ImageWidth: 960,
            ImageHeight: 720,
            DesktopBounds: new PixelRect(-1920, -240, 1920, 1080),
            MonitorHandle: 1,
            WindowHandle: 2,
            ActiveApp: "TestApp",
            ActiveWindowTitle: "Main");

        // Negative origin + independent X/Y scaling (X: 2x, Y: 1.5x)
        check(resolver.TryResolvePoint(0, 0, fullFrame, out var origin) &&
              origin.DesktopPixel == new DesktopPixel(-1920, -240),
            "CoordinateResolver negative monitor origin");

        check(resolver.TryResolvePoint(480, 360, fullFrame, out var center) &&
              center.DesktopPixel == new DesktopPixel(-960, 300),
            "CoordinateResolver independent X/Y axis scaling");

        // Out-of-bounds and non-finite strictly rejected (never clamped)
        foreach (var (x, y, label) in new[]
        {
            (-0.01, 10.0, "negative X"),
            (10.0, -0.01, "negative Y"),
            (960.0, 0.0, "exclusive right edge"),
            (0.0, 720.0, "exclusive bottom edge"),
            (double.NaN, 10.0, "NaN"),
            (10.0, double.PositiveInfinity, "Infinity")
        })
        {
            check(!resolver.TryResolvePoint(x, y, fullFrame, out _), $"CoordinateResolver rejects {label}");
        }

        // Normalized & relative move + missing anchor rejection
        var normPt = resolver.ResolveMove(new MoveAction(0.5, 0.5, false, false, true), fullFrame);
        check(normPt.ImageX == 480 && normPt.ImageY == 360 && normPt.DesktopPixel == new DesktopPixel(-960, 300),
            "CoordinateResolver normalized move");

        var relPt = resolver.ResolveMove(new MoveAction(20, -10, true, true, false), fullFrame, (480, 360));
        check(relPt.ImageX == 500 && relPt.ImageY == 350 && relPt.DesktopPixel == new DesktopPixel(-920, 285),
            "CoordinateResolver relative move with same-frame anchor");

        bool missingAnchorRejected = false;
        try { resolver.ResolveMove(new MoveAction(10, 10, true, true, false), fullFrame, null); }
        catch (AssistantException) { missingAnchorRejected = true; }
        check(missingAnchorRejected, "CoordinateResolver rejects relative move without anchor");

        bool relOobRejected = false;
        try { resolver.ResolveMove(new MoveAction(-20, 0, true, false, false), fullFrame, (10, 10)); }
        catch (AssistantException) { relOobRejected = true; }
        check(relOobRejected, "CoordinateResolver rejects out-of-bounds relative move");

        // Zoomed frame mapping + consecutive zoom non-compounding
        // Full image is 960x720 -> Desktop (-1920, -240, 1920, 1080)
        // Zoom 1: (240, 180) to (720, 540) => width 480, height 360 centered on (480, 360)
        var roi1 = resolver.ResolveZoomRoi(new ZoomAction(240, 180, 720, 540), fullFrame);
        check(roi1 == new PixelRect(240, 180, 480, 360), "ResolveZoomRoi first zoom maps to full image coords");

        var zoomedFrame1 = fullFrame with
        {
            FrameId = 2,
            ImageWidth = 800,
            ImageHeight = 600,
            IsZoomed = true,
            ZoomRegionInFullImage = roi1,
            FullImageWidth = 960,
            FullImageHeight = 720
        };

        // Center of zoomedFrame1 (400, 300) must resolve to full (480, 360) -> desktop (-960, 300)
        var zoomCenter1 = resolver.ResolvePoint(400, 300, zoomedFrame1);
        check(zoomCenter1.FullImageX == 480 && zoomCenter1.FullImageY == 360 &&
              zoomCenter1.DesktopPixel == new DesktopPixel(-960, 300),
            "CoordinateResolver maps zoomed image coords through ROI to physical desktop pixel");

        // Second consecutive zoom on zoomedFrame1: inner 50% (200, 150) to (600, 450)
        // Must resolve back to FULL unzoomed 960x720 frame coords: (360, 270, 240, 180)
        var roi2 = resolver.ResolveZoomRoi(new ZoomAction(200, 150, 600, 450), zoomedFrame1);
        check(roi2 == new PixelRect(360, 270, 240, 180),
            "ResolveZoomRoi second consecutive zoom maps directly to full unzoomed frame (no crop compounding)");

        var zoomedFrame2 = fullFrame with
        {
            FrameId = 3,
            ImageWidth = 800,
            ImageHeight = 600,
            IsZoomed = true,
            ZoomRegionInFullImage = roi2,
            FullImageWidth = 960,
            FullImageHeight = 720
        };
        var zoomCenter2 = resolver.ResolvePoint(400, 300, zoomedFrame2);
        check(zoomCenter2.FullImageX == 480 && zoomCenter2.FullImageY == 360 &&
              zoomCenter2.DesktopPixel == new DesktopPixel(-960, 300),
            "CoordinateResolver second zoom center maps to identical physical desktop pixel");
    }

    private static void TestConversationWindow(Action<bool, string> check)
    {
        var window = new TerraConversationWindow(highWatermark: 40, targetAfterPrune: 15);

        // Add 39 user+assistant turns (39 images): no pruning yet
        for (int i = 1; i <= 39; i++)
        {
            bool pruned = window.AppendUserTurn(
                i % 3 == 0 ? $"[WIRE_RESULTS]\nOK step-{i}" : $"User question #{i}",
                [new FrameAttachment(FakeJpeg, 640, 360, $"Caption #{i}")],
                isContinuation: i % 3 == 0);
            check(!pruned || i == 40, $"no prune before watermark at image {i}");
            window.CommitAssistantTurn($"Assistant reply #{i}", $"resp_{i}");
        }
        check(window.ImageCount == 39 && window.PreviousResponseId == "resp_39" && !window.ChainInvalidated,
            "window holds 39 images and active chain before high watermark");

        // 40th image triggers watermark prune 40 -> 15 and invalidates chain
        bool tripped = window.AppendUserTurn("User question #40", [new FrameAttachment(FakeJpeg, 640, 360, "Caption #40")]);
        check(tripped && window.ImageCount == 15 && window.PreviousResponseId is null && window.ChainInvalidated,
            "watermark prune 40->15 immediately invalidates active previous_response_id chain");
        window.CommitAssistantTurn("Assistant reply #40", null);

        var msgs = window.GetMessages();
        var userMsgs = msgs.Where(m => m.Role == "user").ToList();
        var assistantMsgs = msgs.Where(m => m.Role == "assistant").ToList();
        bool allTextsPreserved =
            userMsgs.Count == 40 &&
            assistantMsgs.Count == 40 &&
            userMsgs.Where((m, idx) => (idx + 1) % 3 != 0)
                    .All(m => m.TextParts[0].StartsWith("User question #", StringComparison.Ordinal)) &&
            userMsgs.Where((m, idx) => (idx + 1) % 3 == 0)
                    .All(m => m.TextParts[0].StartsWith("[WIRE_RESULTS]", StringComparison.Ordinal)) &&
            userMsgs.Take(25).All(m => m.ImageCount == 0 && m.TextParts.Contains(TerraConversationWindow.PrunedImagePlaceholder)) &&
            userMsgs.Skip(25).All(m => m.ImageCount == 1);

        check(tripped && window.ImageCount == 15 && window.PreviousResponseId is null && allTextsPreserved,
            "watermark prune 40->15 replaces only oldest 25 images with placeholder and preserves ALL text (zero text amnesia)");

        // Emergency prune 15 -> 12 invalidates active chain
        window.CommitAssistantTurn("Ready", "resp_active");
        int emergencyRemoved = window.EmergencyPrune(12);
        check(emergencyRemoved == 3 && window.ImageCount == 12 &&
              window.PreviousResponseId is null && window.ChainInvalidated,
            "EmergencyPrune(12) trims to 12 images and invalidates chain while preserving all text");

        // RollbackIncompleteTurn restores pre-turn items, images, and PreviousResponseId
        var rollbackWin = new TerraConversationWindow(highWatermark: 3, targetAfterPrune: 1);
        rollbackWin.AppendUserTurn("Q1", [new FrameAttachment(FakeJpeg, 100, 100, "C1")]);
        rollbackWin.CommitAssistantTurn("A1", "r1");
        rollbackWin.AppendUserTurn("Q2", [new FrameAttachment(FakeJpeg, 100, 100, "C2")]);
        rollbackWin.CommitAssistantTurn("A2", "r2");
        // Pending turn 3 trips watermark (3 -> 1), then gets cancelled and rolled back
        bool prunedOnPending = rollbackWin.AppendUserTurn("Q3 cancelled", [new FrameAttachment(FakeJpeg, 100, 100, "C3")]);
        check(prunedOnPending && rollbackWin.ImageCount == 1 && rollbackWin.HasPendingTurn,
            "pending turn triggers watermark before rollback");
        bool rolledBack = rollbackWin.RollbackIncompleteTurn();
        check(rolledBack && !rollbackWin.HasPendingTurn && rollbackWin.ItemCount == 4 &&
              rollbackWin.ImageCount == 2 && rollbackWin.PreviousResponseId == "r2" && !rollbackWin.ChainInvalidated,
            "RollbackIncompleteTurn fully restores pre-turn state including pruned images and chain id");
    }

    private static async Task TestTerraResponsesClientAsync(Action<bool, string> check)
    {
        // 1. Streaming SSE + chaining + multi-image captions + reasoning effort
        var chainedHandler = new FakeHandler((attempt, _) => attempt switch
        {
            1 => SseResponse(
                """{"type":"response.created","response":{"id":"resp_1"}}""",
                Delta("move 100,200\n"),
                Delta("say \"你好\"\n"),
                Delta("done"),
                JsonSerializer.Serialize(new { type = "response.output_text.done", text = "move 100,200\nsay \"你好\"\ndone" }, UnsafeJson),
                """{"type":"response.completed","response":{"id":"resp_1","status":"completed"}}"""),
            _ => SseResponse(
                """{"type":"response.created","response":{"id":"resp_2"}}""",
                Delta("say \"next\"\ndone"),
                """{"type":"response.completed","response":{"id":"resp_2","status":"completed"}}""")
        });

        using (var client = new TerraResponsesClient(FakeConnection, chainedHandler, new TerraClientOptions(EnableChaining: true)))
        {
            var deltas = new List<string>();
            var req1 = new ModelTurnRequest(
                Instructions: "Wire prompt",
                UserText: "Inspect these two frames",
                Images:
                [
                    new FrameAttachment(FakeJpeg, 640, 360, "Frame #1: Desktop"),
                    new FrameAttachment(FakeJpeg, 640, 360, "Frame #2: Dialog")
                ],
                ReasoningEffort: "medium");

            var out1 = await client.StreamTurnAsync(req1, d => deltas.Add(d), default);
            check(out1 is { CompletedCleanly: true, Status: "completed", ResponseId: "resp_1", FullText: "move 100,200\nsay \"你好\"\ndone" } &&
                  deltas.SequenceEqual(["move 100,200\n", "say \"你好\"\n", "done"]),
                "TerraResponsesClient streams deltas and returns clean ModelTurnOutcome");

            using (var doc1 = JsonDocument.Parse(chainedHandler.Bodies[0]))
            {
                var root = doc1.RootElement;
                var parts = root.GetProperty("input")[0].GetProperty("content");
                check(chainedHandler.LastUri == "https://your-resource.openai.azure.com/openai/v1/responses" &&
                      chainedHandler.BearerValid &&
                      root.GetProperty("model").GetString() == "gpt-4.1" &&
                      root.GetProperty("store").GetBoolean() &&
                      root.GetProperty("reasoning").GetProperty("effort").GetString() == "medium" &&
                      !root.TryGetProperty("previous_response_id", out _) &&
                      parts.GetArrayLength() == 5 &&
                      parts[1].GetProperty("text").GetString() == "Frame #1: Desktop" &&
                      parts[2].GetProperty("type").GetString() == "input_image" &&
                      parts[3].GetProperty("text").GetString() == "Frame #2: Dialog" &&
                      parts[4].GetProperty("type").GetString() == "input_image",
                    "TerraResponsesClient sends Bearer auth, multi-image captions in order, and reasoning effort");
            }

            // Turn 2 uses delta chaining with previous_response_id
            var req2 = new ModelTurnRequest("Wire prompt", "[WIRE_RESULTS]\nOK move 100,200", [], IsContinuation: true);
            var out2 = await client.StreamTurnAsync(req2, _ => { }, default);
            using (var doc2 = JsonDocument.Parse(chainedHandler.Bodies[1]))
            {
                var root = doc2.RootElement;
                check(out2.CompletedCleanly && out2.ResponseId == "resp_2" &&
                      root.GetProperty("previous_response_id").GetString() == "resp_1" &&
                      root.GetProperty("input").GetArrayLength() == 1 &&
                      !chainedHandler.Bodies[1].Contains("Inspect these two frames", StringComparison.Ordinal),
                    "TerraResponsesClient delta chaining sends previous_response_id and only delta turn");
            }
        }

        // 1b. Multi-part / multi-item Responses stream: output_text.delta after prior part's output_text.done succeeds!
        var multiPartHandler = new FakeHandler((_, _) => SseResponse(
            """{"type":"response.created","response":{"id":"resp_mp"}}""",
            """{"type":"response.output_text.delta","item_id":"msg_1","output_index":0,"content_index":0,"delta":"hotkey search"}""",
            """{"type":"response.output_text.done","item_id":"msg_1","output_index":0,"content_index":0,"text":"hotkey search"}""",
            """{"type":"response.output_text.delta","item_id":"msg_2","output_index":1,"content_index":0,"delta":"wait 2s"}""",
            """{"type":"response.output_text.done","item_id":"msg_2","output_index":1,"content_index":0,"text":"wait 2s"}""",
            """{"type":"response.completed","response":{"id":"resp_mp","status":"completed"}}"""));

        using (var client = new TerraResponsesClient(FakeConnection, multiPartHandler))
        {
            var mpDeltas = new List<string>();
            var mpOut = await client.StreamTurnAsync(new ModelTurnRequest("inst", "Open camera", []), d => mpDeltas.Add(d), default);
            check(mpOut.CompletedCleanly && mpOut.FullText == "hotkey search\nwait 2s",
                "TerraResponsesClient supports multiple output_text parts without rejecting delta after prior done");
        }

        // 1c. PreWarmConnectionAsync is deduplicated and never throws on HTTP 405/network error
        var preWarmHandler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
        using (var client = new TerraResponsesClient(FakeConnection, preWarmHandler))
        {
            bool w1 = await client.PreWarmConnectionAsync();
            bool w2 = await client.PreWarmConnectionAsync();
            check(w1 && w2 && preWarmHandler.Count == 1,
                "TerraResponsesClient.PreWarmConnectionAsync warms once and deduplicates subsequent calls");
        }

        // 2. Stale previous_response_id HTTP 400 -> automatic 1-shot fallback to full window replay
        var staleHandler = new FakeHandler((attempt, _) => attempt switch
        {
            1 => SseResponse(
                """{"type":"response.created","response":{"id":"resp_old"}}""",
                Delta("say \"t1\"\ndone"),
                """{"type":"response.completed","response":{"id":"resp_old","status":"completed"}}"""),
            2 => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"Invalid previous_response_id: resp_old not found"}}""")
            },
            _ => SseResponse(
                """{"type":"response.created","response":{"id":"resp_fresh"}}""",
                Delta("say \"recovered\"\ndone"),
                """{"type":"response.completed","response":{"id":"resp_fresh","status":"completed"}}""")
        });

        using (var client = new TerraResponsesClient(FakeConnection, staleHandler, new TerraClientOptions(EnableChaining: true)))
        {
            await client.StreamTurnAsync(new ModelTurnRequest("inst", "Turn 1 question", []), _ => { }, default);
            var recovered = await client.StreamTurnAsync(new ModelTurnRequest("inst", "Turn 2 question", []), _ => { }, default);
            using var fallbackBody = JsonDocument.Parse(staleHandler.Bodies[2]);
            check(recovered is { CompletedCleanly: true, ResponseId: "resp_fresh" } &&
                  staleHandler.Count == 3 &&
                  !fallbackBody.RootElement.TryGetProperty("previous_response_id", out _) &&
                  fallbackBody.RootElement.GetProperty("input").GetArrayLength() == 3 &&
                  staleHandler.Bodies[2].Contains("Turn 1 question", StringComparison.Ordinal),
                "stale previous_response_id automatically falls back 1-shot to full window replay");
        }

        // 3. Image limit HTTP 400 -> automatic 1-shot EmergencyPrune(12) + replay
        var imgLimitHandler = new FakeHandler((attempt, _) =>
        {
            if (attempt == 15)
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Too many image inputs: maximum image limit exceeded"}}""")
                };
            }
            return SseResponse(
                $$$"""{"type":"response.created","response":{"id":"r_{{{attempt}}}"}}""",
                Delta($"say \"ok {attempt}\"\ndone"),
                $$$"""{"type":"response.completed","response":{"id":"r_{{{attempt}}}","status":"completed"}}""");
        });

        using (var client = new TerraResponsesClient(
            FakeConnection,
            imgLimitHandler,
            new TerraClientOptions(EnableChaining: false, ImageHighWatermark: 24, ImageTargetAfterPrune: 8)))
        {
            for (int i = 1; i <= 15; i++)
            {
                var r = await client.StreamTurnAsync(
                    new ModelTurnRequest("inst", $"Question {i}", [new FrameAttachment(FakeJpeg, 320, 180, $"F{i}")]),
                    _ => { },
                    default);
                check(r.CompletedCleanly, $"image-limit setup turn {i}");
            }
            check(imgLimitHandler.Count == 16 && client.Window.ImageCount == 12,
                "HTTP 400 image limit triggers EmergencyPrune(12) and succeeds on 1-shot replay");
        }

        // 4. Stateless mode (EnableChaining = false)
        var statelessHandler = new FakeHandler((attempt, _) => SseResponse(
            $$$"""{"type":"response.created","response":{"id":"s_{{{attempt}}}"}}""",
            Delta("say \"ok\"\ndone"),
            $$$"""{"type":"response.completed","response":{"id":"s_{{{attempt}}}","status":"completed"}}"""));

        using (var client = new TerraResponsesClient(FakeConnection, statelessHandler, new TerraClientOptions(EnableChaining: false)))
        {
            await client.StreamTurnAsync(new ModelTurnRequest("inst", "First Q", []), _ => { }, default);
            await client.StreamTurnAsync(new ModelTurnRequest("inst", "Second Q", []), _ => { }, default);
            using var doc = JsonDocument.Parse(statelessHandler.Bodies[1]);
            check(!doc.RootElement.GetProperty("store").GetBoolean() &&
                  !doc.RootElement.TryGetProperty("previous_response_id", out _) &&
                  doc.RootElement.GetProperty("input").GetArrayLength() == 3,
                "stateless mode sets store=false, omits previous_response_id, and replays window");
        }

        // 5. 1-shot retry BEFORE first SSE event succeeds
        var retryBeforeEvent = new FakeHandler((attempt, _) => attempt == 1
            ? throw new HttpRequestException(HttpRequestError.ConnectionError)
            : SseResponse(
                """{"type":"response.created","response":{"id":"r_retry"}}""",
                Delta("say \"after retry\"\ndone"),
                """{"type":"response.completed","response":{"id":"r_retry","status":"completed"}}"""));

        using (var client = new TerraResponsesClient(FakeConnection, retryBeforeEvent))
        {
            var res = await client.StreamTurnAsync(new ModelTurnRequest("inst", "Retry me", []), _ => { }, default);
            check(retryBeforeEvent.Count == 2 && res.CompletedCleanly && res.FullText == "say \"after retry\"\ndone",
                "1-shot retry before first SSE event on ConnectionError succeeds");
        }

        // 6. ZERO retry AFTER first SSE event when stream drops mid-flight
        var dropAfterFirstEvent = new FakeHandler((_, _) =>
        {
            string partial = "data: {\"type\":\"response.created\",\"response\":{\"id\":\"r_mid\"}}\r\n\r\n" +
                             "data: {\"type\":\"response.output_text.delta\",\"delta\":\"move 10,20\\n\"}\r\n\r\n";
            var content = new StreamContent(new FailingMidStream(Encoding.UTF8.GetBytes(partial)));
            content.Headers.ContentType = new("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });

        using (var client = new TerraResponsesClient(FakeConnection, dropAfterFirstEvent))
        {
            bool threw = false;
            try
            {
                await client.StreamTurnAsync(new ModelTurnRequest("inst", "No retry after event", []), _ => { }, default);
            }
            catch (AssistantException)
            {
                threw = true;
            }
            check(threw && dropAfterFirstEvent.Count == 1 && client.Window.ItemCount == 0,
                "zero retry after first SSE event and pending turn rolled back");
        }

        // 7. response.failed and response.cancelled return CompletedCleanly = false and roll back;
        //    response.incomplete preserves user turn, commits only newline-terminated prefix, and invalidates chain (PR #53 unified semantics).
        foreach (var (eventType, expectedStatus) in new[]
        {
            ("response.failed", "failed"),
            ("response.cancelled", "cancelled")
        })
        {
            var h = new FakeHandler((_, _) => SseResponse(
                """{"type":"response.created","response":{"id":"r_nonclean"}}""",
                Delta("partial"),
                $$$"""{"type":"{{{eventType}}}","response":{"id":"r_nonclean","status":"{{{expectedStatus}}}"}}"""));

            using var client = new TerraResponsesClient(FakeConnection, h);
            var outcome = await client.StreamTurnAsync(new ModelTurnRequest("inst", "Test " + expectedStatus, []), _ => { }, default);
            check(!outcome.CompletedCleanly && outcome.Status == expectedStatus && outcome.FullText == "partial" &&
                  client.Window.ItemCount == 0 && client.Window.PreviousResponseId is null,
                $"TerraResponsesClient distinguishes {eventType} and rolls back window");
        }
        {
            var hInc = new FakeHandler((_, _) => SseResponse(
                """{"type":"response.created","response":{"id":"r_inc"}}""",
                Delta("move 10,20\ncli"),
                """{"type":"response.incomplete","response":{"id":"r_inc","status":"incomplete"}}"""));

            using var client = new TerraResponsesClient(FakeConnection, hInc);
            var outcome = await client.StreamTurnAsync(new ModelTurnRequest("inst", "Test incomplete", []), _ => { }, default);
            var msgs = client.Window.GetMessages();
            check(!outcome.CompletedCleanly && outcome.IsIncomplete && outcome.Status == "incomplete" &&
                  msgs.Count == 2 && msgs[1].Role == "assistant" && msgs[1].TextParts[0] == "move 10,20\n" &&
                  client.Window.PreviousResponseId is null && client.Window.ChainInvalidated,
                "TerraResponsesClient distinguishes response.incomplete, commits newline-terminated prefix, and invalidates chain");
        }

        // 8. error event, response ID mismatch, and no raw error leak on HTTP 401
        var mismatchHandler = new FakeHandler((_, _) => SseResponse(
            """{"type":"response.created","response":{"id":"r_one"}}""",
            Delta("ok"),
            """{"type":"response.completed","response":{"id":"r_two","status":"completed"}}"""));
        using (var client = new TerraResponsesClient(FakeConnection, mismatchHandler))
        {
            bool threw = false;
            try { await client.StreamTurnAsync(new ModelTurnRequest("inst", "mismatch", []), _ => { }, default); }
            catch (AssistantException) { threw = true; }
            check(threw && client.Window.ItemCount == 0, "TerraResponsesClient rejects inconsistent response ID");
        }

        var errorEventHandler = new FakeHandler((_, _) => SseResponse(
            """{"type":"error","error":{"message":"secret-internal-trace"}}"""));
        using (var client = new TerraResponsesClient(FakeConnection, errorEventHandler))
        {
            bool threwClean = false;
            try { await client.StreamTurnAsync(new ModelTurnRequest("inst", "err", []), _ => { }, default); }
            catch (AssistantException ex) { threwClean = !ex.Message.Contains("secret-internal-trace", StringComparison.Ordinal); }
            check(threwClean && client.Window.ItemCount == 0, "TerraResponsesClient rejects SSE error event without leaking internals");
        }

        var authErrorHandler = new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("private-backend-stacktrace")
        });
        using (var client = new TerraResponsesClient(FakeConnection, authErrorHandler))
        {
            bool noLeak = false;
            try { await client.StreamTurnAsync(new ModelTurnRequest("inst", "auth", []), _ => { }, default); }
            catch (AssistantException ex) { noLeak = !ex.Message.Contains("private-backend-stacktrace", StringComparison.Ordinal); }
            check(noLeak && authErrorHandler.Count == 1, "HTTP 401 does not leak raw response body or retry");
        }
    }

    private static string Delta(string text) =>
        JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = text }, UnsafeJson);

    private static HttpResponseMessage SseResponse(params string[] events)
    {
        string payload = string.Concat(events.Select(e => $"data: {e}\r\n\r\n"));
        var content = new StreamContent(new SingleByteStream(Encoding.UTF8.GetBytes(payload)));
        content.Headers.ContentType = new("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private sealed class SingleByteStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }

    private sealed class FailingMidStream(byte[] initial) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => initial.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < initial.Length)
            {
                int copy = Math.Min(buffer.Length, initial.Length - _offset);
                initial.AsSpan(_offset, copy).CopyTo(buffer.Span);
                _offset += copy;
                return ValueTask.FromResult(copy);
            }
            throw new HttpRequestException(HttpRequestError.ResponseEnded);
        }
    }

    private sealed class FakeHandler(Func<int, HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int Count { get; private set; }
        public List<string> Bodies { get; } = [];
        public string? LastUri { get; private set; }
        public bool BearerValid { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Bodies.Add(body);
            LastUri = request.RequestUri?.AbsoluteUri;
            BearerValid = request.Headers.Authorization is { Scheme: "Bearer", Parameter: "offline-entra-token" } &&
                          !request.Headers.Contains("api-key");
            return responder(++Count, request);
        }
    }
}
