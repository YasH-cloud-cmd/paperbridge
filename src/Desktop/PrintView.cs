using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PaperBridge;

public partial class MainWindow
{
    private string? localDocument;
    private bool printFormReady;
    private Task<string>? spoolerInspection;
    private IReadOnlyList<PrintJob> latestJobs = [];
    private IReadOnlyList<PrintJob> unresolvedJobs = [];
    private bool refreshingFilters;
    private CheckedPrint? checkedPrint;
    private bool checkingPrint;
    private bool queuingPrint;
    private DriverProfile? populatedOptions;
    private readonly ObservableCollection<LocalUpload> uploads = [];
    private Task<IReadOnlyList<LocalPrinterCheck>>? printerProbe;
    private string? localCheckIssue;
    private string? printerCheckIssue;
    private WindowsQueue? suggestedQueue;
    private sealed record LocalUpload(string Path)
    {
        public string Name => System.IO.Path.GetFileName(Path);
    }
    private sealed record CheckedPrint(string Path, PrintOptions Options, LocalDocumentCheck File,
        IReadOnlyList<LocalPrinterCheck> Printers, DateTimeOffset CheckedAt);
    internal bool PrintInProgress => queuingPrint || printEngine?.IsBusy == true;

    private sealed record MediaSize(string Name, int Width, int Height);
    private sealed record Choice<T>(string Name, T Value);

    private void InitializePrinting()
    {
        LocalFiles.ItemsSource = uploads;
        MediaPicker.DisplayMemberPath = nameof(MediaSize.Name);
        MediaPicker.ItemsSource = new MediaSize[]
        {
            new("A4", 210000, 297000), new("A3", 297000, 420000), new("A5", 148000, 210000),
            new("A6", 105000, 148000), new("Letter", 215900, 279400), new("Legal", 215900, 355600),
            new("Tabloid", 279400, 431800), new("4 × 6 photo", 101600, 152400), new("Custom", 0, 0)
        };
        MediaPicker.SelectedIndex = 0;
        Options(OrientationPicker, new Choice<PaperOrientation>("Portrait", PaperOrientation.Portrait), new("Landscape", PaperOrientation.Landscape));
        Options(InkPicker, new Choice<Ink>("Grayscale", Ink.Mono), new("Colour", Ink.Colour));
        Options(BindingPicker, new Choice<Binding>("Single-sided", Binding.Simplex), new("Long edge", Binding.LongEdge), new("Short edge", Binding.ShortEdge));
        Options(ScalePicker, new Choice<PageScale>("Fit", PageScale.Fit), new("Actual size", PageScale.Actual), new("Fill and crop", PageScale.Fill));
        TrayPicker.ItemsSource = new[] { "Driver default" };
        ResolutionPicker.ItemsSource = new[] { "Driver default" };
        TrayPicker.SelectedIndex = ResolutionPicker.SelectedIndex = 0;
        QueueStateFilter.ItemsSource = new[] { "All states", "NeedsReview", "SentToWindows", "Accepted", "Preparing", "Submitting",
            "Confirmed", "FailedBeforeSubmit", "CancelledBeforeSubmit", "OperatorClosed" };
        QueueStateFilter.SelectedIndex = 0;
        printFormReady = true;
        var evidenceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        evidenceTimer.Tick += (_, _) => UpdateLiveWindowsEvidence();
        Loaded += (_, _) => evidenceTimer.Start();
        Closed += (_, _) => evidenceTimer.Stop();
        UpdatePrintSetup();
        RefreshDocuments();

        static void Options<T>(System.Windows.Controls.Primitives.Selector picker, params Choice<T>[] choices)
        {
            picker.DisplayMemberPath = nameof(Choice<T>.Name);
            picker.ItemsSource = choices;
            picker.SelectedIndex = 0;
        }
    }

    private void UpdatePrintPicker(IReadOnlyList<WindowsQueue> queues)
    {
        var name = (PrintQueuePicker.SelectedItem as WindowsQueue)?.Name;
        PrintQueuePicker.ItemsSource = queues.Where(NativePrint.IsPhysical).ToArray();
        PrintQueuePicker.SelectedItem = queues.FirstOrDefault(queue => queue.Name == name && NativePrint.IsPhysical(queue));
        UpdatePrintSetup();
    }

