using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PaperBridge;

internal sealed record WindowsQueue(string Name, string Driver, string Port, string Status, string Source, DateTimeOffset Observed,
    uint Jobs = 0, uint StatusFlags = 0)
{
    public bool HasBlockingStatus => (StatusFlags & WindowsQueues.BlockingFlags) != 0;
    public string CardPolicy { get; init; } = "";
    public string CardCalibration { get; init; } = "";
    public string Connection => !NativePrint.IsPhysical(this) ? "Virtual queue" :
        Port.StartsWith("USB", StringComparison.OrdinalIgnoreCase) ? "USB · " + Port : "Windows port · " + Port;
}

internal static class WindowsQueues
{
    internal const uint BlockingFlags = 1 | 2 | 8 | 16 | 64 | 128 | 2048 | 262144 | 1048576 | 4194304;
    // PRINTER_INFO_2. Embedded pointers remain valid until the enumeration buffer is freed.
    [StructLayout(LayoutKind.Sequential)]
    private struct QueueInfo
    {
        public IntPtr Server, Name, Share, Port, Driver, Comment, Location, DevMode, Separator,
            Processor, DataType, Parameters, SecurityDescriptor;
        public uint Attributes, Priority, DefaultPriority, StartTime, UntilTime, Status, Jobs, AveragePpm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueueName { public IntPtr Name, Server; public uint Attributes; }

    [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumPrinters(uint flags, string? name, uint level, IntPtr buffer, uint size,
        out uint needed, out uint count);

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string? name, out PrinterHandle handle, IntPtr defaults);
    [DllImport("winspool.drv", EntryPoint = "GetPrinterW", SetLastError = true)]
    private static extern bool GetPrinter(PrinterHandle handle, uint level, IntPtr buffer, uint size, out uint needed);
    [DllImport("winspool.drv")]
    private static extern bool ClosePrinter(IntPtr handle);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern IntPtr FindFirstPrinterChangeNotification(PrinterHandle handle, uint filter, uint options, IntPtr details);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool FindNextPrinterChangeNotification(IntPtr handle, out uint changes, IntPtr options, IntPtr details);
    [DllImport("winspool.drv")]
    private static extern bool FindClosePrinterChangeNotification(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    private sealed class PrinterHandle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => ClosePrinter(handle);
    }

    internal static IReadOnlyList<string> DiscoverNames() => Enumerate<QueueName, string>(4, item => Read(item.Name));

    internal static WindowsQueue ReadQueue(string name)
    {
        if (!OpenPrinter(name, out var handle, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using (handle)
        {
            GetPrinter(handle, 2, IntPtr.Zero, 0, out var bytes);
            for (var retry = 0; retry < 3 && bytes >= Marshal.SizeOf<QueueInfo>() && bytes <= 16 * 1024 * 1024; retry++)
            {
                var buffer = Marshal.AllocHGlobal((int)bytes);
                try
                {
                    if (GetPrinter(handle, 2, buffer, bytes, out bytes))
                        return Observe(Marshal.PtrToStructure<QueueInfo>(buffer));
                    if (Marshal.GetLastWin32Error() != 122) throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
        throw new Win32Exception("Windows did not return valid printer details.");
    }

    internal static void Monitor(Action<bool> changed, System.Threading.CancellationToken token)
    {
        const uint changesOfInterest = 0x000000ff | 0x0000ff00 | 0x00070000 | 0x00700000 | 0x70000000;
        while (!token.IsCancellationRequested)
        {
            if (OpenPrinter(null, out var printer, IntPtr.Zero))
            {
                using (printer)
                {
                    var notice = FindFirstPrinterChangeNotification(printer, changesOfInterest, 0, IntPtr.Zero);
                    if (notice != new IntPtr(-1) && notice != IntPtr.Zero)
                    {
                        try
                        {
                            changed(true);
                            while (!token.IsCancellationRequested)
                            {
                                var wait = WaitForSingleObject(notice, 1000);
                                if (wait == 258) continue;
                                if (wait != 0 || !FindNextPrinterChangeNotification(notice, out var flags, IntPtr.Zero, IntPtr.Zero)) break;
                                changed((flags & 0x0000ff00u) != flags);
                            }
                        }
                        finally { FindClosePrinterChangeNotification(notice); }
                    }
                }
            }
            token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
        }
    }

    public static IReadOnlyList<WindowsQueue> Discover() => Enumerate<QueueInfo, WindowsQueue>(2, Observe);

    private static WindowsQueue Observe(QueueInfo queue) =>
        new(Read(queue.Name), Read(queue.Driver), Read(queue.Port), Describe(queue.Status),
            "Windows spooler queue (may be cached)", DateTimeOffset.UtcNow, queue.Jobs, queue.Status);

    private static IReadOnlyList<TResult> Enumerate<TNative, TResult>(uint level, Func<TNative, TResult> project) where TNative : struct
    {
        const uint localAndConnections = 2 | 4;
        if (EnumPrinters(localAndConnections, null, level, IntPtr.Zero, 0, out var bytes, out _)) return [];
        var error = Marshal.GetLastWin32Error();
        if (error != 122 || bytes > 16 * 1024 * 1024) throw new Win32Exception(error);
        for (var retry = 0; retry < 3 && bytes <= 16 * 1024 * 1024; retry++)
        {
            var buffer = Marshal.AllocHGlobal(checked((int)bytes));
            try
            {
                if (!EnumPrinters(localAndConnections, null, level, buffer, bytes, out bytes, out var count))
                {
                    if (Marshal.GetLastWin32Error() == 122) continue;
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                var result = new List<TResult>();
                var stride = Marshal.SizeOf<TNative>();
                for (var index = 0; index < count; index++)
                    result.Add(project(Marshal.PtrToStructure<TNative>(buffer + index * stride)));
                return result;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new Win32Exception("Windows printer inventory changed during discovery.");
    }

    private static string Read(IntPtr value) => Marshal.PtrToStringUni(value) ?? "Unavailable";

    private static string Describe(uint flags)
    {
        if (flags == 0) return "No status flags reported";
        var status = new List<string>();
        if ((flags & 1) != 0) status.Add("Paused");
        if ((flags & 2) != 0) status.Add("Queue error");
        if ((flags & 8) != 0) status.Add("Paper jam reported");
        if ((flags & 16) != 0) status.Add("Paper out reported");
        if ((flags & 64) != 0) status.Add("Paper handling problem");
        if ((flags & 128) != 0) status.Add("Offline reported");
        if ((flags & 1024) != 0) status.Add("Printing reported");
        if ((flags & 2048) != 0) status.Add("Output bin full");
        if ((flags & 131072) != 0) status.Add("Toner low");
        if ((flags & 262144) != 0) status.Add("Toner empty");
        if ((flags & 1048576) != 0) status.Add("Operator intervention required");
        if ((flags & 4194304) != 0) status.Add("Door open");
        status.Add($"Flags 0x{flags:X}");
        return string.Join(", ", status);
    }
}
