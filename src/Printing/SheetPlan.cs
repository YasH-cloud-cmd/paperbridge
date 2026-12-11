using System;
using System.Collections.Generic;
using System.Linq;

namespace PaperBridge;

internal enum Ink { Mono, Colour }
internal enum Binding { Simplex, LongEdge, ShortEdge }
internal sealed record Page(int Number, Ink Ink, Binding Binding, PrintMode? MediaMode = null);
internal sealed record Sheet(int Copy, int Index, Page Front, Page? Back, int Run = 0)
{
    public string Layout => Front.Binding == Binding.Simplex ? $"{Front.Number}" : $"{Front.Number}, {Back?.Number.ToString() ?? "blank"}";
}

internal static class SheetPlan
{
    public static IReadOnlyList<Sheet> Build(int pages, IReadOnlyList<Page> selected, int copies, bool splitRuns = false)
    {
        if (pages is < 1 or > 500 || copies is < 1 or > 99 || selected.Count is < 1 or > 500 ||
            selected.Any(p => p.Number < 1 || p.Number > pages || !Enum.IsDefined(p.Ink) || !Enum.IsDefined(p.Binding)) ||
            !selected.Select(p => p.Number).SequenceEqual(selected.Select(p => p.Number).Distinct().Order()))
            throw new ArgumentException("Use unique, ascending page numbers within the approved document.");

        var sheets = new List<Sheet>();
        var runs = new int[selected.Count];
        if (splitRuns)
            for (var i = 1; i < selected.Count; i++)
                runs[i] = runs[i - 1] + (selected[i].Number != selected[i - 1].Number + 1 ||
                    selected[i].Ink != selected[i - 1].Ink || selected[i].Binding != selected[i - 1].Binding ? 1 : 0);
        for (var copy = 1; copy <= copies; copy++)
        {
            for (var index = 0; index < selected.Count; index++)
            {
                var front = selected[index];
                var run = runs[index];
                Page? back = null;
                if (front.Binding != Binding.Simplex && index + 1 < selected.Count && selected[index + 1].Binding == front.Binding &&
                    run == runs[index + 1] && selected[index + 1].MediaMode == front.MediaMode)
                {
                    back = selected[++index];
                    if (back.Ink != front.Ink)
                        throw new InvalidOperationException($"Pages {front.Number} and {back.Number} request different colour modes on one duplex sheet.");
                }
                sheets.Add(new Sheet(copy, sheets.Count + 1, front, back, run));
            }
        }
        if (sheets.Sum(sheet => sheet.Front.Binding == Binding.Simplex ? 1 : 2) > 2000)
            throw new ArgumentException("The plan exceeds 2,000 sides including intentional blanks.");
        return sheets;
    }
}
