using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    private static readonly string[] office = [".doc", ".docx", ".docm", ".xls", ".xlsx", ".xlsm", ".ppt", ".pptx", ".pptm",
        ".odt", ".ods", ".odp", ".rtf"];
    private static readonly Encoding utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);
    private static readonly Encoding utf16Le = new System.Text.UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true);
    private static readonly Encoding utf16Be = new System.Text.UnicodeEncoding(bigEndian: true, byteOrderMark: true, throwOnInvalidBytes: true);

    internal static IReadOnlyList<string> AcceptedExtensions { get; } = Array.AsReadOnly<string>([".pdf", ".txt", .. images]);

    internal static (string Code, string Detail)? FormatIssue(string extension)
    {
        if (AcceptedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)) return null;
        if (office.Contains(extension, StringComparer.OrdinalIgnoreCase))
            return ("OFFICE_PDF_REQUIRED", "Export this Office document to PDF before printing it with PaperBridge.");
        return ("UNSUPPORTED_DOCUMENT_FORMAT", "Export this file to PDF before printing it with PaperBridge.");
    }

    internal static void RequireSupportedFormat(string extension)
    {
        if (FormatIssue(extension) is { } issue) throw new PrintValidationException(issue.Code, issue.Detail);
    }

    public static async Task<PreparedDocument> RunWorker(string source, string work, PrintOptions options, CancellationToken token,
        bool requireUtf8 = false)
    {
        RequireSupportedFormat(Path.GetExtension(source));
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown Bridge executable path.");
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work };
        start.ArgumentList.Add("--render-worker");
        start.ArgumentList.Add(work);
        start.Environment["TEMP"] = work;
        start.Environment["TMP"] = work;
        File.WriteAllBytes(Path.Combine(work, "input.json"), JsonSerializer.SerializeToUtf8Bytes(new RenderInput(source, options, requireUtf8)));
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
            var extension = Path.GetExtension(source).ToLowerInvariant();
            RequireSupportedFormat(extension);
            if (!File.Exists(source) || new FileInfo(source).Length is <= 0 or > MaxInputBytes)
                throw new ArgumentException("Select a non-empty file up to 100 MiB.");

            var result = extension switch
            {
                ".pdf" => await RenderPdf(source, work, request.Options).ConfigureAwait(false),
                ".txt" => await RenderTextOnSta(source, work, request.Options, request.RequireUtf8).ConfigureAwait(false),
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

    private static Task<PreparedDocument> RenderTextOnSta(string path, string work, PrintOptions options, bool requireUtf8)
    {
        var completion = new TaskCompletionSource<PreparedDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(RenderText(path, work, options, requireUtf8)); }
            catch (Exception error) { completion.SetException(error); }
        }) { IsBackground = true, Name = "PaperBridge text layout" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static PreparedDocument RenderText(string path, string work, PrintOptions options, bool requireUtf8)
    {
        const double dpi = 180;
        const double pixelsPerDip = dpi / 96;
        const int linesPerPage = 55;
        if (new FileInfo(path).Length > 3 * 1024 * 1024) throw new ArgumentException("Plain text input is limited to 3 MiB.");
        var paper = options.Mode.Orientation == PaperOrientation.Portrait ? (options.Mode.WidthMm, options.Mode.HeightMm) :
            (options.Mode.HeightMm, options.Mode.WidthMm);
        var textWidth = paper.Item1 - 16;
        var textHeight = paper.Item2 - 16;
        var widthDip = textWidth * 96 / 25.4;
        var heightDip = textHeight * 96 / 25.4;
        var pageWidth = (int)Math.Ceiling(textWidth * dpi / 25.4);
        var pageHeight = (int)Math.Ceiling(textHeight * dpi / 25.4);
        var face = new Typeface(new FontFamily("Consolas, Nirmala UI, Global User Interface"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        const double baseSize = 10 * 96 / 72d;
        var rowHeight = heightDip / linesPerPage;
        var reference = Shape(new string('M', 90), baseSize);
        var fontSize = baseSize * Math.Min(1, Math.Min(widthDip / reference.Width, rowHeight / reference.Height));
        var lines = PaperPrintTextLines(File.ReadAllBytes(path), requireUtf8);
        var count = Math.Max(1, (lines.Count + linesPerPage - 1) / linesPerPage);
        options.Plan(count);
        var pages = new List<PreparedPage>();
        long output = 0;
        foreach (var number in PageRanges.Parse(options.Range, count, allWhenEmpty: true))
        {
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, pageWidth / pixelsPerDip, pageHeight / pixelsPerDip));
                var first = (number - 1) * linesPerPage;
                for (var row = 0; row < linesPerPage && first + row < lines.Count; row++)
                {
                    var line = lines[first + row].Replace('\t', ' ').Replace('\r', ' ');
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var shaped = Shape(line, fontSize);
                    var fit = Math.Min(widthDip / shaped.WidthIncludingTrailingWhitespace, rowHeight / shaped.Height);
                    if (fit < 1) shaped = Shape(line, fontSize * fit);
                    drawing.DrawText(shaped, new Point(0, row * rowHeight));
                }
            }
            var bitmap = new RenderTargetBitmap(pageWidth, pageHeight, dpi, dpi, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var rendered = PagePath(work, number);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(rendered)) encoder.Save(stream);
            output += new FileInfo(rendered).Length;
            if (output > MaxOutputBytes) throw new InvalidOperationException("The rendered text exceeds the local workspace budget.");
            pages.Add(new PreparedPage(number, textWidth, textHeight));
        }
        return new PreparedDocument(count, pages);

        FormattedText Shape(string text, double size) => new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            face, size, Brushes.Black, pixelsPerDip);
    }

    internal static IReadOnlyList<string> PaperPrintTextLines(ReadOnlySpan<byte> bytes, bool requireUtf8 = false)
    {
        var text = DecodeText(bytes, requireUtf8);
        var lines = new List<string>();
        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.Length == 0) lines.Add("");
            for (var i = 0; i < raw.Length; i += 90) lines.Add(raw.Substring(i, Math.Min(90, raw.Length - i)));
            if (lines.Count > 55 * 500) throw new ArgumentException("The text document exceeds 500 printable pages.");
        }
        return lines;
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes, bool requireUtf8)
    {
        var guidance = requireUtf8 ? "Save the text file as UTF-8 for PaperPrint orders." :
            "Save the text file as UTF-8 or UTF-16 with a byte-order mark.";
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe, 0x00, 0x00]) ||
            bytes.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xfe, 0xff]))
            throw new PrintValidationException("INVALID_TEXT_ENCODING", guidance);

        var encoding = bytes.StartsWith(utf16Le.Preamble) ? utf16Le :
            bytes.StartsWith(utf16Be.Preamble) ? utf16Be : utf8;
        if (requireUtf8 && encoding != utf8)
            throw new PrintValidationException("INVALID_TEXT_ENCODING", guidance);
        if (bytes.StartsWith(encoding.Preamble)) bytes = bytes[encoding.Preamble.Length..];
        try
        {
            var text = encoding.GetString(bytes);
            if (text.Contains('\0')) throw new PrintValidationException("INVALID_TEXT_ENCODING", guidance);
            return text;
        }
        catch (DecoderFallbackException) { throw new PrintValidationException("INVALID_TEXT_ENCODING", guidance); }
    }

    public static string PagePath(string folder, int number) => Path.Combine(folder, $"render-{number:D4}.png");

    private sealed record RenderInput(string Source, PrintOptions Options, bool RequireUtf8);
}
