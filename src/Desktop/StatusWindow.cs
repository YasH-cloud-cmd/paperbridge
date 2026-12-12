using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace PaperBridge;

internal sealed class StatusWindow : Window
{
    private readonly StationHost station;
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
    private readonly TextBlock attention = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
    private readonly TextBox code = new() { IsReadOnly = true, Visibility = Visibility.Collapsed };
    private readonly TextBlock pairStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button pair = new() { Content = "Get pairing code" };
    private readonly DispatcherTimer expiry = new();

    internal StatusWindow(StationHost station, Action diagnostics)
    {
        this.station = station;
        Title = "PaperBridge";
        Width = 460;
        MinWidth = 360;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var content = new StackPanel { Margin = new Thickness(20) };
        Content = content;
        content.Children.Add(new TextBlock { Text = "PaperBridge", FontSize = 24, Margin = new Thickness(0, 0, 0, 10) });
        content.Children.Add(status);
        content.Children.Add(attention);
        var controls = new WrapPanel();
        content.Children.Add(controls);
        var website = new Button { Content = "Open PaperPrint" };
        website.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(Loopback.Origin + "/shopkeeper") { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { attention.Text = "Windows could not open PaperPrint."; }
        };
        controls.Children.Add(website);
        controls.Children.Add(pair);
        var support = new Button { Content = "Diagnostics" };
        support.Click += (_, _) => diagnostics();
        controls.Children.Add(support);
        content.Children.Add(code);
        content.Children.Add(pairStatus);
        content.Children.Add(new TextBlock { Text = $"Version {App.DisplayVersion}", Margin = new Thickness(0, 12, 0, 0) });
        System.Windows.Automation.AutomationProperties.SetName(code, "One-time pairing code");
        expiry.Tick += (_, _) => { ClearCode(); pairStatus.Text = "Pairing code expired."; };
        pair.Click += (_, _) => BeginPairing();
        station.Changed += Refresh;
        station.JobsChanged += Refresh;
        station.CodeConsumed += ClearCode;
        Closed += (_, _) =>
        {
            station.Changed -= Refresh;
            station.JobsChanged -= Refresh;
            station.CodeConsumed -= ClearCode;
            expiry.Stop();
        };
        Refresh();
    }

    private void Refresh()
    {
        status.Text = station.Status;
        pair.IsEnabled = station.Listening;
        try
        {
            var counts = station.Ledger?.DocumentCounts();
            var holds = counts is not null && counts.TryGetValue("NeedsReview", out var pending) ? pending : 0;
            attention.Text = holds > 0 ? "A print attempt needs review. Open Diagnostics to check the original Windows job." :
                !station.SettingsAvailable ? "Printer permissions could not be read." : "";
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { attention.Text = "The local print ledger is unavailable."; }
        attention.Visibility = attention.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void BeginPairing()
    {
        pair.IsEnabled = false;
        pairStatus.Text = "Checking PaperPrint…";
        try
        {
            var pending = await station.BeginPairing();
            code.Text = pending.Value;
            code.Visibility = Visibility.Visible;
            code.Focus();
            code.SelectAll();
            pairStatus.Text = "Enter this code in PaperPrint, then choose Connect Bridge.";
            expiry.Stop();
            expiry.Interval = pending.Expires - DateTimeOffset.UtcNow;
            expiry.Start();
        }
        catch (OperationCanceledException)
        { pairStatus.Text = $"PaperPrint did not respond in {SignerConfiguration.DownloadTimeout.TotalSeconds:g} seconds. Check the shop’s internet connection and try again."; }
        catch (Exception error) when (error is InvalidOperationException or System.Net.Http.HttpRequestException or
            System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException or
            System.Security.Cryptography.CryptographicException)
        { pairStatus.Text = "Could not prepare a code. Check the network and PaperPrint signer endpoint."; }
        finally { pair.IsEnabled = station.Listening; }
    }

    private void ClearCode()
    {
        expiry.Stop();
        code.Clear();
        code.Visibility = Visibility.Collapsed;
        pairStatus.Text = "";
    }
}
