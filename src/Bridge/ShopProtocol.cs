using System;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PaperBridge;

internal static class ShopProtocol
{
    private static readonly JsonSerializerOptions web = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
    private static readonly string[] common = ["iss", "aud", "iat", "exp", "jti", "kind", "installationId", "shopId",
        "origin", "keyFingerprint", "browserChallenge", "attemptId"];

    internal sealed record Reply(string Type, object Body);

    public static async Task<Reply> Handle(string type, System.Text.Json.JsonElement body, Pairing pairing, Pairing.Session session,
        PrintEngine? engine, CancellationToken token, bool preparationAllowed = true)
    {
        if (!pairing.IsCurrent(session)) return Fail("AUTH_REQUIRED", "Authenticate again to continue.");
        if (engine is null) return Fail("PRINT_ENGINE_OFFLINE", "The local print ledger is unavailable.");
        try
        {
            switch (type)
            {
                case "bridge.health":
                    return new("bridge.health", new { local = true, pause = engine.Paused, documentExtensions = DocumentPreparation.AcceptedExtensions });
                case "printers.list":
                    var printers = engine.Discover();
                    return new("printers.list", new { printers = printers.Take(100).Select(printer => new {
                        printerId = printer.Id, label = printer.Queue.Name, enabled = printer.Enabled, maintenance = printer.Maintenance,
                        status = printer.Queue.Status, blocking = printer.Queue.HasBlockingStatus, source = printer.Queue.Source,
                        observedAt = printer.Queue.Observed, windowsJobs = printer.Queue.Jobs
                    }) });
                case "printers.capabilities":
                    if (!body.TryGetProperty("printerId", out var printerId) || printerId.ValueKind != JsonValueKind.String)
                        return Fail("INVALID_REQUEST", "A printer id is required.");
                    var route = engine.Discover().SingleOrDefault(candidate => candidate.Id == printerId.GetString());
                    if (route is null) return Fail("PRINTER_UNAVAILABLE", "The requested queue is unavailable.");
                    var observed = await engine.Inventory.ReadProfile(route.Id, route.Queue, token).ConfigureAwait(false);
                    return new("printers.capabilities", new { printerId = route.Id, route.Enabled, route.Maintenance, observed.Forms, observed.Trays, observed.Colours,
                            observed.Sides, observed.Resolution, observed.PaperForms, driverVersion = observed.Version, observed.Observed, source = "Windows driver",
                            qualifiedModes = engine.VerifiedModes(route.Queue, observed.Version),
                            lastDeviceReport = engine.DeviceStatus(route.Queue.Name) });
                case "jobs.get":
                    if (!body.TryGetProperty("attemptId", out var requested) || !requested.TryGetGuid(out var attemptId))
                        return Fail("INVALID_REQUEST", "An attempt id is required.");
                    var prior = engine.Find(attemptId);
                    return prior?.Shop == session.Shop.ToString() ? Status("jobs.get", prior, engine, pairing) : Fail("JOB_UNAVAILABLE", "The attempt is unavailable.");
                case "jobs.submit":
                case "jobs.prepare":
                case "jobs.cancel":
                    return await Execute(type, body, pairing, session, engine, token, preparationAllowed).ConfigureAwait(false);
                default:
                    return Fail("INVALID_REQUEST", "This Bridge command is unsupported.");
            }
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException or ArgumentException or
            TimeoutException or System.ComponentModel.Win32Exception or System.Printing.PrintSystemException or Microsoft.Data.Sqlite.SqliteException)
        {
            return error is PrintQueueFullException ? new("error", new { code = "BRIDGE_BUSY", retryClass = "backoff", details = error.Message }) :
                error is PrintValidationException printValidation ? Fail(printValidation.Code, printValidation.Message) :
                error is TimeoutException ? Fail("PRINTER_TIMEOUT", "Windows has not reported the printer yet.") :
                error.Message == "IDEMPOTENCY_CONFLICT" ? Fail("IDEMPOTENCY_CONFLICT", "The existing attempt has different job settings.") :
                Fail("REQUEST_REJECTED", "The local station rejected the request. Check its printer setup, calibration, and queue.");
        }
    }

