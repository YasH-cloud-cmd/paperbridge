using System;
using System.Collections.Generic;
using System.Linq;
using System.Printing;

namespace PaperBridge;

internal sealed record SpoolerJob(int Id, string Marker, PrintJobStatus Status, int PagesPrinted);
internal sealed record ObservedSegment(int Number, int? WindowsId, string Status, int? PagesPrinted, string[] Issues);
internal sealed record WindowsJobEvidence(DateTimeOffset ObservedAt, string QueueStatus, string[] QueueIssues,
    ObservedSegment[] Segments)
{
    public bool Stale => DateTimeOffset.UtcNow - ObservedAt > TimeSpan.FromSeconds(15);
}

internal static class SpoolerEvidence
{
    public static string Inspect(string queueName, IReadOnlyList<SegmentEvidence> segments)
    {
        var (queue, jobs) = ReadQueue(queueName);
        var observed = Match(queue, jobs, segments);
        return $"Windows spooler · {observed.ObservedAt.ToLocalTime():g}\n{observed.QueueStatus}\n" +
            string.Join("\n", segments.Zip(observed.Segments, (segment, job) =>
                $"Sheets {segment.FirstSheet}–{segment.LastSheet}: " +
                (job.WindowsId is int id ? $"job {id}, {job.Status}" : "no unique matching Windows job"))) +
            "\nCheck physical output before closing or retrying the attempt.";
    }

    public static (WindowsQueue Queue, SpoolerJob[] Jobs) ReadQueue(string queueName)
    {
        var reading = WindowsQueues.ReadQueue(queueName);
        using var server = new LocalPrintServer();
        using var queue = queueName.StartsWith(@"\\", StringComparison.Ordinal)
            ? new PrintQueue(server, queueName) : server.GetPrintQueue(queueName);
        using var jobs = queue.GetPrintJobInfoCollection();
        return (reading, jobs.Select(job => new SpoolerJob(job.JobIdentifier, job.JobName, job.JobStatus, job.NumberOfPagesPrinted)).ToArray());
    }

    internal static WindowsJobEvidence Match(WindowsQueue queue, IReadOnlyList<SpoolerJob> jobs, IReadOnlyList<SegmentEvidence> segments)
    {
        var queueIssues = new List<string>();
        AddIssue(8, "PaperJam");
        AddIssue(16, "PaperOut");
        AddIssue(128, "Offline");
        AddIssue(0x400000, "DoorOpen");
        AddIssue(0x100000, "UserIntervention");
        var observed = segments.Select(segment =>
        {
            var matches = jobs.Where(job => job.Marker == segment.Marker &&
                (segment.WindowsId is null || job.Id == segment.WindowsId)).Take(2).ToArray();
            if (matches.Length != 1) return new ObservedSegment(segment.Number, null, "NotObserved", null, []);
            var job = matches[0];
            var issues = new List<string>();
            foreach (var flag in new[] { PrintJobStatus.PaperOut, PrintJobStatus.Offline, PrintJobStatus.Blocked,
                PrintJobStatus.UserIntervention, PrintJobStatus.Error })
                if (job.Status.HasFlag(flag)) issues.Add(flag.ToString());
            return new ObservedSegment(segment.Number, job.Id, job.Status.ToString(), job.PagesPrinted, issues.ToArray());
        }).ToArray();
        return new(queue.Observed, queue.Status, queueIssues.ToArray(), observed);

        void AddIssue(uint flag, string label)
        {
            if ((queue.StatusFlags & flag) != 0) queueIssues.Add(label);
        }
    }
}
