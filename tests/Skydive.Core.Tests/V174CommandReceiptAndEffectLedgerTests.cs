namespace Skydive.Core.Tests;

internal static class V174CommandReceiptAndEffectLedgerTests
{
    public static void Run(Action<bool, string> check)
    {
        TestFourStateReceiptsAndSummaryFormatting(check);
        TestPerStatusEvictionPreservesStickyExternalInvariants(check);
        TestSingleSettlementLiveCounterAndRetryIdReuse(check);
        TestCommandDispatchCounterScopeAndSuppression(check);
    }

    private static void TestFourStateReceiptsAndSummaryFormatting(Action<bool, string> check)
    {
        var negClamp = new CommandReceipt("#1", "click", CommandExecutionStatus.Succeeded, postedEvents: -5, deliveredUtf16Units: -2);
        check(negClamp.PostedEvents == 0 && negClamp.DeliveredUtf16Units == 0 && !negClamp.HasDispatchedOutput,
            "v1.74 #189: CommandReceipt clamps negative counts to 0 and computes HasDispatchedOutput accurately");

        var ledger = new EffectLedger();
        ledger.RecordExecuted("click 100,200", isExternalAction: true, isVisualAction: false, postedEvents: 2);
        ledger.RecordFailed("hotkey ctrl+x", isExternalAction: true, isVisualAction: false, detail: "blocked");
        ledger.RecordCancelled("press enter", isExternalAction: true, isVisualAction: false);

        string cleanSummary = ledger.RenderCommandReceiptsSummary();
        bool cleanOk = cleanSummary.Contains("#1 click 100,200 -> succeeded (2 events)", StringComparison.Ordinal) &&
                       cleanSummary.Contains("#2 hotkey ctrl+x -> failed (blocked)", StringComparison.Ordinal) &&
                       cleanSummary.Contains("#3 press enter -> skipped", StringComparison.Ordinal) &&
                       !cleanSummary.Contains(EffectLedger.InterruptedHonestNote, StringComparison.Ordinal) &&
                       ledger.HasConfirmedExternalExecution &&
                       ledger.Receipts.Count == 3;

        // Zero-output interrupted receipt does NOT append InterruptedHonestNote
        var zeroIntLedger = new EffectLedger();
        zeroIntLedger.RecordReceipt("press tab", CommandExecutionStatus.Interrupted, postedEvents: 0, deliveredUtf16Units: 0);
        bool zeroIntNoNote = !zeroIntLedger.RenderCommandReceiptsSummary().Contains(EffectLedger.InterruptedHonestNote, StringComparison.Ordinal);

        // Dispatched interrupted receipt appends exact Original-Skydive honest note and clears HasConfirmedExternalExecution!
        ledger.RecordDispatchedOutcomeUnknown("text", isExternalAction: true, isVisualAction: false, postedEvents: 4, deliveredUtf16Units: 2, detail: "short_write");
        string intSummary = ledger.RenderCommandReceiptsSummary();
        bool intOk = intSummary.Contains("#4 text -> interrupted (4 events, delivered 2 utf16 units, short_write)", StringComparison.Ordinal) &&
                     intSummary.EndsWith(EffectLedger.InterruptedHonestNote, StringComparison.Ordinal) &&
                     !ledger.HasConfirmedExternalExecution &&
                     ledger.HasExternalSideEffect;

        check(cleanOk && zeroIntNoNote && intOk,
            $"v1.74 #189: 4-state CommandReceipt chronological summary & InterruptedHonestNote verified (clean={cleanOk}, zeroInt={zeroIntNoNote}, int={intOk})");
    }

    private static void TestPerStatusEvictionPreservesStickyExternalInvariants(Action<bool, string> check)
    {
        var ledger = new EffectLedger(maxEntriesPerBucket: 3);
        ledger.RecordExecuted("click 10,10", isExternalAction: true, isVisualAction: false, postedEvents: 2);
        // Flood with 10 visual overlay Succeeded + 10 Skipped commands so small bucket evicts "click 10,10" from _receipts!
        for (int i = 0; i < 10; i++)
        {
            ledger.RecordExecuted($"ink dot {i}", isExternalAction: false, isVisualAction: true);
            ledger.RecordCancelled($"skipped {i}", isExternalAction: true, isVisualAction: false);
        }

        bool confirmedStickyOk = ledger.HasConfirmedExternalExecution &&
                                 ledger.HasExternalSideEffect &&
                                 ledger.ConfirmedCount == 11 &&
                                 ledger.CancelledCount == 10 &&
                                 ledger.ConfirmedEntries.Count == 3 &&
                                 ledger.CancelledEntries.Count == 3 &&
                                 ledger.InterruptedExternalSummary is { } sum &&
                                 sum.Contains("click 10,10", StringComparison.Ordinal);

        // Now add 1 dispatched external Interrupted, then flood with 5 non-external Interrupted so it evicts from _receipts:
        ledger.RecordDispatchedOutcomeUnknown("press enter", isExternalAction: true, isVisualAction: false, postedEvents: 1);
        for (int i = 0; i < 5; i++)
            ledger.RecordDispatchedOutcomeUnknown($"overlay {i}", isExternalAction: false, isVisualAction: true, postedEvents: 0);

        bool unknownStickyOk = !ledger.HasConfirmedExternalExecution &&
                               ledger.HasExternalSideEffect &&
                               ledger.InterruptedExternalSummary!.Contains("unknown outcome: press enter", StringComparison.Ordinal) &&
                               ledger.RenderCommandReceiptsSummary().Contains(EffectLedger.InterruptedHonestNote, StringComparison.Ordinal);

        check(confirmedStickyOk && unknownStickyOk,
            $"v1.74 #189: per-status eviction preserves sticky external confirmation/unknown flags, 5/3 tails, and honest note (conf={confirmedStickyOk}, unk={unknownStickyOk})");
    }

