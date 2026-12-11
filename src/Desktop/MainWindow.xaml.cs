using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace PaperBridge;

public partial class MainWindow : Window
{
    private readonly StationHost station;
    private Ledger? ledger => station.Ledger;
    private PrintEngine? printEngine => station.Engine;
    private readonly DispatcherTimer pairingTimer = new();
    private bool calibrationInProgress;
    internal bool CalibrationInProgress => calibrationInProgress;

    internal MainWindow(string localDataDirectory) : this(new StationHost(localDataDirectory, Dispatcher.CurrentDispatcher))
    {
        Closed += (_, _) => station.Dispose();
    }

    internal MainWindow(StationHost station)
    {
        this.station = station;
        InitializeComponent();
        InitializeStation();
        RefreshAttempts();
        RefreshCalibrations();
        StorageStatus.Text = ledger is null ? "Local ledger unavailable." : $"Local ledger available. SQLite {ledger.Version}.";
        InitializePrinting();
        station.Changed += UpdateListenerStatus;
        station.JobsChanged += RefreshDocuments;
        station.CodeConsumed += ClearConsumedCode;
        Closed += (_, _) =>
        {
            stationTimer.Stop();
            pairingTimer.Stop();
            station.Changed -= UpdateListenerStatus;
            station.JobsChanged -= RefreshDocuments;
            station.CodeConsumed -= ClearConsumedCode;
        };
        UpdateListenerStatus();
        pairingTimer.Tick += (_, _) =>
        {
            pairingTimer.Stop();
            ClearPairCode("Pairing code expired.");
        };
    }

    private async void RefreshPrinters(object sender, RoutedEventArgs args)
    {
        if (!RefreshQueues.IsEnabled) return;
        RefreshQueues.IsEnabled = false;
        CalibrationButton.IsEnabled = false;
        PrinterStatus.Text = "Reading Windows queues…";
        try
        {
            var previous = Printers.SelectedItem as WindowsQueue;
            var discovered = await ReadQueues();
            var queues = discovered.Where(NativePrint.IsPhysical).Select(queue => PrinterCard(queue, discovered)).ToArray();
            latestQueues = queues;
            Printers.ItemsSource = queues;
            Printers.SelectedItem = queues.FirstOrDefault(queue => queue.Name == previous?.Name);
            UpdatePrintPicker(queues);
            UpdateQueueSummary();
            PrinterStatus.Text = queues.Length == 0 ? "No physical printers found. Add a printer in Windows, then refresh." :
                $"Windows queue report at {queues[0].Observed.ToLocalTime():t}. Remote results may be cached.";
        }
        catch (Exception error)
        {
            if (latestQueues.Count == 0) QueueCount.Text = "—";
            PrinterStatus.Text = $"Windows queue discovery failed. {error.Message}";
            OverviewHardware.Text = latestQueues.Count == 0 ? "Windows queue status unavailable." : "Refresh failed. Showing the last observed queues.";
        }
        finally
        {
            RefreshQueues.IsEnabled = true;
            OnPrinterSelected(this, null);
        }
    }

    private void OnPrinterSelected(object sender, SelectionChangedEventArgs? args) => UpdateSelectedPrinter();