    private void PrintSetupChanged(object sender, SelectionChangedEventArgs e)
    {
        if (printFormReady && sender == PrintQueuePicker && PrintQueuePicker.SelectedItem is WindowsQueue queue)
            Printers.SelectedItem = queue;
        else if (printFormReady && sender != PrintQueuePicker) ClearLocalCheckErrors();
        UpdatePrintSetup();
    }

    private void CustomSizeChanged(object sender, TextChangedEventArgs e)
    {
        ClearLocalCheckErrors();
        UpdatePrintSetup();
    }

    private void ClearLocalCheckErrors() => localCheckIssue = printerCheckIssue = null;

    private void UpdatePrintSetup()
    {
        if (!printFormReady) return;
        var queue = PrintQueuePicker.SelectedItem as WindowsQueue;
        var modeAvailable = TryPrintMode(out var mode);
        var calibrationAllowed = queue is not null && modeAvailable && CanCalibrate(queue);
        CustomMediaFields.Visibility = MediaPicker.SelectedItem is MediaSize { Width: 0 } ? Visibility.Visible : Visibility.Collapsed;
        var validInputs = localDocument is not null && modeAvailable && TryOptions(mode, out _);
        var current = CurrentCheck();
        SubmitLocalButton.IsEnabled = printEngine is { Paused: false } && !checkingPrint && !queuingPrint && CanSubmit(queue, current);
        PreflightButton.IsEnabled = printEngine is not null && validInputs && !checkingPrint;
        AddWindowsPrinter.Visibility = latestQueues.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PrintQueuePicker.Visibility = latestQueues.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (current is null)
        {
            PreviewCard.Visibility = Visibility.Collapsed;
            LocalPreview.Source = null;
        }
        else if (LocalPreview.Source is null) ShowLocalPreview(current.File);
        var printerSummary = current?.Printers.FirstOrDefault(result => queue is not null && SameQueue(queue, result.Queue))?.Summary;
        if (!checkingPrint) PreflightSummary.Text = localCheckIssue ?? printerSummary ?? current?.File.Summary ??
            (localDocument is null ? "Add a file to see its preview and sheet count." :
                !validInputs ? "Enter valid paper dimensions and a copy count between 1 and 99." : "Check this file to see its preview and sheet count.");
        UpdatePrinterSuggestion(queue, current);
        PauseButton.IsEnabled = printEngine is not null;
        PauseButton.Content = printEngine?.Paused == true ? "Resume printing" : "Pause printing";
        CalibrationButton.IsEnabled = calibrationAllowed && !calibrationInProgress && printEngine is { IsBusy: false, Paused: false };
        CalibrationQueue.Text = queue is null || !modeAvailable ? "Choose a physical printer and paper options on Print documents." :
            HasOpenCalibration(queue) ? $"Review the preceding calibration for {queue.Name} before printing another test." :
            settings.InMaintenance(queue, latestQueues) ? $"{queue.Name} is under maintenance." :
            $"{queue.Name}  ·  {mode.WidthMm:g} × {mode.HeightMm:g} mm  ·  {mode.Orientation}  ·  {mode.Ink}  ·  {mode.Binding}";
        var revision = queue is not null && SameQueue(queue, selectedProfileQueue) ? selectedProfile?.Version : null;
        SaveCalibrationButton.IsEnabled = queue is not null && modeAvailable && revision is not (null or "Unavailable") && ledger is not null &&
            settingsAvailable && !HasOpenCalibration(queue);
        BackMeasurements.Visibility = modeAvailable && mode.Binding != Binding.Simplex ? Visibility.Visible : Visibility.Collapsed;
        RulerInstructions.Text = modeAvailable ? $"Measure the {CalibrationJobs.ReferenceMillimetres(mode)} mm rulers. Confirm the printed target in Recovery Centre before saving." :
            "Read the reference length printed beside each ruler.";
        var calibration = queue is null || !modeAvailable || revision is null ? null : printEngine?.CalibrationFor(queue, revision, mode);
        CalibrationResult.Text = calibration is null ? "Automatic placement uses the selected driver's printable area." :
            $"Saved {calibration.MeasuredAt.ToLocalTime():g} · front scale {calibration.Adjustment.ScaleX:P2} × {calibration.Adjustment.ScaleY:P2}" +
            (calibration.BackAdjustment is { } back ? $" · back scale {back.ScaleX:P2} × {back.ScaleY:P2}" : "");
    }

