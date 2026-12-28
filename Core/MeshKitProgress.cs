using System.Globalization;

namespace PrintControl;

public sealed record MeshKitProgress(string Message, TimeSpan? ReplyTimeout = null, MeshKitDownload? Download = null);
public sealed record MeshKitDownload(long DownloadedBytes, long? TotalBytes, bool Complete);

// Console output can split a progress line across messages or combine it with other lines.
internal sealed class MeshKitDownloadReader(string id, Action<MeshKitDownload> report)
{
    private const int MaxLineLength = 128;
    private const long MaxReportedBytes = 1024L * 1024 * 1024;
    private readonly string _prefix = $"PRINTCONTROL-KIT-TRANSFER:{id}:";
    private string _pending = "";
    private MeshKitDownload? _previous;

    internal void Read(string chunk)
    {
        if (_previous?.Complete == true) return;
        var lines = string.Concat(_pending, chunk).AsSpan();
        int end;
        while ((end = lines.IndexOf('\n')) >= 0)
        {
            ReadLine(lines[..end].TrimEnd('\r'));
            lines = lines[(end + 1)..];
        }
        _pending = lines.Length <= MaxLineLength ? lines.ToString() : "";
    }

    private void ReadLine(ReadOnlySpan<char> line)
    {
        if (_previous?.Complete == true || line.Length > MaxLineLength || !line.StartsWith(_prefix, StringComparison.Ordinal)) return;
        var fields = line[_prefix.Length..];
        if (fields.Length < 5 || fields[1] != ':' || fields[0] is not ('D' or 'V')) return;
        var complete = fields[0] == 'V';
        var amounts = fields[2..];
        var boundary = amounts.IndexOf(':');
        if (boundary < 1 || !long.TryParse(amounts[..boundary], NumberStyles.None, CultureInfo.InvariantCulture, out var downloaded) ||
            !long.TryParse(amounts[(boundary + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var total) ||
            downloaded > MaxReportedBytes || total > MaxReportedBytes || (total > 0 && downloaded > total) ||
            (complete && (total == 0 || downloaded != total)) || (_previous is { } previous && downloaded < previous.DownloadedBytes) ||
            (_previous?.TotalBytes is long previousTotal && total != previousTotal)) return;

        var update = new MeshKitDownload(downloaded, total > 0 ? total : null, complete);
        if (update == _previous) return;
        _previous = update;
        report(update);
    }
}
