using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PaperBridge;

internal readonly record struct PaperDimensions(int WidthUm, int HeightUm)
{
    public static PaperDimensions For(int width, int height) =>
        new(NativePrecision(Math.Min(width, height)), NativePrecision(Math.Max(width, height)));

    private static int NativePrecision(int micrometres) => (int)Math.Round(micrometres / 100d) * 100;

    public static readonly (string Name, PaperDimensions Size, string NativeForm)[] Standard =
    [
        ("A4", new(210000, 297000), "ISOA4"), ("A3", new(297000, 420000), "ISOA3"),
        ("A5", new(148000, 210000), "ISOA5"), ("A6", new(105000, 148000), "ISOA6"),
        ("Letter", new(215900, 279400), "NorthAmericaLetter"), ("Legal", new(215900, 355600), "NorthAmericaLegal"),
        ("Tabloid", new(279400, 431800), "NorthAmericaTabloid"), ("4 × 6 photo", new(101600, 152400), "NorthAmerica4x6")
    ];

    public string Label
    {
        get
        {
            foreach (var form in Standard)
                if (form.Size == this) return form.Name;
            return FormattableString.Invariant($"{WidthUm / 1000d:0.###} × {HeightUm / 1000d:0.###} mm");
        }
    }

    public static PaperDimensions FromPdf(PreparedPage page)
    {
        var width = page.StockWidthMm.GetValueOrDefault();
        var height = page.StockHeightMm.GetValueOrDefault();
        if (!double.IsFinite(width) || !double.IsFinite(height) || width is <= 0 or > 2500 || height is <= 0 or > 2500)
            throw new PrintValidationException("UNSUPPORTED_PRINT_COMBINATION", $"PDF page {page.Number} has invalid paper dimensions.");
        var size = For((int)Math.Round(width * 1000), (int)Math.Round(height * 1000));
        foreach (var form in Standard)
            if (Math.Abs(size.WidthUm - form.Size.WidthUm) <= 600 && Math.Abs(size.HeightUm - form.Size.HeightUm) <= 600)
                return form.Size;
        return size;
    }
}

internal sealed record WindowsPaperTray(ushort Id, string Name)
{
    private const string Prefix = "windows-bin/";
    public string Key => $"{Prefix}{Id.ToString(CultureInfo.InvariantCulture)}";
    public string Label => $"{Name} (source {Id.ToString(CultureInfo.InvariantCulture)})";
    public static bool TryReadKey(string? key, out ushort id)
    {
        id = 0;
        return key?.StartsWith(Prefix, StringComparison.Ordinal) == true &&
            ushort.TryParse(key.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out id);
    }
}

internal sealed record PaperTrayRoute(PaperDimensions Paper, WindowsPaperTray Tray)
{
    public string Label => $"{Paper.Label} → {Tray.Name}";
}

internal sealed record PrinterPaperRouting(string Driver, string Port, string DriverVersion, bool MixedPdf, PaperTrayRoute[] Routes,
    bool UseForDashboard = false)
{
    public bool Matches(WindowsQueue queue, string version) =>
        Driver == queue.Driver && Port == queue.Port && DriverVersion == version && version != "Unavailable";
}

internal static class PaperRouting
{
    internal static WindowsPaperTray? DashboardTray(PrintMode mode, PrinterPaperRouting? policy) =>
        mode.Tray is null && policy is { UseForDashboard: true }
            ? policy.Routes.SingleOrDefault(route => route.Paper == PaperDimensions.For(mode.WidthUm, mode.HeightUm))?.Tray
            : null;

    public static IReadOnlyList<PrintSegment> Plan(PrintOptions options, PreparedDocument document,
        PrinterPaperRouting? policy)
    {
        var mode = options.Mode;
        if (policy is null) return options.PlanSegments(document.PageCount);

        var requested = PaperDimensions.For(mode.WidthUm, mode.HeightUm);
        if (policy.MixedPdf && document.Pages.Count > 1 && document.Pages.Any(page => page.StockWidthMm.HasValue))
        {
            var sizes = document.Pages.ToDictionary(page => page.Number, PaperDimensions.FromPdf);
            if (sizes.Values.Distinct().Skip(1).Any())
            {
                if (mode.Tray is not null)
                    throw new PrintValidationException("MEDIA_MISMATCH", "Use automatic tray selection for a mixed-size PDF.");
                var pageModes = document.Pages.ToDictionary(page => page.Number, page =>
                {
                    var paper = sizes[page.Number];
                    if (paper.WidthUm is < 50000 or > 500000 || paper.HeightUm is < 50000 or > 710000)
                        throw new PrintValidationException("UNSUPPORTED_PRINT_COMBINATION", $"PDF page {page.Number} is outside the supported paper dimensions.");
                    return ApplyTray(mode with
                    {
                        WidthUm = paper.WidthUm,
                        HeightUm = paper.HeightUm,
                        Orientation = page.StockWidthMm > page.StockHeightMm ? PaperOrientation.Landscape : PaperOrientation.Portrait
                    }, paper, policy);
                });
                if (pageModes.Values.Select(value => value.Tray).Distinct().Count() != sizes.Values.Distinct().Count())
                    throw new PrintValidationException("MEDIA_MISMATCH", "Assign a different loaded tray to each paper size in this PDF.");
                return Segments.Group(mode, options.Plan(document.PageCount, pageModes));
            }
        }

        mode = ApplyTray(mode, requested, policy);
        return Segments.Group(mode, options.Plan(document.PageCount));
    }

    private static PrintMode ApplyTray(PrintMode mode, PaperDimensions paper, PrinterPaperRouting policy)
    {
        if (mode.Tray is not null) return mode;
        var route = policy.Routes.SingleOrDefault(route => route.Paper == paper);
        if (route is null)
            throw new PrintValidationException("MEDIA_MISMATCH", $"Assign a tray for {paper.Label} in PaperBridge printer settings.");
        mode = mode with { Tray = route.Tray.Key };
        mode.Validate();
        return mode;
    }
}
