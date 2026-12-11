using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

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

    [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumPrinters(uint flags, string? name, uint level, IntPtr buffer, uint size,
        out uint needed, out uint count);

    public static IReadOnlyList<WindowsQueue> Discover()
    {
        const uint localAndConnections = 2 | 4;
        if (EnumPrinters(localAndConnections, null, 2, IntPtr.Zero, 0, out var bytes, out _)) return [];
        var error = Marshal.GetLastWin32Error();
        if (error != 122 || bytes > 16 * 1024 * 1024) throw new Win32Exception(error);
        var buffer = Marshal.AllocHGlobal(checked((int)bytes));
        try
        {
            if (!EnumPrinters(localAndConnections, null, 2, buffer, bytes, out _, out var count))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            var result = new List<WindowsQueue>();
            var now = DateTimeOffset.UtcNow;
            var stride = Marshal.SizeOf<QueueInfo>();
            for (var index = 0; index < count; index++)
            {
                var queue = Marshal.PtrToStructure<QueueInfo>(buffer + index * stride);
                result.Add(new WindowsQueue(Read(queue.Name), Read(queue.Driver), Read(queue.Port), Describe(queue.Status),
                    "Windows spooler queue (may be cached)", now, queue.Jobs, queue.Status));
            }
            return result;
        }
        finally { Marshal.FreeHGlobal(buffer); }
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
