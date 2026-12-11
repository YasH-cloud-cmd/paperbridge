using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PaperBridge;

// Reservations are made under the engine's durable admission lock. An early
// cancellation releases its successor only after its own predecessor completes.
internal sealed class SubmissionOrder
{
    private readonly object gate = new();
    private readonly Dictionary<string, Task> tails = new(StringComparer.OrdinalIgnoreCase);

    public Ticket Reserve(string destination)
    {
        lock (gate)
        {
            var previous = tails.GetValueOrDefault(destination, Task.CompletedTask);
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tails[destination] = done.Task;
            return new Ticket(previous, () =>
            {
                lock (gate)
                {
                    if (tails[destination] == done.Task) tails.Remove(destination);
                    done.SetResult();
                }
            });
        }
    }

    internal sealed class Ticket(Task previous, Action release) : IDisposable
    {
        private int disposed;
        public Task WaitAsync(CancellationToken token) => previous.WaitAsync(token);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            if (previous.IsCompleted) release();
            else _ = previous.ContinueWith(_ => release(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
