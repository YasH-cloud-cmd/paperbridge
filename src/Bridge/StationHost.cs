using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.AspNetCore.Builder;

namespace PaperBridge;

// Owned by App for the signed-in user's session. State changes are dispatched
// to the application dispatcher whether or not a window has been created.
internal sealed class StationHost : IDisposable
{
    private readonly Dispatcher dispatcher;
    private readonly DispatcherTimer retry = new();
    private readonly string data;
    private WebApplication? listener;
    private Task? starting;
    private int failures;
    private bool wanted;
    private volatile Pairing? pairing;
    private volatile StationSettings settings = StationSettings.Empty();

    public StationHost(string data, Dispatcher dispatcher)
    {
        this.data = data;
        this.dispatcher = dispatcher;
        SettingsPath = Path.Combine(data, "station.json");
        try { settings = StationSettings.Read(SettingsPath); SettingsAvailable = true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { Status = "Station settings could not be read."; }
        try
        {
            var ledger = new Ledger(data);
            ledger.Reconcile();
            ledger.ReconcileCalibration();
            Engine = new PrintEngine(ledger, data, () => Settings, () => dispatcher.BeginInvoke((Action)(() => JobsChanged?.Invoke())));
            Ledger = ledger;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        { Status = "The local print ledger is unavailable."; }
        retry.Tick += (_, _) => { retry.Stop(); _ = StartAsync(); };
    }

    public event Action? Changed;
    public event Action? JobsChanged;
    public event Action? CodeConsumed;
    public Ledger? Ledger { get; }
    public PrintEngine? Engine { get; }
    public string SettingsPath { get; }
    public bool SettingsAvailable { get; }
    public StationSettings Settings { get => settings; set => settings = value; }
    public bool Listening => listener is not null;
    public bool IsPaired => pairing?.IsPaired == true;
    public int Sessions { get; private set; }
    public string Status { get; private set; } = "Starting the local listener…";
    public bool IsBusy => Engine?.IsBusy == true;

    public Task StartAsync()
    {
        wanted = true;
        if (listener is not null) return Task.CompletedTask;
        return starting is { IsCompleted: false } ? starting : starting = StartListener();
    }

    private async Task StartListener()
    {
        try
        {
            pairing ??= Pairing.FromConfiguration(data, ConfirmPair);
            listener = await Loopback.Start(pairing, delta => dispatcher.BeginInvoke((Action)(() =>
            {
                Sessions = Math.Max(0, Sessions + delta);
                if (Listening) PublishStatus();
            })), Engine, currentPairing: () => pairing);
            failures = 0;
            PublishStatus();
        }
        catch (Exception error)
        {
            var conflict = error.GetBaseException() is System.Net.Sockets.SocketException;
            Status = conflict ? "Port 17171 is unavailable. PaperBridge will retry." : "Check PaperBridge's installation and pairing data.";
            Changed?.Invoke();
            if (wanted && conflict)
            {
                retry.Interval = TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Clamp(++failures, 1, 6))));
                retry.Start();
            }
        }
    }

    private void PublishStatus()
    {
        Status = Engine is null ? "The local print ledger is unavailable." :
            Sessions > 0 ? "Connected to the PaperPrint dashboard." :
            IsPaired ? "Paired. Connect from the PaperPrint dashboard." :
            "Ready to pair with the PaperPrint dashboard.";
        Changed?.Invoke();
    }

    public async Task<Pairing.PairingCode> BeginPairing()
    {
        if (!Listening) throw new InvalidOperationException("The local listener is unavailable.");
        if (pairing is null)
        {
            await SignerConfiguration.Download(data);
            pairing = Pairing.FromConfiguration(data, ConfirmPair);
        }
        return (pairing ?? throw new InvalidOperationException("The website signing key is unavailable.")).Begin();
    }

    private async Task<bool> ConfirmPair(string _) => await dispatcher.InvokeAsync(() =>
    {
        CodeConsumed?.Invoke();
        return true;
    });

    public void Unpair()
    {
        if (Listening || IsBusy || pairing is null) throw new InvalidOperationException("Stop the listener and wait for print activity to finish first.");
        pairing.RemoveBinding();
        pairing = null;
        Changed?.Invoke();
    }

    public void Wake()
    {
        Engine?.Inventory.RequestRefresh();
        if (wanted && listener is null) _ = StartAsync();
    }

    public async Task StopAsync()
    {
        wanted = false;
        retry.Stop();
        if (starting is not null) await starting;
        pairing?.CancelPairing();
        var running = listener;
        listener = null;
        if (running is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await running.StopAsync(timeout.Token); }
            catch (OperationCanceledException) { }
            finally { await running.DisposeAsync(); }
        }
        Sessions = 0;
        Status = "Listener stopped.";
        Changed?.Invoke();
    }

    public void Dispose()
    {
        retry.Stop();
        Engine?.Dispose();
    }
}
