using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using Forms = System.Windows.Forms;

namespace PaperBridge;

public partial class App : Application
{
    private Mutex? instance;
    private Forms.NotifyIcon? tray;
    private System.Drawing.Icon? appIcon;
    private EventWaitHandle? showRequest;
    private RegisteredWaitHandle? showWait;
    private StationHost? station;
    private StatusWindow? statusWindow;
    private MainWindow? diagnostics;
    private bool canClose;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--render-worker", var renderDirectory])
        {
            Shutdown(System.Threading.Tasks.Task.Run(() => DocumentPreparation.RenderWorker(renderDirectory)).GetAwaiter().GetResult());
            return;
        }
        if (e.Args is ["--spool-worker", var spoolDirectory])
        {
            Shutdown(System.Threading.Tasks.Task.Run(() => SpoolWorker.Run(spoolDirectory)).GetAwaiter().GetResult());
            return;
        }
        if (Array.IndexOf(e.Args, "--self-test") >= 0)
        {
            Shutdown(SelfTest.Run(e.Args));
            return;
        }

        var name = @"Local\PaperBridge-" + System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        instance = new Mutex(false, name);
        bool acquired;
        try { acquired = instance.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
        {
            instance.Dispose();
            instance = null;
            if (e.Args is ["--upgrade-installed", ..])
            {
                Shutdown(4);
                return;
            }
            if (e.Args is ["--install"])
                MessageBox.Show("Exit PaperBridge from the Windows notification area before installing an update.", "PaperBridge Setup");
            else if (Array.IndexOf(e.Args, "--tray") < 0 && EventWaitHandle.TryOpenExisting(name + "-Show", out var running))
            {
                using (running) running.Set();
            }
            Shutdown();
            return;
        }

        if (e.Args is ["--upgrade-installed", ..])
        {
            try { BridgeSetup.UpgradeInstalled(); Shutdown(); }
            catch (Exception error)
            {
                if (e.Args is ["--upgrade-installed", var report]) File.WriteAllText(report, error.ToString());
                Shutdown(1);
            }
            return;
        }

        if (e.Args is ["--install"])
        {
            var installed = BridgeSetup.Install();
            instance.ReleaseMutex();
            instance.Dispose();
            instance = null;
            if (installed is not null)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(installed) { UseShellExecute = true });
            Shutdown();
            return;
        }

        station = new StationHost(DataDirectory, Dispatcher);
        showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-Show");
        showWait = ThreadPool.RegisterWaitForSingleObject(showRequest, (_, _) =>
            Dispatcher.BeginInvoke((Action)ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open PaperBridge", null, (_, _) => Dispatcher.Invoke(ShowWindow));
        menu.Items.Add("Open PaperPrint", null, (_, _) => Dispatcher.Invoke(OpenDashboard));
        menu.Items.Add("Diagnostics", null, (_, _) => Dispatcher.Invoke(ShowDiagnostics));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(ExitBridge));
        appIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        tray = new Forms.NotifyIcon
        {
            Icon = appIcon ?? System.Drawing.SystemIcons.Application, Text = "PaperBridge", Visible = true, ContextMenuStrip = menu
        };
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowWindow);
        if (Array.IndexOf(e.Args, "--tray") < 0) ShowWindow();
        _ = station.StartAsync();
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerChanged;
    }

    private void ShowWindow()
    {
        if (station is null) return;
        if (statusWindow is null)
        {
            statusWindow = new StatusWindow(station, ShowDiagnostics);
            statusWindow.Closed += (_, _) => statusWindow = null;
        }
        Reveal(statusWindow);
    }

    private void ShowDiagnostics()
    {
        if (station is null) return;
        if (diagnostics is null)
        {
            diagnostics = new MainWindow(station);
            diagnostics.ShowPage(4);
            diagnostics.Closing += (_, args) =>
            {
                if (canClose || !diagnostics.CalibrationInProgress) return;
                args.Cancel = true;
                diagnostics.Hide();
            };
            diagnostics.Closed += (_, _) => diagnostics = null;
        }
        Reveal(diagnostics);
    }

    private static void Reveal(Window window)
    {
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    private void OpenDashboard()
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Loopback.Origin + "/shopkeeper") { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { ShowWindow(); }
    }

    private async void ExitBridge()
    {
        if (canClose) return;
        if (station?.IsBusy == true || diagnostics?.CalibrationInProgress == true)
        {
            MessageBox.Show("A print job is in progress. Wait for its Windows submission to finish before exiting.", "PaperBridge");
            return;
        }
        canClose = true;
        try { if (station is not null) await station.StopAsync(); }
        finally { Shutdown(); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerChanged;
        tray?.ContextMenuStrip?.Dispose();
        tray?.Dispose();
        appIcon?.Dispose();
        station?.Dispose();
        showWait?.Unregister(null);
        showRequest?.Dispose();
        instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }

    private void OnPowerChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume && !Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(() => station?.Wake());
    }

    internal static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PaperPrint", "Bridge", "Development");

    internal static string DisplayVersion =>
        typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ??
        typeof(App).Assembly.GetName().Version?.ToString() ?? "Unknown";
}
