using System;
using System.Linq;
using System.Printing;
using System.Runtime.InteropServices;
using System.Drawing.Printing;

namespace PaperBridge;

internal sealed record DriverForm(string Name, int WidthUm, int HeightUm);
internal sealed record DriverProfile(string Forms, string Trays, string Resolution, string Sides, string Colours,
    string Version, DateTimeOffset Observed, DriverForm[] PaperForms, WindowsPaperTray[]? PaperTrays = null);

internal static class DriverProfiles
{
    public static DriverProfile Read(WindowsQueue queue)
    {
        using var spooler = new LocalPrintServer();
        using var printer = queue.Name.StartsWith(@"\\", StringComparison.Ordinal)
            ? new PrintQueue(spooler, queue.Name) : spooler.GetPrintQueue(queue.Name);
        var capabilities = printer.GetPrintCapabilities();
        const double umPerDip = 25400.0 / 96;
        var paperForms = capabilities.PageMediaSizeCapability
            .Where(size => size.Width is > 0 and < 10000 && size.Height is > 0 and < 10000)
            .Select(size => new DriverForm(size.PageMediaSizeName?.ToString() ?? "Custom",
                (int)Math.Round(size.Width!.Value * umPerDip), (int)Math.Round(size.Height!.Value * umPerDip)))
            .Distinct().Take(100).ToArray();
        return new DriverProfile(
            Join(capabilities.PageMediaSizeCapability.Select(size => size.PageMediaSizeName?.ToString())),
            Join(capabilities.InputBinCapability.Select(bin => bin.ToString())),
            Join(capabilities.PageResolutionCapability.Where(resolution => resolution.X.HasValue && resolution.Y.HasValue)
                .Select(resolution => $"{resolution.X} × {resolution.Y} dpi")),
            Join(capabilities.DuplexingCapability.Select(side => side switch
            {
                Duplexing.OneSided => "Single-sided",
                Duplexing.TwoSidedLongEdge => "Long-edge duplex",
                Duplexing.TwoSidedShortEdge => "Short-edge duplex",
                _ => null
            })),
            Join(capabilities.OutputColorCapability.Select(ink => ink switch
            {
                OutputColor.Color => "Colour",
                OutputColor.Grayscale => "Grayscale",
                OutputColor.Monochrome => "Monochrome",
                _ => null
            })), Version(queue), DateTimeOffset.UtcNow, paperForms, ReadPaperTrays(queue));
    }

    public static string Version(WindowsQueue queue)
    {
        var version = DeviceCapabilities(queue.Name, queue.Port, 11, IntPtr.Zero, IntPtr.Zero);
        return version >= 0 ? $"0x{version:X}" : "Unavailable";
    }

    public static WindowsPaperTray[] ReadPaperTrays(WindowsQueue queue)
    {
        var printer = new PrinterSettings { PrinterName = queue.Name };
        if (!printer.IsValid) return [];
        return printer.PaperSources.Cast<PaperSource>()
            .Where(source => source.RawKind is > 0 and <= ushort.MaxValue and not (4 or 6 or 7 or 15) &&
                !string.IsNullOrWhiteSpace(source.SourceName))
            .Select(source => new WindowsPaperTray((ushort)source.RawKind, source.SourceName.Trim()))
            .GroupBy(source => source.Id).Where(group => group.Select(source => source.Name).Distinct().Count() == 1)
            .Select(group => group.First()).ToArray();
    }

    private static string Join(System.Collections.Generic.IEnumerable<string?> values)
    {
        var list = values.OfType<string>().Distinct().ToArray();
        return list.Length == 0 ? "Unavailable" :
            string.Join(", ", list.Take(20)) + (list.Length > 20 ? $" and {list.Length - 20} more" : "");
    }

    [DllImport("winspool.drv", EntryPoint = "DeviceCapabilitiesW", CharSet = CharSet.Unicode)]
    private static extern int DeviceCapabilities(string printer, string port, ushort capability, IntPtr output, IntPtr devMode);
}
