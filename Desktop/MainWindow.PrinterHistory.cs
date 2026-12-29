using System.ComponentModel;
using System.Windows;

namespace PrintControl;

public partial class MainWindow
{
    private readonly PrinterHistory _printerHistory = PrinterHistory.ForCurrentUser();
    private readonly Dictionary<string, Task> _printerHistoryWrites = [];
    private readonly HashSet<string> _printerHistoryWriteErrors = [];
    private bool _drainingPrinterHistory;

    private string HistoryStation(Profile profile, string machine)
    {
        if (profile.Portal is { } portal) return $"mesh:{portal.Link}";
        var computer = machine.ToUpperInvariant();
        if (profile == _local) return $"local:{computer}";
        if (profile.Target is TerminalTarget) return $"terminal:{computer}";
        return $"remote:{profile.Label.ToUpperInvariant()}:{computer}";
    }

    private void QueuePrinterHistory(Profile profile, Inventory inventory, DateTimeOffset observedAt, bool includeLive,
        MeshCentralTarget? source = null)
    {
        var mesh = source ?? profile.Target as MeshCentralTarget;
        var snapshot = mesh is null ? null : inventory.Monitor;
        if (_drainingPrinterHistory || profile == _demo || inventory.Printers.Length == 0 && snapshot?.Entries is null) return;
        var station = HistoryStation(profile, inventory.Machine);
        var previous = _printerHistoryWrites.GetValueOrDefault(station) ?? Task.CompletedTask;
        _printerHistoryWrites[station] = SaveAsync(previous);

        async Task SaveAsync(Task pending)
        {
            await pending;
            try
            {
                await Task.Run(() => _printerHistory.Record(station, includeLive ? inventory.Printers : [], observedAt, snapshot?.Entries));
                if (snapshot is { Entries: not null }) mesh!.AcknowledgeHistory(snapshot.Revision);
                _printerHistoryWriteErrors.Remove(station);
            }
            catch (Exception error) when (PrinterHistory.IsStorageError(error))
            {
                _printerHistoryWriteErrors.Add(station);
            }
        }
    }

    private async void FlushPrinterHistoryOnClosing(object? sender, CancelEventArgs e)
    {
        var pending = _printerHistoryWrites.Values.Where(write => !write.IsCompleted).ToArray();
        if (pending.Length == 0) return;
        e.Cancel = true;
        if (_drainingPrinterHistory) return;
        _drainingPrinterHistory = true;
        await Task.WhenAll(pending);
        if (!_windowLifetime.IsCancellationRequested) Close();
    }

    private void PrinterHistoryClick(object sender, RoutedEventArgs e)
    {
        if (PrinterGrid.SelectedItem is not PrinterRow row || row.Profile == _demo) return;
        var station = HistoryStation(row.Profile, row.Machine);
        var history = new PrinterHistoryWindow(row.Printer.Name, row.Machine, ReadAsync) { Owner = this, Icon = Icon };
        if (row.Profile.Portal is { } portal)
        {
            var current = _inventories.GetValueOrDefault(row.Profile);
            if (row.Profile.Target is MeshCentralTarget { IsConnected: true } mesh &&
                current is { Monitor: { } monitor, Admin: true } && current.Machine == row.Machine && row.SavedAt is null)
            {
                history.ConfigureMonitor(monitor.State, async enabled =>
                {
                    var state = await mesh.ConfigureHistoryAsync(row.Machine, enabled, _windowLifetime.Token);
                    if (state is "Running" or "Waiting" or "Off" && row.Profile.Target == mesh &&
                        _inventories.TryGetValue(row.Profile, out var latest))
                        _inventories[row.Profile] = latest with { Monitor = new(state, 0, null) };
                    return state;
                });
            }
            else history.ConfigureMonitor(portal.KitFolder.TrimEnd('\\').Equals(PortalProfile.DefaultKitFolder,
                StringComparison.OrdinalIgnoreCase) ? "Reconnect" : "Unsupported", null);
        }
        history.ShowDialog();

        async Task<(PrinterHistoryEntry[] Entries, bool WriteFailed)> ReadAsync()
        {
            if (_printerHistoryWrites.TryGetValue(station, out var pending)) await pending;
            var entries = await Task.Run(() => _printerHistory.Read(station, row.Printer.Name));
            return (entries, _printerHistoryWriteErrors.Contains(station));
        }
    }
}