    private bool CanSubmit(WindowsQueue? queue, CheckedPrint? check) =>
        queue is not null && !queue.HasBlockingStatus && !settings.InMaintenance(queue, latestQueues) &&
        DateTimeOffset.UtcNow - queue.Observed < TimeSpan.FromMinutes(2) &&
        check?.Printers.Any(candidate => SameQueue(queue, candidate.Queue) && candidate.Issue is null) == true;

    private void UpdatePrinterSuggestion(WindowsQueue? queue, CheckedPrint? check)
    {
        suggestedQueue = LocalPrintCheck.Candidates(latestQueues, candidate => check?.Printers.Any(result =>
            SameQueue(candidate, result.Queue) && result.Issue is null) == true &&
            !settings.InMaintenance(candidate, latestQueues)).FirstOrDefault();
        UseSuggestedPrinter.Visibility = suggestedQueue is not null && (queue is null || !SameQueue(queue, suggestedQueue))
            ? Visibility.Visible : Visibility.Collapsed;
        var selected = queue is null ? null : check?.Printers.FirstOrDefault(result => SameQueue(queue, result.Queue));
        PrinterSuggestion.Text = latestQueues.Count == 0
            ? "No physical printers found. Add one in Windows, then return here."
            : selected?.Issue ?? (suggestedQueue is { } suggestion
                ? $"Suggested: {suggestion.Name}. Its driver passed these settings."
                : printerCheckIssue ?? (checkingPrint ? "Checking available printer drivers…" : check is null
                    ? "Check the file and options to find a compatible printer."
                    : "No checked printer passed. Change the settings or select another printer and check again."));
    }

    private void SelectSuggestedPrinter(object sender, RoutedEventArgs e)
    {
        if (suggestedQueue is not null) PrintQueuePicker.SelectedItem = suggestedQueue;
    }

    private bool TryPrintMode(out PrintMode mode)
    {
        mode = new PrintMode(210000, 297000, PaperOrientation.Portrait, Ink.Mono, Binding.Simplex, PageScale.Fit);
        if (MediaPicker.SelectedItem is not MediaSize size || OrientationPicker.SelectedItem is not Choice<PaperOrientation> orientation ||
            InkPicker.SelectedItem is not Choice<Ink> ink || BindingPicker.SelectedItem is not Choice<Binding> binding ||
            ScalePicker.SelectedItem is not Choice<PageScale> scale) return false;
        var width = size.Width;
        var height = size.Height;
        if (width == 0 &&
            (!Dimension(CustomWidth.Text, 50, 500, out width) || !Dimension(CustomHeight.Text, 50, 710, out height))) return false;
        var tray = TrayPicker.SelectedIndex > 0 ? TrayPicker.SelectedItem as string : null;
        int? dpiX = null, dpiY = null;
        if (ResolutionPicker.SelectedIndex > 0 && ResolutionPicker.SelectedItem is string resolution)
        {
            var dimensions = resolution.Replace(" dpi", "", StringComparison.Ordinal).Split('×', StringSplitOptions.TrimEntries);
            if (dimensions.Length != 2 || !int.TryParse(dimensions[0], out var x) || !int.TryParse(dimensions[1], out var y)) return false;
            (dpiX, dpiY) = (x, y);
        }
        mode = new PrintMode(width, height, orientation.Value, ink.Value, binding.Value, scale.Value, tray, dpiX, dpiY);
        return true;

        static bool Dimension(string text, decimal min, decimal max, out int micrometres)
        {
            micrometres = 0;
            if (!decimal.TryParse(text, out var mm) || mm < min || mm > max) return false;
            micrometres = (int)Math.Round(mm * 1000);
            return true;
        }
    }

    private void SetAdvancedOptions(DriverProfile? profile)
    {
        if (!printFormReady || ReferenceEquals(populatedOptions, profile)) return;
        populatedOptions = profile;
        var tray = TrayPicker.SelectedItem;
        var resolution = ResolutionPicker.SelectedItem;
        TrayPicker.ItemsSource = Choices(profile?.Trays, "Automatic");
        ResolutionPicker.ItemsSource = Choices(profile?.Resolution);
        TrayPicker.SelectedItem = tray;
        ResolutionPicker.SelectedItem = resolution;
        if (TrayPicker.SelectedIndex < 0) TrayPicker.SelectedIndex = 0;
        if (ResolutionPicker.SelectedIndex < 0) ResolutionPicker.SelectedIndex = 0;
        static string[] Choices(string? values, string defaultLabel = "Driver default") => values is null or "Unavailable" ? [defaultLabel] :
            [defaultLabel, .. values.Split(", ", StringSplitOptions.RemoveEmptyEntries).Where(value => !value.Contains(" more"))];
    }

