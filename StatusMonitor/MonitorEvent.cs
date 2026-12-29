using System.Text.Json.Serialization;

namespace PrintControl;

public sealed record MonitorEvent(string Name, DateTimeOffset ObservedAt, string Status)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? JobId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? Pages { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Document { get; init; }

    // Only the job label supplied to the spooler. Do not retain full file paths or web links.
    public static string? DocumentTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var title = string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        title = new string(title.Where(c => !char.IsControl(c) &&
            c is not (>= '\u202A' and <= '\u202E') and not (>= '\u2066' and <= '\u2069')).ToArray()).Trim();
        if (title.Contains("://", StringComparison.Ordinal) || title.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return null;
        if (title.Contains('\\') || title.StartsWith('/') || title.Contains(":/", StringComparison.Ordinal))
            title = title[(Math.Max(title.LastIndexOf('\\'), title.LastIndexOf('/')) + 1)..].Trim();
        if (title.Length == 0) return null;
        if (title.Length <= 256) return title;
        return title[..(char.IsHighSurrogate(title[254]) ? 254 : 255)] + "…";
    }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? FinishedAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Partial { get; init; }
}
