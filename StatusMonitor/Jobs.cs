namespace PrintControl.StatusMonitor;

internal sealed record JobDelta(uint Id, string? Printer = null, uint? Flags = null, uint? Pages = null,
    string? Document = null);

internal sealed class Jobs
{
    private const uint Printing = 0x10, Printed = 0x80, Complete = 0x1000, Removed = 0x104;
    private readonly Dictionary<uint, JobDelta> _known = [];
    private readonly Dictionary<uint, MonitorEvent> _active = [];
    private readonly Dictionary<uint, MonitorEvent> _ended = [];
    internal string[] Active => _active.Values.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // A job's title can arrive before its first printing signal or after its page counter.
    internal MonitorEvent[] Apply(JobDelta[] updates, DateTimeOffset now, bool snapshot = false, bool initial = false)
    {
        Dictionary<uint, MonitorEvent> changed = [];
        foreach (var update in updates)
        {
            var old = _known.GetValueOrDefault(update.Id);
            var job = update with
            {
                Printer = update.Printer ?? old?.Printer,
                Flags = update.Flags ?? old?.Flags,
                Pages = update.Pages ?? old?.Pages,
                Document = update.Document ?? old?.Document
            };
            _known[job.Id] = job;
            if (string.IsNullOrWhiteSpace(job.Printer) || job.Flags is not uint flags) continue;
            _active.TryGetValue(job.Id, out var previous);
            if (_ended.TryGetValue(job.Id, out var ended))
            {
                if ((flags & Printing) == 0 || (flags & (Printed | Complete | Removed)) != 0)
                {
                    var final = ended with
                    {
                        Document = job.Document ?? ended.Document,
                        Pages = job.Pages > (ended.Pages ?? 0) ? job.Pages : ended.Pages,
                        Status = (flags & Printed) != 0 ? "Imprimată" : ended.Status
                    };
                    if (final != ended) changed[job.Id] = _ended[job.Id] = final;
                    continue;
                }
                _ended.Remove(job.Id);
            }
            var finished = (flags & (Printed | Complete | Removed)) != 0;
            if (previous is null)
            {
                // Do not replay completed jobs that Windows retained before we subscribed.
                if (initial && finished) continue;
                var completedNow = (flags & (Printed | Complete)) != 0 &&
                    ((old?.Flags ?? 0) & (Printed | Complete)) == 0;
                if ((flags & Printing) == 0 && !completedNow) continue;
            }
            var entry = previous ?? new MonitorEvent(job.Printer, now, "Se imprimă")
                { JobId = job.Id, Partial = initial || finished };
            if (job.Document is not null && entry.Document != job.Document) entry = entry with { Document = job.Document };
            if (job.Pages is > 0 && job.Pages > (entry.Pages ?? 0)) entry = entry with { Pages = job.Pages };
            if (finished)
            {
                var status = (flags & Printed) != 0 ? "Imprimată" :
                    (flags & Complete) != 0 ? "Trimisă imprimantei" : "Final neconfirmat";
                entry = entry with { Status = status, FinishedAt = now };
                _active.Remove(job.Id);
                _ended[job.Id] = entry;
            }
            else _active[job.Id] = entry;
            if (previous != entry) changed[job.Id] = entry;
        }
        if (snapshot)
        {
            var present = updates.Select(job => job.Id).ToHashSet();
            foreach (var id in _known.Keys.Where(id => !present.Contains(id)).ToArray())
            {
                _known.Remove(id);
                _ended.Remove(id);
                if (_active.Remove(id, out var entry))
                    changed[id] = entry with { Status = "Final neconfirmat", FinishedAt = now };
            }
        }
        return [.. changed.Values];
    }
}
