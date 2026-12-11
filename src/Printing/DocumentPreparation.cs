using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace PaperBridge;

internal sealed record PreparedPage(int Number, double WidthMm, double HeightMm, double? StockWidthMm = null, double? StockHeightMm = null);
internal sealed record PreparedDocument(int PageCount, IReadOnlyList<PreparedPage> Pages);

internal static class DocumentPreparation
{
    internal const long MaxInputBytes = 100L * 1024 * 1024;
    private const long MaxOutputBytes = 768L * 1024 * 1024;
    private static readonly string[] images = [".jpg", ".jpeg", ".png", ".webp", ".heic", ".heif", ".bmp", ".gif", ".tif", ".tiff"];
    private static readonly string[] office = [".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".rtf"];
    internal static string? OfficePath => new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
        .Select(folder => Path.Combine(Environment.GetFolderPath(folder), "LibreOffice", "program", "soffice.com"))
        .FirstOrDefault(File.Exists);

    internal static string[] AcceptedExtensions => new[] { ".pdf", ".txt" }.Concat(images)
        .Concat(OfficePath is null ? [] : office).ToArray();

    internal static string? LocalFormatIssue(string path)
    {
        var extension = Path.GetExtension(path);
        if (AcceptedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) return null;
        return office.Contains(extension, StringComparer.OrdinalIgnoreCase)
            ? "Install LibreOffice or export this Office document to PDF."
            : "This file type has no local renderer. Export it to PDF and add the PDF.";
    }

    public static async Task<PreparedDocument> RunWorker(string source, string work, PrintOptions options, CancellationToken token)
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown Bridge executable path.");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work };
        start.ArgumentList.Add("--render-worker");
        start.ArgumentList.Add(work);
        start.Environment["TEMP"] = work;
        start.Environment["TMP"] = work;
        File.WriteAllBytes(Path.Combine(work, "input.json"), JsonSerializer.SerializeToUtf8Bytes(new RenderInput(source, options)));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The document worker could not start.");
        try
        {
            using var limits = WorkerLimits.Attach(process);
            // The worker waits for this marker before opening document bytes.
            File.WriteAllText(Path.Combine(work, "worker.ready"), "");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var error = Path.Combine(work, "error.txt");
                throw new InvalidOperationException(File.Exists(error) ? File.ReadAllText(error) : "The document worker could not prepare this file.");
            }
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        var manifestPath = Path.Combine(work, "output.json");
        if (!File.Exists(manifestPath) || new FileInfo(manifestPath).Length > 128 * 1024) throw new IOException("The rendered document manifest is invalid.");
        var result = JsonSerializer.Deserialize<PreparedDocument>(File.ReadAllBytes(manifestPath)) ??
            throw new IOException("The rendered document manifest is invalid.");
        var plan = options.Plan(result.PageCount);
        var expected = PageRanges.Parse(options.Range, result.PageCount, allWhenEmpty: true);
        if (plan.Count == 0 || !result.Pages.Select(page => page.Number).SequenceEqual(expected) ||
            result.Pages.Any(page => !double.IsFinite(page.WidthMm) || !double.IsFinite(page.HeightMm) ||
                page.WidthMm <= 0 || page.HeightMm <= 0 || page.WidthMm > 2500 || page.HeightMm > 2500 ||
                !File.Exists(PagePath(work, page.Number))))
            throw new IOException("The rendered pages do not match the requested document.");
        return result;
    }

