using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Printing;
using System.Printing.Interop;
using System.Runtime.InteropServices;
using System.Threading;

namespace PaperBridge;

internal sealed record PhysicalAdjustment(double ScaleX = 1, double ScaleY = 1, double ShiftXmm = 0, double ShiftYmm = 0);
internal sealed class PrintValidationException(string code, string detail) : InvalidOperationException($"{code}: {detail}")
{
    public string Code { get; } = code;
}

internal static class NativePrint
{
    private static readonly string[] virtualPorts = ["FILE:", "PORTPROMPT:", "NUL:", "SHRFAX:"];
    private static readonly string[] virtualDrivers =
        ["print to pdf", "xps document writer", "onenote", "shared fax driver", "adobe pdf", "pdfcreator", "cutepdf",
         "pdf24", "foxit pdf", "bullzip pdf", "dopdf", "virtual pdf"];

    public static bool IsPhysical(WindowsQueue queue)
    {
        var ports = queue.Port.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return ports.Length != 0 && ports.All(port => !port.Equals("Unavailable", StringComparison.OrdinalIgnoreCase) &&
            !virtualPorts.Contains(port, StringComparer.OrdinalIgnoreCase)) &&
            !virtualDrivers.Any(word => (queue.Name + " " + queue.Driver).Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    public static DriverMode ReadMode(WindowsQueue printer, PrintMode mode)
    {
        mode.Validate();
        using var server = new LocalPrintServer();
        using var queue = server.GetPrintQueue(printer.Name);
        var baseline = queue.UserPrintTicket ?? queue.DefaultPrintTicket ?? new PrintTicket();
        var capabilities = queue.GetPrintCapabilities(baseline);
        const double units = 96 / 25.4;
        var width = mode.WidthMm * units;
        var height = mode.HeightMm * units;
        var paper = SelectPaper(mode, capabilities.PageMediaSizeCapability);
        var orientation = mode.Orientation == PaperOrientation.Portrait ? PageOrientation.Portrait : PageOrientation.Landscape;
        var binding = mode.Binding switch
        {
            Binding.Simplex => Duplexing.OneSided,
            Binding.LongEdge => Duplexing.TwoSidedLongEdge,
            Binding.ShortEdge => Duplexing.TwoSidedShortEdge,
            _ => throw new ArgumentException("Unknown binding.")
        };
        var ink = mode.Ink == Ink.Colour ? OutputColor.Color :
            capabilities.OutputColorCapability.Contains(OutputColor.Monochrome) ? OutputColor.Monochrome : OutputColor.Grayscale;
        var request = new PrintTicket
        {
            PageMediaSize = paper, PageOrientation = orientation, Duplexing = binding, OutputColor = ink,
            CopyCount = 1, PageScalingFactor = 100
        };
        InputBin? bin = null;
        var hasNativeTray = WindowsPaperTray.TryReadKey(mode.Tray, out var trayId);
        if (hasNativeTray && !DriverProfiles.ReadPaperTrays(printer).Any(tray => tray.Id == trayId))
            throw new PrintValidationException("MEDIA_MISMATCH", "The configured Windows paper source is unavailable.");
        if ((mode.Tray is null || hasNativeTray) && capabilities.InputBinCapability.Contains(InputBin.AutoSelect))
            request.InputBin = InputBin.AutoSelect;
        if (mode.Tray is not null && !hasNativeTray)
        {
            if (!Enum.TryParse<InputBin>(mode.Tray, out var selectedBin) || !capabilities.InputBinCapability.Contains(selectedBin))
                throw new PrintValidationException("MEDIA_MISMATCH", "Select a tray advertised by the chosen driver.");
            request.InputBin = bin = selectedBin;
        }
        if (mode.DpiX is int dpiX && mode.DpiY is int dpiY)
        {
            if (!capabilities.PageResolutionCapability.Any(option => option.X == dpiX && option.Y == dpiY))
                throw new InvalidOperationException("Select a resolution advertised by the chosen driver.");
            request.PageResolution = new PageResolution(dpiX, dpiY);
        }
        var validation = queue.MergeAndValidatePrintTicket(baseline, request, PrintTicketScope.JobScope);
        var result = validation.ValidatedPrintTicket;
        CheckTicket(result, width, height, orientation, binding, ink);
        CheckAdvanced(result, bin, mode.DpiX, mode.DpiY);
        if (validation.ConflictStatus == ConflictStatus.ConflictResolved)
            throw new PrintValidationException("UNSUPPORTED_PRINT_COMBINATION", "Windows resolved a conflict in the requested printer settings.");
        using var converter = new PrintTicketConverter(printer.Name, PrintTicketConverter.MaxPrintSchemaVersion);
        var requestedDevice = converter.ConvertPrintTicketToDevMode(result, BaseDevModeType.UserDefault, PrintTicketScope.JobScope);
        if (hasNativeTray) SetNativeTray(requestedDevice, trayId);
        var devMode = ValidateDevMode(printer.Name, requestedDevice);
        if (hasNativeTray) CheckNativeTray(devMode, trayId);
        var effective = converter.ConvertDevModeToPrintTicket(devMode, PrintTicketScope.JobScope);
        CheckTicket(effective, width, height, orientation, binding, ink);
        CheckAdvanced(effective, bin, mode.DpiX, mode.DpiY);
        using var dc = PrinterContext.Open(printer.Name, devMode);
        var geometry = dc.Geometry;
        var intended = mode.Orientation == PaperOrientation.Portrait ? (mode.WidthMm, mode.HeightMm) : (mode.HeightMm, mode.WidthMm);
        try { geometry.CheckForm(intended.Item1, intended.Item2); }
        catch (InvalidOperationException error) { throw new PrintValidationException("PAPER_SIZE_SUBSTITUTED", error.Message); }
        if (mode.DpiX is int x && mode.DpiY is int y && (geometry.DpiX != x || geometry.DpiY != y))
            throw new PrintValidationException("UNSUPPORTED_PRINT_COMBINATION", "The printer device context changed the requested DPI.");
        return new DriverMode(devMode, geometry, hasNativeTray ? trayId : null);
    }

    internal static PageMediaSize SelectPaper(PrintMode mode, System.Collections.Generic.IEnumerable<PageMediaSize> forms)
    {
        var name = PaperDimensions.Standard.FirstOrDefault(form =>
            form.Size == new PaperDimensions(mode.WidthUm, mode.HeightUm)).NativeForm;
        var width = mode.WidthMm * 96 / 25.4;
        var height = mode.HeightMm * 96 / 25.4;
        var matching = forms.Where(form => Exact(form, width, height)).ToArray();
        if (name is null or "NorthAmerica4x6") return matching.FirstOrDefault(form => form.PageMediaSizeName?.ToString() == name && name is not null) ??
            matching.FirstOrDefault(form => form.PageMediaSizeName.HasValue) ??
            matching.FirstOrDefault() ?? new PageMediaSize(width, height);
        return matching.FirstOrDefault(form => form.PageMediaSizeName?.ToString() == name) ??
            matching.FirstOrDefault(form => form.PageMediaSizeName.HasValue &&
                mode.WidthUm == 279400 && form.PageMediaSizeName.ToString() == "NorthAmerica11x17") ??
            throw new PrintValidationException("UNSUPPORTED_PRINT_COMBINATION", $"The driver does not advertise the required {name} form.");
    }

    // Fixed public offsets in DEVMODEW. Preserve the complete private driver buffer.
    private const int DevModeSizeOffset = 68;
    private const int DevModeFieldsOffset = 72;
    private const int DevModeSourceOffset = 88;
    private const uint DmDefaultSource = 0x200;

    internal static void SetNativeTray(byte[] devMode, ushort tray)
    {
        var fields = ReadDevModeFields(devMode);
        BinaryPrimitives.WriteUInt32LittleEndian(devMode.AsSpan(DevModeFieldsOffset), fields | DmDefaultSource);
        BinaryPrimitives.WriteUInt16LittleEndian(devMode.AsSpan(DevModeSourceOffset), tray);
    }

    internal static void CheckNativeTray(byte[] devMode, ushort tray)
    {
        if ((ReadDevModeFields(devMode) & DmDefaultSource) == 0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(devMode.AsSpan(DevModeSourceOffset)) != tray)
            throw new PrintValidationException("MEDIA_MISMATCH", "The driver did not preserve the configured Windows paper source.");
    }

    private static uint ReadDevModeFields(byte[] devMode)
    {
        const int minimum = DevModeSourceOffset + sizeof(ushort);
        if (devMode.Length < minimum || BinaryPrimitives.ReadUInt16LittleEndian(devMode.AsSpan(DevModeSizeOffset)) < minimum)
            throw new PrintValidationException("MEDIA_MISMATCH", "The driver returned no usable Windows paper-source settings.");
        return BinaryPrimitives.ReadUInt32LittleEndian(devMode.AsSpan(DevModeFieldsOffset));
    }

    private static byte[] ValidateDevMode(string name, byte[] input)
    {
        if (!OpenPrinter(name, out var handle, IntPtr.Zero)) throw Failure("Windows could not open the queue for driver validation.");
        try
        {
            var size = DocumentProperties(IntPtr.Zero, handle, name, IntPtr.Zero, IntPtr.Zero, 0);
            if (size is < 72 or > 1048576 || input.Length < size)
                throw new PrintValidationException("UNSUPPORTED_PRINT_COMBINATION", "Windows returned incomplete driver settings.");
            var output = new byte[size];
            var source = GCHandle.Alloc(input, GCHandleType.Pinned);
            var target = GCHandle.Alloc(output, GCHandleType.Pinned);
            try
            {
                if (DocumentProperties(IntPtr.Zero, handle, name, target.AddrOfPinnedObject(), source.AddrOfPinnedObject(), 10) != 1)
                    throw new PrintValidationException("UNSUPPORTED_PRINT_COMBINATION", "The driver rejected noninteractive validation.");
                return output;
            }
            finally { target.Free(); source.Free(); }
        }
        finally { _ = ClosePrinter(handle); }
    }

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string name, out IntPtr handle, IntPtr defaults);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr handle);
    [DllImport("winspool.drv", EntryPoint = "DocumentPropertiesW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int DocumentProperties(IntPtr window, IntPtr printer, string name, IntPtr output, IntPtr input, int flags);

    internal static void CheckAdvanced(PrintTicket ticket, InputBin? bin, int? x, int? y)
    {
        if (bin.HasValue && ticket.InputBin != bin)
            throw new PrintValidationException("MEDIA_MISMATCH", "The driver changed the selected paper tray.");
        if (x.HasValue && (ticket.PageResolution?.X != x || ticket.PageResolution?.Y != y))
            throw new PrintValidationException("UNSUPPORTED_PRINT_COMBINATION", "The driver changed the selected resolution.");
    }

    private static void CheckTicket(PrintTicket ticket, double width, double height, PageOrientation orientation, Duplexing binding, OutputColor ink)
    {
        if (!Exact(ticket.PageMediaSize, width, height))
            throw new PrintValidationException("PAPER_SIZE_SUBSTITUTED", "Windows changed the requested paper size.");
        if (ticket.PageOrientation != orientation ||
            ticket.Duplexing != binding && !(binding == Duplexing.OneSided && ticket.Duplexing is null) ||
            ticket.OutputColor != ink && !(ink == OutputColor.Grayscale && ticket.OutputColor == OutputColor.Monochrome) ||
            ticket.CopyCount is not (null or 1) || ticket.PageScalingFactor is not (null or 100))
            throw new PrintValidationException("UNSUPPORTED_PRINT_COMBINATION", "The driver changed the requested orientation, ink, duplex, copies, or scaling.");
    }

    private static bool Exact(PageMediaSize? size, double width, double height) =>
        size?.Width is double w && size.Height is double h && Math.Abs(w - width) < 1.9 && Math.Abs(h - height) < 1.9;

    public static RectangleF Placement(PrintGeometry device, PreparedPage page, PageScale scaling, PhysicalAdjustment adjustment)
    {
        var spanX = device.PrintableWidth * 25.4 / device.DpiX;
        var spanY = device.PrintableHeight * 25.4 / device.DpiY;
        var widthRatio = spanX / page.WidthMm;
        var heightRatio = spanY / page.HeightMm;
        var scale = scaling switch
        {
            PageScale.Fit => Math.Min((spanX - 2 * Math.Abs(adjustment.ShiftXmm)) / page.WidthMm / adjustment.ScaleX,
                (spanY - 2 * Math.Abs(adjustment.ShiftYmm)) / page.HeightMm / adjustment.ScaleY),
            PageScale.Fill => Math.Max(widthRatio / adjustment.ScaleX, heightRatio / adjustment.ScaleY),
            PageScale.Actual => 1,
            _ => throw new ArgumentException("Unknown scale.")
        };
        var w = page.WidthMm * scale * adjustment.ScaleX * device.DpiX / 25.4;
        var h = page.HeightMm * scale * adjustment.ScaleY * device.DpiY / 25.4;
        var x = (device.PrintableWidth - w) / 2 + adjustment.ShiftXmm * device.DpiX / 25.4;
        var y = (device.PrintableHeight - h) / 2 + adjustment.ShiftYmm * device.DpiY / 25.4;
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(w) || !double.IsFinite(h) || w <= 0 || h <= 0 ||
            scaling != PageScale.Fill && (x < -0.6 || y < -0.6 || x + w > device.PrintableWidth + 0.6 || y + h > device.PrintableHeight + 0.6))
            throw new InvalidOperationException("This scale and calibration would clip printable content. Choose Fit or verify the calibration and paper.");
        if (scaling != PageScale.Fill)
        {
            x = Math.Max(0, x);
            y = Math.Max(0, y);
            w = Math.Min(w, device.PrintableWidth - x);
            h = Math.Min(h, device.PrintableHeight - y);
        }
        return new RectangleF((float)x, (float)y, (float)w, (float)h);
    }

    internal sealed record DriverMode(byte[] DevMode, PrintGeometry Geometry, ushort? ExpectedTray = null);

    public static int Submit(string printer, DriverMode mode, string marker, Action entering,
        Action<int> started, int sideCount, Action<Graphics, int> draw, CancellationToken cancellationToken)
    {
        var devMode = mode.DevMode;
        if (mode.ExpectedTray is ushort bin)
        {
            // Revalidate in the process that will call StartDoc. A change to any
            // public or private settings invalidates the completed preflight.
            devMode = ValidateDevMode(printer, devMode);
            CheckNativeTray(devMode, bin);
            if (!devMode.AsSpan().SequenceEqual(mode.DevMode))
                throw new PrintValidationException("UNSUPPORTED_PRINT_COMBINATION", "The native driver settings changed after preflight.");
        }
        using var dc = PrinterContext.Open(printer, devMode);
        if (dc.Geometry != mode.Geometry) throw new InvalidOperationException("Printer geometry changed after preflight.");
        cancellationToken.ThrowIfCancellationRequested();
        var document = new DocInfo { Size = Marshal.SizeOf<DocInfo>(), Name = marker };
        entering();
        var submission = Stopwatch.GetTimestamp();
        var id = StartDoc(dc.Handle, ref document);
        if (id <= 0) throw Failure("Windows did not confirm starting the print job.");
        try
        {
            started(id);
            for (var side = 0; side < sideCount; side++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (StartPage(dc.Handle) <= 0) throw Failure("Windows could not start a page.");
                using (var graphics = Graphics.FromHdc(dc.Handle))
                {
                    graphics.PageUnit = GraphicsUnit.Pixel;
                    graphics.SetClip(new Rectangle(0, 0, mode.Geometry.PrintableWidth, mode.Geometry.PrintableHeight));
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    draw(graphics, side);
                    graphics.Flush();
                }
                if (EndPage(dc.Handle) <= 0) throw Failure("Windows could not finish a page.");
                if (side == 0) BridgeTiming.Elapsed("first-page-submitted", submission);
            }
            if (EndDoc(dc.Handle) <= 0) throw Failure("Windows did not confirm the end of the print job.");
            return id;
        }
        catch { _ = AbortDoc(dc.Handle); throw; }
    }

    public static void Draw(Graphics graphics, string path, RectangleF rectangle, Ink ink)
    {
        using var image = Image.FromFile(path);
        var destination = Rectangle.Round(rectangle);
        if (ink == Ink.Colour)
        {
            graphics.DrawImage(image, destination);
            return;
        }
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(new ColorMatrix([
            [0.2126f, 0.2126f, 0.2126f, 0, 0], [0.7152f, 0.7152f, 0.7152f, 0, 0],
            [0.0722f, 0.0722f, 0.0722f, 0, 0], [0, 0, 0, 1, 0], [0, 0, 0, 0, 1]
        ]));
        graphics.DrawImage(image, destination, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attributes);
    }

    private sealed class PrinterContext(IntPtr handle) : IDisposable
    {
        internal IntPtr Handle => handle;
        internal PrintGeometry Geometry => new(Cap(88), Cap(90), Cap(110), Cap(111), Cap(112), Cap(113), Cap(8), Cap(10));
        private int Cap(int id) => GetDeviceCaps(handle, id);

        internal static PrinterContext Open(string printer, byte[] mode)
        {
            var pin = GCHandle.Alloc(mode, GCHandleType.Pinned);
            try
            {
                var dc = CreateDC("WINSPOOL", printer, null, pin.AddrOfPinnedObject());
                return dc != IntPtr.Zero ? new PrinterContext(dc) : throw Failure("Windows could not open the printer context.");
            }
            finally { pin.Free(); }
        }
        public void Dispose() => _ = DeleteDC(handle);
    }

    private static Win32Exception Failure(string message) => new(Marshal.GetLastWin32Error(), message);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DocInfo
    {
        public int Size;
        public string Name;
        public string? Output, DataType;
        public uint Type;
    }
    [DllImport("gdi32.dll", EntryPoint = "CreateDCW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDC(string driver, string device, string? port, IntPtr settings);
    [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr dc, int index);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll", EntryPoint = "StartDocW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int StartDoc(IntPtr dc, ref DocInfo document);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern int StartPage(IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern int EndPage(IntPtr dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern int EndDoc(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern int AbortDoc(IntPtr dc);
}
