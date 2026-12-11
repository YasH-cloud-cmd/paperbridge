using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PaperBridge;

// The worker cannot cross StartDoc until the coordinator commits intent, and cannot
// generate page data until the coordinator commits the Windows job identifier.
internal static class SpoolWorker
{
    internal sealed record Side(int Page, float X, float Y, float Width, float Height);
    private sealed record Request(string Source, string Printer, NativePrint.DriverMode Mode, string Marker,
        Ink Ink, IReadOnlyList<Side?> Sides, string? ExpectedDriver, string? ExpectedPort);

    public static async Task Submit(string source, int ordinal, string printer, NativePrint.DriverMode driver,
        string marker, Ink ink, IReadOnlyList<Side?> sides, Action entering, Action<int> started, CancellationToken token,
        WindowsQueue? expected = null)
    {
        var work = Path.Combine(source, $"segment-{ordinal:D4}");
        Directory.CreateDirectory(work);
        var job = new Request(source, printer, driver, marker, ink, sides, expected?.Driver, expected?.Port);
        File.WriteAllBytes(Path.Combine(work, "spool.json"), JsonSerializer.SerializeToUtf8Bytes(job));
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown Bridge executable path.");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work };
        start.ArgumentList.Add("--spool-worker");
        start.ArgumentList.Add(work);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The Windows spool worker could not start.");
        try
        {
            using var workerLimits = WorkerLimits.Attach(process);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(8));
            Mark(work, "ready");
            await Wait(work, "intent", process, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            var intent = Stopwatch.GetTimestamp();
            entering();
            BridgeTiming.Elapsed("submission-intent", intent);
            Mark(work, "start");
            await Wait(work, "id", process, deadline.Token).ConfigureAwait(false);
            BridgeTiming.Elapsed("startdoc-return", intent);
            if (!int.TryParse(File.ReadAllText(Path.Combine(work, "id")), NumberStyles.None, CultureInfo.InvariantCulture, out var windowsId) || windowsId <= 0)
                throw new InvalidOperationException("Windows returned an invalid spool identifier.");
            var persistence = Stopwatch.GetTimestamp();
            started(windowsId);
            BridgeTiming.Elapsed("spool-id-persisted", persistence);
            Mark(work, "recorded");
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            VerifyExit(process, work);
            BridgeTiming.Elapsed("enddoc-observed", intent);
        }
        catch (Exception error)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            if (error is OperationCanceledException && !token.IsCancellationRequested)
                throw new InvalidOperationException("The spool worker timed out. Review Windows and physical output before retrying.", error);
            throw;
        }
    }

    public static async Task<int> Run(string work)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(8));
            await Wait(work, "ready", null, deadline.Token).ConfigureAwait(false);
            var request = JsonSerializer.Deserialize<Request>(File.ReadAllBytes(Path.Combine(work, "spool.json"))) ??
                throw new InvalidOperationException("Missing local spool parameters.");
            if (request.ExpectedDriver is not null)
            {
                var selected = WindowsQueues.ReadQueue(request.Printer);
                if (selected.Name != request.Printer || selected.Driver != request.ExpectedDriver ||
                    selected.Port != request.ExpectedPort || selected.HasBlockingStatus)
                    throw new InvalidOperationException("The authorized Windows queue changed before submission.");
            }
            // Paths are generated in the private workspace by the coordinator.
            _ = NativePrint.Submit(request.Printer, request.Mode, request.Marker,
                () =>
                {
                    Mark(work, "intent");
                    Wait(work, "start", null, deadline.Token).GetAwaiter().GetResult();
                },
                id =>
                {
                    Mark(work, "id", id.ToString(CultureInfo.InvariantCulture));
                    Wait(work, "recorded", null, deadline.Token).GetAwaiter().GetResult();
                }, request.Sides.Count,
                (graphics, index) =>
                {
                    if (request.Sides[index] is not Side side) return;
                    NativePrint.Draw(graphics, DocumentPreparation.PagePath(request.Source, side.Page),
                        new RectangleF(side.X, side.Y, side.Width, side.Height), request.Ink);
                }, deadline.Token);
            return 0;
        }
        catch (Exception error)
        {
            var message = error is InvalidOperationException or System.ComponentModel.Win32Exception
                ? error.Message : $"The Windows spool worker failed ({error.GetType().Name}).";
            File.WriteAllText(Path.Combine(work, "spool-error.txt"), message[..Math.Min(message.Length, 320)]);
            return 1;
        }
    }

    private static async Task Wait(string folder, string marker, Process? process, CancellationToken token)
    {
        var path = Path.Combine(folder, marker);
        while (!File.Exists(path))
        {
            if (process?.HasExited == true)
            {
                VerifyExit(process, folder);
                throw new InvalidOperationException("The Windows spool worker exited without completing its handshake.");
            }
            await Task.Delay(25, token).ConfigureAwait(false);
        }
    }

    private static void Mark(string folder, string name, string data = "")
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path + ".tmp", data);
        File.Move(path + ".tmp", path);
    }

    private static void VerifyExit(Process process, string work)
    {
        if (process.ExitCode == 0) return;
        var error = Path.Combine(work, "spool-error.txt");
        throw new InvalidOperationException(File.Exists(error) ? File.ReadAllText(error) : "The Windows spool worker stopped unexpectedly.");
    }
}
