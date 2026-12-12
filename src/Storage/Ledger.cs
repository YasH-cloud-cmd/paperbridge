using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace PaperBridge;

internal enum AttemptState { Accepted, Submitting, Sent, NeedsReview, Confirmed, Cancelled }
internal sealed record Attempt(string Id, AttemptState State, long Revision, string Evidence, string Time);
internal sealed record CalibrationAttempt(string Id, string Queue, string Driver, string Port, string State,
    int? WindowsJobId, string Evidence, string ChangedAt)
{
    public string Marker => $"PaperBridge calibration {Id}";
}

// Production customer jobs are gated separately. This ledger stores rehearsal and calibration records.
internal sealed partial class Ledger
{
    private readonly string connectionString;
    public string Version { get; }

    public Ledger(string directory)
    {
        Directory.CreateDirectory(directory);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "simulation.sqlite"), ForeignKeys = true, DefaultTimeout = 2, Pooling = false
        }.ToString();
        SQLitePCL.Batteries_V2.Init();
        using var connection = Open();
        Version = (string)Command(connection, null, "SELECT sqlite_version()").ExecuteScalar()!;
        var version = System.Version.Parse(Version);
        if (version < new Version(3, 51, 3))
            throw new InvalidOperationException("SQLite is below the required patched version.");
        if (!Equals(Command(connection, null, "PRAGMA quick_check").ExecuteScalar(), "ok"))
            throw new InvalidOperationException("Simulation ledger failed its integrity check.");
        if (!Equals(Command(connection, null, "PRAGMA journal_mode=WAL").ExecuteScalar(), "wal"))
            throw new InvalidOperationException("The simulation ledger could not enable WAL.");
        Command(connection, null, """
            CREATE TABLE IF NOT EXISTS attempts (
              id TEXT PRIMARY KEY, plan TEXT NOT NULL, state TEXT NOT NULL, revision INTEGER NOT NULL,
              evidence TEXT NOT NULL, utc TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS events (
              seq INTEGER PRIMARY KEY AUTOINCREMENT, attempt TEXT NOT NULL REFERENCES attempts(id),
              revision INTEGER NOT NULL, state TEXT NOT NULL, evidence TEXT NOT NULL, utc TEXT NOT NULL,
              UNIQUE(attempt, revision)
            );
            CREATE TABLE IF NOT EXISTS calibration_attempts (
              id TEXT PRIMARY KEY, queue TEXT NOT NULL, driver TEXT NOT NULL, port TEXT NOT NULL,
              state TEXT NOT NULL, job INTEGER, evidence TEXT NOT NULL, utc TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS one_open_calibration ON calibration_attempts(queue)
              WHERE state IN ('Prepared', 'Submitting', 'SentToWindows', 'NeedsReview');
            CREATE TABLE IF NOT EXISTS calibration_modes (
              attempt TEXT PRIMARY KEY REFERENCES calibration_attempts(id), mode TEXT NOT NULL, driver_revision TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS print_jobs (
              id TEXT PRIMARY KEY, shop TEXT NOT NULL, queue TEXT NOT NULL, intent TEXT NOT NULL,
              state TEXT NOT NULL, revision INTEGER NOT NULL, evidence TEXT NOT NULL, utc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS unresolved_print_jobs ON print_jobs(utc DESC) WHERE state='NeedsReview';
            CREATE INDEX IF NOT EXISTS monitored_print_jobs ON print_jobs(utc DESC)
              WHERE state IN ('Submitting', 'SentToWindows', 'NeedsReview');
            CREATE TABLE IF NOT EXISTS print_segments (
              job TEXT NOT NULL REFERENCES print_jobs(id), ordinal INTEGER NOT NULL, marker TEXT NOT NULL UNIQUE,
              first_sheet INTEGER NOT NULL, last_sheet INTEGER NOT NULL, win_id INTEGER, status TEXT NOT NULL,
              PRIMARY KEY(job, ordinal)
            );
            CREATE TABLE IF NOT EXISTS print_job_context (
              job TEXT PRIMARY KEY REFERENCES print_jobs(id), order_id TEXT NOT NULL,
              digest TEXT, options TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS print_destinations (
              job TEXT PRIMARY KEY REFERENCES print_jobs(id), destination TEXT NOT NULL
            );
            """).ExecuteNonQuery();
    }

    public Attempt Accept(string id, string plan)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        var now = DateTimeOffset.UtcNow.ToString("O");
        const string evidence = "Simulation accepted locally";
        using var insert = Command(connection, transaction, """
            INSERT INTO attempts VALUES ($id, $plan, 'Accepted', 0, $evidence, $utc) ON CONFLICT(id) DO NOTHING
            """, ("$id", id), ("$plan", plan), ("$evidence", evidence), ("$utc", now));
        if (insert.ExecuteNonQuery() == 1)
            Event(connection, transaction, new Attempt(id, AttemptState.Accepted, 0, evidence, now));
        using var query = Command(connection, transaction, "SELECT id,state,revision,evidence,utc,plan FROM attempts WHERE id=$id", ("$id", id));
        using var reader = query.ExecuteReader();
        if (!reader.Read() || reader.GetString(5) != plan)
            throw new InvalidOperationException("IDEMPOTENCY_CONFLICT");
        var attempt = Read(reader);
        reader.Close();
        transaction.Commit();
        return attempt;
    }

    public Attempt Move(Attempt current, AttemptState next, string evidence)
    {
        if (!Allowed(current.State, next))
            throw new InvalidOperationException("That action is unavailable for the current evidence.");
        var updated = new Attempt(current.Id, next, current.Revision + 1, evidence, DateTimeOffset.UtcNow.ToString("O"));
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            UPDATE attempts SET state=$next, revision=revision+1, evidence=$evidence, utc=$utc
            WHERE id=$id AND state=$state AND revision=$revision
            """, ("$next", next.ToString()), ("$evidence", evidence), ("$utc", updated.Time), ("$id", updated.Id),
            ("$state", current.State.ToString()), ("$revision", current.Revision));
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("The attempt changed. Refresh and try again.");
        Event(connection, transaction, updated);
        transaction.Commit();
        return updated;
    }

    public List<Attempt> List()
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT id,state,revision,evidence,utc FROM attempts ORDER BY utc DESC");
        using var reader = command.ExecuteReader();
        var attempts = new List<Attempt>();
        while (reader.Read()) attempts.Add(Read(reader));
        return attempts;
    }

    public void Reconcile()
    {
        foreach (var attempt in List())
            if (attempt.State == AttemptState.Submitting)
                Move(attempt, AttemptState.NeedsReview, "Simulation restarted after submission intent. Check output before continuing.");
    }

    public CalibrationAttempt PrepareCalibration(WindowsQueue queue)
    {
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToString("O");
        const string evidence = "Calibration requested by operator.";
        using var connection = Open();
        using var command = Command(connection, null, """
            INSERT INTO calibration_attempts VALUES ($id,$queue,$driver,$port,'Prepared',NULL,$evidence,$utc)
            """, ("$id", id), ("$queue", queue.Name), ("$driver", queue.Driver), ("$port", queue.Port), ("$evidence", evidence), ("$utc", now));
        command.ExecuteNonQuery();
        return new CalibrationAttempt(id, queue.Name, queue.Driver, queue.Port, "Prepared", null, evidence, now);
    }

    public CalibrationAttempt UpdateCalibration(CalibrationAttempt current, string state, int? job, string evidence)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        using var connection = Open();
        using var command = Command(connection, null, """
            UPDATE calibration_attempts SET state=$state,job=$job,evidence=$evidence,utc=$utc
            WHERE id=$id AND state=$previous AND utc=$previousUtc
            """, ("$state", state), ("$job", job.HasValue ? job.Value : DBNull.Value), ("$evidence", evidence),
            ("$utc", now), ("$id", current.Id), ("$previous", current.State), ("$previousUtc", current.ChangedAt));
        if (command.ExecuteNonQuery() != 1) throw new InvalidOperationException("Calibration attempt changed. Refresh its evidence.");
        return current with { State = state, WindowsJobId = job, Evidence = evidence, ChangedAt = now };
    }

    public List<CalibrationAttempt> Calibrations()
    {
        using var connection = Open();
        using var command = Command(connection, null,
            "SELECT id,queue,driver,port,state,job,evidence,utc FROM calibration_attempts ORDER BY utc DESC");
        using var reader = command.ExecuteReader();
        var records = new List<CalibrationAttempt>();
        while (reader.Read())
            records.Add(new CalibrationAttempt(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.GetString(6), reader.GetString(7)));
        return records;
    }

    public void RecordCalibrationMode(string attempt, string mode, string driverRevision)
    {
        using var connection = Open();
        using var command = Command(connection, null, "INSERT INTO calibration_modes VALUES ($attempt,$mode,$driver)",
            ("$attempt", attempt), ("$mode", mode), ("$driver", driverRevision));
        command.ExecuteNonQuery();
    }

    public bool HasCalibrationVerification(WindowsQueue queue, PrintMode mode, string revision) =>
        HasReferenceVerification(queue, revision, mode.Key);

    public bool HasReferenceVerification(WindowsQueue queue, string revision, string? mode = null)
    {
        using var connection = Open();
        using var command = Command(connection, null, """
            SELECT 1 FROM calibration_attempts AS a JOIN calibration_modes AS m ON a.id=m.attempt
            WHERE a.queue=$queue AND a.driver=$driver AND a.port=$port AND a.state='Confirmed'
              AND ($mode IS NULL OR m.mode=$mode) AND m.driver_revision=$revision LIMIT 1
            """, ("$queue", queue.Name), ("$driver", queue.Driver), ("$port", queue.Port),
            ("$mode", (object?)mode ?? DBNull.Value), ("$revision", revision));
        return command.ExecuteScalar() is not null;
    }

    public void ReconcileCalibration()
    {
        foreach (var attempt in Calibrations())
        {
            if (attempt.State == "Prepared")
                UpdateCalibration(attempt, "FailedBeforeSubmit", null, "Bridge restarted before Windows submission intent.");
            else if (attempt.State == "Submitting")
                UpdateCalibration(attempt, "NeedsReview", attempt.WindowsJobId, "Bridge restarted after submission intent. Check the queue and output.");
        }
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var pragma = Command(connection, null, "PRAGMA synchronous=FULL");
            pragma.ExecuteNonQuery();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static bool Allowed(AttemptState state, AttemptState next) => (state, next) switch
    {
        (AttemptState.Accepted, AttemptState.Submitting or AttemptState.Cancelled) => true,
        (AttemptState.Submitting, AttemptState.Sent or AttemptState.NeedsReview) => true,
        (AttemptState.Sent or AttemptState.NeedsReview, AttemptState.Confirmed) => true,
        _ => false
    };

    private static Attempt Read(SqliteDataReader reader) => new(reader.GetString(0), Enum.Parse<AttemptState>(reader.GetString(1)),
        reader.GetInt64(2), reader.GetString(3), reader.GetString(4));

    private static void Event(SqliteConnection connection, SqliteTransaction transaction, Attempt attempt)
    {
        using var command = Command(connection, transaction, "INSERT INTO events(attempt,revision,state,evidence,utc) VALUES ($id,$revision,$state,$evidence,$utc)",
            ("$id", attempt.Id), ("$revision", attempt.Revision), ("$state", attempt.State.ToString()), ("$evidence", attempt.Evidence), ("$utc", attempt.Time));
        command.ExecuteNonQuery();
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Key, object Value)[] values)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
        return command;
    }
}