    public static async Task<int> RenderWorker(string work)
    {
        try
        {
            for (var wait = 0; !File.Exists(Path.Combine(work, "worker.ready")); wait++)
            {
                if (wait == 50) throw new InvalidOperationException("The document worker was unable to acquire its limits.");
                await Task.Delay(100).ConfigureAwait(false);
            }
            var request = JsonSerializer.Deserialize<RenderInput>(File.ReadAllBytes(Path.Combine(work, "input.json")))
                ?? throw new ArgumentException("No document was provided.");
            request.Options.Mode.Validate();
            var source = Path.GetFullPath(request.Source);
            if (!File.Exists(source) || new FileInfo(source).Length is <= 0 or > MaxInputBytes)
                throw new ArgumentException("Select a non-empty file up to 100 MiB.");
            var extension = Path.GetExtension(source).ToLowerInvariant();
            if (office.Contains(extension))
            {
                source = await ConvertOffice(source, work).ConfigureAwait(false);
                extension = ".pdf";
            }

            var result = extension switch
            {
                ".pdf" => await RenderPdf(source, work, request.Options).ConfigureAwait(false),
                ".txt" => RenderText(source, work, request.Options),
                _ when images.Contains(extension) => await RenderImage(source, work, request.Options).ConfigureAwait(false),
                _ => throw new ArgumentException("This file type has no enabled local document renderer."),
            };
            File.WriteAllBytes(Path.Combine(work, "output.json"), JsonSerializer.SerializeToUtf8Bytes(result));
            return 0;
        }
        catch (Exception error)
        {
            var message = error is ArgumentException or InvalidOperationException ? error.Message : $"The file could not be rendered ({error.GetType().Name}).";
            File.WriteAllText(Path.Combine(work, "error.txt"), message[..Math.Min(message.Length, 500)]);
            return 1;
        }
    }

