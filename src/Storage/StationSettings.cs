using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace PaperBridge;

internal sealed record StationSettings(HashSet<string> Maintenance)
{
    public HashSet<string> ShopPrinters { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, MediaCalibration> MediaCalibrations { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> LocalPrinterAddresses { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PrinterGroups { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> MaintenanceDestinations { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PrinterPaperRouting> PaperRouting { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public bool InMaintenance(WindowsQueue queue, IEnumerable<WindowsQueue> inventory)
    {
        var key = PrinterDestination.Resolve(queue, this);
        if (MaintenanceDestinations.Contains(key) || Maintenance.Contains(queue.Name)) return true;
        foreach (var alias in inventory)
            if (Maintenance.Contains(alias.Name) && PrinterDestination.Resolve(alias, this) == key) return true;
        return false;
    }

    public static StationSettings Empty() => new(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    public static StationSettings Read(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<StationSettings>(File.ReadAllBytes(path)) ?? throw new JsonException("Invalid station settings.")
        : Empty();

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, this);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }
}

internal sealed record MediaCalibration(string Queue, string Driver, string Port, string DriverVersion, PrintMode Mode,
    PhysicalAdjustment Adjustment, DateTimeOffset MeasuredAt, PhysicalAdjustment? BackAdjustment = null)
{
    public static string Key(string queue, PrintMode mode) => $"{queue}\n{mode.Key}";
}

internal static class StationStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Entry = "PaperPrintBridge";
    internal static bool Enabled => WithKey(key => key?.GetValue(Entry) is string);

    internal static string? Registration
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(Entry) as string;
        }
    }

    internal static void Set(bool enable, string? executable = null)
    {
        if (enable && executable is null)
        {
            executable = BridgeSetup.InstalledExecutable;
            if (!File.Exists(executable))
                throw new InvalidOperationException("Install PaperBridge before enabling Windows sign-in startup.");
        }
        Write(enable ? $"\"{executable}\" --tray" : null);
    }

    internal static void Write(string? registration)
    {
        if (registration is not null)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            key.SetValue(Entry, registration);
        }
        else
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(Entry, throwOnMissingValue: false);
        }
    }

    private static bool WithKey(Func<RegistryKey?, bool> action)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return action(key);
    }
}
