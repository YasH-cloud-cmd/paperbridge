using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PaperBridge;

internal sealed class PrinterInventory : IDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim refresh = new(0, 1);
    private readonly ConcurrentDictionary<string, DriverProfile> capabilities = new();
    private readonly SemaphoreSlim profileSlots = new(2);
    private readonly Task updates;
    private readonly Task notifications;
    private volatile IReadOnlyList<WindowsQueue> snapshot = [];
    private int generation;

    public IReadOnlyList<WindowsQueue> Snapshot => snapshot;

    public PrinterInventory()
    {
        updates = Task.Run(RefreshLoop);
        notifications = Task.Factory.StartNew(() => WindowsQueues.Monitor(RequestRefresh, stopping.Token),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public void RequestRefresh(bool configurationChanged = true)
    {
        if (configurationChanged)
        {
            Interlocked.Increment(ref generation);
            capabilities.Clear();
        }
        try { refresh.Release(); }
        catch (SemaphoreFullException) { }
    }

    private async Task RefreshLoop()
    {
        var token = stopping.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var names = WindowsQueues.DiscoverNames();
                    var current = new ConcurrentBag<WindowsQueue>();
                    await Parallel.ForEachAsync(names.Distinct(StringComparer.OrdinalIgnoreCase),
                        new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token }, (name, _) =>
                        {
                            try
                            {
                                var queue = WindowsQueues.ReadQueue(name);
                                if (queue.Driver != "Unavailable" && queue.Port != "Unavailable") current.Add(queue);
                            }
                            catch (Win32Exception) { }
                            return ValueTask.CompletedTask;
                        }).ConfigureAwait(false);
                    snapshot = current.OrderBy(queue => queue.Name, StringComparer.Ordinal).ToArray();
                }
                catch (Win32Exception) { }
                await refresh.WaitAsync(TimeSpan.FromSeconds(25), token).ConfigureAwait(false);
                await Task.Delay(500, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public async Task<DriverProfile> ReadProfile(string id, WindowsQueue queue, CancellationToken token)
    {
        if (capabilities.TryGetValue(id, out var cached) &&
            DateTimeOffset.UtcNow - cached.Observed < TimeSpan.FromSeconds(30)) return cached;
        // Keep the slot until the real driver call returns, even if its caller times out.
        if (!await profileSlots.WaitAsync(0, token).ConfigureAwait(false)) throw new TimeoutException();
        var revision = Volatile.Read(ref generation);
        var query = Task.Run(() =>
        {
            try
            {
                var profile = DriverProfiles.Read(queue);
                foreach (var old in capabilities)
                    if (DateTimeOffset.UtcNow - old.Value.Observed >= TimeSpan.FromSeconds(30)) capabilities.TryRemove(old);
                if (capabilities.Count < 100 && revision == Volatile.Read(ref generation)) capabilities[id] = profile;
                return profile;
            }
            finally { profileSlots.Release(); }
        });
        _ = query.ContinueWith(failed => _ = failed.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return await query.WaitAsync(TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        stopping.Cancel();
        // A native provider can still be blocked. Leave its wait handle alive
        // until both owned loops have exited.
        _ = Task.WhenAll(updates, notifications).ContinueWith(done =>
        {
            _ = done.Exception;
            refresh.Dispose();
            stopping.Dispose();
        }, TaskScheduler.Default);
    }
}
