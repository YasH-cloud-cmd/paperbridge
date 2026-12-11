using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace PaperBridge;

public partial class MainWindow
{
    private void OpenSimulation(object sender, RoutedEventArgs e)
    {
        SimulationTools.Visibility = Visibility.Visible;
        ShowCalibrationAttempts.Visibility = Visibility.Visible;
        ShowCalibrationAttempts.IsChecked = false;
        SwitchRecoveryView(sender, e);
        ShowPage(3);
    }
    private IReadOnlyList<CalibrationAttempt> calibrationAttempts = [];
    private Task<string>? calibrationObservation;

    private void RefreshCalibrations(string? selectedId = null)
    {
        calibrationAttempts = ledger?.Calibrations() ?? [];
        ReviewCount.Text = ledger is null ? "—" : calibrationAttempts.Count(attempt => attempt.State is "SentToWindows" or "NeedsReview").ToString();
        LiveAttempts.ItemsSource = calibrationAttempts;
        LiveAttempts.SelectedItem = calibrationAttempts.FirstOrDefault(item => item.Id == selectedId);
        if (ShowCalibrationAttempts.IsChecked == true) PresentLiveRecovery();
        UpdateSelectedPrinter();
    }

    private bool HasOpenCalibration(WindowsQueue queue) => calibrationAttempts.Any(attempt => attempt.Queue == queue.Name &&
        attempt.State is "Prepared" or "Submitting" or "SentToWindows" or "NeedsReview");

    private void SwitchRecoveryView(object sender, RoutedEventArgs e)
    {
        if (ShowCalibrationAttempts.IsChecked == true)
        {
            Attempts.Visibility = ConfirmButton.Visibility = CancelButton.Visibility = Visibility.Collapsed;
            LiveAttempts.Visibility = RefreshEvidenceButton.Visibility = OpenAttemptQueueButton.Visibility = ConfirmCalibrationButton.Visibility =
                ClearCalibrationButton.Visibility = Visibility.Visible;
            PresentLiveRecovery();
        }
        else
        {
            LiveAttempts.Visibility = RefreshEvidenceButton.Visibility = OpenAttemptQueueButton.Visibility = ConfirmCalibrationButton.Visibility =
                ClearCalibrationButton.Visibility = Visibility.Collapsed;
            Attempts.Visibility = ConfirmButton.Visibility = CancelButton.Visibility = Visibility.Visible;
            OnAttemptSelected(this, null);
        }
    }

    private void OnCalibrationSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ShowCalibrationAttempts.IsChecked == true) PresentLiveRecovery();
    }

    private void PresentLiveRecovery()
    {
        var attempt = LiveAttempts.SelectedItem as CalibrationAttempt;
        OpenAttemptQueueButton.IsEnabled = attempt is not null;
        RefreshEvidenceButton.IsEnabled = attempt is not null && calibrationObservation is not { IsCompleted: false };
        ConfirmCalibrationButton.IsEnabled = ClearCalibrationButton.IsEnabled = !calibrationInProgress &&
            attempt?.State is "SentToWindows" or "NeedsReview";
        ConfirmButton.Visibility = CancelButton.Visibility = Visibility.Collapsed;
        AttemptDetail.Text = attempt is null ? "Print an A4 target to create a real calibration record." :
            $"{attempt.Evidence}\nLocal calibration ledger • {DateTimeOffset.Parse(attempt.ChangedAt).ToLocalTime():g}" +
            (attempt.WindowsJobId.HasValue ? $" • Windows job {attempt.WindowsJobId.Value}" : "");
    }

    private void OpenCalibrationQueue(object sender, RoutedEventArgs e)
    {
        if (LiveAttempts.SelectedItem is CalibrationAttempt attempt) OpenQueue(attempt.Queue);
    }

    private async void RefreshCalibrationEvidence(object sender, RoutedEventArgs e)
    {
        if (LiveAttempts.SelectedItem is not CalibrationAttempt attempt || calibrationObservation is { IsCompleted: false }) return;
        RefreshEvidenceButton.IsEnabled = false;
        var query = Task.Run(() => CalibrationJobs.Observe(attempt));
        calibrationObservation = query;
        string evidence;
        try { evidence = await query.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error)
        {
            if (!query.IsCompleted)
                _ = query.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            evidence = $"{DateTimeOffset.Now:g} • Windows queue observation unavailable ({error.GetType().Name}). Check the printer.";
        }
        if (LiveAttempts.SelectedItem is CalibrationAttempt selected && selected.Id == attempt.Id && ShowCalibrationAttempts.IsChecked == true)
        {
            AttemptDetail.Text = evidence;
            RefreshEvidenceButton.IsEnabled = query.IsCompleted;
            if (!query.IsCompleted) _ = query.ContinueWith(_ => Dispatcher.BeginInvoke((Action)PresentLiveRecovery));
        }
    }

    private void ConfirmCalibrationOutput(object sender, RoutedEventArgs e) => CloseCalibration(
        "Confirm printed test sheet", "I checked the printer and physically verified the calibration test sheet.",
        "Confirmed", "Operator verified the physical calibration sheet.");

    private void CloseCalibrationWithoutOutput(object sender, RoutedEventArgs e) => CloseCalibration(
        "Close stopped test", "I checked the device and Windows queue. This test is stopped, and I accounted for any sheets it produced.",
        "OperatorClosed", "Operator reviewed the queue and accounted for any output from the stopped test.");

    private void CloseCalibration(string title, string question, string state, string evidence)
    {
        if (calibrationInProgress || ledger is null || LiveAttempts.SelectedItem is not CalibrationAttempt attempt ||
            attempt.State is not ("SentToWindows" or "NeedsReview")) return;
        if (MessageBox.Show(this, question, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            ledger.UpdateCalibration(attempt, state, attempt.WindowsJobId, evidence);
            RefreshCalibrations(attempt.Id);
            Notice.Text = evidence;
        }
        catch (Exception error) { Notice.Text = $"Could not record the operator decision ({error.GetType().Name})."; }
    }
}