    private static void TestSingleSettlementLiveCounterAndRetryIdReuse(Action<bool, string> check)
    {
        var ledger = new EffectLedger();
        var counter = new CommandDispatchCounter();
        string id1 = ledger.BeginExecutingExternalAction("press enter", counter);
        // Simulate pre-dispatch WithheldBeforeDispatchException retry reusing the SAME command ID!
        ledger.EndExecutingExternalAction();
        string id1Retry = ledger.BeginExecutingExternalAction("press enter", counter, existingCommandId: id1);
        counter.AddPostedEvents(1);

        // Concurrent interrupt thread settles #1 as Interrupted with live counter count (DOWN=1):
        ledger.ConvertExecutingExternalToUnknownIfActive(detail: "voice_brake");
        // Late ungated UP finishes afterwards -> Complete returns false (never upgrades Interrupted->Succeeded)
        // AND monotonically merges the late UP event count (1 -> 2) onto the existing #1 receipt!
        bool lateSettled = ledger.CompleteExecutingExternalAsExecuted("press enter", postedEvents: 2, expectedCommandId: id1Retry);

        // Pre-dispatch yield before any OS output rewinds unused #1 so RecordCancelled starts cleanly at #1 (Codex R1 P2#6),
        // AND if a retried command fails preflight using explicit #1, the next receipt advances cleanly to #2 (Codex R2 P2#2)!
        var yieldLedger = new EffectLedger();
        string reservedId = yieldLedger.BeginExecutingExternalAction("click 10,10");
        yieldLedger.EndExecutingExternalAction();
        yieldLedger.RecordCancelled("click 10,10", isExternalAction: true, isVisualAction: false);

        var retryFailLedger = new EffectLedger();
        string rId = retryFailLedger.BeginExecutingExternalAction("hotkey ctrl+c");
        retryFailLedger.EndExecutingExternalAction(); // rewound #1 on Withheld
        retryFailLedger.CompleteExecutingExternalAsFailed("hotkey ctrl+c", detail: "focus_drift", expectedCommandId: rId);
        retryFailLedger.RecordCancelled("press enter", isExternalAction: true, isVisualAction: false);

        // Late CompleteExecutingExternalAsUnknown with same commandId also merges monotonic counts (Codex R2 P2#1):
        ledger.CompleteExecutingExternalAsUnknown("press enter", postedEvents: 3, deliveredUtf16Units: 0, expectedCommandId: id1Retry);

        check(id1 == "#1" &&
              id1Retry == "#1" &&
              !lateSettled &&
              ledger.Receipts.Count == 1 &&
              ledger.Receipts[0].CommandId == "#1" &&
              ledger.Receipts[0].Status == CommandExecutionStatus.Interrupted &&
              ledger.Receipts[0].PostedEvents == 3 &&
              !ledger.HasConfirmedExternalExecution &&
              reservedId == "#1" &&
              yieldLedger.Receipts.Count == 1 &&
              yieldLedger.Receipts[0].CommandId == "#1" &&
              yieldLedger.Receipts[0].Status == CommandExecutionStatus.Skipped &&
              retryFailLedger.Receipts.Count == 2 &&
              retryFailLedger.Receipts[0].CommandId == "#1" &&
              retryFailLedger.Receipts[1].CommandId == "#2",
            $"v1.74 #189: single-settlement returns false on late complete, merges late UP/unknown counts (1->2->3), rewinds unused #1, and advances sequence past explicit #1 on preflight fail (count={ledger.Receipts.Count}, posted={ledger.Receipts[0].PostedEvents}, nextAfterFail={retryFailLedger.Receipts[1].CommandId})");
    }

    private static void TestCommandDispatchCounterScopeAndSuppression(Action<bool, string> check)
    {
        var outer = new CommandDispatchCounter();
        using (CommandDispatchCounter.BeginScope(outer))
        {
            CommandDispatchCounter.Current?.AddPostedEvents(2);
            var (reused, nestedScope) = CommandDispatchCounter.EnterOrReuseScope();
            using (nestedScope)
            {
                reused.AddPostedEvents(3);
                reused.AddDeliveredUtf16Units(4);
            }
            using (CommandDispatchCounter.SuppressScope())
            {
                CommandDispatchCounter.Current?.AddPostedEvents(99);
            }
            CommandDispatchCounter.Current?.AddPostedEvents(1);
        }
        check(CommandDispatchCounter.Current is null && outer.PostedEvents == 6 && outer.DeliveredUtf16Units == 4,
            $"v1.74 #189: CommandDispatchCounter reuses outer scope, isolates SuppressScope, and restores cleanly (posted={outer.PostedEvents}, units={outer.DeliveredUtf16Units})");
    }
}
