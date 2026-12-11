using System;
using System.Collections.Generic;
using System.Linq;
using System.Printing;

namespace PaperBridge;

internal static class SpoolerEvidence
{
    public static string Inspect(string queueName, IReadOnlyList<SegmentEvidence> segments)
    {
        using var server = new LocalPrintServer();
        using var queue = server.GetPrintQueue(queueName);
        using var jobs = queue.GetPrintJobInfoCollection();
        var observed = jobs.ToArray();
        return $"Windows spooler · {DateTimeOffset.Now:g}\n" + string.Join("\n", segments.Select(segment =>
        {
            var matches = observed.Where(job => job.JobName == segment.Marker &&
                (segment.WindowsId is null || job.JobIdentifier == segment.WindowsId)).Take(2).ToArray();
            var identity = matches.Length == 1 ? $"job {matches[0].JobIdentifier}, {matches[0].JobStatus}" :
                "no unique matching Windows job";
            return $"Sheets {segment.FirstSheet}–{segment.LastSheet}: {identity}";
        })) + "\nCheck physical output before closing or retrying the attempt.";
    }
}