    private void StepCopies(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var step))
            CopyCount.Text = Math.Clamp((int.TryParse(CopyCount.Text, out var count) && count is >= 1 and <= 99 ? count : 1) + step, 1, 99).ToString();
    }

    private bool TryOptions(PrintMode mode, out PrintOptions options)
    {
        var valid = int.TryParse(CopyCount.Text, out var copies) && copies is >= 1 and <= 99;
        options = new PrintOptions(mode, copies, PageRange.Text, ColourRange.Text, DuplexRange.Text);
        return valid;
    }

    private CheckedPrint? CurrentCheck()
    {
        return checkedPrint is { } check && localDocument == check.Path &&
            DateTimeOffset.UtcNow - check.CheckedAt < TimeSpan.FromMinutes(2) &&
            TryPrintMode(out var mode) && TryOptions(mode, out var options) && check.Options == options ? check : null;
    }

    private async void RunLocalPreflight(object sender, RoutedEventArgs e)
    {
        if (checkingPrint || printEngine is not { } engine || localDocument is not string source ||
            !TryPrintMode(out var mode) || !TryOptions(mode, out var options)) return;
        checkingPrint = true;
        checkedPrint = null;
        localCheckIssue = printerCheckIssue = null;
        UpdatePrintSetup();
        PreflightSummary.Text = "Preparing a local preview…";
        try
        {
            var document = await Task.Run(() => engine.InspectLocal(source, options));
            if (!IsCurrentInput()) return;
            checkedPrint = new(source, options, document, [], DateTimeOffset.UtcNow);
            ShowLocalPreview(document);
            PreflightSummary.Text = document.Summary;
            var queues = latestQueues;
            if (queues.Count == 0) return;
            if (printerProbe is { IsCompleted: false })
            {
                printerCheckIssue = "Windows is still checking an earlier printer. Refresh the printer list and try again.";
                return;
            }
            var selected = PrintQueuePicker.SelectedItem as WindowsQueue;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var token = deadline.Token;
            var probe = Task.Run(() => engine.CheckLocalPrinters(queues, selected, options, document.Document, token), token);
            printerProbe = probe;
            _ = probe.ContinueWith(failed => _ = failed.Exception, TaskContinuationOptions.OnlyOnFaulted);
            try
            {
                var results = await probe.WaitAsync(token);
                if (IsCurrentInput()) checkedPrint = new(source, options, document, results, DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException)
            {
                printerCheckIssue = "A printer driver took too long. Check the printer in Windows and try again.";
            }
        }
        catch (Exception error) { if (IsCurrentInput()) localCheckIssue = error.Message; }
        finally { checkingPrint = false; UpdatePrintSetup(); }

        bool IsCurrentInput() => localDocument == source && TryPrintMode(out var activeMode) &&
            TryOptions(activeMode, out var activeOptions) && activeOptions == options;
    }

    private void ShowLocalPreview(LocalDocumentCheck document)
    {
        using var stream = new MemoryStream(document.Preview);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        LocalPreview.Source = image;
        PreviewTitle.Text = $"Page {document.Document.Pages[0].Number} preview";
        PreviewCard.Visibility = Visibility.Visible;
    }

    private void BrowseLocalDocument(object sender, RoutedEventArgs e)
    {
        var extensions = string.Join(";", DocumentPreparation.AcceptedExtensions.Select(extension => "*" + extension));
        var dialog = new OpenFileDialog { Filter = $"Documents and images|{extensions}|All files|*.*", CheckFileExists = true, Multiselect = true };
        if (dialog.ShowDialog(this) == true) AddLocalDocuments(dialog.FileNames);
    }

    private void DocumentDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void DropLocalDocuments(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files) AddLocalDocuments(files);
        e.Handled = true;
    }

    private void AddLocalDocuments(IEnumerable<string> files)
    {
        LocalUpload? first = null;
        foreach (var file in files)
        {
            if (uploads.Count == 24) { Notice.Text = "Remove a file to add more than 24."; break; }
            if (DocumentPreparation.FormatIssue(Path.GetExtension(file)) is { } issue)
            {
                Notice.Text = $"{Path.GetFileName(file)}: {issue.Detail}";
                continue;
            }
            var upload = uploads.FirstOrDefault(item => string.Equals(item.Path, file, StringComparison.OrdinalIgnoreCase));
            if (upload is null) { upload = new(file); uploads.Add(upload); }
            first ??= upload;
        }
        if (first is not null) LocalFiles.SelectedItem = first;
        LocalFiles.Visibility = uploads.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void LocalFileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!printFormReady) return;
        var upload = LocalFiles.SelectedItem as LocalUpload;
        localDocument = upload?.Path;
        LocalDocumentLabel.Text = upload?.Name ?? "No file selected";
        checkedPrint = null;
        localCheckIssue = printerCheckIssue = null;
        PageRange.Clear();
        ColourRange.Clear();
        DuplexRange.Clear();
        RemoveLocalButton.Visibility = upload is null ? Visibility.Collapsed : Visibility.Visible;
        UpdatePrintSetup();
    }

    private void RemoveLocalDocument(object sender, RoutedEventArgs e)
    {
        var index = LocalFiles.SelectedIndex;
        if (index < 0) return;
        uploads.RemoveAt(index);
        LocalFiles.SelectedIndex = Math.Min(index, uploads.Count - 1);
        LocalFiles.Visibility = uploads.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdatePrintSetup();
    }

    private async void PrintLocalDocument(object sender, RoutedEventArgs e)
    {
        if (queuingPrint || printEngine is not { Paused: false } engine || CurrentCheck() is not { } check ||
            PrintQueuePicker.SelectedItem is not WindowsQueue queue ||
            !CanSubmit(queue, check)) return;
        if (calibrationInProgress)
        {
            Notice.Text = "Wait for the calibration submission to finish.";
            return;
        }
        queuingPrint = true;
        UpdatePrintSetup();
        try
        {
            var job = await Task.Run(() =>
            {
                if (LocalFileStamp.Read(check.Path) != check.File.Approval.Stamp)
                    throw new InvalidOperationException("This file changed. Check it again before printing.");
                return engine.QueueLocal(check.Path, queue, check.Options, check.File.Approval);
            });
            if (ReferenceEquals(checkedPrint, check)) checkedPrint = null;
            RefreshDocuments();
            DocumentJobs.SelectedItem = DocumentJobs.Items.OfType<PrintJob>().FirstOrDefault(item => item.Id == job.Id);
            Notice.Text = "File accepted. Open Activity to see the Windows submission.";
        }
        catch (Exception error) { Notice.Text = error.Message; }
        finally { queuingPrint = false; UpdatePrintSetup(); }
    }

    private void RefreshDocuments()
    {
        if (ledger is null) return;
        var prior = (DocumentJobs.SelectedItem as PrintJob)?.Id;
        try
        {
            var jobs = ledger.Documents();
            var interrupted = ledger.UnresolvedDocuments();
            var counts = ledger.DocumentCounts();
            OperationalCounts.Text = $"{counts.GetValueOrDefault("Accepted")} queued   ·   {counts.GetValueOrDefault("Preparing")} preparing   ·   " +
                $"{counts.GetValueOrDefault("Submitting")} submitting to Windows\n{counts.GetValueOrDefault("SentToWindows")} accepted by Windows   ·   " +
                $"{counts.GetValueOrDefault("NeedsReview")} need review   ·   {counts.GetValueOrDefault("Confirmed")} confirmed";
            latestJobs = jobs;
            unresolvedJobs = interrupted;
            UpdateStationCondition();
            var previousRecovery = (RecoveryJobs.SelectedItem as PrintJob)?.Id;
            RecoveryJobs.ItemsSource = interrupted;
            RecoveryJobs.SelectedItem = interrupted.FirstOrDefault(job => job.Id == previousRecovery) ?? interrupted.FirstOrDefault();
            RecoveryJobActions.Visibility = interrupted.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            RecoveryJobs.Visibility = interrupted.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            RecoveryEmpty.Text = interrupted.Count == 0 ? "No print jobs currently need an output decision." :
                interrupted.Count == 1 ? "One job needs an output decision." : $"{interrupted.Count} jobs need an output decision.";
            refreshingFilters = true;
            try
            {
                var printer = QueuePrinterFilter.SelectedItem as string;
                QueuePrinterFilter.ItemsSource = new[] { "All printers" }
                    .Concat(jobs.Concat(interrupted).Select(job => job.Queue).Distinct()).ToArray();
                QueuePrinterFilter.SelectedItem = printer;
                if (QueuePrinterFilter.SelectedIndex < 0) QueuePrinterFilter.SelectedIndex = 0;
            }
            finally { refreshingFilters = false; }
            ApplyQueueFilter();
            DocumentJobs.SelectedItem = DocumentJobs.Items.OfType<PrintJob>().FirstOrDefault(job => job.Id == prior);
            UpdatePrintSetup();
        }
        catch (Exception error) when (error is System.IO.IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            Notice.Text = "The document ledger could not be read.";
        }
    }

    private PrintJob? SelectedJobForReview => (Views.SelectedIndex == 3 ? RecoveryJobs.SelectedItem : DocumentJobs.SelectedItem) as PrintJob;

    private void QueueFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshingFilters && printFormReady) ApplyQueueFilter();
    }

    private void ApplyQueueFilter()
    {
        var source = QueueStateFilter.SelectedItem as string == "NeedsReview" ? unresolvedJobs : latestJobs;
        var result = source.Where(job =>
            (QueueStateFilter.SelectedIndex <= 0 || job.State == QueueStateFilter.SelectedItem as string) &&
            (QueuePrinterFilter.SelectedIndex <= 0 || job.Queue == QueuePrinterFilter.SelectedItem as string)).ToArray();
        DocumentJobs.ItemsSource = result;
        QueueEmpty.Text = result.Length == 0 ? "No print jobs match these filters." : $"{result.Length} {(result.Length == 1 ? "job" : "jobs")} shown";
    }

    private void OpenInterruptedJobs(object sender, RoutedEventArgs e)
    {
        QueueStateFilter.SelectedItem = "NeedsReview";
        QueuePrinterFilter.SelectedIndex = 0;
        ShowPage(6);
    }

    private void TogglePrinting(object sender, RoutedEventArgs e)
    {
        if (printEngine is null) return;
        printEngine.Paused = !printEngine.Paused;
        UpdatePrintSetup();
        Notice.Text = printEngine.Paused ? "Printing paused. Windows may finish segments it already received." : "Bridge is accepting new print jobs.";
    }

    private void OnDocumentSelected(object sender, SelectionChangedEventArgs? e)
    {
        var selected = DocumentJobs.SelectedItem as PrintJob;
        ReviewLocalButton.IsEnabled = selected?.State is "SentToWindows" or "NeedsReview";
        InspectDocumentButton.IsEnabled = ReviewLocalButton.IsEnabled && spoolerInspection is not { IsCompleted: false };
        CancelDocumentButton.IsEnabled = selected?.State is "Accepted" or "Preparing" or "Submitting";
        OpenDocumentQueueButton.IsEnabled = selected is not null;
        UpdateLiveWindowsEvidence();
    }

    private void UpdateLiveWindowsEvidence()
    {
        if (LiveWindowsEvidence is null) return;
        var observed = DocumentJobs.SelectedItem is PrintJob job ? printEngine?.WindowsEvidence(job.Id) : null;
        LiveWindowsEvidence.Visibility = observed is null ? Visibility.Collapsed : Visibility.Visible;
        if (observed is null) return;
        var issues = observed.QueueIssues.Concat(observed.Segments.SelectMany(segment => segment.Issues)).Distinct();
        var statuses = observed.Segments.Select(segment => segment.Status).Distinct();
        var text = $"Windows spooler · {observed.ObservedAt.ToLocalTime():t}" + (observed.Stale ? " · Stale" : "") +
            $"\n{observed.QueueStatus}\nOriginal jobs: {string.Join(", ", statuses)}";
        if (issues.Any()) text += $"\nReported issues: {string.Join(", ", issues)}";
        if (LiveWindowsEvidence.Text != text) LiveWindowsEvidence.Text = text;
    }

    private async void InspectPrintDocument(object sender, RoutedEventArgs e)
    {
        if (ledger is null || SelectedJobForReview is not PrintJob job || spoolerInspection is { IsCompleted: false }) return;
        try
        {
            var segments = ledger.DocumentSegments(job.Id);
            if (segments.Count == 0) { Notice.Text = "This attempt has no Windows submission evidence."; return; }
            var inspection = Task.Run(() => SpoolerEvidence.Inspect(job.Queue, segments));
            spoolerInspection = inspection;
            InspectDocumentButton.IsEnabled = false;
            var result = await inspection.WaitAsync(TimeSpan.FromSeconds(5));
            if (SelectedJobForReview?.Id == job.Id)
                MessageBox.Show(this, result, "Windows print evidence", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error)
        {
            Notice.Text = $"Windows evidence unavailable ({error.GetType().Name}). Check the original queue and printed sheets.";
        }
        finally
        {
            if (spoolerInspection is { IsCompleted: false } blocked)
                _ = blocked.ContinueWith(task => { _ = task.Exception; Dispatcher.BeginInvoke(() => OnDocumentSelected(this, null)); });
            OnDocumentSelected(this, null);
        }
    }

    private void OpenDocumentQueue(object sender, RoutedEventArgs e)
    {
        if (DocumentJobs.SelectedItem is PrintJob job) OpenQueue(job.Queue);
    }

    private void CancelDocument(object sender, RoutedEventArgs e)
    {
        if (printEngine is null || DocumentJobs.SelectedItem is not PrintJob job ||
            job.State is not ("Accepted" or "Preparing" or "Submitting")) return;
        if (MessageBox.Show(this, "Stop preparing or submitting further pages? Windows may still finish pages it already received.",
                "Stop further printing", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        Notice.Text = printEngine.Cancel(Guid.Parse(job.Id), job.Shop) ? "Stop requested. Check the queue for the resulting state." :
            "Bridge has already left the active submission stage. Check Windows for the original job.";
    }

    private void ReviewPrintDocument(object sender, RoutedEventArgs e)
    {
        if (ledger is null || SelectedJobForReview is not PrintJob job || job.State is not ("SentToWindows" or "NeedsReview"))
        {
            Notice.Text = "Select a print job that needs an output decision.";
            return;
        }
        var segments = string.Join("\n", ledger.DocumentSegments(job.Id).Select(segment =>
            $"Sheets {segment.FirstSheet}–{segment.LastSheet} · Windows job {segment.WindowsId?.ToString() ?? "unknown"} · {segment.State}"));
        var dialog = new Window { Owner = this, Title = "Review physical output", Width = 520, Height = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var body = new DockPanel { Margin = new Thickness(18) };
        var commands = new WrapPanel();
        DockPanel.SetDock(commands, Dock.Bottom);
        body.Children.Add(commands);
        body.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = $"{job.Evidence}\n\n{segments}\n\nConfirm only after checking all intended output. If the job stopped, account for any sheets before closing it.",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,16) }
        });
        dialog.Content = body;
        string? decision = null;
        Add("Confirm complete output", "Confirmed");
        Add("Close stopped job", "OperatorClosed");
        Add("Keep under review", null);
        dialog.ShowDialog();
        if (decision is null) return;
        try
        {
            ledger.UpdateDocument(job, decision, decision == "Confirmed" ? "Operator verified all physical output." :
                "Operator checked the original work and closed it.");
            RefreshDocuments();
        }
        catch (Exception error) { Notice.Text = error.Message; }

        void Add(string label, string? state)
        {
            var button = new Button { Content = label, IsCancel = state is null };
            button.Click += (_, _) => { decision = state; dialog.Close(); };
            commands.Children.Add(button);
        }
    }

    private void ToggleShopPrinter(object sender, RoutedEventArgs e)
    {
        if (!settingsAvailable || Printers.SelectedItem is not WindowsQueue queue || !NativePrint.IsPhysical(queue)) return;
        var routes = new HashSet<string>(settings.ShopPrinters, StringComparer.OrdinalIgnoreCase);
        if (!routes.Remove(queue.Name)) routes.Add(queue.Name);
        if (!SaveSettings(settings with { ShopPrinters = routes })) return;
        Notice.Text = routes.Contains(queue.Name) ? "PaperPrint can request this printer. The Windows driver validates each job." : "Shop access to this printer is disabled.";
        UpdateSelectedPrinter();
        RefreshPrinters(this, e);
    }
}
