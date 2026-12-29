using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace PrintControl.StatusMonitor;

// Use the Windows pull subscription so the standalone kit needs no extra runtime assemblies.
internal sealed class PrintLog : IDisposable
{
    internal const string Channel = "Microsoft-Windows-PrintService/Operational";
    private const string Provider = "Microsoft-Windows-PrintService";
    private const string Query = "*[System[Provider[@Name='" + Provider + "'] and EventID=307]]";
    internal EventWaitHandle Signal { get; } = new(false, EventResetMode.ManualReset);
    private IntPtr _subscription;
    internal bool Listening => _subscription != IntPtr.Zero;

    internal PrintLog() => Subscribe();

    internal void Subscribe()
    {
        if (Listening) return;
        Signal.Reset();
        var config = EvtOpenChannelConfig(IntPtr.Zero, Channel, 0);
        if (config != IntPtr.Zero)
        {
            try
            {
                // A disabled channel may still allow creating an idle subscription.
                var enabled = new byte[16]; // EVT_VARIANT, EvtChannelConfigEnabled = 0
                if (EvtGetChannelConfigProperty(config, 0, 0, enabled.Length, enabled, out _) &&
                    BitConverter.ToInt32(enabled) == 0) return;
            }
            finally { EvtClose(config); }
        }
        _subscription = EvtSubscribe(IntPtr.Zero, Signal.SafeWaitHandle.DangerousGetHandle(),
            Channel, Query, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1); // future events only
    }

    internal MonitorEvent[] Drain()
    {
        Signal.Reset();
        List<MonitorEvent> results = [];
        if (!Listening) return [];
        for (int i = 0; i < 64; i++)
        {
            if (!EvtNext(_subscription, 1, out var handle, 0, 0, out _))
            {
                if (Marshal.GetLastWin32Error() is not (259 or 1460))
                {
                    EvtClose(_subscription);
                    _subscription = IntPtr.Zero;
                }
                return [.. results];
            }
            try
            {
                EvtRender(IntPtr.Zero, handle, 1, 0, null, out var size, out _);
                if (size is < 2 or > 131072) continue;
                var buffer = new byte[size];
                if (EvtRender(IntPtr.Zero, handle, 1, size, buffer, out var used, out _) &&
                    Parse(Encoding.Unicode.GetString(buffer, 0, used).TrimEnd('\0')) is { } item)
                    results.Add(item);
            }
            finally { EvtClose(handle); }
        }
        Signal.Set();
        return [.. results];
    }

    internal static MonitorEvent? Parse(string xml)
    {
        XElement root;
        try { root = XElement.Parse(xml); }
        catch (XmlException) { return null; }
        var ns = root.Name.Namespace;
        var system = root.Element(ns + "System");
        var data = root.Element(ns + "UserData")?.Elements().FirstOrDefault(x => x.Name.LocalName == "DocumentPrinted");
        if (system?.Element(ns + "EventID")?.Value != "307" ||
            system.Element(ns + "Provider")?.Attribute("Name")?.Value != Provider || data is null ||
            !DateTimeOffset.TryParse(system.Element(ns + "TimeCreated")?.Attribute("SystemTime")?.Value,
                CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var time) || time == default) return null;
        string? Param(string key) => data.Element(data.Name.Namespace + key)?.Value;
        if (!uint.TryParse(Param("Param1"), out var id) || id == 0 ||
            Param("Param5") is not { Length: > 0 and <= 512 } name || string.IsNullOrWhiteSpace(name)) return null;
        return new(name, time, "Imprimată")
        {
            JobId = id, FinishedAt = time, Partial = true,
            Document = MonitorEvent.DocumentTitle(Param("Param2")),
            Pages = uint.TryParse(Param("Param8"), out var pages) && pages > 0 ? pages : null
        };
    }

    public void Dispose()
    {
        if (Listening) EvtClose(_subscription);
        _subscription = IntPtr.Zero;
        Signal.Dispose();
    }

    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr EvtOpenChannelConfig(IntPtr session, string channel, int flags);
    [DllImport("wevtapi.dll")]
    private static extern bool EvtGetChannelConfigProperty(IntPtr config, int property, int flags, int size,
        [Out] byte[] buffer, out int used);
    [DllImport("wevtapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr EvtSubscribe(IntPtr session, IntPtr signal, string channel, string query,
        IntPtr bookmark, IntPtr context, IntPtr callback, int flags);
    [DllImport("wevtapi.dll", SetLastError = true)]
    private static extern bool EvtNext(IntPtr subscription, int count, out IntPtr handle, int timeout, int flags, out int returned);
    [DllImport("wevtapi.dll")]
    private static extern bool EvtRender(IntPtr context, IntPtr handle, int flags, int size, [Out] byte[]? buffer,
        out int used, out int count);
    [DllImport("wevtapi.dll")]
    private static extern bool EvtClose(IntPtr handle);
}
