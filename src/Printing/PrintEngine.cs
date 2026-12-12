using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PaperBridge;

internal sealed record AuthorizedFile(string OriginUrl, string Extension, int PageCount, long Length, string Sha256);
internal sealed class PrintQueueFullException() : InvalidOperationException("Bridge is at capacity. Wait for an active print job to finish.");
internal sealed record PrinterRoute(string Id, WindowsQueue Queue, bool Enabled, bool Maintenance);

internal sealed class PrintEngine : IDisposable
{
    private static readonly HttpClient files = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, AutomaticDecompression = DecompressionMethods.None
    }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Ledger ledger;
    private readonly string data;
    private readonly string workRoot;
    private readonly Func<StationSettings> settings;
    private readonly Action changed;
    private readonly Func<CancellationToken, Task>? beforePreparation;
    private readonly PrinterLanes lanes = new(2);
    private readonly SubmissionOrder orderOfSubmission = new();
    private readonly SemaphoreSlim workspaces = new(2);
    internal PrinterInventory Inventory { get; }
    private readonly SpoolerMonitor spoolerMonitor;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> active = new();
    private readonly ConcurrentDictionary<string, DeviceReport> telemetry = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly PreparedCache preparedCache = new();
    private readonly SemaphoreSlim preparationSlot = new(1);
    private readonly object admission = new();
    public bool IsBusy => !active.IsEmpty;
    private volatile bool paused;
    public bool Paused { get => paused; set => paused = value; }
    public PrintJob? Find(Guid id) => ledger.FindDocument(id);
    public List<SegmentEvidence> Evidence(string id) => ledger.DocumentSegments(id);
    internal WindowsJobEvidence? WindowsEvidence(string id) => spoolerMonitor.Latest(id);
    public DeviceReport? DeviceStatus(string queue) => telemetry.GetValueOrDefault(queue);
    public void StoreDeviceStatus(string queue, DeviceReport report) => telemetry[queue] = report;
    public void ClearDeviceStatus(string queue) => telemetry.TryRemove(queue, out _);

    public async Task<CalibrationAttempt> PrintCalibration(WindowsQueue queue, PrintMode mode)
    {
        var destination = PrinterDestination.Resolve(queue, settings());
        using var lane = await lanes.Acquire(destination).ConfigureAwait(false);
        var current = settings();
        var inventory = Inventory.Snapshot;
        if (Paused || PrinterDestination.Resolve(queue, current) != destination ||
            current.InMaintenance(queue, inventory) || ledger.HasDestinationHold(queue, current, inventory))
            throw new InvalidOperationException("The station or selected printer is paused.");
        return await Task.Run(() => CalibrationJobs.SendMode(ledger, queue, mode)).ConfigureAwait(false);
    }

    public bool Cancel(Guid id, string shop)
    {
        lock (admission)
        {
            var job = ledger.FindDocument(id);
            if (job?.Shop != shop || !active.TryGetValue(id, out var execution)) return false;
            try { execution.Cancel(); return true; }
            catch (ObjectDisposedException) { return false; }
        }
    }

    public PrintEngine(Ledger ledger, string data, Func<StationSettings> settings, Action changed,
        Func<CancellationToken, Task>? beforePreparation = null)
    {
        this.ledger = ledger;
        this.data = data;
        this.settings = settings;
        this.changed = changed;
        this.beforePreparation = beforePreparation;
        workRoot = Path.GetFullPath(Path.Combine(data, "render-work"));
        Directory.CreateDirectory(workRoot);
        if ((File.GetAttributes(workRoot) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The print workspace cannot be redirected.");
        foreach (var leftover in Directory.EnumerateDirectories(workRoot))
            if (Guid.TryParseExact(Path.GetFileName(leftover), "N", out _)) Cleanup(leftover);
        ledger.ReconcileDocuments();
        Inventory = new();
        spoolerMonitor = new(ledger, stopping.Token);
    }

    public PrintJob QueueLocal(string path, WindowsQueue queue, PrintOptions options, LocalPrintApproval approval)
    {
        DocumentPreparation.RequireSupportedFormat(Path.GetExtension(path));
        var id = Guid.NewGuid();
        return Queue(id, "", queue, options, null, Path.GetFullPath(path), DateTimeOffset.UtcNow.AddMinutes(30), id.ToString(), "", approval);
    }

    internal async Task<LocalDocumentCheck> InspectLocal(string source, PrintOptions options)
    {
        DocumentPreparation.RequireSupportedFormat(Path.GetExtension(source));
        var stamp = LocalFileStamp.Read(source);
        var work = Path.Combine(workRoot, Guid.NewGuid().ToString("N"));
        try
        {
            if (new DriveInfo(Path.GetPathRoot(data)!).AvailableFreeSpace < 2L * 1024 * 1024 * 1024)
                throw new InvalidOperationException("Free up at least 2 GiB on the Bridge data drive to check this file.");
            CreatePrivateWorkspace(work);
            var (local, digest) = await CopyLocalFile(source, work, stamp, stopping.Token).ConfigureAwait(false);
            var document = await DocumentPreparation.RunWorker(local, work, options, stopping.Token).ConfigureAwait(false);
            RemoveScratchFile(local);
            using var original = System.Drawing.Image.FromFile(DocumentPreparation.PagePath(work, document.Pages[0].Number));
            var scale = Math.Min(1.0, 440d / Math.Max(original.Width, original.Height));
            using var thumbnail = new System.Drawing.Bitmap(original,
                Math.Max(1, (int)(original.Width * scale)), Math.Max(1, (int)(original.Height * scale)));
            using var preview = new MemoryStream();
            thumbnail.Save(preview, System.Drawing.Imaging.ImageFormat.Png);
            return new(new(stamp, digest, document.PageCount), document, LocalPrintCheck.PageSummary(document, options), preview.ToArray());
        }
        finally { Cleanup(work); }
    }

    internal IReadOnlyList<LocalPrinterCheck> CheckLocalPrinters(IReadOnlyList<WindowsQueue> queues, WindowsQueue? selected,
        PrintOptions options, PreparedDocument document, CancellationToken token)
    {
        var station = settings();
        var results = new List<LocalPrinterCheck>();
        var candidates = LocalPrintCheck.Candidates(queues, queue => !station.InMaintenance(queue, queues)).ToArray();
        var ordered = candidates.OrderByDescending(queue => queue.Name == selected?.Name).Take(8);
        if (selected is not null && !candidates.Any(queue => queue.Name == selected.Name))
            results.Add(new(selected, "This queue is no longer available, reports a fault, or is under maintenance."));
        foreach (var queue in ordered)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (ledger.HasDestinationHold(queue, station, queues))
                    throw new InvalidOperationException("Resolve the preceding uncertain job on this printer.");
                var policy = station.PaperRouting.GetValueOrDefault(queue.Name);
                var segments = PlanLocalMedia(queue, options, document, policy);
                _ = Preflight(queue, segments, document);
                results.Add(new(queue, null, LocalPrintCheck.PageSummary(document, options, segments, policy)));
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or System.Printing.PrintSystemException or
                System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                results.Add(new(queue, error is InvalidOperationException ? error.Message : "Windows could not validate this printer."));
            }
        }
        return results;
    }

    public PrintJob QueueShop(Guid id, Guid shop, string order, string printerId, AuthorizedFile file, PrintOptions options, DateTimeOffset startBy)
    {
        ValidateFile(file);
        var path = new Uri(file.OriginUrl);
        var intent = JobIntent(order, printerId, file, options);
        var existing = ledger.FindDocument(id);
        if (existing is not null)
        {
            if (existing.Shop != shop.ToString() || existing.Intent != intent) throw new InvalidOperationException("IDEMPOTENCY_CONFLICT");
            return existing;
        }
        DocumentPreparation.RequireSupportedFormat(file.Extension);
        var lookup = Stopwatch.GetTimestamp();
        var route = Discover().SingleOrDefault(route => route.Id == printerId)
            ?? throw new InvalidOperationException("The requested Windows printer is unavailable.");
        BridgeTiming.Elapsed("route-lookup", lookup);
        if (!route.Enabled || route.Maintenance) throw new InvalidOperationException("This shop printer is disabled or under maintenance.");
        return Queue(id, shop.ToString(), route.Queue, options, file, path.AbsoluteUri, startBy, intent, order);
    }

    private static string JobIntent(string order, string printerId, AuthorizedFile file, PrintOptions options) =>
        Hash(JsonSerializer.Serialize(new { order, printerId, file.Extension, file.PageCount, file.Length, file.Sha256, options }));

    internal async Task<string> PrepareShop(Guid id, Guid shop, string order, string printerId, AuthorizedFile file,
        PrintOptions options, DateTimeOffset until, CancellationToken token)
    {
        ValidateFile(file);
        DocumentPreparation.RequireSupportedFormat(file.Extension);
        _ = options.Plan(file.PageCount);
        var key = CacheKey(shop.ToString(), id, JobIntent(order, printerId, file, options), file);
        if (Paused || ledger.FindDocument(id) is not null) return "Unavailable";
        if (preparedCache.Contains(key)) return "Prepared";
        if (!await preparationSlot.WaitAsync(0, token).ConfigureAwait(false)) return "Busy";
        if (!workspaces.Wait(0))
        {
            preparationSlot.Release();
            return "Busy";
        }
        var work = Path.Combine(workRoot, Guid.NewGuid().ToString("N"));
        try
        {
            if (beforePreparation is not null) await beforePreparation(token).ConfigureAwait(false);
            if (new DriveInfo(Path.GetPathRoot(data)!).AvailableFreeSpace < 3L * 1024 * 1024 * 1024) return "Unavailable";
            var route = Discover().SingleOrDefault(candidate => candidate.Id == printerId);
            if (route is null || !route.Enabled || route.Maintenance || route.Queue.HasBlockingStatus) return "Unavailable";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, stopping.Token);
            var remaining = until - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return "Unavailable";
            deadline.CancelAfter(remaining);
            CreatePrivateWorkspace(work);
            var path = Path.Combine(work, "document" + file.Extension);
            await Download(file, path, until, deadline.Token).ConfigureAwait(false);
            var document = await DocumentPreparation.RunWorker(path, work, options, deadline.Token, requireUtf8: true).ConfigureAwait(false);
            RemoveScratchFile(path);
            if (document.PageCount != file.PageCount) return "PageCountMismatch";
            var paperPolicy = RelevantPaperPolicy(settings(), route.Queue, options.Mode, shop: true);
            Preflight(route.Queue, PlanDashboardMedia(route.Queue, options, document.PageCount, paperPolicy), document);
            if (!deadline.IsCancellationRequested && preparedCache.Store(key, until, document, work)) return "Prepared";
            return "Unavailable";
        }
        finally
        {
            Cleanup(work);
            workspaces.Release();
            preparationSlot.Release();
        }
    }

    private static string CacheKey(string shop, Guid id, string intent, AuthorizedFile file) =>
        $"{shop}/{id:D}/{intent}/{Hash(file.OriginUrl)}";

    public IReadOnlyList<PrinterRoute> Discover()
    {
        var local = settings();
        var inventory = Inventory.Snapshot;
        return inventory.Where(NativePrint.IsPhysical).Select(queue => new PrinterRoute(
            Hash($"{queue.Name}\n{queue.Driver}\n{queue.Port}"), queue, local.ShopPrinters.Contains(queue.Name),
            local.InMaintenance(queue, inventory))).ToArray();
    }

    private PrintJob Queue(Guid id, string shop, WindowsQueue target, PrintOptions options, AuthorizedFile? file,
        string source, DateTimeOffset startBy, string intent, string order, LocalPrintApproval? approval = null)
    {
        options.Mode.Validate();
        if (Paused || stopping.IsCancellationRequested) throw new InvalidOperationException("The local print station is paused.");
        var local = settings();
        var inventory = Inventory.Snapshot;
        var destination = PrinterDestination.Resolve(target, local);
        if (ledger.HasDestinationHold(target, local, inventory)) throw new InvalidOperationException("Review the preceding uncertain job on this printer.");
        if (!NativePrint.IsPhysical(target) || local.InMaintenance(target, inventory) || target.HasBlockingStatus)
            throw new InvalidOperationException("Choose an available physical printer.");
        if (file is not null) options.Plan(file.PageCount);
        var context = new PrintJobContext(order, file?.Sha256 ?? approval?.Sha256, JsonSerializer.Serialize(options));
        lock (admission)
        {
            if (stopping.IsCancellationRequested) throw new InvalidOperationException("The local print station is stopping.");
            if (active.Count >= 24 && ledger.FindDocument(id) is null)
                throw new PrintQueueFullException();
            var started = Stopwatch.GetTimestamp();
            var accepted = ledger.AcceptDocument(id, shop, target.Name, intent, context, destination);
            BridgeTiming.Elapsed("durable-admission", started);
            if (accepted.Created)
            {
                var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                active[id] = cancellation;
                var ticket = orderOfSubmission.Reserve(destination);
                // Enqueue workspace reservations in admission order. Later
                // prepared documents cannot exhaust the budget ahead of an earlier one.
                var workspace = workspaces.WaitAsync(cancellation.Token);
                var paperPolicy = RelevantPaperPolicy(local, target, options.Mode, shop: file is not null);
                changed();
                _ = Task.Run(() => Execute(accepted.Job, target, options, file, source, startBy, destination,
                    approval, ticket, workspace, paperPolicy, cancellation.Token));
            }
            return accepted.Job;
        }
    }

    private async Task Execute(PrintJob job, WindowsQueue target, PrintOptions options, AuthorizedFile? file, string source, DateTimeOffset startBy,
        string destination, LocalPrintApproval? approval, SubmissionOrder.Ticket order, Task reservation,
        PrinterPaperRouting? paperPolicy, CancellationToken token)
    {
        var id = Guid.Parse(job.Id);
        var work = Path.Combine(workRoot, id.ToString("N"));
        var entered = false;
        var ownsWorkspace = false;
        IDisposable? lane = null;
        try
        {
            await reservation.ConfigureAwait(false);
            ownsWorkspace = true;
            if (Paused || DateTimeOffset.UtcNow >= startBy) throw new InvalidOperationException("The job is paused or its start authorization expired.");
            var drive = new DriveInfo(Path.GetPathRoot(data)!);
            if (drive.AvailableFreeSpace < 2L * 1024 * 1024 * 1024)
                throw new InvalidOperationException("The print drive needs at least 2 GiB free for the reserve and rendered pages.");
            job = ledger.UpdateDocument(job, "Preparing", "Preparing documents and checking printer settings.");
            changed();
            CreatePrivateWorkspace(work);
            PreparedDocument? document = null;
            if (file is not null)
            {
                var cacheKey = CacheKey(job.Shop, id, job.Intent, file);
                var cacheStart = Stopwatch.GetTimestamp();
                if (preparedCache.Contains(cacheKey) && await CheckFileTicket(file, token).ConfigureAwait(false) &&
                    DateTimeOffset.UtcNow < startBy)
                    document = preparedCache.Take(cacheKey, work);
                BridgeTiming.Elapsed(document is null ? "cache-miss" : "cache-hit", cacheStart);
                if (document is null)
                {
                    var local = Path.Combine(work, "document" + file.Extension);
                    await Download(file, local, startBy, token).ConfigureAwait(false);
                    source = local;
                }
            }
            else
            {
                if (approval is null) throw new InvalidOperationException("Check the local file first.");
                var (local, digest) = await CopyLocalFile(source, work, approval.Stamp, token).ConfigureAwait(false);
                if (digest != approval.Sha256) throw new InvalidOperationException("This file changed. Check it again before printing.");
                source = local;
            }
            var renderStart = Stopwatch.GetTimestamp();
            if (document is null)
            {
                document = await DocumentPreparation.RunWorker(source, work, options, token, requireUtf8: file is not null).ConfigureAwait(false);
                RemoveScratchFile(source);
                BridgeTiming.Elapsed("render", renderStart);
            }
            if (file is not null && file.PageCount != document.PageCount)
                throw new InvalidOperationException("PAGE_COUNT_MISMATCH: The rendered page count differs from the approved order.");
            if (approval is not null && approval.PageCount != document.PageCount)
                throw new InvalidOperationException("PAGE_COUNT_MISMATCH: The rendered page count changed. Check the local document again.");
            var prepared = document.Pages.ToDictionary(page => page.Number);
            var waiting = Stopwatch.GetTimestamp();
            await order.WaitAsync(token).ConfigureAwait(false);
            lane = await lanes.Acquire(destination, token).ConfigureAwait(false);
            BridgeTiming.Elapsed("destination-wait", waiting);
            var inventory = Inventory.Snapshot;
            var driverCheck = Stopwatch.GetTimestamp();
            var current = RevalidateDestination();
            var segments = file is null ? PlanLocalMedia(current, options, document, paperPolicy) :
                PlanDashboardMedia(current, options, document.PageCount, paperPolicy);
            var modes = Preflight(current, segments, document);
            BridgeTiming.Elapsed("driver-validation", driverCheck);
            var lastUse = new Dictionary<int, int>();
            for (var index = 0; index < segments.Count; index++)
                foreach (var sheet in segments[index].Sheets)
                {
                    lastUse[sheet.Front.Number] = index;
                    if (sheet.Back is { } back) lastUse[back.Number] = index;
                }
            for (var index = 0; index < segments.Count; index++)
            {
                var latest = settings();
                if (Paused || DateTimeOffset.UtcNow >= startBy || PrinterDestination.Resolve(target, latest) != destination ||
                    latest.InMaintenance(target, inventory) || MediaPolicyChanged(latest) ||
                    file is not null && !latest.ShopPrinters.Contains(target.Name))
                    throw new InvalidOperationException("The print station, printer, or authorization changed before another segment.");
                token.ThrowIfCancellationRequested();
                var segment = segments[index];
                var ordinal = index + 1;
                var marker = $"PaperBridge {job.Id} segment {ordinal}";
                var (driver, correction, backCorrection) = modes[segment.Mode];
                var pages = segment.Sheets.SelectMany(sheet => sheet.Front.Binding == Binding.Simplex
                    ? new Page?[] { sheet.Front } : [sheet.Front, sheet.Back]).ToArray();
                var sides = pages.Select((page, side) =>
                {
                    if (page is null) return null;
                    var sideAdjustment = segment.Mode.Binding != Binding.Simplex && side % 2 == 1 ? backCorrection : correction;
                    var area = NativePrint.Placement(driver.Geometry, prepared[page.Number], segment.Mode.Scale, sideAdjustment);
                    return new SpoolWorker.Side(page.Number, area.X, area.Y, area.Width, area.Height);
                }).ToArray();
                await SpoolWorker.Submit(work, ordinal, target.Name, driver, marker, segment.Mode.Ink, sides,
                    () =>
                    {
                        lock (admission)
                        {
                            token.ThrowIfCancellationRequested();
                            var effective = settings();
                            if (Paused || DateTimeOffset.UtcNow >= startBy || PrinterDestination.Resolve(target, effective) != destination ||
                                effective.InMaintenance(target, Inventory.Snapshot) || MediaPolicyChanged(effective) ||
                                file is not null && !effective.ShopPrinters.Contains(target.Name))
                                throw new InvalidOperationException("The printer policy or authorization changed before submission.");
                            job = ledger.BeginSegment(job, ordinal, segment, marker);
                            entered = true;
                        }
                        changed();
                    },
                    idFromWindows => ledger.RecordSegmentId(job, ordinal, idFromWindows), token, current).ConfigureAwait(false);
                ledger.FinishSegment(job, ordinal);
                foreach (var side in sides)
                    if (side is not null && lastUse[side.Page] == index)
                        RemoveScratchFile(DocumentPreparation.PagePath(work, side.Page));
            }
            var settlement = Stopwatch.GetTimestamp();
            ledger.UpdateDocument(job, "SentToWindows", "Windows accepted all segments. Physical output has no device confirmation.");
            BridgeTiming.Elapsed("ledger-settlement", settlement);
        }
        catch (Exception failure)
        {
            var reason = file is null && failure is ArgumentException or InvalidOperationException ? failure.Message :
                entered ? "Check the original Windows jobs and sheets before attempting a reprint." :
                failure is InvalidOperationException or ArgumentException ? failure.Message : $"Preparation failed ({failure.GetType().Name}).";
            if (failure is OperationCanceledException && !entered) reason = "Cancelled before Windows submission.";
            try { ledger.UpdateDocument(job, entered ? "NeedsReview" : failure is OperationCanceledException ? "CancelledBeforeSubmit" : "FailedBeforeSubmit", reason); }
            catch (Exception storageFailure) when (storageFailure is IOException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
            {
                Paused = true;
            }
        }
        finally
        {
            Cleanup(work);
            lane?.Dispose();
            order.Dispose();
            if (ownsWorkspace) workspaces.Release();
            if (active.TryRemove(id, out var execution)) execution.Dispose();
            changed();
        }

        bool MediaPolicyChanged(StationSettings station) =>
            !ReferenceEquals(paperPolicy, RelevantPaperPolicy(station, target, options.Mode, shop: file is not null));

        WindowsQueue RevalidateDestination()
        {
            token.ThrowIfCancellationRequested();
            var station = settings();
            if (Paused || DateTimeOffset.UtcNow >= startBy || PrinterDestination.Resolve(target, station) != destination ||
                station.InMaintenance(target, Inventory.Snapshot) || MediaPolicyChanged(station) ||
                ledger.HasDestinationHold(target, station, Inventory.Snapshot) ||
                file is not null && !station.ShopPrinters.Contains(target.Name))
                throw new InvalidOperationException("The exact printer, printer policy, or authorization is no longer available.");
            var actual = WindowsQueues.ReadQueue(target.Name);
            if (actual.Name != target.Name || actual.Driver != target.Driver || actual.Port != target.Port ||
                actual.HasBlockingStatus || !NativePrint.IsPhysical(actual))
                throw new InvalidOperationException("The selected printer changed or reports a blocking fault.");
            return actual;
        }
    }

    private static async Task<bool> CheckFileTicket(AuthorizedFile file, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var request = new HttpRequestMessage(HttpMethod.Head, file.OriginUrl);
        try
        {
            using var response = await files.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength == file.Length;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
    }

    public void Dispose()
    {
        lock (admission) stopping.Cancel();
        spoolerMonitor.DrainLedgerReads();
        Inventory.Dispose();
        preparedCache.Dispose();
    }

    private static async Task<(string Path, string Sha256)> CopyLocalFile(string source, string work, LocalFileStamp expected, CancellationToken token)
    {
        var local = Path.Combine(work, "document" + Path.GetExtension(source).ToLowerInvariant());
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        if (LocalFileStamp.Read(source) != expected)
            throw new InvalidOperationException("This file changed. Check it again before printing.");
        using var output = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var copied = await CopyBounded(input, output, expected.Length, hash, token).ConfigureAwait(false);
        if (copied != expected.Length || LocalFileStamp.Read(source) != expected)
            throw new InvalidOperationException("This file changed. Check it again before printing.");
        return (local, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    private static IReadOnlyList<PrintSegment> PlanLocalMedia(WindowsQueue queue, PrintOptions options, PreparedDocument document,
        PrinterPaperRouting? policy)
    {
        var segments = PaperRouting.Plan(options, document, policy);
        return VerifyMappedTrays(queue, segments, policy);
    }

    internal static IReadOnlyList<PrintSegment> PlanDashboardMedia(WindowsQueue queue, PrintOptions options, int pageCount,
        PrinterPaperRouting? policy)
    {
        var tray = PaperRouting.DashboardTray(options.Mode, policy);
        if (tray is null) return options.PlanSegments(pageCount);
        var routed = options with { Mode = options.Mode with { Tray = tray.Key } };
        return VerifyMappedTrays(queue, routed.PlanSegments(pageCount), policy);
    }

    private static PrinterPaperRouting? RelevantPaperPolicy(StationSettings station, WindowsQueue queue, PrintMode mode, bool shop)
    {
        var policy = station.PaperRouting.GetValueOrDefault(queue.Name);
        return !shop || PaperRouting.DashboardTray(mode, policy) is not null ? policy : null;
    }

    private static IReadOnlyList<PrintSegment> VerifyMappedTrays(WindowsQueue queue, IReadOnlyList<PrintSegment> segments,
        PrinterPaperRouting? policy)
    {
        if (policy is not null)
        {
            if (!policy.Matches(queue, DriverProfiles.Version(queue)))
                throw new PrintValidationException("MEDIA_MISMATCH", "Review the tray mappings after the Windows printer or driver changed.");
            var usedTrays = segments.Select(segment => segment.Mode.Tray).Distinct();
            var mappedTrays = policy.Routes.Select(route => route.Tray).Where(tray => usedTrays.Contains(tray.Key)).Distinct().ToArray();
            if (mappedTrays.Length > 0 && !mappedTrays.All(DriverProfiles.ReadPaperTrays(queue).Contains))
                throw new PrintValidationException("MEDIA_MISMATCH", "A configured tray changed or disappeared. Review the tray mappings.");
        }
        return segments;
    }

    private Dictionary<PrintMode, (NativePrint.DriverMode, PhysicalAdjustment, PhysicalAdjustment)> Preflight(
        WindowsQueue target, IReadOnlyList<PrintSegment> segments, PreparedDocument document)
    {
        var prepared = document.Pages.ToDictionary(page => page.Number);
        var modes = new Dictionary<PrintMode, (NativePrint.DriverMode, PhysicalAdjustment, PhysicalAdjustment)>();
        var revision = settings().MediaCalibrations.Values.Any(profile => profile.Queue == target.Name &&
            profile.Driver == target.Driver && profile.Port == target.Port) ? DriverProfiles.Read(target).Version : "Unavailable";
        foreach (var mode in segments.Select(segment => segment.Mode).Distinct())
        {
            var calibration = CalibrationFor(target, revision, mode);
            var front = calibration?.Adjustment ?? new PhysicalAdjustment();
            modes.Add(mode, (NativePrint.ReadMode(target, mode), front, calibration?.BackAdjustment ?? front));
        }
        foreach (var segment in segments)
        {
            var (driver, correction, backCorrection) = modes[segment.Mode];
            foreach (var sheet in segment.Sheets)
            {
                _ = NativePrint.Placement(driver.Geometry, prepared[sheet.Front.Number], segment.Mode.Scale, correction);
                if (sheet.Back is not null)
                    _ = NativePrint.Placement(driver.Geometry, prepared[sheet.Back.Number], segment.Mode.Scale, backCorrection);
            }
        }
        return modes;
    }

    public MediaCalibration? CalibrationFor(WindowsQueue queue, string revision, PrintMode mode)
    {
        return settings().MediaCalibrations.TryGetValue(MediaCalibration.Key(queue.Name, mode), out var saved) &&
            saved.Driver == queue.Driver && saved.Port == queue.Port && saved.DriverVersion == revision && revision != "Unavailable" ? saved : null;
    }

    public PrintMode[] VerifiedModes(WindowsQueue queue, string revision) =>
        settings().MediaCalibrations.Values.Where(profile => profile.Queue == queue.Name && profile.Driver == queue.Driver &&
            profile.Port == queue.Port && profile.DriverVersion == revision && revision != "Unavailable")
            .Select(profile => profile.Mode).Take(100).ToArray();

    private static void ValidateFile(AuthorizedFile file)
    {
        if (!Uri.TryCreate(file.OriginUrl, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            !Loopback.IsPaperPrintOrigin(url.GetLeftPart(UriPartial.Authority)) || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
            url.Query.Length != 0 || url.Fragment.Length != 0 ||
            !System.Text.RegularExpressions.Regex.IsMatch(url.AbsolutePath, @"\A/api/public/print-file/[a-f0-9]{64}\.[a-z0-9]{1,5}\z") ||
            string.IsNullOrEmpty(file.Extension) || file.Extension[0] != '.' ||
            !url.AbsolutePath.EndsWith(file.Extension, StringComparison.Ordinal) ||
            file.PageCount is < 1 or > 500 || file.Length is < 1 or > DocumentPreparation.MaxInputBytes ||
            !System.Text.RegularExpressions.Regex.IsMatch(file.Sha256, @"\A[a-f0-9]{64}\z"))
            throw new InvalidOperationException("The signed file reference is invalid.");
    }

    private static async Task Download(AuthorizedFile file, string destination, DateTimeOffset startBy, CancellationToken cancellationToken)
    {
        ValidateFile(file);
        DocumentPreparation.RequireSupportedFormat(file.Extension);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var remaining = startBy - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) throw new InvalidOperationException("The print start authorization expired.");
        deadline.CancelAfter(remaining < TimeSpan.FromMinutes(2) ? remaining : TimeSpan.FromMinutes(2));
        try
        {
            for (var retry = 0; ; retry++)
            {
                try
                {
                    await DownloadOnce(file, destination, deadline.Token).ConfigureAwait(false);
                    return;
                }
                catch (HttpRequestException error) when (retry < 2 &&
                    (error.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                    (int?)error.StatusCode >= 500))
                {
                    File.Delete(destination);
                    await Task.Delay(TimeSpan.FromSeconds(1 << retry), deadline.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException("The file could not be downloaded within its authorized time.");
        }
    }

    private static async Task DownloadOnce(AuthorizedFile file, string destination, CancellationToken token)
    {
        var transfer = Stopwatch.GetTimestamp();
        BridgeTiming.Elapsed("download-start", transfer);
        using var response = await files.GetAsync(file.OriginUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is long length && length != file.Length)
            throw new InvalidOperationException("The PaperPrint file ticket expired or the server returned unexpected content.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        var bytes = await CopyBounded(input, output, file.Length, hash, token).ConfigureAwait(false);
        BridgeTiming.Elapsed("download-finished", transfer);
        var verification = Stopwatch.GetTimestamp();
        if (bytes != file.Length || Convert.ToHexStringLower(hash.GetHashAndReset()) != file.Sha256)
            throw new InvalidOperationException("The downloaded bytes do not match the approved document.");
        BridgeTiming.Elapsed("hash-verified", verification);
    }

    private static async Task<long> CopyBounded(Stream input, Stream output, long max, IncrementalHash? hash, CancellationToken token)
    {
        var buffer = new byte[81920];
        long bytes = 0;
        while (await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) is int read && read > 0)
        {
            bytes += read;
            if (bytes > max) throw new InvalidOperationException("Document exceeded the approved byte limit.");
            hash?.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        return bytes;
    }

    private static void CreatePrivateWorkspace(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("Cannot identify the current Windows user.");
        var descriptor = new DirectorySecurity();
        descriptor.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        descriptor.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        FileSystemAclExtensions.CreateDirectory(descriptor, path);
    }

    private void Cleanup(string path)
    {
        var resolved = Path.GetFullPath(path);
        if (Path.GetDirectoryName(resolved) != workRoot || !Guid.TryParseExact(Path.GetFileName(resolved), "N", out _)) return;
        try { if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void RemoveScratchFile(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static string Hash(string input) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
}
