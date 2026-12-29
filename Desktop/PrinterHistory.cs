using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PrintControl;

// The spooler can identify a hosted queue by its UNC share instead of its Windows display name.
internal static class HistoryQueue
{
    internal static string Resolve(Inventory inventory, string name)
    {
        if (!name.StartsWith(@"\\", StringComparison.Ordinal)) return name;
        var prefix = $@"\\{inventory.Machine}\";
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            inventory.Printers.Any(p => name.Equals(p.Name, StringComparison.OrdinalIgnoreCase))) return name;
        var suffix = name[prefix.Length..];
        var matches = inventory.Printers.Where(p => suffix.Equals(p.Name, StringComparison.OrdinalIgnoreCase) ||
            p.Shared && suffix.Equals(p.ShareName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Name : name;
    }

    internal static MonitorEvent[] Resolve(Inventory inventory, MonitorEvent[] entries) =>
        entries.Select(entry =>
        {
            var name = Resolve(inventory, entry.Name);
            return name != entry.Name ? entry with { Name = name } : entry;
        }).ToArray();
}

internal static class TestPage
{
    internal const string Requested = "Test solicitat";
    internal const string Sent = "Test trimis";
    internal const string Unconfirmed = "Test neconfirmat";
    internal static bool IsCommand(string status) => status is Requested or Sent or Unconfirmed;
    internal static string Color(string status) => status == Unconfirmed ? "#A64920" : "#1A5786";
}

// One instance per station. Mesh returns a whole journal on change, local notifications are deltas.
internal sealed class RecentPrints
{
    internal const int DurationMs = 5000;
    private readonly Dictionary<string, DateTimeOffset> _latest = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _visible = new(StringComparer.OrdinalIgnoreCase);
    private long? _lastMeshRead;

    internal bool Observe(MonitorEvent[]? events, HashSet<string> active, Printer[] printers, bool mesh, long now)
    {
        // Establish a baseline on first import and after a long gap, independent of remote clock skew.
        var live = !mesh || _lastMeshRead is long last && now - last <= 30_000;
        if (mesh) _lastMeshRead = now;
        foreach (var item in events ?? [])
        {
            if (item is not { JobId: not null, Status: "Imprimată", FinishedAt: { } finished }) continue;
            if (_latest.TryGetValue(item.Name, out var previous) && previous >= finished) continue;
            _latest[item.Name] = finished;
            if (live) _pending[item.Name] = now + 15_000;
        }
        foreach (var name in active)
        {
            _pending.Remove(name);
            _visible.Remove(name);
        }
        if (_pending.Count == 0 && _visible.Count == 0) return false;
        var changed = false;
        foreach (var printer in printers)
        {
            var name = printer.Name;
            if (!_pending.ContainsKey(name) && !_visible.ContainsKey(name)) continue;
            var status = printer.DisplayStatus;
            if (status != "Gata" || _visible.GetValueOrDefault(name) <= now) _visible.Remove(name);
            // The previous inventory can still say Printing when the job-end notification arrives.
            if (status is "Se imprimă" or "În lucru") continue;
            if (_pending.Remove(name, out var deadline) && deadline > now && status == "Gata")
            {
                _visible[name] = now + DurationMs;
                changed = true;
            }
        }
        return changed;
    }

    internal bool Visible(string name, long now) => _visible.GetValueOrDefault(name) > now;
}

internal sealed record PrinterHistoryEntry(DateTimeOffset ObservedAt, string Status,
    uint? JobId = null, DateTimeOffset? FinishedAt = null, uint? Pages = null, bool Partial = false,
    string? Document = null)
{
    internal string Duration => Partial || FinishedAt is not { } end || end < ObservedAt ? "—" :
        end - ObservedAt < TimeSpan.FromSeconds(1) ? "< 1 s" :
        $"{(long)(end - ObservedAt).TotalHours:00}:{(end - ObservedAt).Minutes:00}:{(end - ObservedAt).Seconds:00}";
}

internal sealed class PrinterHistory(string directory)
{
    private const int EntriesPerPrinter = 200;

    internal static PrinterHistory ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrintControl", "printer-history"));

