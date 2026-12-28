namespace PrintControl;

internal sealed class DriverTransferStatus
{
    private MeshDriverTransferProgress _progress = new(UiText.Get("Se pregătește transferul"));
    private TimeSpan _started;
    private TimeSpan _lastConfirmation;

    internal double? Percent => _progress.TotalBytes > 0
        ? 100.0 * _progress.CopiedBytes / _progress.TotalBytes : null;

    internal void Update(MeshDriverTransferProgress progress, TimeSpan now)
    {
        if (_progress.Stage != progress.Stage || _progress.TotalBytes != progress.TotalBytes ||
            _progress.CopiedBytes > progress.CopiedBytes)
        {
            _started = now;
            _lastConfirmation = now;
        }
        else if (progress.CopiedBytes > _progress.CopiedBytes)
        {
            _lastConfirmation = now;
        }
        _progress = progress;
    }

    internal string Describe(TimeSpan now)
    {
        if (_progress.TotalBytes <= 0) return $"{_progress.Stage} · {(now - _started).TotalSeconds:0} s";
        var (stage, copied, total) = _progress;
        var seconds = (_lastConfirmation - _started).TotalSeconds;
        var rate = copied > 0 && seconds > 0 ? copied / seconds : 0;
        var amount = total >= 1024 * 1024
            ? $"{copied / 1048576.0:0.00} / {total / 1048576.0:0.00} MiB"
            : $"{copied / 1024.0:0.0} / {total / 1024.0:0.0} KiB";
        var speed = rate switch
        {
            >= 1024 * 1024 => $"{rate / 1048576:0.00} MiB/s",
            > 0 => $"{rate / 1024:0.0} KiB/s",
            _ => "—"
        };
        var remaining = rate > 0 ? Duration(TimeSpan.FromSeconds(Math.Ceiling((total - copied) / rate))) : "—";
        var age = (now - _lastConfirmation).TotalSeconds;
        var confirmation = copied > 0 ? UiText.Format($"Ultima confirmare acum {age:0} s") : UiText.Format($"Se așteaptă primul bloc de {age:0} s");
        return $"{stage} · {amount} ({Percent:0.#} %){Environment.NewLine}" +
            UiText.Format($"Viteză medie {speed} · Rămas estimat {remaining} · {confirmation}");
    }

    private static string Duration(TimeSpan remaining) => remaining.TotalHours >= 1
        ? $"{(int)remaining.TotalHours} h {remaining.Minutes} min"
        : remaining.TotalMinutes >= 1 ? $"{remaining.Minutes} min {remaining.Seconds} s" : $"{remaining.Seconds} s";
}
