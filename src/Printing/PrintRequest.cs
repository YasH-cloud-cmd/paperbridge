using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace PaperBridge;

internal enum PaperOrientation { Portrait, Landscape }
internal enum PageScale { Fit, Actual, Fill }
internal sealed record PrintMode(int WidthUm, int HeightUm, PaperOrientation Orientation, Ink Ink, Binding Binding, PageScale Scale,
    string? Tray = null, int? DpiX = null, int? DpiY = null)
{
    public double WidthMm => WidthUm / 1000.0;
    public double HeightMm => HeightUm / 1000.0;
    public string Key => $"{WidthUm}x{HeightUm}/{Orientation}/{Ink}/{Binding}" +
        (Tray is null && DpiX is null ? "" : $"/{Tray ?? "Default"}/{DpiX}x{DpiY}");

    public void Validate()
    {
        if (WidthUm is < 50000 or > 500000 || HeightUm is < 50000 or > 710000 ||
            !Enum.IsDefined(Orientation) || !Enum.IsDefined(Ink) || !Enum.IsDefined(Binding) || !Enum.IsDefined(Scale) ||
            (DpiX is null) != (DpiY is null) || DpiX is < 72 or > 9600 || DpiY is < 72 or > 9600 ||
            Tray is { Length: > 40 })
            throw new ArgumentException("The requested paper size or print mode is outside supported limits.");
    }
}

internal sealed record PrintOptions(PrintMode Mode, int Copies, string Range, string ColourRanges = "", string DuplexRanges = "")
{
    public IReadOnlyList<PrintSegment> PlanSegments(int pageCount) => Segments.Group(Mode, Plan(pageCount));

    public IReadOnlyList<Sheet> Plan(int pageCount, IReadOnlyDictionary<int, PrintMode>? pageModes = null)
    {
        Mode.Validate();
        if (Copies is < 1 or > 99 || pageCount is < 1 or > 500)
            throw new ArgumentException("The document or copy count is outside supported limits.");
        var selected = PageRanges.Parse(Range, pageCount, allWhenEmpty: true);
        var colour = PageRanges.Parse(ColourRanges, pageCount, allWhenEmpty: false);
        var duplex = PageRanges.Parse(DuplexRanges, pageCount, allWhenEmpty: false);
        var binding = Mode.Binding == Binding.Simplex ? Binding.LongEdge : Mode.Binding;
        return SheetPlan.Build(pageCount, selected.Select(number => new Page(number,
            colour.Count == 0 ? Mode.Ink : colour.Contains(number) ? Ink.Colour : Ink.Mono,
            duplex.Count == 0 ? Mode.Binding : duplex.Contains(number) ? binding : Binding.Simplex,
            pageModes?.GetValueOrDefault(number))).ToArray(), Copies,
            splitRuns: colour.Count != 0 || duplex.Count != 0);
    }
}

internal static class PageRanges
{
    public static SortedSet<int> Parse(string range, int total, bool allWhenEmpty)
    {
        if (string.IsNullOrWhiteSpace(range)) return allWhenEmpty ? new(Enumerable.Range(1, total)) : [];
        if (range.Length > 4000) throw new ArgumentException("The page range is too long.");
        var pages = new SortedSet<int>();
        foreach (var token in range.Split(','))
        {
            if (string.IsNullOrWhiteSpace(token)) continue;
            var extent = token.Split('-', StringSplitOptions.TrimEntries);
            var from = Read(extent[0]);
            var to = extent.Length == 1 ? from : Read(extent[^1]);
            if (extent.Length > 2 || from > to) throw new ArgumentException("Use ascending ranges such as 1-4, 7.");
            for (var i = from; i <= to; i++) pages.Add(i);
        }
        if (pages.Count == 0) throw new ArgumentException("Enter at least one selected page.");
        return pages;

        int Read(string value) => int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= total
            ? number : throw new ArgumentException($"A page range contains a value outside 1–{total}.");
    }
}

internal sealed record PrintSegment(PrintMode Mode, IReadOnlyList<Sheet> Sheets);

internal static class Segments
{
    public static IReadOnlyList<PrintSegment> Group(PrintMode original, IReadOnlyList<Sheet> plan)
    {
        var result = new List<PrintSegment>();
        var group = new List<Sheet>();
        var current = original;
        foreach (var sheet in plan)
        {
            var mode = (sheet.Front.MediaMode ?? original) with { Ink = sheet.Front.Ink, Binding = sheet.Front.Binding };
            if (group.Count != 0 && (mode != current || sheet.Copy != group[0].Copy || sheet.Run != group[0].Run))
            {
                result.Add(new PrintSegment(current, group));
                group = [];
            }
            current = mode;
            group.Add(sheet);
        }
        if (group.Count != 0) result.Add(new PrintSegment(current, group));
        return result;
    }
}
