using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace PaperBridge;

internal sealed record PrintJob(string Id, string Shop, string Queue, string Intent, string State, long Revision, string Evidence, string Time,
    string? OrderId = null)
{
    public string DisplayReference => string.IsNullOrEmpty(OrderId) ? $"Local {Id[..8]}" : $"Order {OrderId[..8]}";
    public string DisplayState => State switch
    {
        "NeedsReview" => "Needs review",
        "SentToWindows" => "Sent to Windows",
        "FailedBeforeSubmit" => "Stopped before submission",
        "CancelledBeforeSubmit" => "Cancelled before submission",
        "OperatorClosed" => "Closed by operator",
        _ => State
    };
}
internal sealed record PrintJobContext(string OrderId, string? Digest, string Options);
internal sealed record SegmentEvidence(int Number, string Marker, int FirstSheet, int LastSheet, int? WindowsId, string State);

internal sealed partial class Ledger
{
    private const string SelectDocuments = "SELECT j.*, c.order_id FROM print_jobs AS j LEFT JOIN print_job_context AS c ON c.job=j.id";

    public (PrintJob Job, bool Created) AcceptDocument(Guid id, string shop, string queue, string intent, PrintJobContext? context = null,
        string? destination = null)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var existing = Command(connection, transaction, SelectDocuments + " WHERE j.id=$id", ("$id", id.ToString()));
        using var lookup = existing.ExecuteReader();
        if (lookup.Read())
        {
            var job = ReadJob(lookup);
            if (job.Intent != intent || job.Shop != shop || job.Queue != queue)
                throw new InvalidOperationException("IDEMPOTENCY_CONFLICT");
            return (job, false);
        }
        lookup.Close();
        using var limit = Command(connection, transaction, "SELECT count(*) FROM print_jobs WHERE state IN ('Accepted','Preparing','Submitting')");
        if ((long)limit.ExecuteScalar()! >= 50) throw new InvalidOperationException("The local queue is full.");
        var next = new PrintJob(id.ToString(), shop, queue, intent, "Accepted", 0, "Accepted by the local Bridge ledger.", DateTimeOffset.UtcNow.ToString("O"), context?.OrderId);
        using var insert = Command(connection, transaction,
            "INSERT INTO print_jobs VALUES ($id,$shop,$queue,$intent,'Accepted',0,$evidence,$utc)",
            ("$id", next.Id), ("$shop", shop), ("$queue", queue), ("$intent", intent), ("$evidence", next.Evidence), ("$utc", next.Time));
        insert.ExecuteNonQuery();
        if (destination is not null)
        {
            using var bind = Command(connection, transaction, "INSERT INTO print_destinations VALUES ($id,$destination)",
                ("$id", next.Id), ("$destination", destination));
            bind.ExecuteNonQuery();
        }
        if (context is not null)
        {
            using var save = Command(connection, transaction, "INSERT INTO print_job_context VALUES ($job,$order,$digest,$options)",
                ("$job", next.Id), ("$order", context.OrderId), ("$digest", (object?)context.Digest ?? DBNull.Value), ("$options", context.Options));
            save.ExecuteNonQuery();
        }
        transaction.Commit();
        return (next, true);
    }

    public PrintJob UpdateDocument(PrintJob current, string state, string evidence)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var next = SaveJob(connection, transaction, current, state, evidence);
        transaction.Commit();
        return next;
    }

    public PrintJob BeginSegment(PrintJob current, int ordinal, PrintSegment segment, string marker)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var next = SaveJob(connection, transaction, current, "Submitting", $"Recorded Windows submission intent for segment {ordinal}.");
        using var insert = Command(connection, transaction,
            "INSERT INTO print_segments VALUES ($job,$ordinal,$marker,$first,$last,NULL,'Submitting')",
            ("$job", current.Id), ("$ordinal", ordinal), ("$marker", marker), ("$first", segment.Sheets[0].Index),
            ("$last", segment.Sheets[^1].Index));
        insert.ExecuteNonQuery();
        transaction.Commit();
        return next;
    }

    public void RecordSegmentId(PrintJob job, int ordinal, int id)
    {
        using var connection = Open();
        using var command = Command(connection, null,
            "UPDATE print_segments SET win_id=$win WHERE job=$job AND ordinal=$ordinal AND status='Submitting' AND win_id IS NULL",
            ("$win", id), ("$job", job.Id), ("$ordinal", ordinal));
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Could not record the Windows job identifier before page output.");
    }

    public void FinishSegment(PrintJob job, int ordinal)
    {
        using var connection = Open();
        using var command = Command(connection, null,
            "UPDATE print_segments SET status='SentToWindows' WHERE job=$job AND ordinal=$ordinal AND status='Submitting' AND win_id IS NOT NULL",
            ("$job", job.Id), ("$ordinal", ordinal));
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("The spooler result could not be persisted.");
    }

    public PrintJob? FindDocument(Guid id)
    {
        using var connection = Open();
        using var command = Command(connection, null, SelectDocuments + " WHERE j.id=$id", ("$id", id.ToString()));
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadJob(reader) : null;
    }

    public bool HasAmbiguousDocument(string queue)
    {
        using var connection = Open();
        using var command = Command(connection, null,
            "SELECT 1 FROM print_jobs WHERE queue=$queue AND state='NeedsReview' LIMIT 1", ("$queue", queue));
        return command.ExecuteScalar() is not null;
    }

    public bool HasDestinationHold(WindowsQueue candidate, StationSettings settings, IReadOnlyList<WindowsQueue> inventory)
    {
        var destination = PrinterDestination.Resolve(candidate, settings);
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT j.queue,d.destination FROM print_jobs j LEFT JOIN print_destinations d ON d.job=j.id
            WHERE j.state='NeedsReview'
            UNION ALL SELECT queue,NULL FROM calibration_attempts WHERE state='NeedsReview'
            """);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(1) && reader.GetString(1) == destination) return true;
            var name = reader.GetString(0);
            if (string.Equals(name, candidate.Name, StringComparison.OrdinalIgnoreCase)) return true;
            var recorded = inventory.FirstOrDefault(queue => string.Equals(queue.Name, name, StringComparison.OrdinalIgnoreCase));
            if (recorded is not null && PrinterDestination.Resolve(recorded, settings) == destination) return true;
            if (recorded is null && reader.IsDBNull(1)) return true; // Preserve legacy unbound holds until reconciled.
        }
        return false;
    }

    public bool HasUnresolvedDestinations()
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT 1 FROM print_jobs WHERE state IN ('Accepted','Preparing','Submitting','NeedsReview','SentToWindows')
            UNION ALL SELECT 1 FROM calibration_attempts WHERE state IN ('Prepared','Submitting','NeedsReview','SentToWindows') LIMIT 1
            """);
        return command.ExecuteScalar() is not null;
    }

    public List<PrintJob> Documents() => ReadDocuments(" ORDER BY j.utc DESC LIMIT 150");

    public List<PrintJob> UnresolvedDocuments() => ReadDocuments(" WHERE j.state='NeedsReview' ORDER BY j.utc DESC");

    internal List<PrintJob> MonitorSpooler() => ReadDocuments("""
         WHERE j.state IN ('Submitting', 'SentToWindows', 'NeedsReview')
           AND EXISTS (SELECT 1 FROM print_segments WHERE job=j.id)
         ORDER BY CASE j.state WHEN 'Submitting' THEN 0 ELSE 1 END, j.utc DESC LIMIT 48
        """);

    private List<PrintJob> ReadDocuments(string filter)
    {
        using var connection = Open();
        using var command = Command(connection, null, SelectDocuments + filter);
        using var reader = command.ExecuteReader();
        var jobs = new List<PrintJob>();
        while (reader.Read()) jobs.Add(ReadJob(reader));
        return jobs;
    }

    public Dictionary<string, int> DocumentCounts()
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT state,count(*) FROM print_jobs GROUP BY state");
        using var reader = command.ExecuteReader();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        while (reader.Read()) counts.Add(reader.GetString(0), reader.GetInt32(1));
        return counts;
    }

    public List<SegmentEvidence> DocumentSegments(string id, int limit = -1)
    {
        using var connection = Open();
        using var command = Command(connection, null,
            "SELECT ordinal,marker,first_sheet,last_sheet,win_id,status FROM print_segments WHERE job=$id ORDER BY ordinal LIMIT $limit",
            ("$id", id), ("$limit", limit));
        using var reader = command.ExecuteReader();
        var results = new List<SegmentEvidence>();
        while (reader.Read())
            results.Add(new SegmentEvidence(reader.GetInt32(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt32(4), reader.GetString(5)));
        return results;
    }

    public void ReconcileDocuments()
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            UPDATE print_jobs SET state='NeedsReview', revision=revision+1, evidence='Bridge restarted after possible Windows submission. Verify physical output.', utc=$utc WHERE state='Submitting';
            UPDATE print_jobs SET state='FailedBeforeSubmit', revision=revision+1, evidence='Bridge restarted before the Windows submission boundary.', utc=$utc WHERE state IN ('Accepted','Preparing');
            """, ("$utc", DateTimeOffset.UtcNow.ToString("O")));
        command.ExecuteNonQuery();
    }

    private static PrintJob SaveJob(SqliteConnection connection, SqliteTransaction transaction, PrintJob current, string state, string evidence)
    {
        var next = current with { State = state, Evidence = evidence, Revision = current.Revision + 1, Time = DateTimeOffset.UtcNow.ToString("O") };
        using var update = Command(connection, transaction, """
            UPDATE print_jobs SET state=$state, revision=$revision, evidence=$evidence, utc=$utc
            WHERE id=$id AND revision=$previous AND state=$previousState
            """, ("$state", next.State), ("$revision", next.Revision), ("$evidence", evidence), ("$utc", next.Time),
            ("$id", current.Id), ("$previous", current.Revision), ("$previousState", current.State));
        if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("The print job changed. Refresh before taking another action.");
        return next;
    }

    private static PrintJob ReadJob(SqliteDataReader reader) => new(reader.GetString(0), reader.GetString(1), reader.GetString(2),
        reader.GetString(3), reader.GetString(4), reader.GetInt64(5), reader.GetString(6), reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8));
}
