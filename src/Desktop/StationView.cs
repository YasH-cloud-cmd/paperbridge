using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PaperBridge;

public partial class MainWindow
{
    private readonly string settingsPath;
    private volatile StationSettings settings = StationSettings.Empty();
    private bool settingsAvailable;
    private IReadOnlyList<WindowsQueue> latestQueues = [];
    private Task<IReadOnlyList<WindowsQueue>>? discovery;
    private Task<DriverProfile>? driverRead;
    private WindowsQueue? requestedProfile;
    private WindowsQueue? selectedProfileQueue;
    private DriverProfile? selectedProfile;
    private int activeSessions;
    private readonly DispatcherTimer stationTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private string? ippSelected;
    private bool ippReading;

    private void InitializeStation()
    {
        try
        {
            settings = StationSettings.Read(settingsPath);
            settingsAvailable = true;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            Notice.Text = "Station settings could not be read. Printer management actions are unavailable.";
        }
        Navigation.SelectedIndex = 0;
        try { StartWithWindows.IsChecked = StationStartup.Enabled; }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException)
        {
            StartWithWindows.IsEnabled = false;
            StartWithWindows.ToolTip = "Windows denied access to startup settings.";
        }
        Loaded += (_, _) => RefreshPrinters(this, new RoutedEventArgs());
        stationTimer.Tick += (_, _) =>
        {
            RefreshPrinters(this, new RoutedEventArgs());
            CheckDisk();
        };
        stationTimer.Start();
        CheckDisk();
    }

    private void Navigate(object sender, SelectionChangedEventArgs e)
    {
        if (Views is null || Navigation.SelectedIndex < 0) return;
        if (Navigation.SelectedItem is not ListBoxItem { Tag: string tag } || !int.TryParse(tag, out var page)) return;
        if (Views.SelectedIndex == 3 && page != 3 && SimulationTools is not null)
        {
            SimulationTools.Visibility = Visibility.Collapsed;
            ShowCalibrationAttempts.Visibility = Visibility.Collapsed;
            ShowCalibrationAttempts.IsChecked = true;
            SwitchRecoveryView(this, e);
        }
        Views.SelectedIndex = page;
    }

    private void GoTo(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string index } && int.TryParse(index, out var page)) ShowPage(page);
    }

    internal void ShowPage(int page) =>
        Navigation.SelectedItem = Navigation.Items.OfType<ListBoxItem>().Single(item => Equals(item.Tag, page.ToString(CultureInfo.InvariantCulture)));

    private void OpenPrinterVerification(object sender, RoutedEventArgs e)
    {
        if (Printers.SelectedItem is not WindowsQueue queue || !NativePrint.IsPhysical(queue)) return;
        PrintQueuePicker.SelectedItem = PrintQueuePicker.Items.OfType<WindowsQueue>().FirstOrDefault(item => SameQueue(queue, item));
        ShowPage(2);
    }

    internal void CreateSampleForTest() => AddSample(this, new RoutedEventArgs());
    internal void StartConfiguredListener()
    {
        automaticListener = true;
        RefreshPrinters(this, new RoutedEventArgs());
        StartDiagnostic(this, new RoutedEventArgs());
    }

    internal void RefreshAfterWake()
    {
        RefreshPrinters(this, new RoutedEventArgs());
        if (automaticListener && host is null) StartDiagnostic(this, new RoutedEventArgs());
    }

    internal void OpenShopDashboard() => Open(Loopback.Origin + "/shopkeeper");

    private void OpenDashboard(object sender, RoutedEventArgs e) => OpenShopDashboard();
    private void OpenPrinterSettings(object sender, RoutedEventArgs e) =>
        Open("ms-settings:printers", "Windows could not open Printers & scanners. Open it from the Settings app.");

    private void OpenWindowsQueue(object sender, RoutedEventArgs e)
    {
        if (Printers.SelectedItem is WindowsQueue queue) OpenQueue(queue.Name);
    }

    private void OpenQueue(string name)
    {
        try
        {
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var start = new ProcessStartInfo(Path.Combine(system, "rundll32.exe")) { UseShellExecute = false };
            start.ArgumentList.Add("printui.dll,PrintUIEntry");
            start.ArgumentList.Add("/o");
            start.ArgumentList.Add("/n");
            start.ArgumentList.Add(name);
            using var launched = Process.Start(start);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Notice.Text = "Windows could not open the selected printer queue.";
        }
    }

    private void Open(string destination, string failure = "Windows could not open the shop dashboard.")
    {
        try { using var launched = Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true }); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Notice.Text = failure;
        }
    }

    private async Task<IReadOnlyList<WindowsQueue>> ReadQueues()
    {
        if (discovery is null) discovery = Task.Run(WindowsQueues.Discover);
        try { return await discovery.WaitAsync(TimeSpan.FromSeconds(4)); }
        finally
        {
            if (discovery.IsCompleted) discovery = null;
        }
    }

    private void UpdateQueueSummary()
    {
        QueueCount.Text = latestQueues.Count.ToString(CultureInfo.CurrentCulture);
        var blocked = latestQueues.Count(queue => queue.HasBlockingStatus);
        OverviewHardware.Text = blocked == 0
            ? "No blocking flags in the latest Windows queue report."
            : $"Windows reports a blocking condition on {blocked} {(blocked == 1 ? "queue" : "queues")}. Open Printers to inspect it.";
        UpdateStationCondition();
    }

    private void UpdateStationCondition()
    {
        var enabled = latestQueues.Where(queue => NativePrint.IsPhysical(queue) && settings.ShopPrinters.Contains(queue.Name)).ToArray();
        StationCondition.Text = !settingsAvailable || ledger is null || pairing is not { IsPaired: true } || enabled.Length == 0 ||
            latestJobs.Any(job => job.State == "NeedsReview")
            ? "Action required"
            : host is null || printEngine is not { Paused: false } ||
                enabled.All(queue => DateTimeOffset.UtcNow - queue.Observed > TimeSpan.FromMinutes(2) ||
                    queue.HasBlockingStatus || settings.InMaintenance(queue, latestQueues))
                ? "Printing temporarily unavailable" : "Everything operational";
    }

    private void CheckDisk()
    {
        try
        {
            var free = FreeSpace();
            DiskSummary.Text = $"{free:N1} GiB free on the Bridge data drive • {DateTimeOffset.Now:t}" +
                (free < 1 ? " • Below the 1 GiB reserve" : "");
        }
        catch (IOException) { DiskSummary.Text = "Free space on the Bridge data drive is unavailable."; }
    }

    private double FreeSpace() => new DriveInfo(Path.GetPathRoot(settingsPath)!).AvailableFreeSpace / (1024d * 1024 * 1024);

    private void UpdateSelectedPrinter()
    {
        var queue = Printers.SelectedItem as WindowsQueue;
        var maintenance = queue is not null && settings.InMaintenance(queue, latestQueues);
        UpdateIppControls(queue);
        OpenQueueButton.IsEnabled = queue is not null;
        MaintenanceButton.IsEnabled = queue is not null && settingsAvailable;
        MaintenanceButton.Content = maintenance ? "End maintenance" : "Enable maintenance";
        SavePrinterGroup.IsEnabled = queue is not null && NativePrint.IsPhysical(queue) && settingsAvailable;
        PhysicalGroup.Text = queue is null ? "" : settings.PrinterGroups.GetValueOrDefault(PrinterDestination.Port(queue)) ?? "";
        ShopPrinterButton.IsEnabled = queue is not null && settingsAvailable && NativePrint.IsPhysical(queue);
        VerifyPrinterButton.IsEnabled = queue is not null && NativePrint.IsPhysical(queue);
        ShopPrinterButton.Content = queue is not null && settings.ShopPrinters.Contains(queue.Name) ? "Disable for shop" : "Enable for shop";
        PrinterDetailName.Text = queue?.Name ?? "Select a printer";
        var cached = queue is not null && SameQueue(queue, selectedProfileQueue) ? selectedProfile : null;
        SetAdvancedOptions(cached);
        UpdatePrintSetup();
        if (queue is null)
        {
            PrinterDetail.Text = "Choose a queue to see status, capabilities and source.";
            return;
        }

        PrinterDetail.Text = DescribeQueue(queue, maintenance, cached);
        if (cached is null || DateTimeOffset.UtcNow - cached.Observed > TimeSpan.FromMinutes(2)) ReadDriver(queue);
    }

    private WindowsQueue PrinterCard(WindowsQueue queue, IReadOnlyList<WindowsQueue> inventory)
    {
        var policy = !NativePrint.IsPhysical(queue) ? "Local virtual queue" :
            settings.InMaintenance(queue, inventory) ? "Maintenance" :
            settings.ShopPrinters.Contains(queue.Name) ? "Shop enabled" : "Shop disabled";
        var profiles = settings.MediaCalibrations.Values.Count(profile => profile.Queue == queue.Name &&
            profile.Driver == queue.Driver && profile.Port == queue.Port);
        return queue with { CardPolicy = policy, CardCalibration = profiles == 0 ? "No saved calibration" : $"{profiles} saved modes · verify driver revision" };
    }

    internal void AddPreviewFixtures()
    {
        var now = DateTimeOffset.UtcNow;
        var queues = new[]
        {
            new WindowsQueue("Fixture · counter laser", "Fixture driver", "USB900", "Paper jam reported (fixture)", "Simulated", now, 2, 8),
            new WindowsQueue("Fixture · office colour", "Fixture driver", "TCP_FIXTURE", "Windows reports no blocking flags (fixture)", "Simulated", now)
        };
        latestQueues = queues.Select(queue => PrinterCard(queue, queues)).ToArray();
        Printers.ItemsSource = latestQueues;
        Printers.SelectedItem = latestQueues[0];
        UpdatePrintPicker(latestQueues);
        PrintQueuePicker.SelectedItem = latestQueues[1];
        AddLocalDocuments(["Fixture · customer worksheet.pdf", "Fixture · counter photo.jpg"]);
        PrinterStatus.Text = "Two physical printer fixtures";
        Notice.Text = "Example documents and printer states.";
        var attempt = ledger?.AcceptDocument(Guid.NewGuid(), "", queues[0].Name, "ui-fixture").Job;
        if (attempt is not null)
        {
            ledger!.UpdateDocument(attempt, "NeedsReview", "Simulated evidence. Check the original Windows job.");
            RefreshDocuments();
        }
    }

    private async void ReadDriver(WindowsQueue queue)
    {
        if (driverRead is { IsCompleted: false }) return;
        if (requestedProfile is not null && SameQueue(queue, requestedProfile) &&
            DateTimeOffset.UtcNow - requestedProfile.Observed < TimeSpan.FromSeconds(20)) return;
        requestedProfile = queue with { Observed = DateTimeOffset.UtcNow };
        var query = Task.Run(() => DriverProfiles.Read(queue));
        driverRead = query;
        try
        {
            var result = await query.WaitAsync(TimeSpan.FromSeconds(5));
            selectedProfile = result;
            selectedProfileQueue = queue;
        }
        catch (Exception error) when (error is TimeoutException or System.Printing.PrintSystemException
            or InvalidOperationException or ArgumentException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            if (!query.IsCompleted)
                _ = query.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            if (Printers.SelectedItem is WindowsQueue current && SameQueue(queue, current))
                PrinterDetail.Text = DescribeQueue(current, settings.InMaintenance(current, latestQueues), null);
        }
        finally
        {
            if (query.IsCompleted) driverRead = null;
        }
        if (Printers.SelectedItem is WindowsQueue selected &&
            (selectedProfile is not null && SameQueue(selected, selectedProfileQueue) || !SameQueue(selected, queue)))
            UpdateSelectedPrinter();
    }

    private static bool SameQueue(WindowsQueue current, WindowsQueue? previous) => previous is not null &&
        current.Name == previous.Name && current.Driver == previous.Driver && current.Port == previous.Port;

    private static string DescribeQueue(WindowsQueue queue, bool maintenance, DriverProfile? profile)
    {
        var stale = DateTimeOffset.UtcNow - queue.Observed >= TimeSpan.FromMinutes(2) ? " · Stale snapshot" : "";
        var health = $"{queue.Status}\n{queue.Source} • {queue.Observed.ToLocalTime():g}{stale}\n" +
            $"Driver: {queue.Driver} · {queue.Port}\nInk and toner levels: Unavailable · Loaded paper: Unavailable";
        if (maintenance) health = $"Bridge maintenance enabled.\n{health}";
        if (profile is null) return $"{health}\n\nDriver capabilities: Unavailable until read.";
        return $"{health}\n\nWindows driver capabilities • {profile.Observed.ToLocalTime():g} · Version {profile.Version}\n" +
            $"Forms: {profile.Forms}\nTrays: {profile.Trays}\nColour: {profile.Colours}\nSides: {profile.Sides}\nResolution: {profile.Resolution}";
    }

    private void UpdateIppControls(WindowsQueue? queue)
    {
        if (queue?.Name != ippSelected)
        {
            ippSelected = queue?.Name;
            IppAddress.Text = queue is null ? "" : settings.LocalPrinterAddresses.GetValueOrDefault(queue.Name) ?? "";
        }
        SaveIppButton.IsEnabled = settingsAvailable && queue is not null && NativePrint.IsPhysical(queue);
        IppAddress.IsEnabled = SaveIppButton.IsEnabled;
        ReadIppButton.IsEnabled = !ippReading && queue is not null && settings.LocalPrinterAddresses.ContainsKey(queue.Name);
        var report = queue is null ? null : printEngine?.DeviceStatus(queue.Name);
        IppDetail.Text = report is null ? "Device readings unavailable until queried." : DescribeDevice(report);
    }

    private void SaveIppAddress(object sender, RoutedEventArgs e)
    {
        if (!settingsAvailable || Printers.SelectedItem is not WindowsQueue queue || !NativePrint.IsPhysical(queue)) return;
        var addresses = new Dictionary<string, string>(settings.LocalPrinterAddresses, StringComparer.OrdinalIgnoreCase);
        var value = IppAddress.Text.Trim();
        if (value.Length == 0) addresses.Remove(queue.Name);
        else if (IppStatus.TryLocalUri(value, out var uri)) addresses[queue.Name] = uri.AbsoluteUri;
        else
        {
            Notice.Text = "Use an IPP or IPPS address with the printer's private IPv4 address and printer path.";
            return;
        }
        if (!SaveSettings(settings with { LocalPrinterAddresses = addresses })) return;
        printEngine?.ClearDeviceStatus(queue.Name);
        UpdateIppControls(queue);
        Notice.Text = "Saved the local device status address.";
    }

    private async void ReadIppStatus(object sender, RoutedEventArgs e)
    {
        if (ippReading || Printers.SelectedItem is not WindowsQueue queue ||
            !settings.LocalPrinterAddresses.TryGetValue(queue.Name, out var address)) return;
        ippReading = true;
        ReadIppButton.IsEnabled = false;
        IppDetail.Text = "Reading printer over the local network…";
        try
        {
            var report = await IppStatus.Query(address);
            if (settings.LocalPrinterAddresses.GetValueOrDefault(queue.Name) != address) return;
            printEngine?.StoreDeviceStatus(queue.Name, report);
            if (ippSelected == queue.Name) IppDetail.Text = DescribeDevice(report);
        }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or ArgumentException or InvalidOperationException or IOException or OperationCanceledException)
        {
            if (ippSelected == queue.Name) IppDetail.Text = $"Device unreachable or readings unavailable • {DateTimeOffset.Now:g}";
        }
        finally
        {
            ippReading = false;
            ReadIppButton.IsEnabled = ippSelected is not null && settings.LocalPrinterAddresses.ContainsKey(ippSelected);
        }
    }

    private static string DescribeDevice(DeviceReport report)
    {
        var stale = DateTimeOffset.UtcNow - report.Observed > TimeSpan.FromMinutes(2) ? " · stale" : "";
        var reasons = report.Reasons.Length > 0 ? string.Join(", ", report.Reasons) : "Unavailable";
        var media = report.ReadyMedia.Length > 0 ? string.Join(", ", report.ReadyMedia) : "Unavailable";
        var supplies = report.Supplies.Select(supply => $"{supply.Name} ({supply.Kind}): " +
            (supply.Percentage is int percent ? $"{percent}% reported level" : "Unavailable"));
        return $"{report.Source} • {report.Observed.ToLocalTime():g}{stale}\n{report.State} · {reasons}\nReady media: {media}\n" +
            (report.Supplies.Length == 0 ? "Supply levels: Unavailable" : string.Join("\n", supplies));
    }

    private bool CanCalibrate(WindowsQueue queue) => !queue.HasBlockingStatus && !settings.InMaintenance(queue, latestQueues) &&
        ledger is not null && settingsAvailable && !HasOpenCalibration(queue) && NativePrint.IsPhysical(queue) &&
        DateTimeOffset.UtcNow - queue.Observed < TimeSpan.FromMinutes(2);

    private void ToggleMaintenance(object sender, RoutedEventArgs e)
    {
        if (!settingsAvailable || Printers.SelectedItem is not WindowsQueue queue) return;
        var key = PrinterDestination.Resolve(queue, settings);
        var maintenance = new HashSet<string>(settings.MaintenanceDestinations, StringComparer.OrdinalIgnoreCase);
        var legacy = new HashSet<string>(settings.Maintenance, StringComparer.OrdinalIgnoreCase);
        var enabled = !settings.InMaintenance(queue, latestQueues);
        if (enabled) maintenance.Add(key);
        else
        {
            maintenance.Remove(key);
            legacy.Remove(queue.Name);
            foreach (var alias in latestQueues)
                if (PrinterDestination.Resolve(alias, settings) == key) legacy.Remove(alias.Name);
        }
        if (!SaveSettings(settings with { Maintenance = legacy, MaintenanceDestinations = maintenance })) return;
        Notice.Text = enabled ? $"Maintenance enabled for {queue.Name} and its aliases." : $"Maintenance ended for {queue.Name} and its aliases.";
        UpdateSelectedPrinter();
        RefreshPrinters(this, e);
    }

    private void SavePhysicalGroup(object sender, RoutedEventArgs e)
    {
        if (Printers.SelectedItem is not WindowsQueue queue || ledger is null || !settingsAvailable) return;
        if (PrintInProgress || CalibrationInProgress || ledger.HasUnresolvedDestinations() || settings.InMaintenance(queue, latestQueues))
        {
            Notice.Text = "Resolve active jobs, output checks, and maintenance on this printer before editing its alias group.";
            return;
        }
        var group = PhysicalGroup.Text.Trim();
        if (group.Length > 48 || group.Any(c => !char.IsLetterOrDigit(c) && c is not (' ' or '-' or '_')))
        {
            Notice.Text = "Enter a group name with up to 48 letters, numbers, spaces, dashes, or underscores.";
            return;
        }
        var groups = new Dictionary<string, string>(settings.PrinterGroups, StringComparer.OrdinalIgnoreCase);
        var port = PrinterDestination.Port(queue);
        if (group.Length == 0) groups.Remove(port);
        else if (settings.MaintenanceDestinations.Contains("GROUP:" + group.ToUpperInvariant()))
        {
            Notice.Text = "End maintenance on the destination group before editing its membership.";
            return;
        }
        else groups[port] = group;
        if (SaveSettings(settings with { PrinterGroups = groups }))
        {
            Notice.Text = "Printer alias group saved.";
            RefreshPrinters(this, e);
        }
    }

    private void RecordMeasurements(object sender, RoutedEventArgs e)
    {
        if (PrintQueuePicker.SelectedItem is not WindowsQueue queue || !settingsAvailable || ledger is null ||
            !TryPrintMode(out var mode) || !SameQueue(queue, selectedProfileQueue) ||
            selectedProfile is not { Version: not "Unavailable" } profile) return;
        if (!ledger.HasCalibrationVerification(queue, mode, profile.Version))
        {
            Notice.Text = "Confirm the matching printed calibration target in Recovery Centre before saving measurements.";
            return;
        }
        var reference = CalibrationJobs.ReferenceMillimetres(mode);
        if (!ReadRuler(MeasuredX.Text, reference, out var horizontal) || !ReadRuler(MeasuredY.Text, reference, out var vertical) ||
            !ReadShift(FrontShiftX.Text, out var shiftX) || !ReadShift(FrontShiftY.Text, out var shiftY))
        {
            Notice.Text = $"Enter front ruler lengths within 10% of {reference} mm and offsets between −10 and 10 mm.";
            return;
        }
        var back = default(PhysicalAdjustment);
        if (mode.Binding != Binding.Simplex)
        {
            if (!ReadRuler(MeasuredBackX.Text, reference, out var backX) || !ReadRuler(MeasuredBackY.Text, reference, out var backY) ||
                !ReadShift(BackShiftX.Text, out var backRight) || !ReadShift(BackShiftY.Text, out var backDown))
            {
                Notice.Text = $"Enter back ruler lengths within 10% of {reference} mm and offsets between −10 and 10 mm.";
                return;
            }
            back = new PhysicalAdjustment((double)(reference / backX), (double)(reference / backY), backRight, backDown);
        }
        var all = new Dictionary<string, MediaCalibration>(settings.MediaCalibrations, StringComparer.OrdinalIgnoreCase)
        {
            [MediaCalibration.Key(queue.Name, mode)] = new(queue.Name, queue.Driver, queue.Port, profile.Version, mode,
                new PhysicalAdjustment((double)(reference / horizontal), (double)(reference / vertical), shiftX, shiftY), DateTimeOffset.UtcNow, back)
        };
        if (!SaveSettings(settings with { MediaCalibrations = all })) return;
        Notice.Text = $"Saved the calibration profile for {queue.Name} and this print mode.";
        UpdatePrintSetup();
    }

    private static bool ReadRuler(string text, int reference, out decimal value) =>
        decimal.TryParse(text, out value) && value >= reference * 0.9m && value <= reference * 1.1m;

    private static bool ReadShift(string text, out double value) =>
        double.TryParse(text, out value) && value is >= -10 and <= 10;

    private bool SaveSettings(StationSettings proposed)
    {
        try
        {
            proposed.Save(settingsPath);
            settings = proposed;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notice.Text = "The station settings could not be saved.";
            return false;
        }
    }

    private void ChangeSessions(int delta)
    {
        activeSessions = Math.Max(0, activeSessions + delta);
        SessionSummary.Text = activeSessions == 0 ? "No authenticated sessions" : $"{activeSessions} authenticated browser {(activeSessions == 1 ? "session" : "sessions")}";
        if (host is not null && pairing?.IsPaired == true)
        {
            ConnectionSummary.Text = activeSessions > 0 ? "Connected" : "Paired";
            HostStatus.Text = activeSessions > 0 ? "An authenticated shop dashboard is connected." : "Listening. This installation is bound to a shop.";
        }
        UpdateStationCondition();
    }

    private void ChangeStartup(object sender, RoutedEventArgs e)
    {
        var enable = StartWithWindows.IsChecked == true;
        try
        {
            StationStartup.Set(enable);
            Notice.Text = enable ? "Windows will launch Bridge into the notification area at sign-in." : "Automatic launch at sign-in is off.";
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException)
        {
            StartWithWindows.IsChecked = !enable;
            Notice.Text = "Windows denied the startup preference change.";
        }
    }

    private void ExportDiagnostics(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "JSON document (*.json)|*.json", FileName = "paperprint-bridge-diagnostics.json" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var report = JsonSerializer.Serialize(new
            {
                observedAtUtc = DateTimeOffset.UtcNow,
                osVersion = Environment.OSVersion.Version.ToString(),
                bridgeVersion = typeof(App).Assembly.GetName().Version?.ToString(),
                sqliteVersion = ledger?.Version, listening = host is not null, authenticatedSessions = activeSessions,
                queueObservations = latestQueues.Select(queue => new { queue.Observed, queue.StatusFlags, queue.Jobs, queue.Source }),
                calibrationProfiles = settings.MediaCalibrations.Count, maintenanceQueues = settings.Maintenance.Count
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(dialog.FileName, report);
            Notice.Text = "Redacted diagnostics exported.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Notice.Text = "Could not save the diagnostics file.";
        }
    }
}