    private static async Task<PreparedDocument> RenderPdf(string path, string work, PrintOptions options)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        var pdf = await PdfDocument.LoadFromFileAsync(file);
        var count = checked((int)pdf.PageCount);
        if (pdf.IsPasswordProtected || count is < 1 or > 500)
            throw new ArgumentException("Use an unlocked PDF with 1–500 pages.");
        options.Plan(count);
        var pages = new List<PreparedPage>();
        long output = 0;
        foreach (var number in PageRanges.Parse(options.Range, count, allWhenEmpty: true))
        {
            using var page = pdf.GetPage((uint)(number - 1));
            using var stream = new InMemoryRandomAccessStream();
            var size = page.Size;
            if (size.Width <= 0 || size.Height <= 0 || size.Width > 9450 || size.Height > 9450)
                throw new ArgumentException("One of the PDF page dimensions is invalid.");
            var ratio = Math.Min(3.125, 4800 / Math.Max(size.Width, size.Height));
            await page.RenderToStreamAsync(stream, new PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Max(1, Math.Round(size.Width * ratio)),
                DestinationHeight = (uint)Math.Max(1, Math.Round(size.Height * ratio)),
                BitmapEncoderId = Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId,
                BackgroundColor = new Windows.UI.Color { A = 255, R = 255, G = 255, B = 255 }
            });
            output += checked((long)stream.Size);
            if (output > MaxOutputBytes) throw new InvalidOperationException("The rendered pages exceed the local workspace budget.");
            using var outputFile = File.Create(PagePath(work, number));
            using var input = stream.GetInputStreamAt(0).AsStreamForRead();
            await input.CopyToAsync(outputFile).ConfigureAwait(false);
            var mediaBox = page.Dimensions.MediaBox;
            var swap = page.Rotation is PdfPageRotation.Rotate90 or PdfPageRotation.Rotate270;
            pages.Add(new PreparedPage(number, size.Width * 25.4 / 96, size.Height * 25.4 / 96,
                (swap ? mediaBox.Height : mediaBox.Width) * 25.4 / 96,
                (swap ? mediaBox.Width : mediaBox.Height) * 25.4 / 96));
        }
        return new PreparedDocument(count, pages);
    }

    private static async Task<PreparedDocument> RenderImage(string path, string work, PrintOptions options)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenAsync(FileAccessMode.Read);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        Windows.Graphics.Imaging.BitmapDecoder decoder;
        try { decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream); }
        catch (Exception error) when (error.HResult is unchecked((int)0x88982F50) or unchecked((int)0x88982F60))
        {
            var suffix = ext is ".heic" or ".heif" or ".webp" ? " Install the corresponding Windows image codec or export it to PNG or PDF." :
                " Check that the file opens in another app, or export it to PNG or PDF.";
            throw new InvalidOperationException($"Windows could not decode this {ext[1..].ToUpperInvariant()} file.{suffix}", error);
        }
        var count = ext is ".tif" or ".tiff" ? checked((int)decoder.FrameCount) : 1;
        options.Plan(count);
        long output = 0;
        var pages = new List<PreparedPage>();
        foreach (var number in PageRanges.Parse(options.Range, count, allWhenEmpty: true))
        {
            var frame = await decoder.GetFrameAsync((uint)(number - 1));
            var width = frame.OrientedPixelWidth;
            var height = frame.OrientedPixelHeight;
            if (width == 0 || height == 0 || (long)width * height > 64_000_000)
                throw new ArgumentException("The image exceeds the 64 megapixel decode limit.");
            var scale = Math.Min(1, 4800.0 / Math.Max(width, height));
            var transform = new Windows.Graphics.Imaging.BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, Math.Round(frame.PixelWidth * scale)),
                ScaledHeight = (uint)Math.Max(1, Math.Round(frame.PixelHeight * scale))
            };
            if (frame is not Windows.Graphics.Imaging.IBitmapFrameWithSoftwareBitmap software)
                throw new InvalidOperationException("This Windows image codec cannot render the selected frame.");
            using var pixels = await software.GetSoftwareBitmapAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
                Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, transform,
                Windows.Graphics.Imaging.ExifOrientationMode.RespectExifOrientation, Windows.Graphics.Imaging.ColorManagementMode.ColorManageToSRgb);
            using var encoded = new InMemoryRandomAccessStream();
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, encoded);
            encoder.SetSoftwareBitmap(pixels);
            await encoder.FlushAsync();
            output += checked((long)encoded.Size);
            if (output > MaxOutputBytes) throw new InvalidOperationException("The rendered images exceed the local workspace budget.");
            using var png = File.Create(PagePath(work, number));
            using var bytes = encoded.GetInputStreamAt(0).AsStreamForRead();
            await bytes.CopyToAsync(png).ConfigureAwait(false);
            var dpiX = frame.DpiX is >= 72 and <= 1200 ? frame.DpiX : 96;
            var dpiY = frame.DpiY is >= 72 and <= 1200 ? frame.DpiY : 96;
            if (width != frame.PixelWidth) (dpiX, dpiY) = (dpiY, dpiX);
            pages.Add(new PreparedPage(number, width * 25.4 / dpiX, height * 25.4 / dpiY));
        }
        return new PreparedDocument(count, pages);
    }

    private static PreparedDocument RenderText(string path, string work, PrintOptions options)
    {
        const float dpi = 180;
        if (new FileInfo(path).Length > 3 * 1024 * 1024) throw new ArgumentException("Plain text input is limited to 3 MiB.");
        using var referenceFont = new Font("Consolas", 10, FontStyle.Regular, GraphicsUnit.Point);
        using var metrics = new Bitmap(1, 1);
        metrics.SetResolution(dpi, dpi);
        using var measure = Graphics.FromImage(metrics);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        var paper = options.Mode.Orientation == PaperOrientation.Portrait ? (options.Mode.WidthMm, options.Mode.HeightMm) :
            (options.Mode.HeightMm, options.Mode.WidthMm);
        var textWidth = paper.Item1 - 16;
        var textHeight = paper.Item2 - 16;
        var pageWidth = (int)Math.Ceiling(textWidth * dpi / 25.4);
        var pageHeight = (int)Math.Ceiling(textHeight * dpi / 25.4);
        const int linesPerPage = 55;
        var fontScale = Math.Min(1f, Math.Min(pageWidth / measure.MeasureString(new string('M', 90), referenceFont, int.MaxValue, format).Width,
            (pageHeight / (float)linesPerPage - 1f) / referenceFont.GetHeight(measure)));
        using var font = new Font("Consolas", 10 * fontScale, FontStyle.Regular, GraphicsUnit.Point);
        var lineHeight = (int)Math.Ceiling(font.GetHeight(measure));
        var lines = PaperPrintTextLines(File.ReadAllBytes(path));
        var count = Math.Max(1, (lines.Count + linesPerPage - 1) / linesPerPage);
        options.Plan(count);
        var pages = new List<PreparedPage>();
        long output = 0;
        foreach (var number in PageRanges.Parse(options.Range, count, allWhenEmpty: true))
        {
            using var bitmap = new Bitmap(pageWidth, pageHeight);
            bitmap.SetResolution(dpi, dpi);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var page = lines.Skip((number - 1) * linesPerPage).Take(linesPerPage).ToArray();
            for (var row = 0; row < page.Length; row++)
                graphics.DrawString(page[row].Replace('\t', ' ').Replace('\r', ' '), font, Brushes.Black, 0, row * lineHeight, format);
            var rendered = PagePath(work, number);
            bitmap.Save(rendered, ImageFormat.Png);
            output += new FileInfo(rendered).Length;
            if (output > MaxOutputBytes) throw new InvalidOperationException("The rendered text exceeds the local workspace budget.");
            pages.Add(new PreparedPage(number, textWidth, textHeight));
        }
        return new PreparedDocument(count, pages);
    }

    internal static IReadOnlyList<string> PaperPrintTextLines(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        if (text.StartsWith('\uFEFF')) text = text[1..];
        var lines = new List<string>();
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.Length == 0) lines.Add("");
            for (var i = 0; i < raw.Length; i += 90) lines.Add(raw.Substring(i, Math.Min(90, raw.Length - i)));
            if (lines.Count > 55 * 500) throw new ArgumentException("The text document exceeds 500 printable pages.");
        }
        return lines;
    }

    private static async Task<string> ConvertOffice(string source, string work)
    {
        var office = OfficePath ?? throw new InvalidOperationException("Install LibreOffice to enable local Office document printing.");
        ValidateOfficePackage(source);
        var input = Path.Combine(work, "office-input" + Path.GetExtension(source));
        File.Copy(source, input);
        var start = new ProcessStartInfo(office) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work };
        start.ArgumentList.Add("-env:UserInstallation=" + new Uri(Path.Combine(work, "office-profile")).AbsoluteUri);
        foreach (var flag in new[] { "--headless", "--nologo", "--nodefault", "--norestore", "--convert-to", "pdf", "--outdir", work, input })
            start.ArgumentList.Add(flag);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The Office renderer could not start.");
        await process.WaitForExitAsync().ConfigureAwait(false);
        var pdf = Path.Combine(work, "office-input.pdf");
        if (process.ExitCode != 0 || !File.Exists(pdf) || new FileInfo(pdf).Length > MaxInputBytes)
            throw new InvalidOperationException("LibreOffice could not produce a printable PDF.");
        return pdf;
    }

    private static void ValidateOfficePackage(string source)
    {
        var ext = Path.GetExtension(source).ToLowerInvariant();
        if (ext is not (".docx" or ".xlsx" or ".pptx" or ".odt" or ".ods" or ".odp")) return;
        using var archive = ZipFile.OpenRead(source);
        if (archive.Entries.Count > 1500 || archive.Entries.Sum(entry => entry.Length) > 200L * 1024 * 1024)
            throw new ArgumentException("The Office package exceeds the local conversion limits.");
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (name.StartsWith('/') || name.Split('/', '\\').Contains("..") ||
                name.Contains("vbaProject", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("/embeddings/", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Scripts/", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Basic/", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Export this Office document to PDF before printing embedded or executable content.");
            if (!name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)) continue;
            using var contents = entry.Open();
            using var xml = XmlReader.Create(contents, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 524288 });
            while (xml.Read())
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "Relationship" &&
                    (string.Equals(xml.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase) ||
                        Uri.TryCreate(xml.GetAttribute("Target"), UriKind.Absolute, out var target) && !target.IsFile))
                    throw new ArgumentException("Export this Office document to PDF before printing externally linked content.");
        }
    }

    public static string PagePath(string folder, int number) => Path.Combine(folder, $"render-{number:D4}.png");

    private sealed record RenderInput(string Source, PrintOptions Options);
}
