using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace PaperBridge;

internal static class PrinterDestination
{
    public static string Port(WindowsQueue queue) =>
        string.IsNullOrWhiteSpace(queue.Port) || queue.Port == "Unavailable"
            ? "QUEUE:" + queue.Name.Trim().ToUpperInvariant()
            : "PORT:" + queue.Port.Trim().ToUpperInvariant();

    public static string Resolve(WindowsQueue queue, StationSettings settings) =>
        settings.PrinterGroups.TryGetValue(Port(queue), out var group)
            ? "GROUP:" + group.Trim().ToUpperInvariant() : Port(queue);
}

internal sealed class PrinterLanes(int maxConcurrent)
{
    private readonly SemaphoreSlim capacity = new(maxConcurrent, maxConcurrent);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> destinations = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IDisposable> Acquire(WindowsQueue queue, CancellationToken token = default)
        => await Acquire(PrinterDestination.Port(queue), token).ConfigureAwait(false);

    public async Task<IDisposable> Acquire(string destination, CancellationToken token = default)
    {
        var lane = destinations.GetOrAdd(destination, _ => new SemaphoreSlim(1, 1));
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await capacity.WaitAsync(token).ConfigureAwait(false);
            return new Lease(lane, capacity);
        }
        catch
        {
            lane.Release();
            throw;
        }
    }

    private sealed class Lease(SemaphoreSlim lane, SemaphoreSlim capacity) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            capacity.Release();
            lane.Release();
        }
    }
}
