using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace PrintControl;

public partial class MainWindow
{
    private static readonly TimeSpan MeshDirectoryInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MeshPickerFreshness = TimeSpan.FromSeconds(15);
    private readonly DispatcherTimer _meshDirectoryTimer = new() { Interval = MeshPickerFreshness };
    private readonly HashSet<string> _meshDirectoryScopes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _meshDirectoryAuthRequired = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _meshDirectoryAttempts = new(StringComparer.Ordinal);
    private Func<Uri, string, string, string, CancellationToken, Task<MeshCentralTarget.PortalInventory>> _discoverMeshDirectory =
        MeshCentralTarget.DiscoverAsync;
    private bool _readingMeshDirectory;
    private int _meshDirectoryPauseDepth;
    private int _meshDirectoryRevision;

    private void MeshTargetsOpened(object sender, EventArgs e) =>
        _ = RefreshSavedMeshDirectoryAsync(MeshPickerFreshness);

    private void RegisterMeshDirectory(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return;
        try { _meshDirectoryScopes.Add(MeshDevice.PortalEndpoint(address).GetLeftPart(UriPartial.Path)); }
        catch (ArgumentException) { }
    }

    private async Task RefreshSavedMeshDirectoryAsync(TimeSpan freshness)
    {
        var lifetime = _windowLifetime.Token;
        if (_busy || _meshDirectoryPauseDepth > 0 || _readingMeshDirectory || lifetime.IsCancellationRequested) return;
        var started = DateTimeOffset.UtcNow;
        var scopes = _meshDirectoryScopes.Where(scope => !_meshDirectoryAuthRequired.Contains(scope) &&
            started - _meshDirectoryAttempts.GetValueOrDefault(scope) >= freshness).ToArray();
        if (scopes.Length == 0) return;

        var revision = _meshDirectoryRevision;
        _readingMeshDirectory = true;
        using var connections = new SemaphoreSlim(3);
        bool CanApply() => !lifetime.IsCancellationRequested && !_busy && _meshDirectoryPauseDepth == 0 && revision == _meshDirectoryRevision;
        try
        {
            var results = await Task.WhenAll(scopes.Select(ReadPortalAsync));
            if (!CanApply()) return;
            var updated = results.Count(result => result == true);
            var failed = results.Count(result => result == false);
            if (updated + failed > 0)
            {
                MeshDirectoryButton.ToolTip = failed > 0
                    ? UiText.Format($"{updated} portaluri actualizate · {failed} portaluri fără o listă completă. Datele anterioare au fost păstrate la erori.")
                    : UiText.Format($"Lista Mesh a fost verificată la {DateTime.Now:HH:mm:ss}.");
                if (_meshDirectoryAuthRequired.Count > 0)
                    MeshDirectoryButton.ToolTip += " Un portal cere reconectare.";
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally { _readingMeshDirectory = false; }

        async Task<bool?> ReadPortalAsync(string scope)
        {
            await connections.WaitAsync(lifetime);
            try
            {
                if (!CanApply()) return null;
                _meshDirectoryAttempts[scope] = DateTimeOffset.UtcNow;
                if (_credentialStore.Read(scope) is not { } login) return null;
                using var directory = await _discoverMeshDirectory(login.ForEndpoint(new Uri(scope)), login.User, login.Password, "", lifetime);
                if (!CanApply()) return null;
                if (!directory.IsComplete) return false;
                UpdatePortalDirectory(scope, directory.Stations, preferPortal: false);
                return true;
            }
            catch (Exception ex) when (!lifetime.IsCancellationRequested &&
                ex is IOException or UnauthorizedAccessException or Win32Exception or JsonException or InvalidOperationException or ArgumentException)
            {
                if (!CanApply()) return null;
                if (DirectoryAuthenticationRequired(ex.Message)) _meshDirectoryAuthRequired.Add(scope);
                return false;
            }
            finally { connections.Release(); }
        }
    }

    private static bool DirectoryAuthenticationRequired(string message) =>
        new[] { "CREDENTIALS", "2FA", "LINK", "NOTOOLS", "EMAIL", "LOCKED", "BANNED", "REFUSED", "ORIGIN" }
            .Any(code => message.Contains($"[PC-AUTH-{code}]", StringComparison.Ordinal));

    private void MeshDirectoryCredentialsChanged(string scope)
    {
        _meshDirectoryScopes.Add(scope);
        _meshDirectoryAttempts.Remove(scope);
        _meshDirectoryAuthRequired.Remove(scope);
        _meshDirectoryRevision++;
    }

    private T WithMeshDirectoryPaused<T>(Func<T> action)
    {
        _meshDirectoryPauseDepth++;
        _meshDirectoryRevision++;
        try { return action(); }
        finally { _meshDirectoryPauseDepth--; }
    }

    private bool ShowPortalSetup(Window setup) => WithMeshDirectoryPaused(() => setup.ShowDialog() == true);

    private async void MeshDirectoryClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var setup = CreatePortalDialog(null, directoryOnly: true);
        if (ShowPortalSetup(setup)) await ApplyDirectoryResultAsync(setup);
    }

    private MeshPortalDialog CreatePortalDialog(PortalProfile? saved, bool directoryOnly = false)
    {
        var setup = saved is null ? new MeshPortalDialog() : new MeshPortalDialog(saved);
        setup.Owner = this;
        var address = _target.Portal?.Link ?? _lastDirectoryPortal ?? _profiles.Where(profile => profile.Portal is not null)
            .Select(profile => profile.Portal!).OrderByDescending(portal => portal.ReadAt).FirstOrDefault()?.Link;
        setup.ConfigureLookup(address, endpoint => _credentialStore.Read(endpoint.GetLeftPart(UriPartial.Path)), _discoverMeshDirectory);
        setup.ConfigureSavedUser(_credentialStore.ReadUser, scope =>
        {
            _credentialStore.Delete(scope);
            _changedCredentialScopes.Add(scope);
            MeshDirectoryCredentialsChanged(scope);
        });
        var kitStates = _profiles.Where(profile => profile.Portal is not null)
            .ToDictionary(profile => profile.Portal!.Link, profile => profile.Portal!.VerifiedKit, StringComparer.Ordinal);
        setup.ConfigureDirectory(device => kitStates.GetValueOrDefault(PortalProfile.LinkFor(device)), directoryOnly);
        setup.KitInstalled += (device, credential, remember) =>
        {
            kitStates[PortalProfile.LinkFor(device)] = true;
            SetPortalKitState(device, available: true);
            try
            {
                var scope = PortalCredentialStore.Scope(device);
                _credentialStore.SaveUser(scope, credential.User);
                if (remember)
                {
                    _credentialStore.Save(scope, credential);
                    _changedCredentialScopes.Add(scope);
                    MeshDirectoryCredentialsChanged(scope);
                }
            }
            catch (Exception ex) when (ex is Win32Exception or ArgumentException) { setup.ShowCredentialSaveError(); }
        };
        return setup;
    }

    private Task ApplyDirectoryResultAsync(MeshPortalDialog setup)
    {
        if (setup.DirectoryResult is not { } stations || setup.AcceptedPortal is not { } endpoint)
            return Task.CompletedTask;
        var scope = endpoint.GetLeftPart(UriPartial.Path);
        var credential = new PortalCredential(setup.User.Trim(), setup.Password, endpoint.Query);
        var remember = setup.RememberCredential && string.IsNullOrWhiteSpace(setup.Otp);
        setup.ClearSecrets();
        return RunAsync(UiText.Get("Se actualizează lista calculatoarelor din Mesh…"), () =>
        {
            var updated = ReconcilePortalDirectory(scope, stations);
            var status = UiText.Format($"{endpoint.Host} · {stations.Count} calculatoare · {updated.Added} noi · {updated.Removed} eliminate din listă");
            try
            {
                _credentialStore.SaveUser(scope, credential.User);
                if (remember)
                {
                    _credentialStore.Save(scope, credential);
                    _changedCredentialScopes.Add(scope);
                    MeshDirectoryCredentialsChanged(scope);
                }
                _meshDirectoryAuthRequired.Remove(scope);
                _meshDirectoryAttempts[scope] = DateTimeOffset.UtcNow;
                MeshDirectoryButton.ToolTip = UiText.Format($"Lista Mesh a fost verificată la {DateTime.Now:HH:mm:ss}.");
                SetStatus(status);
            }
            catch (Exception ex) when (ex is Win32Exception or ArgumentException)
            {
                SetStatus(status + ". Windows nu a putut salva datele de acces.", true);
            }
            return Task.CompletedTask;
        });
    }

    private PortalDirectoryChange ReconcilePortalDirectory(string scope, IReadOnlyList<MeshStation> stations) =>
        UpdatePortalDirectory(scope, stations, preferPortal: true);

    private PortalDirectoryChange UpdatePortalDirectory(string scope, IReadOnlyList<MeshStation> stations, bool preferPortal)
    {
        var update = _portalStore.Synchronize(scope, stations, preferPortal);
        _meshDirectoryScopes.Add(scope);
        if (preferPortal || _lastDirectoryPortal is null)
            _lastDirectoryPortal = PortalProfile.AddressFor(new Uri(scope));
        var existing = _profiles.Where(profile => profile.Portal is { } portal &&
            PortalCredentialStore.Scope(MeshDevice.FromLink(portal.Link)) == scope)
            .ToDictionary(profile => profile.Portal!.Link, StringComparer.Ordinal);
        var pickerChanged = false;
        foreach (var portal in update.Profiles)
        {
            if (existing.Remove(portal.Link, out var entry))
            {
                var previous = entry.Portal!;
                pickerChanged |= previous.MeshName != portal.MeshName || previous.Dns != portal.Dns;
                entry.Portal = previous with { MeshName = portal.MeshName, Dns = portal.Dns, AgentOnline = portal.AgentOnline };
                if (entry.Target is null && (preferPortal || previous.AgentOnline != portal.AgentOnline))
                    entry.PortalSyncIssue = null;
            }
            else
            {
                _profiles.Add(new Profile($"Portal · {portal.Machine}", "Portal", null) { Portal = portal });
                pickerChanged = true;
            }
        }

        var removed = existing.Values.ToHashSet();
        _profiles.RemoveAll(removed.Contains);
        foreach (var old in removed)
        {
            _inventories.Remove(old);
            (old.Target as IDisposable)?.Dispose();
        }
        if (removed.Contains(_target)) SetTarget(_local);
        else if (pickerChanged || removed.Count > 0)
        {
            UpdateTargetPicker();
            if (_target.Portal is { } active)
                ActiveName.Text = _inventory?.Machine ?? active.MeshName ?? active.Machine;
            ApplyFilter();
        }
        return update;
    }

    private async Task<Inventory?> OpenDirectoryStationAsync(Profile profile, CancellationToken cancellationToken, bool retryOffline)
    {
        if (profile.Portal is not { } portal || portal.AgentOnline == false && !retryOffline) return null;
        var device = MeshDevice.FromLink(portal.Link);
        ITarget? client = null;
        try
        {
            var login = _credentialStore.Read(PortalCredentialStore.Scope(device));
            if (login is null)
            {
                profile.PortalSyncIssue = UiText.Get("Folosește Reconectează pentru a autoriza citirea inventarului prin portal.");
                return null;
            }
            client = await _connectSavedPortal(login.ForDevice(device), portal.KitFolder, login.User, login.Password, cancellationToken);
            var inventory = (await client.SendAsync(new("inventory"), cancellationToken)).Read<Inventory>();
            if (profile.Target is null)
            {
                profile.Target = client;
                client = null;
            }
            profile.PortalSyncIssue = null;
            return inventory;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            profile.PortalSyncIssue = ex.Message;
            if (ex.Message.Contains(MeshCentralTarget.MissingKitCode, StringComparison.Ordinal))
                SetPortalKitState(device, available: false);
            return null;
        }
        finally { (client as IDisposable)?.Dispose(); }
    }

    private void SetPortalKitState(MeshDevice device, bool available)
    {
        var link = PortalProfile.LinkFor(device);
        var matching = _profiles.FirstOrDefault(profile => profile.Portal?.Link == link);
        if (matching?.Portal is not { } previous) return;
        var latest = previous with { AgentOnline = true, KitAvailable = available };
        matching.Portal = latest;
        if (available) matching.PortalSyncIssue = null;
        try { _portalStore.SaveExisting(latest); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            SetStatus(UiText.Get("Starea kitului a fost verificată în sesiunea curentă. Salvarea pe acest PC a eșuat."), true);
        }
    }
}