    private static async Task<Reply> Execute(string type, JsonElement body, Pairing pairing, Pairing.Session session, PrintEngine engine,
        CancellationToken token, bool preparationAllowed)
    {
        if (!body.EnumerateObject().Select(field => field.Name).SequenceEqual(["grant"]) || body.GetProperty("grant").ValueKind != JsonValueKind.String)
            return Fail("INVALID_REQUEST", "A single typed print grant is required.");
        var cancel = type == "jobs.cancel";
        var prepare = type == "jobs.prepare";
        var lease = prepare ? "prepareUntil" : "startBy";
        var verificationStart = Stopwatch.GetTimestamp();
        using var signed = await pairing.VerifyJobToken(body.GetProperty("grant").GetString()!, session,
            cancel ? "cancelPrint" : prepare ? "prepare" : "print").ConfigureAwait(false);
        BridgeTiming.Elapsed("verify-authorization", verificationStart);
        token.ThrowIfCancellationRequested();
        if (signed is null) return Fail("AUTH_REQUIRED", "A valid shop print grant is required.");
        var payload = signed.RootElement;
        var fields = cancel ? common : [.. common, "printerId", "orderId", "file", "options", lease];
        if (!payload.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal).SequenceEqual(fields.Order(StringComparer.Ordinal)) ||
            !payload.GetProperty("attemptId").TryGetGuid(out var id) || id == Guid.Empty)
            return Fail("INVALID_REQUEST", "The signed print grant does not match this Bridge contract.");
        if (cancel)
        {
            var requested = engine.Cancel(id, session.Shop.ToString());
            var record = engine.Find(id);
            return record?.Shop == session.Shop.ToString() ?
                new("jobs.cancel", new { requested, state = record.State }) : Fail("JOB_UNAVAILABLE", "The attempt is unavailable.");
        }
        if (!payload.GetProperty("orderId").TryGetGuid(out var order) || order == Guid.Empty ||
            payload.GetProperty("printerId").ValueKind != JsonValueKind.String ||
            !payload.GetProperty(lease).TryGetInt64(out var until) ||
            until < DateTimeOffset.UtcNow.ToUnixTimeSeconds() || until > DateTimeOffset.UtcNow.AddMinutes(prepare ? 5 : 30).ToUnixTimeSeconds())
            return Fail("INVALID_REQUEST", "The signed assignment or offline start lease is invalid.");
        var file = payload.GetProperty("file").Deserialize<AuthorizedFile>(web);
        var options = payload.GetProperty("options").Deserialize<PrintOptions>(web);
        if (file is null || options is null) return Fail("INVALID_REQUEST", "Document and print settings are required.");
        var printer = payload.GetProperty("printerId").GetString()!;
        if (prepare)
        {
            if (!preparationAllowed) return new("jobs.prepare", new { attemptId = id, state = "Busy" });
            try
            {
                var state = await Task.Run(() => engine.PrepareShop(id, session.Shop, order.ToString(), printer,
                    file, options, DateTimeOffset.FromUnixTimeSeconds(until), token), token).ConfigureAwait(false);
                return new("jobs.prepare", new { attemptId = id, state });
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return new("jobs.prepare", new { attemptId = id, state = "Unavailable" });
            }
            catch (Exception error) when (error is System.IO.IOException or System.Net.Http.HttpRequestException or System.Security.Cryptography.CryptographicException)
            {
                return Fail("PREPARATION_UNAVAILABLE", "The local document could not be prepared.");
            }
        }
        var job = await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            return engine.QueueShop(id, session.Shop, order.ToString(), printer, file, options, DateTimeOffset.FromUnixTimeSeconds(until));
        }, token).ConfigureAwait(false);
        return Status("jobs.accepted", job, engine, pairing);
    }

    private static Reply Status(string type, PrintJob job, PrintEngine engine, Pairing pairing)
    {
        var windows = engine.WindowsEvidence(job.Id);
        var payload = new { installationId = pairing.InstallationId, shopId = job.Shop, attemptId = job.Id, state = job.State,
            revision = job.Revision, observedAt = job.Time,
            windowsSpooler = windows is null ? null : new
            {
                observedAt = windows.ObservedAt, stale = windows.Stale, queueStatus = windows.QueueStatus, queueIssues = windows.QueueIssues,
                segments = windows.Segments.Select(segment => new { number = segment.Number, windowsId = segment.WindowsId,
                    status = segment.Status, pagesPrinted = segment.PagesPrinted, issues = segment.Issues })
            },
            failureCode = job.State == "FailedBeforeSubmit"
                ? new[] { "PAGE_COUNT_MISMATCH", "PAPER_SIZE_SUBSTITUTED", "MEDIA_MISMATCH", "UNSUPPORTED_PRINT_COMBINATION", "INVALID_TEXT_ENCODING" }
                    .FirstOrDefault(code => job.Evidence.StartsWith(code + ":", StringComparison.Ordinal))
                : null,
            segments = engine.Evidence(job.Id).Take(50).Select(segment => new {
                segment.Number, segment.FirstSheet, segment.LastSheet, segment.WindowsId, segment.State
            }).ToArray() };
        return new(type, new { status = payload, signedReceipt = pairing.SignReceipt(payload) });
    }

    private static Reply Fail(string code, string details) => new("error", new { code, retryClass = "operator", details });
}