    private async void PrintCalibrationTarget(object sender, RoutedEventArgs args)
    {
        if (calibrationInProgress || PrintQueuePicker.SelectedItem is not WindowsQueue queue || !CanCalibrate(queue) || !TryPrintMode(out var selected)) return;
        if (MessageBox.Show(this, $"Send a {selected.WidthMm:g} × {selected.HeightMm:g} mm calibration target to {queue.Name}? Load the selected stock.",
                "Print calibration target", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        calibrationInProgress = true;
        CalibrationButton.IsEnabled = false;
        Notice.Text = "Sending calibration target through Windows…";
        try
        {
            if (ledger is null || printEngine is null) throw new InvalidOperationException("The durable test ledger is unavailable.");
            if (FreeSpace() < 1) throw new InvalidOperationException("The Bridge data drive has less than 1 GiB free. Free space before printing a target.");
            var result = await printEngine.PrintCalibration(queue, selected);
            Notice.Text = result.Evidence;
            RefreshCalibrations(result.Id);
        }
        catch (Exception error) { Notice.Text = error.Message; }
        finally
        {
            calibrationInProgress = false;
            UpdatePrintSetup();
        }
    }

    private void AddSample(object sender, RoutedEventArgs args) => Run(store =>
    {
        ShowCalibrationAttempts.IsChecked = false;
        SwitchRecoveryView(this, args);
        var pages = Enumerable.Range(1, 5).Select(page => new Page(page, Ink.Mono, page <= 3 ? Binding.LongEdge : Binding.Simplex)).ToArray();
        var attempt = store.Accept(Guid.NewGuid().ToString(), JsonSerializer.Serialize(SheetPlan.Build(5, pages, 2)));
        RefreshAttempts(attempt.Id);
        Notice.Text = "Sample accepted into the local simulation ledger.";
    });

    private void SimulateSend(object sender, RoutedEventArgs args) => SubmitSample(interrupted: false);
    private void SimulateInterrupt(object sender, RoutedEventArgs args) => SubmitSample(interrupted: true);

    private void SubmitSample(bool interrupted) => Run(store =>
    {
        if (Attempts.SelectedItem is not Attempt attempt) return;
        var intent = store.Move(attempt, AttemptState.Submitting, "Simulation recorded submission intent.");
        if (interrupted) store.Reconcile();
        else store.Move(intent, AttemptState.Sent, "Simulated handoff. Output requires confirmation.");
        RefreshAttempts(attempt.Id);
        Notice.Text = interrupted ? "Sample held for review after recorded intent." : "Sample handed off. Confirm simulated output to finish.";
    });

    private void ConfirmSample(object sender, RoutedEventArgs args) => Run(store =>
    {
        if (Attempts.SelectedItem is not Attempt attempt) return;
        store.Move(attempt, AttemptState.Confirmed, "Operator confirmed whole simulated order.");
        RefreshAttempts(attempt.Id);
        Notice.Text = "Simulated output confirmed.";
    });

    private void CancelSample(object sender, RoutedEventArgs args) => Run(store =>
    {
        if (Attempts.SelectedItem is not Attempt attempt) return;
        store.Move(attempt, AttemptState.Cancelled, "Operator cancelled before simulated submission.");
        RefreshAttempts(attempt.Id);
        Notice.Text = "Sample cancelled before simulated submission.";
    });

    private void Run(Action<Ledger> action)
    {
        if (ledger is null)
        {
            Notice.Text = "Simulation is unavailable. Check the Connection tab for storage status.";
            return;
        }
        try { action(ledger); }
        catch (Exception failure)
        {
            Notice.Text = $"Simulation action could not be completed ({failure.GetType().Name}).";
        }
    }

    private void RefreshAttempts(string? selection = null)
    {
        var attempts = ledger?.List();
        Attempts.ItemsSource = attempts;
        Attempts.SelectedItem = attempts?.Find(attempt => attempt.Id == selection);
    }

    private void OnAttemptSelected(object sender, SelectionChangedEventArgs? args)
    {
        if (ShowCalibrationAttempts.IsChecked == true) return;
        var selected = Attempts.SelectedItem as Attempt;
        SendSampleButton.IsEnabled = InterruptButton.IsEnabled = CancelButton.IsEnabled = selected?.State == AttemptState.Accepted;
        ConfirmButton.IsEnabled = selected?.State is AttemptState.Sent or AttemptState.NeedsReview;
        AttemptDetail.Text = selected is null ? "Select a sample to see what happened." :
            $"{selected.Evidence}\nLocal simulation ledger • {DateTimeOffset.Parse(selected.Time).ToLocalTime():g} • Revision {selected.Revision}";
    }

    internal static TimeSpan ListenerBackoff(int failures) =>
        TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Clamp(failures, 1, 6))));

    private async void StartDiagnostic(object sender, RoutedEventArgs args) => await station.StartAsync();

    private async void StopDiagnostic(object sender, RoutedEventArgs args)
    {
        await station.StopAsync();
        pairingTimer.Stop();
        ClearPairCode("");
    }

    private async void OpenPairing(object sender, RoutedEventArgs args)
    {
        PairButton.IsEnabled = false;
        PairStatus.Text = "Checking PaperPrint…";
        try
        {
            var code = await station.BeginPairing();
            PairCode.Text = code.Value;
            PairCode.Visibility = Visibility.Visible;
            PairCode.Focus();
            PairCode.SelectAll();
            PairStatus.Text = "Enter the code in PaperPrint, then choose Connect Bridge.";
            pairingTimer.Stop();
            pairingTimer.Interval = code.Expires - DateTimeOffset.UtcNow;
            pairingTimer.Start();
        }
        catch (Exception error) when (error is InvalidOperationException or System.Net.Http.HttpRequestException or
            OperationCanceledException or System.IO.IOException or UnauthorizedAccessException or JsonException or
            System.Security.Cryptography.CryptographicException)
        {
            ClearPairCode("Pairing is unavailable. Check the network and the PaperPrint signer endpoint.");
        }
        finally { PairButton.IsEnabled = station.Listening; }
    }

    private void ClearConsumedCode()
    {
        pairingTimer.Stop();
        ClearPairCode("Check the connection status in the shop dashboard.");
    }

    private void ClearPairCode(string status)
    {
        PairCode.Clear();
        PairCode.Visibility = Visibility.Collapsed;
        PairStatus.Text = status;
    }

    private void RemovePairing(object sender, RoutedEventArgs args)
    {
        if (station.Listening || !station.IsPaired || PrintInProgress) return;
        if (MessageBox.Show(this, "Remove this PC's shop binding?", "Unpair PaperBridge", MessageBoxButton.YesNo,
            MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { station.Unpair(); ClearPairCode("Shop binding removed."); }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        { ClearPairCode("The shop binding could not be removed."); }
    }
}
