using System.ComponentModel;
using System.IO;
using PrintControl.StatusMonitor;
using System.Windows;

namespace PrintControl;

public partial class MainWindow
{
    private readonly PrinterHistory _printerHistory = PrinterHistory.ForCurrentUser();
    private readonly Dictionary<string, Task> _printerHistoryWrites = [];
    private readonly HashSet<string> _printerHistoryWriteErrors = [];
    private bool _drainingPrinterHistory;
    private event Action<string>? HistoryChanged;
    private readonly AutoResetEvent _retryPrintLog = new(false);

    private void ObserveLocalJobs(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var spooler = new Spooler();
                Publish(spooler.Initial(), spooler.Active);
                while (!token.IsCancellationRequested)
                {
                    var changes = spooler.Wait(token, _retryPrintLog);
                    if (changes.Length != 0) Publish(changes, spooler.Active);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
            {
                Publish([], []);
                if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30))) return;
            }
        }

        void Publish(MonitorEvent[] changes, string[] active) => Dispatcher.InvokeAsync(() =>
        {
            if (token.IsCancellationRequested || _drainingPrinterHistory) return;
            var inventory = _inventories.GetValueOrDefault(_local) ??
                new Inventory(Environment.MachineName, "", false, "", [], [], [], []);
            changes = HistoryQueue.Resolve(inventory, changes);
            _local.Printing = active.Select(name => HistoryQueue.Resolve(inventory, name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            ObserveCompletions(_local, changes);
            if (changes.Length > 0)
                QueuePrinterHistory(_local, inventory, DateTimeOffset.Now, includeLive: false, localEvents: changes);
            if (InventoryPageOpen && (_target == _local || AllPrinters.IsChecked == true)) ApplyFilter();
        }, System.Windows.Threading.DispatcherPriority.Normal, token);
    }

    private async Task<string> SendTestPageAsync(PrinterRow row, Func<Task<string>> send)
    {
        var profile = row.Profile;
        var name = row.Printer.Name;
        var requested = DateTimeOffset.UtcNow;
        var inventory = new Inventory(row.Machine, "", false, "", [], [], [], []);
        void Record(string state)
        {
            // Both stages update the same command, independently of Windows job notifications.
            QueuePrinterHistory(profile, inventory, DateTimeOffset.Now, includeLive: false,
                localEvents: [new MonitorEvent(name, requested, state)]);
            var until = Environment.TickCount64 + RecentPrints.DurationMs;
            profile.TestNotice = (name, state, until);
            ApplyFilter();
            _ = ExpireCompletionsAsync(profile, until);
        }

        Record(TestPage.Requested);
        string result;
        try { result = await send(); }
        catch
        {
            Record(TestPage.Unconfirmed);
            throw;
        }
        Record(TestPage.Sent);
        return result;
    }

    private void ObserveCompletions(Profile profile, MonitorEvent[]? events)
    {
        var now = Environment.TickCount64;
        var printers = _inventories.GetValueOrDefault(profile)?.Printers ?? [];
        if (profile.RecentPrints.Observe(events, profile.Printing, printers, profile != _local, now))
            _ = ExpireCompletionsAsync(profile, now + RecentPrints.DurationMs);
    }

    private async Task ExpireCompletionsAsync(Profile profile, long until)
    {
        try
        {
            long remaining;
            while ((remaining = until - Environment.TickCount64) > 0)
                await Task.Delay((int)remaining, _windowLifetime.Token);
        }
        catch (OperationCanceledException) { return; }
        // Re-render only. Expiration must never initiate an inventory read.
        if (!_windowLifetime.IsCancellationRequested && (_target == profile || AllPrinters.IsChecked == true))
            ApplyFilter();
    }

    private string HistoryStation(Profile profile, string machine)
    {
        if (profile.Portal is { } portal) return $"mesh:{portal.Link}";
        var computer = machine.ToUpperInvariant();
        if (profile == _local) return $"local:{computer}";
        if (profile.Target is TerminalTarget) return $"terminal:{computer}";
        return $"remote:{profile.Label.ToUpperInvariant()}:{computer}";
    }

    private void QueuePrinterHistory(Profile profile, Inventory inventory, DateTimeOffset observedAt, bool includeLive,
        MeshCentralTarget? source = null, MonitorEvent[]? localEvents = null)
    {
        var mesh = source ?? profile.Target as MeshCentralTarget;
        var snapshot = mesh is null || localEvents is not null ? null : inventory.Monitor;
        var changes = localEvents ?? snapshot?.Entries;
        if (_drainingPrinterHistory || profile == _demo || inventory.Printers.Length == 0 && changes is null) return;
        var station = HistoryStation(profile, inventory.Machine);
        var previous = _printerHistoryWrites.GetValueOrDefault(station) ?? Task.CompletedTask;
        _printerHistoryWrites[station] = SaveAsync(previous);

        async Task SaveAsync(Task pending)
        {
            await pending;
            try
            {
                var printers = includeLive ? inventory.Printers.Where(printer =>
                    !(profile.Printing.Contains(printer.Name) && printer.DisplayStatus is "Gata" or "Se imprimă") &&
                    !(printer.DisplayStatus == "Se imprimă" && changes?.Any(item => item.JobId.HasValue &&
                        string.Equals(item.Name, printer.Name, StringComparison.OrdinalIgnoreCase) &&
                        item.FinishedAt > observedAt.AddSeconds(-10)) == true)).ToArray() : [];
                await Task.Run(() => _printerHistory.Record(station, printers, observedAt, changes));
                if (snapshot is { Entries: not null }) mesh!.AcknowledgeHistory(snapshot.Revision);
                _printerHistoryWriteErrors.Remove(station);
            }
            catch (Exception error) when (PrinterHistory.IsStorageError(error))
            {
                _printerHistoryWriteErrors.Add(station);
            }
            HistoryChanged?.Invoke(station);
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
                    if (state is "Running" or "RunningNoLog" or "Waiting" or "Off" && row.Profile.Target == mesh &&
                        _inventories.TryGetValue(row.Profile, out var latest))
                        _inventories[row.Profile] = latest with { Monitor = new(state, 0, null) };
                    return state;
                });
            }
            else history.ConfigureMonitor(portal.KitFolder.TrimEnd('\\').Equals(PortalProfile.DefaultKitFolder,
                StringComparison.OrdinalIgnoreCase) ? "Reconnect" : "Unsupported", null);
        }
        else if (row.Profile == _local)
        {
            try
            {
                using var log = new System.Diagnostics.Eventing.Reader.EventLogConfiguration(PrintLog.Channel);
                if (!log.IsEnabled)
                {
                    log.IsEnabled = true;
                    log.SaveChanges();
                }
                _retryPrintLog.Set();
            }
            catch (Exception error) when (error is System.Diagnostics.Eventing.Reader.EventLogException or
                UnauthorizedAccessException or System.Security.SecurityException or Win32Exception or InvalidOperationException)
            {
                history.LocalLogWarning.Visibility = Visibility.Visible;
            }
        }
        void Refresh(string updated)
        {
            if (updated == station) history.RefreshEntries();
        }
        HistoryChanged += Refresh;
        try { history.ShowDialog(); }
        finally { HistoryChanged -= Refresh; }

        async Task<(PrinterHistoryEntry[] Entries, bool WriteFailed)> ReadAsync()
        {
            if (_printerHistoryWrites.TryGetValue(station, out var pending)) await pending;
            var entries = await Task.Run(() => _printerHistory.Read(station, row.Printer.Name));
            var printing = row.Profile.Printing.Contains(row.Printer.Name);
            return (entries.Select(entry => entry.JobId.HasValue && entry.Status == "Se imprimă" && !printing
                ? entry with { Status = "Final neconfirmat" } : entry).ToArray(), _printerHistoryWriteErrors.Contains(station));
        }
    }
}
