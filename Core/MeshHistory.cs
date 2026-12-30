using System.Net.WebSockets;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PrintControl;

public sealed record MonitorSnapshot(string State, long Revision, MonitorEvent[]? Entries);

public sealed partial class MeshCentralTarget
{
    internal const string StandardKit = @"C:\Program Files\Print Control\Transport";
    private long _historyRevision;
    public void AcknowledgeHistory(long revision) => Interlocked.Exchange(ref _historyRevision, revision);

    public async Task<string> ConfigureHistoryAsync(string machine, bool enabled, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (!IsConnected || string.IsNullOrWhiteSpace(machine) || !string.Equals(_machine, machine, StringComparison.OrdinalIgnoreCase)
                || !_kitFolder.TrimEnd('\\').Equals(StandardKit, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Station or kit mismatch.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var id = Guid.NewGuid().ToString("N");
            var state = await MeshCommandChannel.ConfigureHistoryAsync(_socket, _device.NodeId, machine, enabled, id, deadline.Token);
            AcknowledgeHistory(0);
            return state;
        }
        finally { _gate.Release(); }
    }
}

public static partial class MeshCommandChannel
{
    internal static string MonitorInventoryScript(string kitFolder, string marker, long revision) =>
        kitFolder.TrimEnd('\\').Equals(MeshCentralTarget.StandardKit, StringComparison.OrdinalIgnoreCase)
            ? WindowsTarget.Resource("MonitorInventory.ps1").Replace("__MARKER__", marker)
                .Replace("__REVISION__", revision.ToString(System.Globalization.CultureInfo.InvariantCulture))
            : "";

    internal static MonitorSnapshot? ReadMonitor(string result, string marker)
    {
        var line = result.Split('\n').FirstOrDefault(value => value.StartsWith(marker, StringComparison.Ordinal));
        if (line is null) return null;
        var parts = line[marker.Length..].Trim().Split(':', 3);
        if (parts.Length == 3 && parts[0] is "Off" or "Running" or "Waiting" or "Legacy" or
            "RunningV2" or "WaitingV2" or "RunningV3" or "WaitingV3" or "RunningNoLog")
        {
            if (parts[2].Length == 0) return new(parts[0], 0, null);
            if (parts[2].Length <= 110000 && long.TryParse(parts[1], out var revision) && revision > 0)
            {
                try
                {
                    var entries = JsonSerializer.Deserialize<MonitorEvent[]>(Convert.FromBase64String(parts[2]), Protocol.Json);
                    if (entries is { Length: <= 800 } && entries.All(e => e is { Name.Length: > 0 and <= 512, Status.Length: > 0 and <= 32 }
                        && e.ObservedAt != default && (e.FinishedAt is null || e.FinishedAt >= e.ObservedAt)))
                        return new(parts[0], revision, entries);
                }
                catch (Exception ex) when (ex is FormatException or JsonException) { }
            }
        }
        return new("Unavailable", 0, null);
    }

    internal static string SetupScript(string machine, bool enabled, string marker) =>
        BuildSetup(machine, enabled ? "start" : "stop", marker);

    internal static async Task<string> UpdateExistingMonitorAsync(WebSocket socket, string node, CancellationToken token)
    {
        var id = Guid.NewGuid().ToString("N");
        var marker = "PC-MONITOR-CHECK-" + id + ":";
        var probe = PowerShellStdinBlock($$"""
            $dir = 'C:\Program Files\Print Control\Transport\StatusMonitor'
            $state = 'Skipped'
            if ([IO.File]::Exists((Join-Path $dir 'enabled'))) {
                if ([IO.File]::Exists((Join-Path $dir 'jobs-v4'))) { $state = 'Current' }
                else { $state = 'Old:' + $env:COMPUTERNAME }
            }
            '{{marker}}' + $state
            """);
        var result = await RunPowerShellAsync(socket, node, probe, id, token);
        var line = result.Split('\n').FirstOrDefault(x => x.StartsWith(marker, StringComparison.Ordinal))?.Trim();
        if (line == marker + "Skipped") return "Skipped";
        if (line == marker + "Current") return "Current";
        if (line == null || !line.StartsWith(marker + "Old:", StringComparison.Ordinal)) return "Failed";
        var machine = line[(marker.Length + 4)..];
        if (string.IsNullOrWhiteSpace(machine) || machine.Length > 63) return "Failed";
        token.ThrowIfCancellationRequested();
        id = Guid.NewGuid().ToString("N");
        marker = "PC-MONITOR-UPDATE-" + id + ":";
        result = await RunPowerShellAsync(socket, node, BuildSetup(machine, "upgrade", marker), id, token);
        return result.Split('\n').FirstOrDefault(x => x.StartsWith(marker, StringComparison.Ordinal))?[marker.Length..].Trim() ?? "Failed";
    }

    private static string BuildSetup(string machine, string mode, string marker)
    {
        using var payload = new MemoryStream();
        if (mode != "stop")
        {
            using var module = typeof(MeshCommandChannel).Assembly.GetManifestResourceStream("Core.StatusMonitor.dll")
                ?? throw new InvalidOperationException("Status monitor missing.");
            module.CopyTo(payload);
        }
        var bytes = payload.ToArray();
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(bytes);
        return PowerShellStdinBlock(WindowsTarget.Resource("MonitorSetup.ps1")
            .Replace("__MARKER__", marker).Replace("__MODE__", mode)
            .Replace("__MACHINE__", Convert.ToBase64String(Encoding.UTF8.GetBytes(machine)))
            .Replace("__HASH__", Convert.ToHexString(SHA256.HashData(bytes)))
            .Replace("__MODULE__", Convert.ToBase64String(compressed.ToArray())));
    }

    internal static async Task<string> ConfigureHistoryAsync(WebSocket socket, string node, string machine,
        bool enabled, string id, CancellationToken token)
    {
        var marker = $"PRINTCONTROL-MONITOR-{id}:";
        var result = await RunPowerShellAsync(socket, node, SetupScript(machine, enabled, marker), id, token);
        var line = result.Split('\n').FirstOrDefault(value => value.StartsWith(marker, StringComparison.Ordinal));
        if (line is null) throw CommandFailure(result, "Monitor setup not confirmed.");
        return line[marker.Length..].Trim();
    }
}
