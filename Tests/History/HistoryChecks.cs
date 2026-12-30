using System.Reflection;
using System.Text.Json;
using PrintControl;
using PrintControl.StatusMonitor;
using Jobs = PrintControl.StatusMonitor.Jobs;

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
            var xml = $"""
                <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
                  <System><Provider Name="Microsoft-Windows-PrintService"/><EventID>307</EventID>
                  <TimeCreated SystemTime="{start.UtcDateTime:O}"/></System>
                  <UserData><DocumentPrinted xmlns="http://manifests.microsoft.com/win/2005/08/windows/printing/spooler/core/events">
                  <Param1>23</Param1><Param2>Pagina ă</Param2><Param3>ignored</Param3><Param4>ignored</Param4>
                  <Param5>{queue}</Param5><Param6>USB001</Param6><Param7>4096</Param7><Param8>2</Param8>
                  </DocumentPrinted></UserData>
                </Event>
                """;
            var report = PrintLog.Parse(xml)!;
            Check(report is { JobId: 23, Pages: 2, Partial: true, Document: "Pagina ă", Name: queue } &&
                report.ObservedAt == start && report.FinishedAt == start, "307 fields");
            Check(PrintLog.Parse(xml.Replace(">307<", ">308<")) == null && PrintLog.Parse("<broken") == null &&
                PrintLog.Parse(xml.Replace("Pagina ă", "https://example.org").Replace(">2<", ">0<")) is
                { Pages: null, Document: null }, "ignore unrelated events and unavailable fields");
            var fast = new Jobs();
            var only = fast.Confirm([report, report]);
            store.Record("307", [], DateTimeOffset.UtcNow, only);
            Check(only.Length == 1 && store.Read("307", queue).Single() is { Duration: "—", Pages: 2 },
                "log without spooler does not fabricate duration");
            Check(fast.Apply([new(23, queue, 16)], start.AddSeconds(1)).Length == 0 &&
                fast.Apply([new(23, queue, 128)], start.AddSeconds(2)).Length == 0, "log followed by late spooler");
            var delayed = new Jobs();
            var opening = delayed.Apply([new(23, queue, 16, Document: "Word.docx")], start.AddSeconds(-6));
            store.Record("merge", [], DateTimeOffset.UtcNow, opening);
            store.Record("merge", [], DateTimeOffset.UtcNow, delayed.Apply([], start.AddSeconds(-1), snapshot: true));
            store.Record("merge", [], DateTimeOffset.UtcNow, delayed.Confirm([report]));
            Check(store.Read("merge", queue).Single() is { Status: "Imprimată", Duration: "00:00:06",
                Pages: 2, Document: "Word.docx" }, "307 after queue removal");
            var other = new Jobs();
            other.Apply([new(23, "B", 16)], start.AddSeconds(-2));
            Check(other.Confirm([report]).Single().Name == queue && other.Active.Single() == "B", "queue isolation");
            Check(delayed.Confirm([report with { ObservedAt = start.AddHours(1), FinishedAt = start.AddHours(1) }])
                .Single().Document == report.Document, "job ID reuse after expiry");
            foreach (var state in new[] { "RunningV3", "WaitingV3", "RunningNoLog" })
                Check((Invoke("ReadMonitor", $"marker:{state}::", "marker:") as MonitorSnapshot)?.State == state, "monitor states");
            var printer = new Printer(queue, "", "", "Normal", 0, false, false, false, null);
            store.Record("pc", [printer], start.AddSeconds(6));
            for (var i = 0; i < 2; i++) store.Record("pc", [printer], start.AddSeconds(8), result.Entries);
            Check(store.Read("pc", queue).Select(e => e.Status).SequenceEqual(["Gata", "Blocaj hârtie", "Gata"]), "replay");
            Check(store.Read("pc2", queue).Length == 0, "isolation");
            var hosted = new Inventory("TEST-HOST", "", true, "Running",
                [printer with { Shared = true, ShareName = "Queue-1" }], [], [], []);
            Check(HistoryQueue.Resolve(hosted, @"\\test-host\Queue-1") == queue &&
                HistoryQueue.Resolve(hosted, @"\\OTHER\Queue-1") == @"\\OTHER\Queue-1", "resolve only this host");
            var ambiguous = hosted with { Printers = [.. hosted.Printers, printer with { Name = "Queue-1" }] };
            Check(HistoryQueue.Resolve(ambiguous, @"\\TEST-HOST\Queue-1") == @"\\TEST-HOST\Queue-1", "ambiguous share");
            store.Record("test-page", [printer], start);
            var test = new MonitorEvent(queue, start.AddSeconds(1), TestPage.Requested);
            store.Record("test-page", [], start.AddSeconds(1), [test]);
            store.Record("test-page", [], start.AddSeconds(2), [test with { Status = TestPage.Sent }]);
            store.Record("test-page", [printer], start.AddSeconds(3));
            var reopened = new PrinterHistory(folder).Read("test-page", queue);
            Check(reopened.Length == 2 && reopened[0] is { Status: TestPage.Sent, Pages: null,
                JobId: null, FinishedAt: null } && reopened[1].Status == "Gata", "test survives without job events");
            store.Record("test-page", [], start.AddSeconds(4),
                [test with { ObservedAt = start.AddSeconds(4), Status = TestPage.Sent }]);
            store.Record("test-page", [], start.AddSeconds(5),
                [test with { ObservedAt = start.AddSeconds(5), Status = TestPage.Unconfirmed }]);
            var printed = test with { Status = "Imprimată", JobId = 77, Pages = 1, FinishedAt = start.AddSeconds(3) };
            store.Record("test-page", [], start.AddSeconds(6), [printed]);
            var attempts = store.Read("test-page", queue);
            Check(attempts.Length == 5 && attempts.Count(t => t.Status == TestPage.Sent) == 2 &&
                attempts[0].Status == TestPage.Unconfirmed && attempts.Single(t => t.JobId.HasValue).Pages == 1,
                "consecutive tests stay distinct from Windows confirmation and failure");
            var testStatus = new RecentPrints();
            Check(!testStatus.Observe([test with { Status = TestPage.Sent }], [], [printer], false, 0) &&
                !testStatus.Visible(queue, 1), "test command alone never confirms printing");
            journal = new Journal(path);
            for (var i = 0; i < 210; i++) journal.Observe([(queue, (uint)(i % 2 == 0 ? 16 : 0))], start.AddSeconds(10+i));
            var events = JsonSerializer.Deserialize<MonitorEvent[]>(File.ReadAllBytes(path))!;
            Check(events.Length == 200 && new FileInfo(path).Length <= 81920, "retention");
            store.Record("pc", [], DateTimeOffset.UtcNow, events);
            Check(store.Read("pc", queue).Length == 200, "operator retention");
            Check((printer with { Status = "Printing" }).DisplayStatus == "Se imprimă" &&
                (printer with { Status = "PaperOut, Printing" }).DisplayStatus == "Fără hârtie" &&
                (printer with { JobCount = 3, Status = "Busy" }).DisplayStatus != "Se imprimă", "status priority");
            var jobs = new PrintControl.StatusMonitor.Jobs();
            const string browserTitle = "Anunțuri – Primărie | Portal";
            Check(jobs.Apply([new(1, queue, 8, Document: browserTitle)], start).Length == 0, "spooling is not printing");
            var started = jobs.Apply([new(1, Flags: 16), new(2, queue, 16, Document: "Raport.pdf")], start.AddSeconds(1));
            Check(started.Length == 2 && started.All(e => e.Status == "Se imprimă"), "two jobs");
            var jobJournal = new Journal(Path.Combine(folder, "jobs.json"));
            jobJournal.Observe([(queue, 0)], start, started);
            store.Record("jobs", [], DateTimeOffset.UtcNow, started);
            var done = jobs.Apply([new(1, Flags: 128, Pages: 3)], start.AddSeconds(8));
            Check(done.Single().Status == "Imprimată" && jobs.Active.Length == 1, "other job still running");
            var missing = jobs.Apply([], start.AddSeconds(9), snapshot: true);
            Check(missing.Single().Status == "Final neconfirmat" && missing[0].Pages is null && jobs.Active.Length == 0, "unknown finish");
            jobJournal.Observe([(queue, 0)], start.AddSeconds(10), [.. done, .. missing]);
            var imported = JsonSerializer.Deserialize<MonitorEvent[]>(File.ReadAllBytes(Path.Combine(folder, "jobs.json")))!;
            for (var repeat = 0; repeat < 2; repeat++) store.Record("jobs", [], DateTimeOffset.UtcNow, imported);
            var records = store.Read("jobs", queue);
            Check(records.Length == 3 && records[0].Status == "Gata" &&
                records.Single(e => e.JobId == 1) is { Duration: "00:00:07", Pages: 3, Document: browserTitle } &&
                records.Single(e => e.JobId == 2) is { Pages: null, Document: "Raport.pdf" } &&
                records[0].Document is null, "job titles survive completion, removal and replay");
            var replay = "marker:Running:99:" + Convert.ToBase64String(File.ReadAllBytes(Path.Combine(folder, "jobs.json")));
            var received = (MonitorSnapshot)Invoke("ReadMonitor", replay, "marker:")!;
            Check(received.Entries!.Single(e => e.JobId == 1).Document == browserTitle, "mesh wire title");
            var remote = new RecentPrints();
            var local = new RecentPrints();
            var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Check(!remote.Observe(imported, active, [printer], true, 0), "no notification on history import");
            Check(local.Observe(done, active, [printer], false, 50) &&
                local.Visible(queue, 5049) && !local.Visible(queue, 5050), "local five seconds");
            var shortJob = done[0] with { JobId = 42, FinishedAt = start.AddSeconds(12) };
            Check(remote.Observe([.. imported, shortJob], active, [printer], true, 2000) &&
                remote.Visible(queue.ToUpperInvariant(), 6999) && !local.Visible(queue, 6999), "short Mesh job, isolated station");
            Check(!remote.Observe([shortJob with { Pages = 4 }], active, [printer], true, 6000)
                && !remote.Visible(queue, 7000), "replay cannot extend timeout");
            var later = shortJob with { FinishedAt = start.AddSeconds(18) };
            Check(!remote.Observe([later], active, [printer with { Status = "Printing" }], true, 8000)
                && remote.Observe(null, active, [printer], true, 10000) && remote.Visible(queue, 14999),
                "stale printing flag waits for ready");
            remote.Observe(null, active, [printer with { Status = "PaperJam" }], true, 11000);
            Check(!remote.Visible(queue, 11000), "errors take priority");
            Check(!remote.Observe(missing, active, [printer], true, 12000), "unknown end is not a success");
            Check(!remote.Observe([later with { Status = "Trimisă imprimantei", FinishedAt = start.AddSeconds(20) }],
                active, [printer], true, 13000), "sent is not confirmed");
            Check(remote.Observe([later with { FinishedAt = start.AddSeconds(21) }], active, [printer], true, 14000)
                && remote.Observe([later with { FinishedAt = start.AddSeconds(23) }], active, [printer], true, 16000)
                && remote.Visible(queue, 19000), "new completion restarts five seconds");
            remote.Observe(null, [queue], [printer], true, 19500);
            Check(!remote.Visible(queue, 19500), "next job preempts completed");
            Check(!remote.Observe([later with { FinishedAt = start.AddSeconds(99) }], active, [printer], true, 90000),
                "no stale notification after reconnection");
            Check(MonitorEvent.DocumentTitle(@"C:\files\Dosar\Declarație.docx") == "Declarație.docx" &&
                MonitorEvent.DocumentTitle("https://example.org/?s=private") is null &&
                MonitorEvent.DocumentTitle("A\tB\nC") == "A B C" &&
                MonitorEvent.DocumentTitle(new string('x', 300))?.Length == 256, "safe display title");
            var oldEntry = JsonSerializer.Deserialize<PrinterHistoryEntry>("""{"ObservedAt":"2026-01-01T00:00:00Z","JobId":7,"Status":"Imprimată"}""");
            Check(oldEntry is { Document: null, JobId: 7 }, "legacy history without a document");
            Check(jobs.Apply([new(1, queue, 16)], start.AddSeconds(11)).Single().Document is null, "no title from reused id");
            jobs.Apply([new(1, Flags: 128)], start.AddSeconds(12));
            Check(jobs.Apply([new(1, Document: "late.pdf")], start.AddSeconds(13)).Single() is
                { Status: "Imprimată", Document: "late.pdf" }, "late title");
            var partial = jobs.Apply([new(12, queue, 16)], start, snapshot: true, initial: true);
            Check(partial.Single().Partial, "no fabricated start");
            var sent = jobs.Apply([new(12, Flags: 4096, Pages: 0)], start.AddSeconds(1));
            Check(sent.Single() is { Status: "Trimisă imprimantei", Pages: null }, "unreported counter");
            Check(jobs.Apply([new(12, Flags: 128, Pages: 2)], start.AddSeconds(2)).Single() is
                { Status: "Imprimată", Pages: 2 }, "late counter");
            var upgrade = (string)Invoke("BuildSetup", "TEST", "upgrade", "marker:")!;
            Check(upgrade.Length < 65535 && upgrade.Contains("$mode = 'upgrade'") &&
                upgrade.Contains("$task.State -ne 'Running'") && upgrade.Contains("!$task.Settings.Enabled") &&
                !upgrade.Contains("__MODULE__"), "upgrade only existing enabled monitors");
            foreach (var enabled in new[] { true, false })
            {
                var script = (string)Invoke("SetupScript", "TEST", enabled, "marker:")!;
                Check(script.Length < 65535 && !script.Contains("__MODULE__") && !script.Contains("__MACHINE__"), "setup");
                Console.WriteLine($"Setup {enabled}: {script.Length} characters");
            }
            if (args.Contains("--local-spooler"))
            {
                using var spooler = new Spooler();
                spooler.Initial();
                using var stop = new CancellationTokenSource(200);
                try { while (true) spooler.Wait(stop.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                Console.WriteLine($"Subscribed to local Spooler. Queues: {Spooler.ReadLocal().Count}");
            }
            UsbMeshChecks.Run();
            Console.WriteLine("History checks passed.");
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(folder)) File.Delete(file);
            Directory.Delete(folder);
        }
    }
}
