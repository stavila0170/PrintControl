using System.IO;
using System.Windows;

namespace PrintControl;

public partial class MainWindow
{
    private static readonly string MonitorPreference = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrintControl", "auto-monitor-v4");
    private readonly Dictionary<string, Dictionary<string, MeshStation>> _monitorStations = [];
    private readonly Dictionary<(string Scope, string Node), (string Result, DateTimeOffset Retry)> _checks = [];
    private readonly HashSet<string> _updatingPortals = [];
    private readonly SemaphoreSlim _updateSlot = new(1);
    private int _monitorEpoch;

    private void RestoreMonitorPreference()
    {
        try
        {
            AutoMonitor.IsChecked = File.Exists(MonitorPreference) && File.ReadAllText(MonitorPreference) == "enabled";
            if (AutoMonitor.IsChecked == true) ShowMonitorProgress();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { MonitorProgress.Text = UiText.Get("Opțiunea nu a putut fi salvată."); }
    }

    private async void AutoMonitorClick(object sender, RoutedEventArgs e)
    {
        var enable = AutoMonitor.IsChecked == true;
        if (enable && MessageBox.Show(this, UiText.Get("Verifici toate stațiile online din portalurile Mesh salvate și actualizezi automat monitoarele active vechi? Opțiunea se păstrează la pornirile viitoare. Monitorul folosește jurnalul PrintService și poate înregistra titluri de documente sensibile. Jurnalul rămâne activ după oprirea monitorizării."),
            "PrintControl", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
        {
            AutoMonitor.IsChecked = false;
            return;
        }
        _monitorEpoch++;
        _checks.Clear();
        _monitorStations.Clear();
        MonitorProgress.ToolTip = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MonitorPreference)!);
            File.WriteAllText(MonitorPreference, enable ? "enabled" : "off");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AutoMonitor.IsChecked = false;
            MonitorProgress.Text = UiText.Get("Opțiunea nu a putut fi salvată.");
            return;
        }
        ShowMonitorProgress();
        if (enable) await RefreshSavedMeshDirectoryAsync(TimeSpan.Zero);
    }

    private void ShowMonitorProgress()
    {
        if (AutoMonitor.IsChecked != true) { MonitorProgress.Text = UiText.Get("Actualizare automată oprită."); return; }
        if (_monitorStations.Count == 0)
        {
            MonitorProgress.Text = UiText.Get("Se așteaptă lista Mesh completă. Sunt necesare date de acces salvate.");
            return;
        }
        int updated = 0, current = 0, skipped = 0, failed = 0, pending = 0, offline = 0;
        List<string> issues = [];
        foreach (var (scope, stations) in _monitorStations)
        foreach (var (node, station) in stations)
        {
            if (!station.Online) { offline++; continue; }
            switch (_checks.GetValueOrDefault((scope, node)).Result)
            {
                case null: pending++; break;
                case "Current": current++; break;
                case "Running": updated++; break;
                case "Skipped": skipped++; break;
                default: failed++; issues.Add(station.Name); break;
            }
        }
        MonitorProgress.Text = UiText.Format($"Actualizate {updated} · La zi {current} · Omise {skipped} · De verificat {failed} · În așteptare {pending} · Offline {offline}");
        MonitorProgress.ToolTip = issues.Count == 0 ? null : string.Join(Environment.NewLine, issues);
    }

    // Ownership of this directory connection passes to the background operation only on true.
    private bool BeginMonitorUpdates(string scope, MeshCentralTarget.PortalInventory directory)
    {
        if (AutoMonitor.IsChecked != true || !directory.IsComplete) return false;
        var stations = directory.Stations.DistinctBy(s => s.Device.NodeId).ToDictionary(s => s.Device.NodeId);
        _monitorStations[scope] = stations;
        ShowMonitorProgress();
        var pending = stations.Values.Where(s => s.Online &&
            _checks.GetValueOrDefault((scope, s.Device.NodeId)).Retry <= DateTimeOffset.UtcNow)
            .OrderBy(s => _checks.ContainsKey((scope, s.Device.NodeId))).ToArray();
        if (pending.Length == 0 || !_updatingPortals.Add(scope)) return false;
        _ = UpdateMonitorsAsync(scope, directory, pending, _monitorEpoch, _meshDirectoryRevision);
        return true;
    }

    private async Task UpdateMonitorsAsync(string scope, MeshCentralTarget.PortalInventory directory,
        MeshStation[] pending, int epoch, int revision)
    {
        var token = _windowLifetime.Token;
        try
        {
            foreach (var station in pending)
            {
                await _updateSlot.WaitAsync(token);
                try
                {
                    if (epoch != _monitorEpoch || revision != _meshDirectoryRevision || !directory.IsConnected ||
                        _meshDirectoryAuthRequired.Contains(scope)) break;
                    var node = station.Device.NodeId;
                    if (_monitorStations[scope].GetValueOrDefault(node)?.Online != true) continue;
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(40));
                    string result;
                    try { result = await directory.UpdateExistingMonitorAsync(station, deadline.Token); }
                    catch (Exception) { result = "Failed"; }
                    if (token.IsCancellationRequested || epoch != _monitorEpoch) break;
                    _checks[(scope, node)] = (result, result is "Failed" or "Waiting" ?
                        DateTimeOffset.UtcNow.AddMinutes(15) : DateTimeOffset.MaxValue);
                    ShowMonitorProgress();
                }
                finally { _updateSlot.Release(); }
                await Task.Delay(500, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { directory.Dispose(); _updatingPortals.Remove(scope); }
    }
}
