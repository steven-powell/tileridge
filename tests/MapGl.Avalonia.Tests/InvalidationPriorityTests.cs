using System.Diagnostics;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Xunit;


namespace MapGl.Avalonia.Tests;

/// <summary>
/// Measures what a redraw request costs the input queue.
///
/// A tile finishing on a worker thread has to reach the UI thread to ask for a frame, and the
/// control does that by posting to the dispatcher. Avalonia's Render priority is 4 and Input is
/// -1, so every one of those posts is served before pointer input that is already waiting, and
/// nothing coalesces them.
///
/// That looked like a cause of panning going unresponsive and it is not: measured here, two
/// seconds of arrivals at the rate seen while panning with everything on — 240 posts — delay an
/// input item by about 2 ms. Posting is cheap and the handler only asks for a frame. This is kept
/// as the record of that measurement, and as a check on the dispatcher itself. Be clear about what
/// it does not do: it posts its own lambda rather than the control's handler, so no change to the
/// control can fail it. It says posting is cheap, not that the handler stays cheap. WPF was not
/// measured at all — its default BeginInvoke priority is Normal (9) against Input (5), read from
/// the enum, but nothing here times it.
/// </summary>
public class InvalidationPriorityTests(Xunit.ITestOutputHelper output)
{
    /// <summary>How long an item at Input priority waits behind <paramref name="count"/> redraws.</summary>
    private static double InputDelayBehind(int count, DispatcherPriority redrawPriority)
    {
        // Queued from here, which is already the UI thread, so nothing runs until this returns —
        // exactly the position a pointer event is in when a burst of tiles lands.
        for (int i = 0; i < count; i++)
            Dispatcher.UIThread.Post(() => Thread.SpinWait(200), redrawPriority);

        var clock = Stopwatch.StartNew();
        double delayMs = -1;
        Dispatcher.UIThread.Post(() => delayMs = clock.Elapsed.TotalMilliseconds, DispatcherPriority.Input);

        Dispatcher.UIThread.RunJobs(DispatcherPriority.Input);
        return delayMs;
    }

    [AvaloniaFact]
    public void A_burst_of_redraw_requests_does_not_hold_up_input()
    {
        // Two seconds of arrivals at the rate measured while panning with everything on.
        var delay = InputDelayBehind(240, DispatcherPriority.Render);
        output.WriteLine($"input waited {delay:F2} ms behind 240 redraws at Render priority");

        Assert.True(delay >= 0, "the input item never ran");
        Assert.True(delay < 50,
            $"input waited {delay:F1} ms behind 240 redraw requests; a redraw request must only ask "
          + "for a frame, never do work on the dispatcher");
    }
}