    internal void Record(string station, IEnumerable<Printer> printers, DateTimeOffset observedAt, MonitorEvent[]? remote = null)
    {
        var observations = printers.Select(printer => (printer.Name, Status: printer.DisplayStatus))
            .Where(printer => !string.IsNullOrWhiteSpace(printer.Name) && IsTracked(printer.Status))
            .DistinctBy(printer => printer.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var events = (remote ?? []).Where(item => IsTracked(item.Status) &&
            !string.IsNullOrWhiteSpace(item.Name) && item.ObservedAt <= observedAt.AddMinutes(5))
            .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        if (observations.Length == 0 && events.Length == 0) return;

        var path = StationPath(station);
        var snapshot = Load(path);
        if (events.Length == 0 && !observations.Any(observation => IsChange(snapshot, observation))) return;

        Directory.CreateDirectory(directory);
        using var writeLock = OpenWriteLock(path + ".lock");
        var histories = Load(path);
        var changed = false;
        // A startup import can fill gaps between snapshots already saved by this operator.
        foreach (var group in events)
        {
            var existing = histories.GetValueOrDefault(group.Key) ?? [];
            var combined = group.Select(item => new PrinterHistoryEntry(item.ObservedAt.ToUniversalTime(), item.Status,
                    item.JobId, item.FinishedAt, item.Pages, item.Partial,
                    item.JobId.HasValue ? MonitorEvent.DocumentTitle(item.Document) : null))
                .Concat(existing).OrderBy(item => item.ObservedAt)
                .DistinctBy(item => (item.ObservedAt, item.JobId, TestPage.IsCommand(item.Status)));
            List<PrinterHistoryEntry> merged = [];
            foreach (var entry in combined)
                if (entry.JobId.HasValue || TestPage.IsCommand(entry.Status) ||
                    merged.Count == 0 || merged[^1].Status != entry.Status) merged.Add(entry);
            if (merged.Count > EntriesPerPrinter) merged.RemoveRange(0, merged.Count - EntriesPerPrinter);
            if (existing.SequenceEqual(merged)) continue;
            histories[group.Key] = merged;
            changed = true;
        }
        foreach (var observation in observations)
        {
            if (!IsChange(histories, observation)) continue;
            if (!histories.TryGetValue(observation.Name, out var entries)) histories[observation.Name] = entries = [];
            entries.Add(new(observedAt.ToUniversalTime(), observation.Status));
            if (entries.Count > EntriesPerPrinter) entries.RemoveRange(0, entries.Count - EntriesPerPrinter);
            changed = true;
        }
        if (!changed) return;

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temporary)) JsonSerializer.Serialize(stream, histories, Protocol.Json);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }

        bool IsChange(Dictionary<string, List<PrinterHistoryEntry>> snapshot, (string Name, string Status) observation) =>
            !snapshot.TryGetValue(observation.Name, out var entries) ||
            entries.FindLast(entry => !TestPage.IsCommand(entry.Status)) is not { } last ||
            (observedAt > last.ObservedAt && observation.Status != last.Status);
    }

    internal PrinterHistoryEntry[] Read(string station, string printer) =>
        Load(StationPath(station)).TryGetValue(printer, out var entries) ? [.. entries.AsEnumerable().Reverse()] : [];

    internal static bool IsStorageError(Exception exception) => exception is IOException or UnauthorizedAccessException or JsonException;

    private static bool IsTracked(string status) => TestPage.IsCommand(status) || status is "Gata" or "Deconectată" or "Fără hârtie" or
        "Blocaj hârtie" or "Eroare" or "Capac deschis" or "Fără toner" or "Toner scăzut" or "În pauză" or
        "Se imprimă" or "Imprimată" or "Trimisă imprimantei" or "Final neconfirmat";

    private string StationPath(string station) => Path.Combine(directory,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(station))) + ".json");

    private static Dictionary<string, List<PrinterHistoryEntry>> Load(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var saved = JsonSerializer.Deserialize<Dictionary<string, List<PrinterHistoryEntry>>>(stream, Protocol.Json);
            if (saved is null) throw new JsonException("Invalid printer history.");
            var histories = new Dictionary<string, List<PrinterHistoryEntry>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, entries) in saved)
                if (entries is null || entries.Any(entry => entry is null || !IsTracked(entry.Status)) || !histories.TryAdd(name, entries))
                    throw new JsonException("Invalid printer history.");
            return histories;
        }
        catch (FileNotFoundException) { return new(StringComparer.OrdinalIgnoreCase); }
        catch (DirectoryNotFoundException) { return new(StringComparer.OrdinalIgnoreCase); }
    }

    private static FileStream OpenWriteLock(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when (attempt < 3 && (error.HResult & 0xffff) is 32 or 33)
            {
                Thread.Sleep(30 * (attempt + 1));
            }
        }
    }
}
