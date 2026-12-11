using System;
using System.IO;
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

        var window = new MainWindow();
        MainWindow = window;
        showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-Show");
        showWait = ThreadPool.RegisterWaitForSingleObject(showRequest, (_, _) =>
            Dispatcher.BeginInvoke((Action)ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);
        window.Closing += (_, args) =>
        {
            if (canClose) return;
            args.Cancel = true;
            window.Hide();
        };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open PaperBridge", null, (_, _) => Dispatcher.Invoke(ShowWindow));
        menu.Items.Add("Print documents", null, (_, _) => Dispatcher.Invoke(() => { ShowWindow(); window.ShowPage(5); }));
        menu.Items.Add("Open shop dashboard", null, (_, _) => Dispatcher.Invoke(window.OpenShopDashboard));
        menu.Items.Add("Printers", null, (_, _) => Dispatcher.Invoke(() => { ShowWindow(); window.ShowPage(1); }));
        menu.Items.Add("Recovery centre", null, (_, _) => Dispatcher.Invoke(() => { ShowWindow(); window.ShowPage(3); }));
        menu.Items.Add("Connection and support", null, (_, _) => Dispatcher.Invoke(() => { ShowWindow(); window.ShowPage(4); }));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(ExitBridge));
        appIcon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        tray = new Forms.NotifyIcon
        {
            Icon = appIcon ?? System.Drawing.SystemIcons.Application, Text = "PaperBridge", Visible = true, ContextMenuStrip = menu
        };
        tray.DoubleClick += (_, _) => Dispatcher.Invoke(ShowWindow);
        if (Array.IndexOf(e.Args, "--tray") < 0) ShowWindow();
        window.StartConfiguredListener();
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerChanged;
    }

    private void ShowWindow()
    {
        MainWindow.Show();
        if (MainWindow.WindowState == WindowState.Minimized) MainWindow.WindowState = WindowState.Normal;
        MainWindow.Activate();
    }

    private async void ExitBridge()
    {
        if (canClose) return;
        var window = (MainWindow)MainWindow;
        if (window.CalibrationInProgress || window.PrintInProgress)
        {
            MessageBox.Show("A print job is in progress. Wait for its Windows submission to finish before exiting.", "PaperBridge");
            return;
        }
        canClose = true;
        try { await window.StopListener(); }
        finally { Shutdown(); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerChanged;
        tray?.ContextMenuStrip?.Dispose();
        tray?.Dispose();
        appIcon?.Dispose();
        showWait?.Unregister(null);
        showRequest?.Dispose();
        instance?.ReleaseMutex();
        instance?.Dispose();
        base.OnExit(e);
    }

    private void OnPowerChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume && !Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(() => ((MainWindow?)MainWindow)?.RefreshAfterWake());
    }

    internal static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PaperPrint", "Bridge", "Development");
}
