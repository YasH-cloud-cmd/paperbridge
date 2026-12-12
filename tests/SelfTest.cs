using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PaperBridge;

internal static class SelfTest
{
    private static readonly List<string> measurements = [];
    public static int Run(string[] args)
    {
        var reportIndex = Array.IndexOf(args, "--self-test") + 1;
        if (reportIndex >= args.Length) return 2;
        var path = args[reportIndex];
        try
        {
            VerifyUi(args);
            RunChecks().GetAwaiter().GetResult();
            File.WriteAllLines(path, new[] {
                "PASS: Local file inspection and preview, portable startup guard, recovery beyond recent history, shaped UTF-8/UTF-16 text, PDF/JPEG/PNG preparation, Office gate, tray policy, Windows spooler evidence, and canonical and www origin-bound WebSocket grants."
            }.Concat(measurements));
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(path, error.ToString());
            return 1;
        }
    }

    private static void VerifyUi(string[] args)
    {
        var folder = Directory.CreateTempSubdirectory("paperbridge-ui-test-");
        try
        {
            BridgeSetup.WriteShortcut(folder.FullName, Environment.ProcessPath!);
            var shortcut = Path.Combine(folder.FullName, "PaperBridge.lnk");
            Check(File.Exists(shortcut) && new FileInfo(shortcut).Length > 0, "Create the installed app's Desktop shortcut");
            var registration = StationStartup.Registration;
            MustThrow<InvalidOperationException>(() => StationStartup.Set(true, Path.Combine(folder.FullName, "missing.exe")));
            Check(StationStartup.Registration == registration, "Portable startup cannot register a missing installation");
            using var station = new StationHost(folder.FullName, System.Windows.Threading.Dispatcher.CurrentDispatcher);
            Check(Application.Current.MainWindow is null && station.Engine is not null, "Engine can initialize without constructing a window");
            var status = new StatusWindow(station, () => {});
            var statusSurface = (FrameworkElement)status.Content;
            Check(statusSurface is System.Windows.Controls.StackPanel,
                "Default desktop screen presents station status and pairing");
            foreach (var dpi in new[] { 96, 144, 192 })
            {
                statusSurface.Measure(new System.Windows.Size(460, 300));
                statusSurface.Arrange(new System.Windows.Rect(0, 0, 460, 300));
                statusSurface.UpdateLayout();
                var bitmap = new RenderTargetBitmap(460 * dpi / 96, 300 * dpi / 96, dpi, dpi, PixelFormats.Pbgra32);
                bitmap.Render(statusSurface);
                Check(bitmap.PixelWidth >= 460, $"Status window renders at {dpi * 100 / 96}%");
            }
            status.Close();
            var window = new MainWindow(station);
            Check(window.Navigation.Items.OfType<System.Windows.Controls.ListBoxItem>().Any(item =>
                Equals(item.Tag, "5") && item.Visibility == Visibility.Visible), "Print documents is accessible from diagnostics");
            window.ShowPage(4);
            Check(window.Views.SelectedIndex == 4, "Diagnostics opens its connection and support view");
            var surface = (FrameworkElement)window.Content;
            var suite = Array.IndexOf(args, "--capture-suite");
            if (suite >= 0 && suite + 1 < args.Length)
            {
                var output = args[suite + 1];
                Directory.CreateDirectory(output);
                CaptureSuite("empty");
                window.AddPreviewFixtures();
                CaptureSuite("fixture");

                void CaptureSuite(string state)
                {
                    foreach (var (page, name) in new[] { (1, "printers"), (5, "print-settings"), (6, "live-queue"), (3, "recovery") })
                    {
                        window.ShowPage(page);
                        foreach (var dpi in new[] { 96, 144 })
                        {
                            surface.Measure(new System.Windows.Size(850, 600));
                            surface.Arrange(new System.Windows.Rect(0, 0, 850, 600));
                            surface.UpdateLayout();
                            var bitmap = new RenderTargetBitmap(850 * dpi / 96, 600 * dpi / 96, dpi, dpi, PixelFormats.Pbgra32);
                            bitmap.Render(surface);
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(bitmap));
                            using var file = File.Create(Path.Combine(output, $"{name}-{state}-{dpi * 100 / 96}.png"));
                            encoder.Save(file);
                        }
                    }
                }
            }
            window.CreateSampleForTest();
            for (var index = 0; index < 7; index++)
            {
                window.ShowPage(index);
                Check(window.Views.SelectedIndex == index, "WPF page selection");
                surface.Measure(new System.Windows.Size(1130, 710));
                surface.Arrange(new System.Windows.Rect(0, 0, 1130, 710));
                surface.UpdateLayout();
                if (index != 5) continue;
                var screenshot = Array.IndexOf(args, "--capture-overview");
                if (screenshot < 0 || screenshot + 1 >= args.Length) continue;
                var bitmap = new RenderTargetBitmap(1130, 710, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(surface);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var stream = File.Create(args[screenshot + 1]);
                encoder.Save(stream);
            }
            window.Close();
            VerifyOldRecoveryJob(station);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static void VerifyOldRecoveryJob(StationHost station)
    {
        var ledger = station.Ledger!;
        var queue = new WindowsQueue("Held printer fixture", "Test", "USB001", "Fixture", "Fixture", DateTimeOffset.UtcNow);
        var settings = StationSettings.Empty();
        var original = ledger.AcceptDocument(Guid.NewGuid(), "", queue.Name, "fixture",
            destination: PrinterDestination.Resolve(queue, settings)).Job;
        var held = ledger.UpdateDocument(original, "NeedsReview", "Fixture output could not be confirmed.");
        for (var index = 0; index < 150; index++)
        {
            var recent = ledger.AcceptDocument(Guid.NewGuid(), "", "Independent printer fixture", "fixture").Job;
            ledger.UpdateDocument(recent, "Confirmed", "Fixture completed.");
        }
        Check(ledger.Documents().Count == 150 && ledger.Documents().All(job => job.Id != held.Id) &&
            ledger.HasDestinationHold(queue, settings, [queue]), "Older unresolved job falls outside history and still holds its printer");
        var window = new MainWindow(station);
        try
        {
            window.ShowPage(3);
            Check(window.RecoveryJobs.Items.OfType<PrintJob>().Any(job => job.Id == held.Id),
                "Recovery displays an unresolved job beyond the history limit");
            window.ShowPage(6);
            window.QueueStateFilter.SelectedItem = "NeedsReview";
            Check(window.DocumentJobs.Items.OfType<PrintJob>().Any(job => job.Id == held.Id),
                "The NeedsReview queue filter also displays old unresolved jobs");
            ledger.UpdateDocument(held, "OperatorClosed", "Fixture reconciled.");
            Check(ledger.UnresolvedDocuments().All(job => job.Id != held.Id) &&
                !ledger.HasDestinationHold(queue, settings, [queue]), "Reconciling the old job releases the original hold");
        }
        finally { window.Close(); }
    }

    private static async Task RunChecks()
    {
        using (var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var config = new SignerConfiguration("fixture", signer.ExportSubjectPublicKeyInfoPem());
            using var imported = config.OpenPublicKey();
            Check(imported.ExportSubjectPublicKeyInfo().SequenceEqual(signer.ExportSubjectPublicKeyInfo()), "Installer public key");
            MustThrow<InvalidOperationException>(() => (config with { PublicKeyPem = signer.ExportPkcs8PrivateKeyPem() }).OpenPublicKey());
        }
        Check(MainWindow.ListenerBackoff(1) == TimeSpan.FromSeconds(2) &&
            MainWindow.ListenerBackoff(int.MaxValue) == TimeSpan.FromSeconds(60), "Fixed port retry remains bounded");
        Check(SignerConfiguration.DownloadTimeout == TimeSpan.FromSeconds(15), "Signer download allows a bounded slow connection");
        var order = new SubmissionOrder();
        using var first = order.Reserve("PORT:UTF8-α");
        using var cancelled = order.Reserve("port:utf8-α");
        using var last = order.Reserve("PORT:UTF8-α");
        using var other = order.Reserve("PORT:USB002");
        await first.WaitAsync(CancellationToken.None);
        await other.WaitAsync(CancellationToken.None);
        cancelled.Dispose();
        var waiting = last.WaitAsync(CancellationToken.None);
        Check(!waiting.IsCompleted, "Cancelled reservation cannot let a later alias overtake an active one");
        first.Dispose();
        await waiting.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        foreach (var installed in WindowsQueues.Discover())
        {
            var details = WindowsQueues.ReadQueue(installed.Name);
            Check(details.Name == installed.Name && details.Port == installed.Port && details.Driver == installed.Driver,
                "Per-queue hydration preserves the V1 queue, driver and port tuple");
        }
        var pages = Enumerable.Range(1, 5).Select(i => new Page(i, Ink.Mono, i <= 3 ? Binding.LongEdge : Binding.Simplex)).ToArray();
        var layout = SheetPlan.Build(5, pages, 2);
        Check(layout.Select(sheet => sheet.Layout).SequenceEqual(["1, 2", "3, blank", "4", "5", "1, 2", "3, blank", "4", "5"]), "Duplex grouping and collation");
        MustThrow<InvalidOperationException>(() => SheetPlan.Build(2, [new(1, Ink.Mono, Binding.LongEdge), new(2, Ink.Colour, Binding.LongEdge)], 1));
        MustThrow<ArgumentException>(() => SheetPlan.Build(5, pages.Reverse().ToArray(), 1));
        Check(DocumentPreparation.PaperPrintTextLines(Encoding.UTF8.GetBytes(
            string.Join("\r\n", Enumerable.Repeat("a", 54)) + "\r\n" + new string('x', 91)), requireUtf8: true).Count == 56,
            "PaperPrint TXT parity at 90 columns and 55 lines");
        Check(DocumentPreparation.PaperPrintTextLines(Encoding.UTF8.GetBytes("one\n")).Count == 2,
            "PaperPrint counts an empty final logical line");
        var line = new string('é', 90);
        foreach (var encoding in new[] { Encoding.Unicode, Encoding.BigEndianUnicode })
        {
            byte[] text = [.. encoding.GetPreamble(), .. encoding.GetBytes(line)];
            Check(DocumentPreparation.PaperPrintTextLines(text).SequenceEqual([line]), "UTF-16 BOM keeps a 90-column local line intact");
            MustThrow<PrintValidationException>(() => DocumentPreparation.PaperPrintTextLines(text, requireUtf8: true));
        }
        Check(DocumentPreparation.PaperPrintTextLines([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(line)], requireUtf8: true)
            .SequenceEqual([line]), "UTF-8 with BOM preserves the dashboard text layout");
        MustThrow<PrintValidationException>(() => DocumentPreparation.PaperPrintTextLines([0xff, 0xfe, 0x00, 0x00, 0x41, 0, 0, 0]));
        MustThrow<PrintValidationException>(() => DocumentPreparation.PaperPrintTextLines([0xc3, 0x28], requireUtf8: true));
        MustThrow<PrintValidationException>(() => DocumentPreparation.PaperPrintTextLines([0x41, 0x00, 0x42, 0x00]));
        var mixedMode = new PrintMode(210000, 297000, PaperOrientation.Portrait, Ink.Mono, Binding.LongEdge, PageScale.Fit);
        var mixed = Segments.Group(mixedMode, new PrintOptions(mixedMode, 2, "6,1-4,,", "2,3,6").Plan(6));
        Check(mixed.Select(segment => string.Join(";", segment.Sheets.Select(sheet => sheet.Layout))).SequenceEqual(
            ["1, blank", "2, 3", "4, blank", "6, blank", "1, blank", "2, 3", "4, blank", "6, blank"]),
            "Website mixed duplex runs split at colour changes, page gaps and copy boundaries");
        var laneFixture = new WindowsQueue("First", "Test", "USB001", "Fixture", "Fixture", DateTimeOffset.UtcNow);
        var lanes = new PrinterLanes(2);
        using (await lanes.Acquire(laneFixture).ConfigureAwait(false))
        using (await lanes.Acquire(laneFixture with { Name = "Second", Port = "USB002" }).ConfigureAwait(false))
        {
            using var cancel = new CancellationTokenSource();
            var alias = lanes.Acquire(laneFixture with { Name = "Alias" }, cancel.Token);
            var third = lanes.Acquire(laneFixture with { Name = "Third", Port = "USB003" }, cancel.Token);
            Check(!alias.IsCompleted && !third.IsCompleted, "Equal ports serialize and station capacity is bounded");
            cancel.Cancel();
            try { await Task.WhenAll(alias, third).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        var geometry = new PrintGeometry(300, 600, 2480, 7016, 59, 118, 2360, 6780);
        geometry.CheckForm(210, 297);
        Check(geometry.Map(25.4, 25.4) == (241, 482), "Physical offsets applied once per axis");
        MustThrow<InvalidOperationException>(() => (geometry with { OffsetX = 200 }).CheckForm(210, 297));
        MustThrow<InvalidOperationException>(() => (geometry with { Width = 2550 }).CheckForm(210, 297));

        var folder = Directory.CreateTempSubdirectory("paperbridge-selftest-");
        try
        {
            var ledger = new Ledger(folder.FullName);
            var plan = JsonSerializer.Serialize(layout);
            var accepted = ledger.Accept("one", plan);
            Check(ledger.Accept("one", plan) == accepted, "Exact repeat");
            MustThrow<InvalidOperationException>(() => ledger.Accept("one", "different"));
            ledger.Move(accepted, AttemptState.Submitting, "Simulated intent");
            var reopened = new Ledger(folder.FullName);
            reopened.Reconcile();
            var held = reopened.List().Single();
            Check(held.State == AttemptState.NeedsReview && held.Revision == 2, "Crash after intent stays held");
            MustThrow<InvalidOperationException>(() => reopened.Move(held, AttemptState.Submitting, "Unexpected repeat"));
            MustThrow<InvalidOperationException>(() => reopened.Move(accepted, AttemptState.Submitting, "Stale revision"));
            var testQueue = new WindowsQueue("Fixture queue", "Fixture driver", "USB001", "Unknown", "test", DateTimeOffset.UtcNow);
            var calibration = reopened.PrepareCalibration(testQueue);
            MustThrow<Microsoft.Data.Sqlite.SqliteException>(() => reopened.PrepareCalibration(testQueue));
            calibration = reopened.UpdateCalibration(calibration, "Submitting", null, "test intent");
            reopened.UpdateCalibration(calibration, "Submitting", 314, "test job identifier");
            reopened.ReconcileCalibration();
            var interrupted = reopened.Calibrations().Single();
            Check(interrupted.State == "NeedsReview" && interrupted.WindowsJobId == 314, "Calibration restart keeps ambiguous job identity");
            MustThrow<Microsoft.Data.Sqlite.SqliteException>(() => reopened.PrepareCalibration(testQueue));
            reopened.UpdateCalibration(interrupted, "Confirmed", 314, "test operator verification");
            reopened.RecordCalibrationMode(interrupted.Id, "fixture-mode", "driver-v1");
            Check(reopened.HasReferenceVerification(testQueue, "driver-v1") &&
                !reopened.HasReferenceVerification(testQueue, "driver-v2") &&
                !reopened.HasReferenceVerification(testQueue with { Port = "USB099" }, "driver-v1"),
                "Reference verification is bound to the printer and driver revision");
            using var prepared = new PreparedCache();
            var preparedFixture = new PreparedDocument(1, [new PreparedPage(1, 210, 297)]);
            var restoredFolder = Directory.CreateDirectory(Path.Combine(folder.FullName, "cache-restore"));
            File.WriteAllText(DocumentPreparation.PagePath(folder.FullName, 1), "fixture");
            Check(prepared.Store("authorized-intent", DateTimeOffset.UtcNow.AddMinutes(1), preparedFixture, folder.FullName) &&
                prepared.Take("different-intent", restoredFolder.FullName) is null &&
                prepared.Take("authorized-intent", restoredFolder.FullName) == preparedFixture &&
                File.ReadAllText(DocumentPreparation.PagePath(restoredFolder.FullName, 1)) == "fixture" &&
                prepared.Take("authorized-intent", restoredFolder.FullName) is null, "Encrypted cache releases only once to its authorized intent");
            File.Delete(DocumentPreparation.PagePath(folder.FullName, 1));
            Check(reopened.PrepareCalibration(testQueue).State == "Prepared", "New test only after operator decision");
            var jobId = Guid.NewGuid();
            var orderId = Guid.NewGuid().ToString();
            var station = StationSettings.Empty();
            var samePort = testQueue with { Name = "Second queue", Port = " usb001 " };
            var separate = testQueue with { Name = "Other printer", Port = "USB002" };
            var manualAlias = testQueue with { Name = "Manual alias", Port = "WSD-FIXTURE" };
            station.PrinterGroups[PrinterDestination.Port(testQueue)] = "counter one";
            station.PrinterGroups[PrinterDestination.Port(manualAlias)] = "Counter One";
            var destination = PrinterDestination.Resolve(testQueue, station);
            station.MaintenanceDestinations.Add(destination);
            Check(station.InMaintenance(samePort, [testQueue, samePort, manualAlias, separate]) &&
                station.InMaintenance(manualAlias, [testQueue, samePort, manualAlias, separate]) &&
                !station.InMaintenance(separate, [testQueue, samePort, manualAlias, separate]), "Maintenance is shared only by a physical destination");
            var acceptedDocument = reopened.AcceptDocument(jobId, "fixture", testQueue.Name, "manifest", new PrintJobContext(orderId, null, "{}"), destination);
            Check(reopened.FindDocument(jobId)?.OrderId == orderId, "Stored order reference survives the job ledger round trip");
            Check(acceptedDocument.Created && !reopened.AcceptDocument(jobId, "fixture", testQueue.Name, "manifest").Created, "Document submission idempotency");
            MustThrow<InvalidOperationException>(() => reopened.AcceptDocument(jobId, "fixture", testQueue.Name, "tampered"));
            var mode = new PrintMode(210000, 297000, PaperOrientation.Portrait, Ink.Mono, Binding.LongEdge, PageScale.Fit);
            const double dip = 96.0 / 25.4;
            var a4 = new System.Printing.PageMediaSize(System.Printing.PageMediaSizeName.ISOA4, 210 * dip, 297 * dip);
            var a3 = new System.Printing.PageMediaSize(System.Printing.PageMediaSizeName.ISOA3, 297 * dip, 420 * dip);
            var a3Request = mode with { WidthUm = 297000, HeightUm = 420000 };
            CheckPaperRouting(folder.FullName, mode);
            Check(NativePrint.SelectPaper(a3Request, [a4, a3]).PageMediaSizeName == System.Printing.PageMediaSizeName.ISOA3,
                "A3 takes precedence over the driver's first A4 form");
            MustThrow<PrintValidationException>(() => NativePrint.SelectPaper(a3Request, [a4]));
            MustThrow<PrintValidationException>(() => NativePrint.SelectPaper(a3Request, [a4, new System.Printing.PageMediaSize(297 * dip, 420 * dip)]));
            var planned = Segments.Group(mode, new PrintOptions(mode, 2, "1-3").Plan(3));
            Check(planned.Count == 2 && planned.All(segment => segment.Sheets[1].Back is null), "Blank back remains in its copy");
            var submitting = reopened.BeginSegment(acceptedDocument.Job, 1, planned[0], "fixture-marker");
            reopened.RecordSegmentId(submitting, 1, 452);
            var windowEvidence = SpoolerEvidence.Match(testQueue with { StatusFlags = 8 | 4194304 },
                [new(452, "fixture-marker", System.Printing.PrintJobStatus.Printing | System.Printing.PrintJobStatus.PaperOut, 2),
                 new(453, "other-job", System.Printing.PrintJobStatus.Printed, 5)],
                reopened.DocumentSegments(jobId.ToString()));
            var segment = windowEvidence.Segments.Single();
            Check(windowEvidence.QueueIssues.SequenceEqual(["PaperJam", "DoorOpen"]) && segment.WindowsId == 452 &&
                segment.PagesPrinted == 2 && segment.Issues.SequenceEqual(["PaperOut"]),
                "Windows observations retain the original marker and ID and distinguish queue issues from job issues");
            var missing = SpoolerEvidence.Match(testQueue, [new(452, "reused-ID", System.Printing.PrintJobStatus.Printed, 2)],
                reopened.DocumentSegments(jobId.ToString())).Segments.Single();
            Check(missing.Status == "NotObserved" && missing.WindowsId is null &&
                reopened.FindDocument(jobId)?.State == "Submitting", "Unrelated spool jobs cannot determine the original output");
            reopened.ReconcileDocuments();
            Check(reopened.FindDocument(jobId)?.State == "NeedsReview" && reopened.DocumentSegments(jobId.ToString()).Single().WindowsId == 452,
                "Paper submission crash preserves Windows segment evidence");
            Check(reopened.HasAmbiguousDocument(testQueue.Name), "Uncertain print holds its printer");
            var restarted = new Ledger(folder.FullName);
            Check(restarted.HasDestinationHold(samePort, station, [samePort, manualAlias, separate]) &&
                restarted.HasDestinationHold(manualAlias, station, [samePort, manualAlias, separate]) &&
                !restarted.HasDestinationHold(separate, station, [samePort, manualAlias, separate]),
                "Crash hold survives restart for aliases even when the original queue is missing");
            NativePrint.CheckAdvanced(new System.Printing.PrintTicket
            {
                InputBin = System.Printing.InputBin.Manual, PageResolution = new System.Printing.PageResolution(600, 600)
            }, System.Printing.InputBin.Manual, 600, 600);
            MustThrow<InvalidOperationException>(() => NativePrint.CheckAdvanced(new System.Printing.PrintTicket(),
                System.Printing.InputBin.Manual, 600, 600));
            var placement = NativePrint.Placement(geometry, new PreparedPage(1, 200, 300), PageScale.Fit, new PhysicalAdjustment(1.01, 0.98, 1, -1));
            Check(placement.Left >= 0 && placement.Top >= 0 && placement.Bottom <= geometry.PrintableHeight + 0.5, "Calibrated fit preserves printable bounds");
            MustThrow<InvalidOperationException>(() => NativePrint.Placement(geometry, new PreparedPage(1, 295, 415), PageScale.Actual, new PhysicalAdjustment()));
            await CheckRenderers(folder.FullName, mode).ConfigureAwait(false);
            var neverEntered = true;
            try
            {
                await SpoolWorker.Submit(folder.FullName, 1, "PaperBridge-nonexistent-" + Guid.NewGuid(),
                    new NativePrint.DriverMode(new byte[220], geometry), "self-test", Ink.Mono, [null],
                    () => neverEntered = false, _ => neverEntered = false, CancellationToken.None).ConfigureAwait(false);
                throw new InvalidOperationException("The nonexistent print queue should fail before submission.");
            }
            catch (InvalidOperationException error) when (!error.Message.StartsWith("The nonexistent", StringComparison.Ordinal))
            {
                Check(neverEntered, "Spool worker failed before the physical submission boundary");
            }
            CheckIpp();
            await CheckPairing(folder.FullName).ConfigureAwait(false);
        }
        finally { folder.Delete(recursive: true); }

        Check(WindowsQueues.Discover().All(queue => queue.Source.StartsWith("Windows", StringComparison.Ordinal)), "Queue provenance");
        var sample = new WindowsQueue("Test printer", "Test driver", "USB001", "Unknown", "Test", DateTimeOffset.UtcNow);
        Check(NativePrint.IsPhysical(sample) &&
            !NativePrint.IsPhysical(sample with { Port = "PORTPROMPT:" }) &&
            !NativePrint.IsPhysical(sample with { Driver = "Microsoft Print to PDF" }), "Physical queue gate");
        var preferred = sample with { Name = "Free printer", Port = "USB003" };
        Check(LocalPrintCheck.Candidates([
            sample with { Jobs = 5 }, preferred, sample with { Name = "Busy offline", StatusFlags = 128 },
            sample with { Name = "In maintenance" }, sample with { Port = " nul: " },
            sample with { Driver = "Adobe PDF", Port = "Documents" }
        ], printer => printer.Name != "In maintenance").Select(candidate => candidate.Name).SequenceEqual([preferred.Name, sample.Name]),
            "Local suggestions exclude virtual, offline and maintenance queues and rank by job count");
        await using var host = await Loopback.Start(port: 0).ConfigureAwait(false);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var url = new UriBuilder(host.Urls.Single()) { Scheme = "ws", Path = Loopback.Path }.Uri;
        try
        {
            await using var conflict = await Loopback.Start(port: url.Port).ConfigureAwait(false);
            throw new InvalidOperationException("A listener must fail when its port is occupied.");
        }
        catch (IOException error) when (error.GetBaseException() is System.Net.Sockets.SocketException) { }
        foreach (var origin in new[] { "https://example.invalid", "https://www.paperprint.app.example.invalid",
            "http://www.paperprint.app", "https://www.paperprint.ink:8443" })
        {
            using var rejected = new ClientWebSocket();
            rejected.Options.AddSubProtocol(Loopback.Protocol);
            rejected.Options.SetRequestHeader("Origin", origin);
            rejected.Options.CollectHttpResponseDetails = true;
            try
            {
                await rejected.ConnectAsync(url, timeout.Token).ConfigureAwait(false);
                throw new InvalidOperationException("Unexpected origin was accepted");
            }
            catch (WebSocketException) when (rejected.HttpStatusCode == System.Net.HttpStatusCode.Forbidden) { }
        }

        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol(Loopback.Protocol);
        socket.Options.SetRequestHeader("Origin", Loopback.Origin);
        await socket.ConnectAsync(url, timeout.Token).ConfigureAwait(false);
        var buffer = new byte[4096];
        var hello = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token).ConfigureAwait(false);
        Check(Encoding.UTF8.GetString(buffer, 0, hello.Count).Contains("\"type\":\"hello\"", StringComparison.Ordinal), "Diagnostic hello");
        var id = Guid.NewGuid();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { v = 1, requestId = id, type = "jobs.submit", body = new { } });
        await socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
        var denial = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token).ConfigureAwait(false);
        Check(Encoding.UTF8.GetString(buffer, 0, denial.Count).Contains("AUTH_REQUIRED", StringComparison.Ordinal), "Unauthenticated submission refused");
        if (socket.State == WebSocketState.Open)
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
        await host.StopAsync(timeout.Token).ConfigureAwait(false);
    }

    private static void CheckIpp()
    {
        Check(IppStatus.TryLocalUri("ipp://192.168.1.20/ipp/print", out _) &&
            !IppStatus.TryLocalUri("ipp://8.8.8.8/ipp/print", out _) &&
            !IppStatus.TryLocalUri("ipp://127.0.0.1/ipp/print", out _), "Device telemetry stays on the configured private LAN");
        using var packet = new MemoryStream();
        packet.Write([1, 1, 0, 0, 0, 0, 0, 9, 4]);
        Field(0x23, "printer-state", Integer(5));
        Field(0x44, "printer-state-reasons", Encoding.UTF8.GetBytes("media-jam"));
        Field(0x42, "marker-names", Encoding.UTF8.GetBytes("Black"));
        Field(0x42, "", Encoding.UTF8.GetBytes("Cyan"));
        Field(0x21, "marker-levels", Integer(60));
        Field(0x21, "", Integer(-2));
        packet.WriteByte(3);
        var report = IppStatus.Parse(packet.ToArray(), 9, DateTimeOffset.UtcNow);
        Check(report.State == "Stopped" && report.Reasons.SequenceEqual(["media-jam"]) &&
            report.Supplies[0].Percentage == 60 && report.Supplies[1].Percentage is null, "IPP preserves unknown supply levels");
        MustThrow<InvalidDataException>(() => IppStatus.Parse(packet.ToArray()[..^1], 9, DateTimeOffset.UtcNow));

        static byte[] Integer(int value)
        {
            var number = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, value);
            return number;
        }
        void Field(byte tag, string name, byte[] value)
        {
            packet.WriteByte(tag);
            var key = Encoding.ASCII.GetBytes(name);
            packet.WriteByte(0);
            packet.WriteByte((byte)key.Length);
            packet.Write(key);
            packet.WriteByte(0);
            packet.WriteByte((byte)value.Length);
            packet.Write(value);
        }
    }

