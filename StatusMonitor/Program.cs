using System.ComponentModel;
using System.Text.Json;

namespace PrintControl.StatusMonitor;

internal static class Program
{
    private static int Main()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Data");
        var journal = new Journal(Path.Combine(directory, "history.json"));
        var retrySeconds = 5;
        while (true)
        {
            try
            {
                using var subscription = new Spooler();
                journal.Observe(Spooler.ReadLocal(), DateTimeOffset.UtcNow);
                // The file is locked only while the Winspool subscription is live.
                using var lease = new FileStream(Path.Combine(directory, "watching"), FileMode.OpenOrCreate,
                    FileAccess.Write, FileShare.None);
                while (true)
                {
                    subscription.Wait();
                    Thread.Sleep(150); // Coalesce driver bursts and bound work on busy queues.
                    journal.Observe(Spooler.ReadLocal(), DateTimeOffset.UtcNow);
                    retrySeconds = 5;
                }
            }
            catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or JsonException)
            {
                Thread.Sleep(TimeSpan.FromSeconds(retrySeconds));
                retrySeconds = Math.Min(300, retrySeconds * 2);
            }
        }
    }
}

internal sealed record Observation(string Name, DateTimeOffset ObservedAt, string Status);

internal sealed class Journal(string path)
{
    private List<Observation>? _saved;

    internal void Observe(IEnumerable<(string Name, uint Flags)> printers, DateTimeOffset now)
    {
        _saved ??= File.Exists(path)
            ? JsonSerializer.Deserialize<List<Observation>>(File.ReadAllBytes(path)) ?? throw new JsonException()
            : [];
        List<Observation>? next = null;
        foreach (var (name, flags) in printers)
        {
            var status = StatusText(flags);
            if (status is null || _saved.LastOrDefault(e => StringComparer.OrdinalIgnoreCase.Equals(e.Name, name))?.Status == status)
                continue;
            next ??= [.. _saved];
            next.Add(new(name, now.ToUniversalTime(), status));
        }
        if (next is null && File.Exists(path)) return;
        next ??= [];
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        next = next.AsEnumerable().Reverse()
            .Where(item => (counts[item.Name] = counts.GetValueOrDefault(item.Name) + 1) <= 200)
            .Take(800).Reverse().ToList();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
        while (bytes.Length > 80 * 1024)
        {
            next.RemoveRange(0, Math.Max(1, next.Count / 10));
            bytes = JsonSerializer.SerializeToUtf8Bytes(next);
        }
        File.WriteAllBytes(path + ".tmp", bytes);
        File.Move(path + ".tmp", path, overwrite: true);
        _saved = next;
    }

    internal static string? StatusText(uint flags)
    {
        if (flags == 0) return "Gata";
        if ((flags & (0x80 | 0x1000 | 0x800000)) != 0) return "Deconectată";
        if ((flags & 8) != 0) return "Blocaj hârtie";
        if ((flags & 16) != 0) return "Fără hârtie";
        if ((flags & 0x400000) != 0) return "Capac deschis";
        if ((flags & 0x40000) != 0) return "Fără toner";
        if ((flags & 0x300042) != 0) return "Eroare";
        if ((flags & 1) != 0) return "În pauză";
        if ((flags & 0x20000) != 0) return "Toner scăzut";
        return null;
    }
}
