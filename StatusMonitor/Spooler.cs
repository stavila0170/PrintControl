using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PrintControl.StatusMonitor;

internal sealed class Spooler : IDisposable
{
    private static readonly IntPtr Invalid = new(-1);
    private readonly IntPtr _server;
    private readonly IntPtr _signal = Invalid;
    private readonly IntPtr _fields, _type;

    internal Spooler()
    {
        if (!OpenPrinter(null, out _server, IntPtr.Zero)) throw new Win32Exception();
        try
        {
            _fields = Marshal.AllocHGlobal(4);
            Marshal.WriteInt16(_fields, 0, 0x12); // PRINTER_NOTIFY_FIELD_STATUS
            Marshal.WriteInt16(_fields, 2, 1);    // PRINTER_NOTIFY_FIELD_PRINTER_NAME
            _type = Marshal.AllocHGlobal(Marshal.SizeOf<NotifyField>());
            Marshal.StructureToPtr(new NotifyField { Count = 2, Fields = _fields }, _type, false);
            var options = new NotifyOptions { Version = 2, Count = 1, Types = _type };
            _signal = FindFirstPrinterChangeNotification(_server, 1 | 4, 0, ref options);
            if (_signal == Invalid) throw new Win32Exception();
        }
        catch { Dispose(); throw; }
    }

    internal void Wait()
    {
        if (WaitForSingleObject(_signal, uint.MaxValue) != 0) throw new Win32Exception();
        if (!FindNextPrinterChangeNotification(_signal, out _, IntPtr.Zero, out var info)) throw new Win32Exception();
        if (info == IntPtr.Zero) return;
        try
        {
            // Discarded notifications require a new subscription and a fresh snapshot.
            if ((Marshal.ReadInt32(info, 4) & 1) != 0) throw new IOException("Spooler notification overflow.");
        }
        finally { FreePrinterNotifyInfo(info); }
    }

    internal static List<(string Name, uint Flags)> ReadLocal()
    {
        const uint local = 2;
        if (EnumPrinters(local, null, 2, IntPtr.Zero, 0, out var size, out _)) return [];
        if (Marshal.GetLastWin32Error() != 122) throw new Win32Exception();
        if (size == 0 || size > 32 * 1024 * 1024) throw new IOException("Invalid printer snapshot size.");
        var data = Marshal.AllocHGlobal((int)size);
        try
        {
            if (!EnumPrinters(local, null, 2, data, size, out _, out var count)) throw new Win32Exception();
            var stride = Marshal.SizeOf<PrinterInfo2>();
            if (count > size / stride) throw new IOException("Invalid printer count.");
            List<(string, uint)> printers = [];
            for (var i = 0; i < count; i++)
            {
                var printer = Marshal.PtrToStructure<PrinterInfo2>(IntPtr.Add(data, stride * i));
                if (Marshal.PtrToStringUni(printer.Name) is { Length: > 0 and <= 512 } name)
                    printers.Add((name, (printer.Attributes & 0x400) != 0 ? 0x80u : printer.Status));
            }
            return printers;
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    public void Dispose()
    {
        if (_signal != Invalid) FindClosePrinterChangeNotification(_signal);
        ClosePrinter(_server);
        Marshal.FreeHGlobal(_type);
        Marshal.FreeHGlobal(_fields);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterInfo2
    {
        public IntPtr Server, Name, Share, Port, Driver, Comment, Location, Mode, Separator, Processor, DataType, Parameters, Security;
        public uint Attributes, Priority, DefaultPriority, Start, Until, Status, Jobs, Ppm;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NotifyField
    {
        public ushort Type, Reserved;
        public uint Reserved1, Reserved2, Count;
        public IntPtr Fields;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NotifyOptions { public uint Version, Flags, Count; public IntPtr Types; }

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string? name, out IntPtr printer, IntPtr defaults);
    [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumPrinters(uint flags, string? name, uint level, IntPtr data, uint capacity, out uint size, out uint count);
    [DllImport("winspool.drv")] private static extern bool ClosePrinter(IntPtr printer);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern IntPtr FindFirstPrinterChangeNotification(IntPtr printer, uint filter, uint flags, ref NotifyOptions options);
    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool FindNextPrinterChangeNotification(IntPtr notification, out uint change, IntPtr options, out IntPtr info);
    [DllImport("winspool.drv")] private static extern bool FindClosePrinterChangeNotification(IntPtr notification);
    [DllImport("winspool.drv")] private static extern bool FreePrinterNotifyInfo(IntPtr info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
}