    private static void CheckPaperRouting(string folder, PrintMode mode)
    {
        var sizes = new[] { new PaperDimensions(210000, 297000), new(297000, 420000), new(148000, 210000),
            new(215900, 355600), new(182400, 256700) };
        var routes = sizes.Select((size, i) => new PaperTrayRoute(size, new WindowsPaperTray((ushort)(256 + i), $"Tray {i + 1}"))).ToArray();
        var policy = new PrinterPaperRouting("Driver", "Port", "0x1", true, routes);
        var options = new PrintOptions(mode, 2, "");
        var document = new PreparedDocument(6,
        [
            new(1, 210, 297, 210, 297), new(2, 420, 297, 420, 297), new(3, 420, 297, 420, 297),
            new(4, 148, 210, 148, 210), new(5, 215.9, 355.6, 215.9, 355.6),
            new(6, 182.399, 256.701, 182.399, 256.701)
        ]);
        var plan = PaperRouting.Plan(options, document, policy);
        Check(plan.Count == 10 && plan.Take(5).Select(segment => segment.Mode.Tray).SequenceEqual(routes.Select(route => route.Tray.Key)) &&
            plan.Take(5).Select(segment => segment.Mode.Orientation).SequenceEqual([PaperOrientation.Portrait, PaperOrientation.Landscape,
                PaperOrientation.Portrait, PaperOrientation.Portrait, PaperOrientation.Portrait]) &&
            plan.SelectMany(segment => segment.Sheets).Select(sheet => sheet.Layout).SequenceEqual(
                ["1, blank", "2, 3", "4, blank", "5, blank", "6, blank", "1, blank", "2, 3", "4, blank", "5, blank", "6, blank"]),
            "Mixed stock uses five verified source IDs, collates each copy and closes duplex sheets at a size change");
        var summary = LocalPrintCheck.PageSummary(document, options, plan, policy);
        Check(summary.Contains("10 sheets · 8 blank duplex backs") && summary.Contains("Legal · Tray 4"), "Local preflight reports actual mixed stock and tray");
        var standard = PaperRouting.Plan(options, document, policy with { MixedPdf = false });
        Check(standard.All(segment => segment.Mode.WidthUm == 210000 && segment.Mode.Tray == routes[0].Tray.Key),
            "Opt-in is required to use PDF dimensions when printing from the desktop");
        var onePage = new PreparedDocument(6, [document.Pages[1]]);
        var fixedSize = PaperRouting.Plan(options with { Range = "2" }, onePage, policy);
        Check(fixedSize.All(segment => segment.Mode.WidthUm == 210000 && segment.Mode.Tray == routes[0].Tray.Key),
            "Only the selected pages participate in mixed-size detection");
        var a3 = PaperRouting.Plan(options with { Mode = mode with { WidthUm = 297000, HeightUm = 420000 }, Range = "2" },
            onePage, policy);
        Check(a3.All(segment => segment.Mode.Tray == routes[1].Tray.Key), "A3 selects the A3 tray independently of the Windows default");
        var custom = PaperRouting.Plan(options with { Mode = mode with { WidthUm = 182400, HeightUm = 256700 }, Range = "2" },
            onePage, policy);
        Check(custom.All(segment => segment.Mode.Tray == routes[^1].Tray.Key), "Explicit custom dimensions select their mapped source");
        MustThrow<PrintValidationException>(() => PaperRouting.Plan(options, document, policy with { Routes = routes[..^1] }));
        MustThrow<PrintValidationException>(() => PaperRouting.Plan(options, document,
            policy with { Routes = [.. routes[..^1], routes[^1] with { Tray = routes[0].Tray }] }));
        MustThrow<PrintValidationException>(() => PaperRouting.Plan(options with { Mode = mode with { Tray = "Manual" } }, document, policy));

        foreach (var paper in sizes[..4])
        {
            var signedMode = mode with { WidthUm = paper.WidthUm, HeightUm = paper.HeightUm };
            Check(PaperRouting.DashboardTray(signedMode, policy) is null &&
                PaperRouting.DashboardTray(signedMode, policy with { UseForDashboard = true })?.Key == routes[Array.IndexOf(sizes, paper)].Tray.Key &&
                PaperRouting.DashboardTray(signedMode with { Tray = "Upper" }, policy with { UseForDashboard = true }) is null,
                "Dashboard tray mapping is opt-in, selects the exact size, and defers to an explicit tray");
            var signed = new PrintOptions(signedMode, 2, "2-5", "2-3", "2-4").PlanSegments(document.PageCount);
            Check(signed.All(segment => segment.Mode.WidthUm == paper.WidthUm && segment.Mode.HeightUm == paper.HeightUm &&
                    segment.Mode.Tray is null && segment.Mode.Orientation == PaperOrientation.Portrait &&
                    segment.Mode.Scale == PageScale.Fit) &&
                signed.Select(segment => (segment.Mode.Ink, segment.Mode.Binding)).SequenceEqual(
                    [(Ink.Colour, Binding.LongEdge), (Ink.Mono, Binding.LongEdge), (Ink.Mono, Binding.Simplex),
                     (Ink.Colour, Binding.LongEdge), (Ink.Mono, Binding.LongEdge), (Ink.Mono, Binding.Simplex)]) &&
                signed.SelectMany(segment => segment.Sheets.Select(sheet => sheet.Layout)).SequenceEqual(
                    ["2, 3", "4, blank", "5", "2, 3", "4, blank", "5"]),
                $"Dashboard {paper.Label} keeps its requested stock, scale, colour, sides, page range and copies");
        }

        var settingsFile = Path.Combine(folder, "paper-routes.json");
        var settings = StationSettings.Empty();
        settings.PaperRouting.Add("Physical", policy);
        settings.Save(settingsFile);
        var saved = StationSettings.Read(settingsFile).PaperRouting["Physical"];
        Check(saved.MixedPdf && saved.Routes.SequenceEqual(routes), "Mixed-size mappings persist across station restart");
        File.WriteAllText(settingsFile, """{"Maintenance":[]}""");
        Check(StationSettings.Read(settingsFile).PaperRouting.Count == 0, "Existing station settings use default routing");

        var driverSettings = new byte[240];
        BinaryPrimitives.WriteUInt16LittleEndian(driverSettings.AsSpan(68), 220);
        driverSettings[^1] = 123;
        NativePrint.SetNativeTray(driverSettings, 256);
        NativePrint.CheckNativeTray(driverSettings, 256);
        Check(driverSettings[^1] == 123, "Applying a native bin preserves private driver data");
        MustThrow<PrintValidationException>(() => NativePrint.CheckNativeTray(driverSettings, 257));
        driverSettings[73] = 0;
        MustThrow<PrintValidationException>(() => NativePrint.CheckNativeTray(driverSettings, 256));
    }

