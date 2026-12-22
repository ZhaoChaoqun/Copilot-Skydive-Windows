using Skydive.Core;
using Skydive.Windows;

internal static class ScrollChecks
{
    private static readonly WindowTarget Target = new(42, int.MaxValue, 1, "fixture", "synthetic");
    private static readonly WindowFrame Frame = new(Target, new PixelRect(0, 0, 800, 600), 96, 1);
    private static readonly ListState Initial = new(Frame, "item-1", "list-1", new PixelRect(10, 20, 200, 320), 50);

    public static async Task RunAsync()
    {
        using var session = new CancellationTokenSource();
        using var image = new CancellationTokenSource();
        using var turn = new CancellationTokenSource();
        var list = new FakeList();
        try
        {
            _ = new VoiceScrollSession(Target, false, session.Token, list);
            throw new InvalidOperationException("No control consent");
        }
        catch (LocatorException) { Check(list.Reads == 0, "No UIA reads without independent control consent"); }

        var control = new VoiceScrollSession(Target, true, session.Token, list);
        long id = 0;
        Task<ScrollTicket> Bind() => control.BindFrameAsync(Frame, ++id, image.Token);
        async Task<ScrollResult> Run(ScrollTicket ticket, ScrollDirection direction = ScrollDirection.Down) =>
            await ticket.ExecuteAsync(direction, turn.Token);

        list.Protected = true;
        try
        {
            await Bind();
            throw new InvalidOperationException("Protected input should block the grant");
        }
        catch (LocatorException) { Check(list.Writes == 0, "Protected surface is not actionable"); }
        list.Protected = false;
        var first = await Bind();
        var both = await Task.WhenAll(Run(first), Run(first));
        Check(both[0] is { Status: ScrollStatus.Verified, Before: 50, After: 55 } &&
              both[1].Status == ScrollStatus.Rejected && list.Writes == 1, "Exactly one verified scroll per ticket");
        try
        {
            await control.BindFrameAsync(Frame, id, image.Token);
            throw new InvalidOperationException("Duplicate frame was accepted");
        }
        catch (LocatorException) { Check(list.Writes == 1, "Cannot reissue for the same frame"); }
        var old = await Bind();
        var fresh = await Bind();
        Check((await Run(old)).Status == ScrollStatus.Rejected && list.Writes == 1, "New frame supersedes old ticket");
        Check(await Run(fresh, ScrollDirection.Up) is { Status: ScrollStatus.Verified, Before: 55, After: 50 },
            "Same session can verify another direction on a new frame");

        int before = list.Writes;
        foreach (var changed in new[]
        {
            Initial with { FocusId = "other" }, Initial with { FocusId = Initial.ListId },
            Initial with { ListId = "other" }, Initial with { Percent = 52 },
            Initial with { Frame = Frame with { Dpi = 144 } },
            Initial with { Frame = Frame with { Target = Target with { Started = 2 } } },
            Initial with { Bounds = new PixelRect(20, 20, 200, 320) }
        })
        {
            var ticket = await Bind();
            list.State = changed;
            Check((await Run(ticket)).Status == ScrollStatus.Rejected && list.Writes == before,
                "Changed focus, element, position, DPI, process or bounds blocks dispatch");
            list.State = Initial;
        }
        var takeover = await Bind();
        list.BeforeDispatch = () => list.Input++;
        Check((await Run(takeover)).Status == ScrollStatus.Rejected && list.Writes == before,
            "User takeover inside the last UIA read stops dispatch");
        list.BeforeDispatch = null;
        Check((await Run(await Bind(), (ScrollDirection)999)).Status == ScrollStatus.Rejected && list.Writes == before,
            "Unknown intent is never treated as a default scroll");

        list.AfterDispatch = () => list.State = list.State with { FocusId = Initial.ListId };
        Check((await Run(await Bind())).Status == ScrollStatus.Verified && list.Writes == before + 1,
            "UIA may return focus to the owning list after scrolling");
        list.State = Initial;
        list.AfterDispatch = () => list.State = list.State with { FocusId = "item-2" };
        Check((await Run(await Bind())).Status == ScrollStatus.Unverified && list.Writes == before + 2,
            "Moving focus to a different list item cannot verify the scroll");
        list.State = Initial;
        list.AfterDispatch = null;
        before = list.Writes;
        list.Amount = 0;
        Check((await Run(await Bind())).Status == ScrollStatus.Unchanged && list.Writes == before + 1,
            "Unchanged position does not trigger another write");
        list.Amount = -5;
        Check((await Run(await Bind())).Status == ScrollStatus.Unverified && list.Writes == before + 2,
            "Opposite motion is not success");
        list.Amount = 5;
        list.AfterDispatch = () => list.State = list.State with { ListId = "replaced" };
        Check((await Run(await Bind())).Status == ScrollStatus.Unverified && list.Writes == before + 3,
            "A different list cannot verify the action");
        list.AfterDispatch = () => throw new InvalidOperationException("simulated provider failure");
        Check((await Run(await Bind())).Status == ScrollStatus.Unverified && list.Writes == before + 4,
            "Provider failure after dispatch is not permission to try again");
        list.AfterDispatch = turn.Cancel;
        Check((await Run(await Bind())).Status == ScrollStatus.Unverified && list.Writes == before + 5,
            "Cancellation after dispatch never claims success or retries");
        list.AfterDispatch = null;
        before = list.Writes;
        Check((await Run(await Bind())).Status == ScrollStatus.Rejected && list.Writes == before,
            "Pre-cancelled turn cannot dispatch");
        var expired = await Bind();
        image.Cancel();
        Check((await expired.ExecuteAsync(ScrollDirection.Down, session.Token)).Status == ScrollStatus.Rejected &&
              list.Writes == before, "Frame token invalidates the authorization");
        using var next = new CancellationTokenSource();
        var revoked = await control.BindFrameAsync(Frame, ++id, next.Token);
        session.Cancel();
        Check((await revoked.ExecuteAsync(ScrollDirection.Down, next.Token)).Status == ScrollStatus.Rejected &&
              list.Writes == before, "Revocation stops a ticket issued before the session ended");
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
        Console.WriteLine(message);
    }

    private sealed class FakeList : IListSurface
    {
        public ListState State = Initial;
        public int Reads, Writes;
        public uint Input;
        public int Amount = 5;
        public bool Protected;
        public Action? BeforeDispatch, AfterDispatch;
        public uint LastInput() => Input;

        public Task<ListState> ObserveAsync(WindowFrame frame, CancellationToken cancellation,
            Func<ListState, CancellationToken, ScrollDirection>? authorize = null)
        {
            cancellation.ThrowIfCancellationRequested();
            Reads++;
            if (Protected) throw new LocatorException("synthetic protected view");
            var state = State;
            if (authorize != null)
            {
                BeforeDispatch?.Invoke();
                var direction = authorize(state, cancellation);
                Writes++;
                State = state with { Percent = state.Percent + (direction == ScrollDirection.Down ? Amount : -Amount) };
                AfterDispatch?.Invoke();
            }
            return Task.FromResult(state);
        }
    }
}
