using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Printing;
using System.Threading;
using System.Threading.Tasks;

namespace PaperBridge;

internal sealed class SpoolerMonitor
{
    private readonly object ledgerAccess = new();
    private IReadOnlyDictionary<string, WindowsJobEvidence> observations = new Dictionary<string, WindowsJobEvidence>();

    internal WindowsJobEvidence? Latest(string id) => Volatile.Read(ref observations).GetValueOrDefault(id);

    internal SpoolerMonitor(Ledger ledger, CancellationToken token) => _ = Task.Run(() => Observe(ledger, token));

    internal void DrainLedgerReads()
    {
        // The owner cancels first. Wait only for SQLite, even if a driver call is still blocked.
        lock (ledgerAccess) { }
    }

    private async Task Observe(Ledger ledger, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
        try
        {
            do
            {
                try
                {
                    var watched = ReadLedger(ledger.MonitorSpooler);
                    var snapshot = new Dictionary<string, WindowsJobEvidence>();
                    foreach (var job in watched)
                        if (Latest(job.Id) is { } last) snapshot[job.Id] = last;
                    foreach (var target in watched.GroupBy(job => job.Queue, StringComparer.OrdinalIgnoreCase))
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var (queue, jobs) = SpoolerEvidence.ReadQueue(target.Key);
                            foreach (var job in target)
                                snapshot[job.Id] = SpoolerEvidence.Match(queue, jobs, ReadLedger(() => ledger.DocumentSegments(job.Id, limit: 32)));
                        }
                        catch (Exception error) when (error is Win32Exception or PrintSystemException or UnauthorizedAccessException or ArgumentException) { }
                        Volatile.Write(ref observations, new Dictionary<string, WindowsJobEvidence>(snapshot));
                    }
                    Volatile.Write(ref observations, snapshot);
                }
                catch (Microsoft.Data.Sqlite.SqliteException) { }
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }

        T ReadLedger<T>(Func<T> read)
        {
            lock (ledgerAccess)
            {
                token.ThrowIfCancellationRequested();
                return read();
            }
        }
    }
}