    private static async Task CheckRenderers(string folder, PrintMode mode)
    {
        var testYear = DateTimeOffset.UtcNow.Year;
        var text = Path.Combine(folder, "sample.txt");
        File.WriteAllText(text, $"PaperPrint test {testYear}\nPrint in the local worker.");
        var png = Path.Combine(folder, "sample.png");
        var jpg = Path.Combine(folder, "sample.jpg");
        using (var sample = new Bitmap(32, 48))
        using (var graphics = Graphics.FromImage(sample))
        {
            graphics.Clear(System.Drawing.Color.Orange);
            sample.Save(png, ImageFormat.Png);
            sample.Save(jpg, ImageFormat.Jpeg);
        }
        var pdf = Path.Combine(folder, "sample.pdf");
        WritePdf(pdf, ["<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 600] /Resources << >> /Contents 4 0 R >>",
            "<< /Length 20 >>\nstream\n0 0 100 100 re f\n   \nendstream"]);
        var mixedPdf = Path.Combine(folder, "mixed.pdf");
        WritePdf(mixedPdf, ["<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << >> /Contents 5 0 R >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 842 1191] /CropBox [20 20 600 800] /Rotate 90 /Resources << >> /Contents 5 0 R >>",
            "<< /Length 20 >>\nstream\n0 0 100 100 re f\n   \nendstream"]);

        using var engine = new PrintEngine(new Ledger(folder), folder, StationSettings.Empty, () => {});
        var unicode = Path.Combine(folder, "local-utf16.txt");
        File.WriteAllText(unicode, string.Join("\r\n", Enumerable.Repeat("हिंदी मराठी · प्रिंट · क्ष त्र ज्ञ", 55)), Encoding.Unicode);
        var unicodePreview = await engine.InspectLocal(unicode, new PrintOptions(mode, 1, "")).ConfigureAwait(false);
        Check(unicodePreview.Approval.PageCount == 1 && unicodePreview.Preview.Length > 1024,
            "The packaged worker renders and paginates 55 lines of Devanagari UTF-16 text");
        try
        {
            await engine.InspectLocal(Path.Combine(folder, "customer.ODT"), new PrintOptions(mode, 1, "")).ConfigureAwait(false);
            throw new InvalidOperationException("Office files must be rejected even when LibreOffice is installed.");
        }
        catch (PrintValidationException error) when (error.Code == "OFFICE_PDF_REQUIRED") { }
        foreach (var document in new[] { text, png, jpg, pdf })
        {
            var before = Stopwatch.GetTimestamp();
            var result = await engine.InspectLocal(document, new PrintOptions(mode, 2, "1")).ConfigureAwait(false);
            measurements.Add($"Cold {Path.GetExtension(document)} local check (1 page, includes thumbnail): {Stopwatch.GetElapsedTime(before).TotalMilliseconds:F0} ms.");
            Check(result.Approval.PageCount == 1 && result.Preview.Length > 8 && result.Summary.Contains("2 blank duplex backs") &&
                result.Approval.Sha256 == Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(document))),
                $"Local check with no printer: {Path.GetExtension(document)}");
        }
        var mixed = await engine.InspectLocal(mixedPdf, new PrintOptions(mode, 1, "")).ConfigureAwait(false);
        var a3 = mixed.Document.Pages[1];
        Check(mixed.Document.Pages.Select(PaperDimensions.FromPdf).SequenceEqual([new(210000, 297000), new(297000, 420000)]) &&
            a3.StockWidthMm > a3.StockHeightMm && a3.WidthMm < a3.StockWidthMm,
            $"Real PDF selects stock from the rotated MediaBox while rendering the CropBox ({a3})");
    }

    private static void WritePdf(string path, string[] pdfObjects)
    {
        var contents = "%PDF-1.4\n";
        var offsets = new List<int> { 0 };
        foreach (var value in pdfObjects)
        {
            offsets.Add(contents.Length);
            contents += $"{offsets.Count - 1} 0 obj\n{value}\nendobj\n";
        }
        var xref = contents.Length;
        contents += $"xref\n0 {offsets.Count}\n0000000000 65535 f \n" +
            string.Concat(offsets.Skip(1).Select(value => $"{value:D10} 00000 n \n")) +
            $"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n";
        File.WriteAllText(path, contents, Encoding.ASCII);
    }

    private static async Task CheckPairing(string directory)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = Path.Combine(directory, "test-signer.pem");
        File.WriteAllText(pem, key.ExportSubjectPublicKeyInfoPem());
        const string keyPathVariable = "PAPERBRIDGE_SIGNER_PUBLIC_KEY";
        const string keyIdVariable = "PAPERBRIDGE_SIGNER_KEY_ID";
        var previousPath = Environment.GetEnvironmentVariable(keyPathVariable);
        var previousId = Environment.GetEnvironmentVariable(keyIdVariable);
        Environment.SetEnvironmentVariable(keyPathVariable, pem);
        Environment.SetEnvironmentVariable(keyIdVariable, "self-test");
        try
        {
            int confirmations = 0;
            Task<bool> Confirm(string label)
            {
                confirmations++;
                return Task.FromResult(label == "Test Shop");
            }
            var pairing = Pairing.FromConfiguration(directory, Confirm)!;
            var code = pairing.Begin();
            var shop = Guid.NewGuid();
            var signing = new SigningCredentials(new ECDsaSecurityKey(key) { KeyId = "self-test" }, SecurityAlgorithms.EcdsaSha256);
            var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
            var browserChallenge = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
            string Grant(string kind, string challenge, Guid boundShop, string origin = Loopback.Origin, Guid? preparationId = null,
                string extension = ".pdf")
            {
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var claims = new Dictionary<string, object>
                {
                    ["iss"] = Loopback.Origin, ["aud"] = Loopback.Protocol, ["iat"] = now, ["exp"] = now + 90,
                    ["jti"] = Guid.NewGuid(), ["kind"] = kind, ["installationId"] = pairing.InstallationId,
                    ["shopId"] = boundShop, ["origin"] = origin, ["challenge"] = challenge,
                    ["keyFingerprint"] = pairing.Fingerprint, ["browserChallenge"] = browserChallenge
                };
                if (kind == "pair")
                {
                    claims["pairingHash"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(code.Value)));
                    claims["shopLabel"] = "Test Shop";
                }
                if (preparationId is { } attempt)
                {
                    claims.Remove("challenge");
                    claims["attemptId"] = attempt;
                    if (kind == "cancelPrint") return handler.CreateToken(JsonSerializer.Serialize(claims), signing);
                    claims["orderId"] = Guid.NewGuid();
                    claims["printerId"] = "fixture-unavailable";
                    claims[kind == "prepare" ? "prepareUntil" : "startBy"] = now + 120;
                    claims["file"] = new { originUrl = $"{Loopback.Origin}/api/public/print-file/{new string('a', 64)}{extension}",
                        extension, pageCount = 1, length = 1, sha256 = new string('b', 64) };
                    claims["options"] = new { mode = new { widthUm = 210000, heightUm = 297000, orientation = "portrait",
                        ink = "mono", binding = "simplex", scale = "fit" }, copies = 1, range = "" };
                }
                return handler.CreateToken(JsonSerializer.Serialize(claims), signing);
            }
            var pairGrant = Grant("pair", "first", shop);
            Check(await pairing.Authenticate(pairGrant, "wrong").ConfigureAwait(false) is null, "Reject mismatched challenge");
            Check(await pairing.Authenticate(pairGrant, "first").ConfigureAwait(false) is not null && confirmations == 1, "Signed grant and desktop confirmation pair install");
            Check(await pairing.Authenticate(pairGrant, "first").ConfigureAwait(false) is null, "Pair grant cannot be used again");
            var reopened = Pairing.FromConfiguration(directory, Confirm)!;
            Check(reopened.IsPaired && reopened.InstallationId == pairing.InstallationId, "DPAPI identity survives restart");
            code = reopened.Begin();
            Check(await reopened.Authenticate(Grant("pair", "wrong-shop", Guid.NewGuid()), "wrong-shop").ConfigureAwait(false) is null &&
                confirmations == 1, "A fresh code cannot transfer a paired installation to another shop");
            Check(await reopened.Authenticate(Grant("pair", "relink", shop), "relink").ConfigureAwait(false) is not null &&
                confirmations == 2 && reopened.InstallationId == pairing.InstallationId, "A fresh code reconnects the original shop in a new browser");
            Check(await reopened.Authenticate(Grant("session", "second", Guid.NewGuid()), "second").ConfigureAwait(false) is null, "Reject different shop");
            var alternateGrant = Grant("session", "second-origin", shop, Loopback.AlternateOrigin);
            Check(await reopened.Authenticate(alternateGrant, "second-origin").ConfigureAwait(false) is null &&
                (await reopened.Authenticate(alternateGrant, "second-origin", origin: Loopback.AlternateOrigin).ConfigureAwait(false))?.Origin == Loopback.AlternateOrigin,
                "Accept a PaperPrint Ink grant only on its own origin");
            var session = await reopened.Authenticate(Grant("session", "third", shop), "third").ConfigureAwait(false);
            Check(session is not null, "Accept bound session");
            var proof = JsonSerializer.SerializeToUtf8Bytes(new
            {
                aud = Loopback.Protocol, installationId = reopened.InstallationId, shopId = shop, origin = Loopback.Origin,
                browserChallenge, expires = session!.Expires.ToUnixTimeSeconds()
            });
            using var publicKey = ECDsa.Create();
            publicKey.ImportSubjectPublicKeyInfo(Base64UrlEncoder.DecodeBytes(reopened.PublicKey), out _);
            Check(publicKey.VerifyData(proof, Base64UrlEncoder.DecodeBytes(session.Proof), HashAlgorithmName.SHA256), "Installation signs browser challenge");
            var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var finishPreparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var webEngine = new PrintEngine(new Ledger(directory), directory, StationSettings.Empty, () => {}, token =>
            {
                preparing.TrySetResult();
                return finishPreparation.Task.WaitAsync(token);
            });
            await using var host = await Loopback.Start(reopened, engine: webEngine, port: 0).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var url = new UriBuilder(host.Urls.Single()) { Scheme = "ws", Path = Loopback.Path }.Uri;
            foreach (var origin in new[] { Loopback.WwwOrigin, Loopback.WwwAlternateOrigin })
            {
                Check(!Loopback.IsFileTicketOrigin(origin), "Dashboard aliases do not add a file-ticket origin");
                using var aliasSocket = new ClientWebSocket();
                aliasSocket.Options.AddSubProtocol(Loopback.Protocol);
                aliasSocket.Options.SetRequestHeader("Origin", origin);
                await aliasSocket.ConnectAsync(url, timeout.Token).ConfigureAwait(false);
                var aliasBuffer = new byte[4096];
                var aliasFrame = await aliasSocket.ReceiveAsync(new ArraySegment<byte>(aliasBuffer), timeout.Token).ConfigureAwait(false);
                using var aliasHello = JsonDocument.Parse(aliasBuffer.AsMemory(0, aliasFrame.Count));
                var aliasChallenge = aliasHello.RootElement.GetProperty("body").GetProperty("challenge").GetString()!;
                var grant = Grant("session", aliasChallenge, shop, origin);
                Check(await reopened.Authenticate(grant, aliasChallenge).ConfigureAwait(false) is null,
                    "A www grant cannot authenticate an apex socket");
                var aliasPayload = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    v = 1, type = "authenticate", requestId = Guid.NewGuid(), body = new { grant }
                });
                await aliasSocket.SendAsync(new ArraySegment<byte>(aliasPayload), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
                aliasFrame = await aliasSocket.ReceiveAsync(new ArraySegment<byte>(aliasBuffer), timeout.Token).ConfigureAwait(false);
                using var aliasResponse = JsonDocument.Parse(aliasBuffer.AsMemory(0, aliasFrame.Count));
                Check(aliasResponse.RootElement.GetProperty("type").GetString() == "authenticated",
                    "The www WebSocket authenticates with an exact-origin claim and the canonical issuer");
                var aliasSession = await reopened.Authenticate(grant, aliasChallenge, origin: origin).ConfigureAwait(false);
                Check(aliasSession is not null, "The www session is bound to its own origin");
                using var allowedJob = await reopened.VerifyJobToken(Grant("print", "", shop, origin, Guid.NewGuid()),
                    aliasSession!, "print").ConfigureAwait(false);
                using var wrongJob = await reopened.VerifyJobToken(Grant("print", "", shop, Loopback.Origin, Guid.NewGuid()),
                    aliasSession!, "print").ConfigureAwait(false);
                Check(allowedJob is not null && wrongJob is null, "Print grants remain bound to the exact www session origin");
                await aliasSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            }
            using var socket = new ClientWebSocket();
            socket.Options.AddSubProtocol(Loopback.Protocol);
            socket.Options.SetRequestHeader("Origin", Loopback.Origin);
            await socket.ConnectAsync(url, timeout.Token).ConfigureAwait(false);
            async Task<JsonDocument> Receive()
            {
                var buffer = new byte[65536];
                var frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token).ConfigureAwait(false);
                Check(frame.EndOfMessage && frame.MessageType == WebSocketMessageType.Text, "Expected a complete text response");
                return JsonDocument.Parse(buffer.AsMemory(0, frame.Count));
            }
            Task Send(string type, object body) => socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(
                new { v = 1, type, requestId = Guid.NewGuid(), body })), WebSocketMessageType.Text, true, timeout.Token);
            using var hello = await Receive().ConfigureAwait(false);
            var challenge = hello.RootElement.GetProperty("body").GetProperty("challenge").GetString()!;
            await Send("authenticate", new { grant = Grant("session", challenge, shop) }).ConfigureAwait(false);
            using var connected = await Receive().ConfigureAwait(false);
            Check(connected.RootElement.GetProperty("type").GetString() == "authenticated", "Paired shop connects over IPv4 loopback");
            await Send("bridge.health", new { }).ConfigureAwait(false);
            using var health = await Receive().ConfigureAwait(false);
            Check(health.RootElement.GetProperty("type").GetString() == "bridge.health" &&
                health.RootElement.GetProperty("body").GetProperty("local").GetBoolean(), "V1 health envelope");
            var formats = health.RootElement.GetProperty("body").GetProperty("documentExtensions")
                .EnumerateArray().Select(value => value.GetString()).ToArray();
            Check(formats.Contains(".pdf") && !formats.Contains(".docx") && !formats.Contains(".rtf") && !formats.Contains(".odt"),
                "V1 health advertises only active renderers");
            var receiptId = Guid.NewGuid();
            new Ledger(directory).AcceptDocument(receiptId, shop.ToString(), "Fixture queue", "fixture");
            await Send("jobs.get", new { attemptId = receiptId }).ConfigureAwait(false);
            using var status = await Receive().ConfigureAwait(false);
            var signed = status.RootElement.GetProperty("body").GetProperty("signedReceipt").GetString()!.Split('.');
            var receiptBytes = Base64UrlEncoder.DecodeBytes(signed[0]);
            Check(publicKey.VerifyData(receiptBytes, Base64UrlEncoder.DecodeBytes(signed[1]), HashAlgorithmName.SHA256),
                "V1 status contains a verifiable receipt from the pinned installation");
            using var receipt = JsonDocument.Parse(receiptBytes);
            Check(receipt.RootElement.GetProperty("attemptId").GetGuid() == receiptId &&
                receipt.RootElement.GetProperty("state").GetString() == "Accepted", "V1 receipt binds the attempt and state");
            await Send("jobs.cancel", new { grant = "unsigned-command" }).ConfigureAwait(false);
            using var cancelFailure = await Receive().ConfigureAwait(false);
            Check(cancelFailure.RootElement.GetProperty("body").GetProperty("code").GetString() == "AUTH_REQUIRED", "V1 cancel requires a signed grant");
            await Send("printers.list", new { }).ConfigureAwait(false);
            using var printers = await Receive().ConfigureAwait(false);
            Check(printers.RootElement.GetProperty("body").GetProperty("printers").ValueKind == JsonValueKind.Array,
                "Authenticated shop can retrieve Windows printer availability");
            await Send("jobs.submit", new { grant = "unsigned-command" }).ConfigureAwait(false);
            using var rejection = await Receive().ConfigureAwait(false);
            Check(rejection.RootElement.GetProperty("body").GetProperty("code").GetString() == "AUTH_REQUIRED",
                "An authenticated browser still needs a signed print grant");
            await Send("jobs.submit", new { grant = Grant("prepare", challenge, shop) }).ConfigureAwait(false);
            using var wrongGrant = await Receive().ConfigureAwait(false);
            Check(wrongGrant.RootElement.GetProperty("body").GetProperty("code").GetString() == "AUTH_REQUIRED",
                "A signed preparation grant cannot enter the print path");
            foreach (var (type, kind, extension) in new[] { ("jobs.prepare", "prepare", ".rtf"), ("jobs.submit", "print", ".docx") })
            {
                var officeId = Guid.NewGuid();
                await Send(type, new { grant = Grant(kind, challenge, shop, preparationId: officeId, extension: extension) }).ConfigureAwait(false);
                using var denied = await Receive().ConfigureAwait(false);
                Check(denied.RootElement.GetProperty("body").GetProperty("code").GetString() == "OFFICE_PDF_REQUIRED" &&
                    webEngine.Find(officeId) is null && !preparing.Task.IsCompleted,
                    "Signed Office requests stop before preparation or durable admission");
            }
            var pendingId = Guid.NewGuid();
            await Send("jobs.prepare", new { grant = Grant("prepare", challenge, shop, preparationId: pendingId) }).ConfigureAwait(false);
            try
            {
                await preparing.Task.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                await Send("bridge.health", new {}).ConfigureAwait(false);
                using var whilePreparing = await Receive().ConfigureAwait(false);
                Check(whilePreparing.RootElement.GetProperty("type").GetString() == "bridge.health",
                    "Health responds while an authenticated prepare request waits");
                Check(webEngine.Find(pendingId) is null, "Preparation does not register a durable print attempt");
                await Send("jobs.cancel", new { grant = Grant("cancelPrint", challenge, shop, preparationId: pendingId) }).ConfigureAwait(false);
                using var preparationCancel = await Receive().ConfigureAwait(false);
                Check(preparationCancel.RootElement.GetProperty("body").GetProperty("code").GetString() == "JOB_UNAVAILABLE",
                    "V1 cancel does not invent a print attempt for preparation-only work");
            }
            finally { finishPreparation.TrySetResult(); }
            using var preparedStatus = await Receive().ConfigureAwait(false);
            Check(preparedStatus.RootElement.GetProperty("type").GetString() == "jobs.prepare" &&
                preparedStatus.RootElement.GetProperty("body").GetProperty("state").GetString() == "Unavailable",
                "V1 preparation preserves its envelope and missing-printer meaning");
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
            await host.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyPathVariable, previousPath);
            Environment.SetEnvironmentVariable(keyIdVariable, previousId);
        }
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }

    private static void MustThrow<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }
}
