using System.Reflection;
using System.Text.Json;
using PrintControl;
using PrintControl.StatusMonitor;

internal static class HistoryChecks
{
    static void Check(bool test, string name)
    {
        if (!test) throw new InvalidOperationException(name);
    }

    static object? Invoke(string method, params object[] args) =>
        typeof(MeshCommandChannel).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args);

    public static void Main(string[] args)
    {
        var folder = Directory.CreateTempSubdirectory("PrintControl-history-").FullName;
        try
        {
            const string queue = "Test ă";
            var path = Path.Combine(folder, "history.json");
            var journal = new Journal(path);
            var start = DateTimeOffset.UtcNow.AddHours(-1);
            journal.Observe([(queue, 0)], start);
            journal.Observe([(queue, 0x400)], start.AddSeconds(1));
            journal.Observe([(queue, 8)], start.AddSeconds(2));
            journal.Observe([(queue, 8)], start.AddSeconds(3));
            new Journal(path).Observe([(queue, 0)], start.AddSeconds(4));
            var response = "other\nmarker:Running:123:" + Convert.ToBase64String(File.ReadAllBytes(path)) + "\r\n";
            var result = (MonitorSnapshot)Invoke("ReadMonitor", response, "marker:")!;
            Check(result is { State: "Running", Revision: 123, Entries.Length: 3 }, "decode");
            Check(Invoke("ReadMonitor", "marker:Running:123:!!", "marker:") is MonitorSnapshot { State: "Unavailable" }, "damaged");
            Check(Invoke("ReadMonitor", "marker:Running:123:", "marker:") is MonitorSnapshot { Entries: null }, "unchanged");
            Check(Invoke("ReadMonitor", "old", "marker:") == null, "old kit");
            var store = new PrinterHistory(folder);
            var printer = new Printer(queue, "", "", "Normal", 0, false, false, false, null);
            store.Record("pc", [printer], start.AddSeconds(6));
            for (var i = 0; i < 2; i++) store.Record("pc", [printer], start.AddSeconds(8), result.Entries);
            Check(store.Read("pc", queue).Select(e => e.Status).SequenceEqual(["Gata", "Blocaj hârtie", "Gata"]), "replay");
            Check(store.Read("pc2", queue).Length == 0, "isolation");
            journal = new Journal(path);
            for (var i = 0; i < 210; i++) journal.Observe([(queue, (uint)(i % 2 == 0 ? 16 : 0))], start.AddSeconds(10+i));
            var events = JsonSerializer.Deserialize<MonitorEvent[]>(File.ReadAllBytes(path))!;
            Check(events.Length == 200 && new FileInfo(path).Length <= 81920, "retention");
            store.Record("pc", [], DateTimeOffset.UtcNow, events);
            Check(store.Read("pc", queue).Length == 200, "operator retention");
            foreach (var enabled in new[] { true, false })
            {
                var script = (string)Invoke("SetupScript", "TEST", enabled, "marker:")!;
                Check(script.Length < 65535 && !script.Contains("__MODULE__") && !script.Contains("__MACHINE__"), "setup");
                Console.WriteLine($"Setup {enabled}: {script.Length} characters");
            }
            if (args.Contains("--local-spooler"))
            {
                using var spooler = new Spooler();
                Console.WriteLine($"Subscribed to local Spooler. Queues: {Spooler.ReadLocal().Count}");
            }
            Console.WriteLine("History checks passed.");
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(folder)) File.Delete(file);
            Directory.Delete(folder);
        }
    }
}
