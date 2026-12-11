using System;
using System.Drawing;
using System.Linq;
using System.Printing;
using System.Threading;

namespace PaperBridge;

internal static class CalibrationJobs
{
    public static int ReferenceMillimetres(PrintMode mode) => Math.Min(mode.WidthMm, mode.HeightMm) switch
    {
        >= 134 => 100, >= 76 => 50, _ => 20
    };

    public static CalibrationAttempt SendMode(Ledger ledger, WindowsQueue queue, PrintMode mode)
    {
        var attempt = ledger.PrepareCalibration(queue);
        try
        {
            var current = WindowsQueues.Discover().SingleOrDefault(found => found.Name == queue.Name && found.Port == queue.Port &&
                found.Driver == queue.Driver && !found.HasBlockingStatus);
            if (current is null || !NativePrint.IsPhysical(current)) throw new InvalidOperationException("Choose an available physical print queue.");
            var revision = DriverProfiles.Read(current).Version;
            if (revision == "Unavailable") throw new InvalidOperationException("Windows did not provide the driver revision needed to bind calibration.");
            var driver = NativePrint.ReadMode(current, mode);
            var ruler = ReferenceMillimetres(mode);
            var geometry = driver.Geometry;
            if (geometry.PrintableWidth * 25.4 / geometry.DpiX < ruler + 12 || geometry.PrintableHeight * 25.4 / geometry.DpiY < ruler + 12)
                throw new InvalidOperationException("The driver's printable area is too small for the reference target.");
            ledger.RecordCalibrationMode(attempt.Id, mode.Key, revision);
            var job = NativePrint.Submit(queue.Name, driver, attempt.Marker,
                () => attempt = ledger.UpdateCalibration(attempt, "Submitting", null, "Windows submission intent committed."),
                id => attempt = ledger.UpdateCalibration(attempt, "Submitting", id, "Windows job id recorded before the test target."),
                mode.Binding == Binding.Simplex ? 1 : 2, (graphics, side) => DrawTarget(graphics, geometry, ruler, side),
                CancellationToken.None);
            return ledger.UpdateCalibration(attempt, "SentToWindows", job, "Windows accepted the calibration target. Check the printed ruler and side labels.");
        }
        catch (Exception error)
        {
            var entered = attempt.State == "Submitting";
            return ledger.UpdateCalibration(attempt, entered ? "NeedsReview" : "FailedBeforeSubmit", attempt.WindowsJobId,
                $"{(entered ? "Review the Windows job and printed sheets." : "Stopped before Windows submission.")} {error.Message}");
        }
    }

    private static void DrawTarget(Graphics graphics, PrintGeometry geometry, int ruler, int side)
    {
        var unitX = geometry.DpiX / 25.4f;
        var unitY = geometry.DpiY / 25.4f;
        using var pen = new Pen(Color.Black, Math.Max(1, unitX * 0.2f));
        using var font = new Font("Segoe UI", 8, FontStyle.Regular, GraphicsUnit.Point);
        void Line(float left, float top, float right, float bottom) =>
            graphics.DrawLine(pen, left * unitX, top * unitY, right * unitX, bottom * unitY);
        Line(5, 10, 5 + ruler, 10);
        Line(5, 10, 5, 10 + ruler);
        for (var tick = 0; tick <= ruler; tick += 10)
        {
            Line(5 + tick, 10, 5 + tick, 12);
            Line(5, 10 + tick, 7, 10 + tick);
        }
        graphics.DrawString($"{ruler} mm  •  {(side == 0 ? "Front" : "Back")}", font, Brushes.Black, 5 * unitX, 1 * unitY);
    }
    public static string Observe(CalibrationAttempt attempt)
    {
        var queue = WindowsQueues.Discover().SingleOrDefault(queue => queue.Name == attempt.Queue &&
            queue.Driver == attempt.Driver && queue.Port == attempt.Port);
        if (queue is null) return "Queue with the recorded driver and port is unavailable. Check the physical printer.";
        using var spooler = new LocalPrintServer();
        using var printQueue = spooler.GetPrintQueue(attempt.Queue);
        using var jobs = printQueue.GetPrintJobInfoCollection();
        var matches = jobs.Where(job => job.JobName == attempt.Marker &&
            (attempt.WindowsJobId is null || attempt.WindowsJobId == job.JobIdentifier)).Take(2).ToArray();
        var observed = DateTimeOffset.Now.ToString("g");
        return matches.Length == 1
            ? $"Windows spooler • {observed} • Job {matches[0].JobIdentifier} · {matches[0].JobStatus}. Check output before closing this attempt."
            : $"Windows spooler • {observed} • No unique matching job. Physical output is unverified.";
    }
}
