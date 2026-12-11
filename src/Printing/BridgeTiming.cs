using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace PaperBridge;

[EventSource(Name = "PaperBridge-Native")]
internal sealed class BridgeTiming : EventSource
{
    internal static readonly BridgeTiming Log = new();

    [Event(1)]
    public void Stage(string stage, double elapsedMilliseconds) => WriteEvent(1, stage, elapsedMilliseconds);

    [NonEvent]
    internal static void Elapsed(string stage, long since)
    {
        if (Log.IsEnabled()) Log.Stage(stage, Stopwatch.GetElapsedTime(since).TotalMilliseconds);
    }
}
