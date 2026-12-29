using System.ComponentModel;
using System.Runtime.InteropServices;
using System.IO;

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
            _fields = Marshal.AllocHGlobal(12);
            Marshal.WriteInt16(_fields, 0, 0x12); // PRINTER_NOTIFY_FIELD_STATUS
            Marshal.WriteInt16(_fields, 2, 1);    // PRINTER_NOTIFY_FIELD_PRINTER_NAME
            Marshal.WriteInt16(_fields, 4, 0);    // JOB_NOTIFY_FIELD_PRINTER_NAME
            Marshal.WriteInt16(_fields, 6, 0x0a); // JOB_NOTIFY_FIELD_STATUS
            Marshal.WriteInt16(_fields, 8, 0x15); // JOB_NOTIFY_FIELD_PAGES_PRINTED
            Marshal.WriteInt16(_fields, 10, 0x0d); // JOB_NOTIFY_FIELD_DOCUMENT
            var stride = Marshal.SizeOf<NotifyField>();
            _type = Marshal.AllocHGlobal(2 * stride);
            Marshal.StructureToPtr(new NotifyField { Count = 2, Fields = _fields }, _type, false);
            Marshal.StructureToPtr(new NotifyField { Type = 1, Count = 4, Fields = _fields + 4 }, _type + stride, false);
            var options = new NotifyOptions { Version = 2, Count = 2, Types = _type };
            _signal = FindFirstPrinterChangeNotification(_server, 1 | 4 | 0x100 | 0x400, 0, ref options);
            if (_signal == Invalid) throw new Win32Exception();
            _log = new PrintLog();
        }
        catch { Dispose(); throw; }
    }

    private readonly Jobs _jobs = new();
    private readonly PrintLog _log;
    internal bool LogActive => _log.Listening;
    internal string[] Active => _jobs.Active;
    internal MonitorEvent[] Initial() => _jobs.Apply(Read(true, out _), DateTimeOffset.UtcNow, snapshot: true, initial: true);

    internal MonitorEvent[] Wait(CancellationToken token = default, WaitHandle? retryLog = null)
    {
        using var changed = new EventWaitHandle(false, EventResetMode.AutoReset);
        changed.SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(_signal, ownsHandle: false);
        var ready = WaitHandle.WaitAny(retryLog is null ? [token.WaitHandle, changed, _log.Signal] :
            [token.WaitHandle, changed, _log.Signal, retryLog]);
        if (ready == 0) throw new OperationCanceledException(token);
        if (ready == 2) return _jobs.Confirm(_log.Drain());
        if (ready == 3) { _log.Subscribe(); return []; }
        var now = DateTimeOffset.UtcNow;
        var events = _jobs.Apply(Read(false, out var flags), now);
        // DELETE_JOB may not carry the job ID. Resolve departures using a full Spooler snapshot.
        if ((flags & 0x400) == 0) return events;
        return [.. events, .. _jobs.Apply(Read(true, out _), now, snapshot: true)];
    }

    private JobDelta[] Read(bool refresh, out uint flags)
    {
        var options = IntPtr.Zero;
        IntPtr info;
        try
        {
            if (refresh)
            {
                options = Marshal.AllocHGlobal(Marshal.SizeOf<NotifyOptions>());
                Marshal.StructureToPtr(new NotifyOptions { Version = 2, Flags = 1 }, options, false);
            }
            if (!FindNextPrinterChangeNotification(_signal, out flags, options, out info)) throw new Win32Exception();
        }
        finally { Marshal.FreeHGlobal(options); }
        if (info == IntPtr.Zero) return [];
        try
        {
            // Discarded notifications require a new subscription and a fresh snapshot.
            if ((Marshal.ReadInt32(info, 4) & 1) != 0) throw new IOException("Spooler notification overflow.");
            return Decode(info);
        }
        finally { FreePrinterNotifyInfo(info); }
    }

    internal static JobDelta[] Decode(IntPtr info)
    {
        var count = Marshal.ReadInt32(info, 8);
        if (count is < 0 or > 65536) throw new IOException("Invalid Spooler batch.");
        var jobs = new Dictionary<uint, JobDelta>();
        var item = info + (IntPtr.Size == 8 ? 16 : 12);
        for (var i = 0; i < count; i++, item += IntPtr.Size == 8 ? 32 : 20)
        {
            if (Marshal.ReadInt16(item) != 1) continue;
            var id = unchecked((uint)Marshal.ReadInt32(item, 8));
            var job = jobs.GetValueOrDefault(id) ?? new JobDelta(id);
            var value = item + (IntPtr.Size == 8 ? 16 : 12);
            var number = unchecked((uint)Marshal.ReadInt32(value));
            switch (Marshal.ReadInt16(item, 2))
            {
                case 0 when number is >= 2 and <= 1026:
                    var name = Marshal.ReadIntPtr(value, IntPtr.Size);
                    if (name != IntPtr.Zero)
                        jobs[id] = job with { Printer = Marshal.PtrToStringUni(name, (int)number / 2)?.TrimEnd('\0') };
                    break;
                case 0x0a: jobs[id] = job with { Flags = number }; break;
                case 0x0d when number is >= 2 and <= 65536 && number % 2 == 0:
                    var document = Marshal.ReadIntPtr(value, IntPtr.Size);
                    if (document != IntPtr.Zero)
                    {
                        var raw = Marshal.PtrToStringUni(document, (int)number / 2)?.TrimEnd('\0');
                        if (MonitorEvent.DocumentTitle(raw) is { } title) jobs[id] = job with { Document = title };
                    }
                    break;
                case 0x15: jobs[id] = job with { Pages = number }; break;
            }
        }
        return [.. jobs.Values];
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
        _log?.Dispose();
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
}
