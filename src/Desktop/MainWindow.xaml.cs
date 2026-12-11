using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.AspNetCore.Builder;

namespace PaperBridge;

public partial class MainWindow : Window
{
    private Ledger? ledger;
    private PrintEngine? printEngine;
    private WebApplication? host;
    private volatile Pairing? pairing;
    private readonly DispatcherTimer pairingTimer = new();
    private bool calibrationInProgress;
    internal bool CalibrationInProgress => calibrationInProgress;

    public MainWindow() : this(App.DataDirectory) { }

    internal MainWindow(string localDataDirectory)
    {
        settingsPath = System.IO.Path.Combine(localDataDirectory, "station.json");
        InitializeComponent();
        InitializeStation();
        try
        {
            ledger = new Ledger(localDataDirectory);
            ledger.Reconcile();
            ledger.ReconcileCalibration();
            printEngine = new PrintEngine(ledger, localDataDirectory, () => settings, () => Dispatcher.BeginInvoke((Action)RefreshDocuments));
            RefreshAttempts();
            RefreshCalibrations();
            StorageStatus.Text = $"Simulation ledger available. SQLite {ledger.Version}.";
        }
        catch (Exception error)
        {
            ledger = null;
            StorageStatus.Text = $"Simulation ledger unavailable ({error.GetType().Name}).";
        }
        InitializePrinting();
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

    private bool automaticListener;
    private int listenerFailures;
    private DispatcherTimer? listenerRetry;

    internal static TimeSpan ListenerBackoff(int failures) =>
        TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Clamp(failures, 1, 6))));

    private async void StartDiagnostic(object sender, RoutedEventArgs args)
    {
        if (!StartButton.IsEnabled || host is not null) return;
        listenerRetry?.Stop();
        StartButton.IsEnabled = false;
        RemovePairButton.IsEnabled = false;
        try
        {
            pairing ??= Pairing.FromConfiguration(App.DataDirectory, ConfirmPair);
            host = await Loopback.Start(pairing, delta => Dispatcher.BeginInvoke(() => ChangeSessions(delta)), printEngine,
                currentPairing: () => pairing);
            listenerFailures = 0;
            StopButton.IsEnabled = true;
            ConnectionSummary.Text = pairing?.IsPaired == true ? "Paired" : "Pairing needed";
            PairButton.IsEnabled = true;
            HostStatus.Text = pairing?.IsPaired == true ? "Use Connect Bridge in the PaperPrint shop dashboard." :
                "Get a one-time code to link this app to your PaperPrint shop.";
            RemovePairButton.IsEnabled = pairing?.IsPaired == true;
        }
        catch (Exception error)
        {
            var bindFailed = error is System.IO.IOException && error.GetBaseException() is System.Net.Sockets.SocketException;
            HostStatus.Text = bindFailed ? "Could not listen on loopback port 17171. Check for another process using the port." :
                "Bridge setup could not start. Check the signer configuration or the local installation data.";
            ConnectionSummary.Text = "Unavailable";
            StartButton.IsEnabled = true;
            RemovePairButton.IsEnabled = pairing?.IsPaired == true;
            if (automaticListener && bindFailed)
            {
                listenerRetry ??= new DispatcherTimer();
                listenerRetry.Tick -= RetryListener;
                listenerRetry.Tick += RetryListener;
                listenerRetry.Interval = ListenerBackoff(++listenerFailures);
                HostStatus.Text += $" Retrying in {listenerRetry.Interval.TotalSeconds:0} seconds.";
                listenerRetry.Start();
            }
        }
        UpdateStationCondition();
    }

    private void RetryListener(object? sender, EventArgs args)
    {
        listenerRetry?.Stop();
        if (automaticListener) StartDiagnostic(this, new RoutedEventArgs());
    }

    private async void OpenPairing(object sender, RoutedEventArgs args)
    {
        if (host is null) return;
        PairButton.IsEnabled = false;
        try
        {
            if (pairing is null)
            {
                PairStatus.Text = "Checking the PaperPrint website…";
                await SignerConfiguration.Download(App.DataDirectory);
                if (host is null) return;
                pairing = Pairing.FromConfiguration(App.DataDirectory, ConfirmPair);
            }
            if (pairing is not { } ready) return;
            var code = ready.Begin();
            PairCode.Text = code.Value;
            PairCode.Visibility = Visibility.Visible;
            PairCode.Focus();
            PairCode.SelectAll();
            PairStatus.Text = "Enter this one-time code on your shop dashboard, then click Connect Bridge.";
            pairingTimer.Stop();
            pairingTimer.Interval = code.Expires - DateTimeOffset.UtcNow;
            pairingTimer.Start();
        }
        catch (Exception error) when (error is InvalidOperationException or System.Net.Http.HttpRequestException or OperationCanceledException
            or System.IO.IOException or UnauthorizedAccessException or JsonException or System.Security.Cryptography.CryptographicException)
        {
            ClearPairCode("Could not prepare a pairing code. Check your internet connection or ask your PaperPrint administrator to enable Bridge pairing.");
        }
        finally { PairButton.IsEnabled = host is not null; }
    }

    private async Task<bool> ConfirmPair(string shop) => await Dispatcher.InvokeAsync(() =>
    {
        pairingTimer.Stop();
        ClearPairCode($"Pairing with {shop}. Check the connection status in the shop dashboard.");
        return true;
    });

    private void ClearPairCode(string status)
    {
        PairCode.Clear();
        PairCode.Visibility = Visibility.Collapsed;
        PairStatus.Text = status;
    }

    private void RemovePairing(object sender, RoutedEventArgs args)
    {
        if (host is not null || pairing?.IsPaired != true) return;
        if (PrintInProgress)
        {
            ClearPairCode("Wait for active print work to finish before removing this shop binding.");
            return;
        }
        if (MessageBox.Show(this, "Remove this PC's shop binding? Starting the listener again creates a new installation identity.",
                "Unpair PaperPrint", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            pairing.RemoveBinding();
            pairing = null;
            RemovePairButton.IsEnabled = false;
            ClearPairCode("Shop binding removed.");
        }
        catch (System.IO.IOException) { ClearPairCode("The binding could not be removed. Check the local data folder."); }
        catch (UnauthorizedAccessException) { ClearPairCode("Windows denied access to the installation identity."); }
    }

    private async void StopDiagnostic(object sender, RoutedEventArgs args)
    {
        try { await StopListener(); }
        finally
        {
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            PairButton.IsEnabled = false;
            RemovePairButton.IsEnabled = pairing?.IsPaired == true;
            pairingTimer.Stop();
            ClearPairCode("");
            HostStatus.Text = "Listener stopped.";
            ConnectionSummary.Text = "Stopped";
        }
    }

    internal async Task StopListener()
    {
        automaticListener = false;
        listenerRetry?.Stop();
        if (host is null) return;
        pairing?.CancelPairing();
        var listener = host;
        host = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await listener.StopAsync(timeout.Token); }
        catch (OperationCanceledException) { }
        finally { await listener.DisposeAsync(); }
    }
}
