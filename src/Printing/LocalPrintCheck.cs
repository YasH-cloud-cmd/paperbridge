using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PaperBridge;

internal sealed record LocalFileStamp(long Length, DateTime ModifiedUtc)
{
    public static LocalFileStamp Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("The selected file is no longer available.");
        if (file.Length is <= 0 or > DocumentPreparation.MaxInputBytes)
            throw new InvalidOperationException("Choose a non-empty file up to 100 MiB.");
        return new(file.Length, file.LastWriteTimeUtc);
    }
}

internal sealed record LocalPrintApproval(LocalFileStamp Stamp, string Sha256, int PageCount);
internal sealed record LocalDocumentCheck(LocalPrintApproval Approval, PreparedDocument Document, string Summary, byte[] Preview);
internal sealed record LocalPrinterCheck(WindowsQueue Queue, string? Issue);

internal static class LocalPrintCheck
{
    public static IEnumerable<WindowsQueue> Candidates(IEnumerable<WindowsQueue> inventory, Func<WindowsQueue, bool> available) =>
        inventory.Where(queue => NativePrint.IsPhysical(queue) && !queue.HasBlockingStatus && available(queue))
            .OrderBy(queue => queue.Jobs).ThenBy(queue => queue.Name, StringComparer.OrdinalIgnoreCase);

    public static string PageSummary(PreparedDocument document, PrintOptions options)
    {
        var sheets = options.Plan(document.PageCount);
        var blank = sheets.Count(sheet => sheet.Front.Binding != Binding.Simplex && sheet.Back is null);
        var displayed = string.Join(", ", document.Pages.Take(10).Select(page => page.Number));
        if (document.Pages.Count > 10) displayed += ", …";
        return $"{document.PageCount} document pages · selected {displayed} ({document.Pages.Count})\n" +
            $"{sheets.Count} sheets · {blank} blank duplex backs · {options.Copies} copies";
    }
}
