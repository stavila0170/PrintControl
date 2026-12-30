using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace PrintControl;

public partial class MainWindow : Window
{
    private const int PrivateDriveMode = 4;
    private static string PortalReadTimeoutMessage => UiText.Get("Stația nu a returnat inventarul în 15 secunde. Poți încerca din nou.");
    private readonly Profile _local = new(UiText.Get("Acest PC"), "Local", new WindowsTarget());
    private readonly Profile _demo = new(UiText.Get("Atelier · Demo"), UiText.Get("Date demonstrative"), new DemoTarget());
    private readonly PortalProfiles _portalStore;
    private readonly List<Profile> _profiles = [];
    private readonly ListCollectionView _profileView;
    private readonly PortalCredentialStore _credentialStore;
    private readonly Func<MeshDevice, string, string, string, CancellationToken, Task<ITarget>> _connectSavedPortal;
    private readonly CancellationTokenSource _windowLifetime = new();
    private readonly HashSet<string> _changedCredentialScopes = [];
    private readonly Dictionary<Profile, Inventory> _inventories = [];
    private string? _portalSyncStatus;
    private string? _lastDirectoryPortal;
    private Profile _target;
    private Inventory? _inventory;
    private DriverPackage.Archive? _driverArchive;
    private DriverPackageModels? _driverModels;
    private (string Driver, string[] PortTypes, string PreviousPort)? _originalDriverSetup;
    private GoogleDrivePicker.DesktopClient? _driveClient;
    private CancellationTokenSource? _drivePickCancellation;
    private PrintRequest? _approvedPlan;
    private Button[] _navigation = [];
    private FrameworkElement[] _views = [];
    private bool _initialized;
    private bool _changing;
    private bool _busy;
    private bool _nativeSettingsRefreshPending;
    private readonly DispatcherTimer _inventoryTimer = new();
    private bool _pollingInventory;
    private bool _inventoryRefreshPending;
    private int _inventoryViewRevision;
    private readonly DispatcherTimer _usbScanTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _readingUsb;
    private bool _settingUsbChoices;
    private string? _autoUsbModel;
    private string? _autoUsbPort;
    private readonly bool _administrator = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public MainWindow(bool demo) : this(demo, PortalProfiles.ForCurrentUser()) { }

    internal MainWindow(bool demo, PortalProfiles portalStore) : this(demo, portalStore, new(),
        async (device, folder, user, password, cancellation) =>
            await MeshCentralTarget.ConnectAsync(device, folder, user, password, "", cancellation)) { }

    internal MainWindow(bool demo, PortalProfiles portalStore, PortalCredentialStore credentialStore,
        Func<MeshDevice, string, string, string, CancellationToken, Task<ITarget>> connectSavedPortal)
    {
        _portalStore = portalStore;
        Closing += FlushPrinterHistoryOnClosing;
        _credentialStore = credentialStore;
        _connectSavedPortal = connectSavedPortal;
        _target = demo ? _demo : _local;
        InitializeComponent();
        _inventoryTimer.Tick += async (_, _) => await PollInventoryAsync();
        _meshDirectoryTimer.Tick += async (_, _) => await RefreshSavedMeshDirectoryAsync(MeshDirectoryInterval);
        IsVisibleChanged += (_, _) => UpdateInventoryTimer();
        StateChanged += (_, _) => UpdateInventoryTimer();
        Deactivated += (_, _) => TargetSuggestionsPopup.IsOpen = false;
        _usbScanTimer.Tick += async (_, _) =>
        {
            _usbScanTimer.Stop();
            if (!UsbDiscoveryActive || _target != _local || SourceMode.SelectedIndex != 0) return;
            if (_busy || _readingUsb) { _usbScanTimer.Start(); return; }
            await RefreshUsbPrintersAsync(report: false);
        };
        SourceInitialized += (_, _) => ((HwndSource?)PresentationSource.FromVisual(this))?.AddHook(UsbDeviceChange);
        AppVersion.Text = UiText.Format($"Versiunea {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}");
        InitializeLanguagePicker();
        _profileView = new ListCollectionView(_profiles) { Filter = TargetMatchesSearch };
        TargetPicker.ItemsSource = _profileView;
        Closed += (_, _) =>
        {
            _inventoryTimer.Stop();
            _meshDirectoryTimer.Stop();
            _usbScanTimer.Stop();
            _windowLifetime.Cancel();
            _drivePickCancellation?.Cancel();
            _driverArchive?.Dispose();
            foreach (var profile in _profiles)
                if (profile.Target is IDisposable disposable) disposable.Dispose();
        };
        _navigation = [NavInventory, NavInstall, NavDiagnostic, NavCleanup, NavConnections];
        _views = [InventoryPage, InstallPage, DiagnosticPage, CleanupPage, ConnectionsPage];
        _profiles.Add(_local);
        _profiles.Add(_demo);
        string? loadWarning = null;
        if (!demo)
        {
            try
            {
                var snapshot = _portalStore.LoadSnapshot();
                _lastDirectoryPortal = snapshot.LastDirectoryPortal;
                RegisterMeshDirectory(_lastDirectoryPortal);
                foreach (var address in snapshot.DirectoryPortals) RegisterMeshDirectory(address);
                foreach (var portal in snapshot.Profiles)
                {
                    RegisterMeshDirectory(portal.Link);
                    _profiles.Add(new Profile($"Portal · {portal.Machine}", "Portal", null) { Portal = portal });
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                loadWarning = UiText.Get("Inventarul salvat al stațiilor din portal nu a putut fi citit.");
            }
        }
        _initialized = true;
        UpdateTargetPicker();
        Elevate.IsEnabled = !_administrator;
        ShowPage(0);
        UpdateInstallMode();
        UpdateConnectionMode();
        ActiveMode.Text = _target.Mode;
        ActiveName.Text = _target.Label;
        if (demo) AcceptInventory(DemoTarget.Sample);
        else
        {
            ApplyFilter();
            Loaded += async (_, _) =>
            {
                _ = Task.Run(() => ObserveLocalJobs(_windowLifetime.Token));
                await RunAsync(UiText.Get("Se citește inventarul local…"), RefreshAsync);
                if (loadWarning is not null) SetStatus(loadWarning, true);
                if (_windowLifetime.IsCancellationRequested) return;
                RestoreMonitorPreference();
                _meshDirectoryTimer.Start();
                await RefreshSavedMeshDirectoryAsync(TimeSpan.Zero);
                if (!_windowLifetime.IsCancellationRequested) await SyncSavedPortalsAsync(_windowLifetime.Token);
            };
        }
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        var page = int.Parse(((Button)sender).Uid);
        ShowPage(page);
        if (page == 0) RequestInventoryRefresh();
    }

    private void ShowPage(int page)
    {
        var wasInventoryPage = InventoryPage.Visibility == Visibility.Visible;
        string[] titles = [UiText.Get("Imprimante"), UiText.Get("Instalare imprimantă"), UiText.Get("Diagnostic"), UiText.Get("Curățare"), UiText.Get("Conexiuni")];
        string[] subtitles = [
            UiText.Get("Starea cozilor de imprimare de pe calculatorul selectat"),
            UiText.Get("Configurează driverul și portul pe calculatorul selectat"),
            UiText.Get("Verifică serviciul, conectivitatea și evenimentele de imprimare"),
            UiText.Get("Verifică elementele vizate înainte de eliminare"),
            UiText.Get("Administrează acest PC sau adaugă o destinație la distanță")
        ];
        PageTitle.Text = titles[page];
        PageSubtitle.Text = page == 0 && AllPrinters.IsChecked == true
            ? UiText.Get("Imprimante de pe acest PC și din inventarele stațiilor adăugate")
            : subtitles[page];
        for (var index = 0; index < _views.Length; index++)
        {
            _views[index].Visibility = index == page ? Visibility.Visible : Visibility.Collapsed;
            _navigation[index].Tag = index == page ? "Active" : "";
        }
        if (page == 1) ScheduleUsbScan();
        if (wasInventoryPage != (page == 0)) _inventoryViewRevision++;
        UpdateInventoryTimer();
        if (page != 0) _inventoryRefreshPending = false;
    }

    private bool InventoryPageOpen => _initialized && IsVisible && WindowState != WindowState.Minimized &&
        InventoryPage.Visibility == Visibility.Visible && !_windowLifetime.IsCancellationRequested;

    private void UpdateInventoryTimer()
    {
        var seconds = AllPrinters.IsChecked == true ? 10 : _target.Target switch
        {
            WindowsTarget { IsLocal: true } => 3,
            null or DemoTarget or TerminalTarget => 10,
            _ => 2
        };
        var interval = TimeSpan.FromSeconds(seconds);
        if (_inventoryTimer.Interval != interval) _inventoryTimer.Interval = interval;
        if (InventoryPageOpen) _inventoryTimer.Start();
        else _inventoryTimer.Stop();
    }

    private void RequestInventoryRefresh()
    {
        _inventoryRefreshPending = true;
        _ = PollInventoryAsync();
    }

    private async Task PollInventoryAsync()
    {
        if (!InventoryPageOpen || _busy || _pollingInventory) return;
        _pollingInventory = true;
        try
        {
            do
            {
                _inventoryRefreshPending = false;
                await PollVisibleInventoriesAsync();
            } while (_inventoryRefreshPending && InventoryPageOpen && !_busy);
        }
        finally { _pollingInventory = false; }
    }

    private async Task PollVisibleInventoriesAsync()
    {
        var revision = _inventoryViewRevision;
        var profiles = AllPrinters.IsChecked == true
            ? _profiles.OrderByDescending(profile => profile == _target).ToArray()
            : [_target];
        foreach (var batch in profiles.Chunk(3))
        {
            if (!CurrentView()) break;
            await Task.WhenAll(batch.Select(ReadAsync));
        }

        bool CurrentView() => InventoryPageOpen && !_busy && revision == _inventoryViewRevision;

        async Task ReadAsync(Profile profile)
        {
            if (!CurrentView() || profile == _demo || profile.Target is not { } target || target is TerminalTarget ||
                DateTimeOffset.Now < profile.InventoryRefreshFailure?.RetryAt) return;
            try
            {
                // An in-flight portal read must finish to keep the shared command channel open.
                var inventory = (await target.SendAsync(new("inventory"), _windowLifetime.Token)).Read<Inventory>();
                if (!CurrentView() || profile.Target != target) return;
                var persisted = RecordInventory(profile, inventory, automatic: true);
                if (profile == _target)
                {
                    ApplyInventory(inventory);
                    if (!persisted) SetStatus(UiText.Get("Inventarul este disponibil în această sesiune. Salvarea listei pe acest PC a eșuat."), true);
                }
                else ApplyFilter();
            }
            catch (Exception ex)
            {
                if (!CurrentView() || profile.Target != target) return;
                profile.InventoryRefreshFailure = (DateTimeOffset.Now.AddSeconds(30), ex.Message);
                ApplyFilter();
                if (profile == _target) SetStatus(UiText.Format($"Actualizarea automată a eșuat. {ex.Message}"), true);
            }
        }
    }

    private static bool SupportsUsbDiscovery(ITarget? target) => target is WindowsTarget or MeshCentralTarget { IsConnected: true };

    private bool UsbDiscoveryActive => _initialized && SupportsUsbDiscovery(_target.Target) &&
        InstallPage.Visibility == Visibility.Visible && PortMode.SelectedIndex == 0;

    private IntPtr UsbDeviceChange(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int deviceChange = 0x0219;
        if (message == deviceChange) ScheduleUsbScan();
        return IntPtr.Zero;
    }

    private void ScheduleUsbScan()
    {
        if (!UsbDiscoveryActive || _target != _local || SourceMode.SelectedIndex != 0) return;
        _usbScanTimer.Stop();
        _usbScanTimer.Start();
    }

    private async void DetectUsbClick(object sender, RoutedEventArgs e) => await RefreshUsbPrintersAsync(report: true);

    private async Task RefreshUsbPrintersAsync(bool report)
    {
        if (!UsbDiscoveryActive || _readingUsb || _busy) return;
        var profile = _target;
        var target = profile.Target;
        _readingUsb = true;
        DetectUsb.IsEnabled = false;
        if (report) SetStatus(UiText.Format($"Se detectează imprimantele USB pe {profile.Label}…"));
        try
        {
            var reply = await (target switch
            {
                WindowsTarget windows => windows.DiscoverUsbPrintersAsync(_windowLifetime.Token),
                MeshCentralTarget mesh => mesh.DiscoverUsbPrintersAsync(_windowLifetime.Token),
                _ => Task.FromResult(Reply.Fail(UiText.Get("Conectează calculatorul pentru detectarea USB.")))
            });
            if (_target != profile || profile.Target != target || _windowLifetime.IsCancellationRequested) return;
            var devices = reply.Read<UsbDiscovery>().Devices;
            if (!UsbDiscoveryActive) return;
            if (_busy) { ScheduleUsbScan(); return; }
            var ports = ExistingPort.Items.OfType<string>().Concat(devices.Select(device => device.Port).OfType<string>()
                    .Where(port => !string.IsNullOrWhiteSpace(port)))
                .Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
            ReplaceChoices(ExistingPort, ports);
            var previous = (UsbPrinterPicker.SelectedItem as UsbPrinter)?.InstanceId;
            _settingUsbChoices = true;
            try
            {
                UsbPrinterPicker.ItemsSource = devices;
                UsbPrinterPicker.SelectedItem = devices.Length == 1 ? devices[0] :
                    devices.FirstOrDefault(device => device.InstanceId == previous);
                UsbPrinterPicker.Visibility = devices.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            }
            finally { _settingUsbChoices = false; }
            FillUsbFields();
            if (report)
            {
                if (devices.Length == 0) SetStatus(UiText.Format($"Windows nu detectează nicio imprimantă USB pe {profile.Label}."));
                else if (devices.Length > 1) SetStatus(UiText.Get("Selectează imprimanta USB din listă."));
                else if (string.IsNullOrWhiteSpace(devices[0].Port)) SetStatus(UiText.Format($"Windows detectează {devices[0].Label}. Portul USB nu a fost raportat încă."));
                else SetStatus(UiText.Format($"Windows detectează {devices[0].Label}."));
            }
        }
        catch (OperationCanceledException) when (_windowLifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (report && _target == profile && !_windowLifetime.IsCancellationRequested) SetStatus(ex.Message, error: true); }
        finally
        {
            _readingUsb = false;
            DetectUsb.IsEnabled = true;
        }
    }

    private void UsbPrinterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingUsbChoices && UsbDiscoveryActive) FillUsbFields();
    }

    private void FillUsbFields()
    {
        var selected = UsbPrinterPicker.SelectedItem as UsbPrinter;
        if (SourceMode.SelectedIndex == 0 && (string.IsNullOrWhiteSpace(NewDriver.Text) || NewDriver.Text == _autoUsbModel))
        {
            _autoUsbModel = selected?.Model;
            NewDriver.Text = _autoUsbModel ?? "";
        }
        if (string.IsNullOrWhiteSpace(ExistingPort.Text) || ExistingPort.Text == _autoUsbPort)
        {
            _autoUsbPort = selected?.Port;
            ExistingPort.Text = _autoUsbPort ?? "";
        }
    }

    private async Task RunAsync(string status, Func<Task> action)
    {
        if (_busy) return;
        _inventoryViewRevision++;
        _busy = true;
        TargetSuggestionsPopup.IsOpen = false;
        Pages.IsEnabled = false;
        TargetPicker.IsEnabled = false;
        TargetSearch.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        ReconnectButton.IsEnabled = false;
        MeshDirectoryButton.IsEnabled = false;
        LanguagePicker.IsEnabled = false;
        LocalPrintersShortcut.IsEnabled = false;
        BusyIndicator.Visibility = Visibility.Visible;
        SetStatus(status);
        try { await action(); }
        catch (Exception ex) { SetStatus(ex.Message, error: true); }
        finally
        {
            _busy = false;
            Pages.IsEnabled = true;
            TargetPicker.IsEnabled = true;
            TargetSearch.IsEnabled = true;
            RefreshButton.IsEnabled = true;
            ReconnectButton.IsEnabled = true;
            MeshDirectoryButton.IsEnabled = true;
            LanguagePicker.IsEnabled = true;
            LocalPrintersShortcut.IsEnabled = true;
            BusyIndicator.Visibility = Visibility.Collapsed;
            if (_nativeSettingsRefreshPending)
            {
                _nativeSettingsRefreshPending = false;
                await RefreshAfterNativeSettingsAsync();
            }
            if (_inventoryRefreshPending) _ = PollInventoryAsync();
            if (_inventory is { } inventory) _ = ReadSharedSessionConnectionsAsync(_target, inventory);
        }
    }

    private void SetStatus(string message, bool error = false)
    {
        if (error) StatusText.SetResourceReference(TextBlock.ForegroundProperty, "StatusError");
        else StatusText.ClearValue(TextBlock.ForegroundProperty);
        StatusText.Text = UiText.Get(message);
        StatusText.ToolTip = StatusText.Text;
    }

    private async Task<T> RequestAsync<T>(PrintRequest request, CancellationToken cancellationToken = default)
    {
        var target = _target.Target ?? throw new InvalidOperationException(UiText.Get("Reconectează stația din portal."));
        return (await target.SendAsync(request, cancellationToken)).Read<T>();
    }

    private async Task RefreshAsync()
    {
        try { AcceptInventory(await RequestAsync<Inventory>(new("inventory"))); }
        catch
        {
            _inventories.Remove(_target);
            ApplyInventory(null);
            throw;
        }
    }

    private static bool HasPrinterInventory(Inventory? inventory) => inventory is not null &&
        !inventory.Warnings.Any(warning => warning.StartsWith("Inventar imprimante:", StringComparison.Ordinal));

    private void AcceptInventory(Inventory inventory, bool observed = true)
    {
        var persisted = RecordInventory(_target, inventory, observed: observed);
        ApplyInventory(inventory);
        if (!persisted) SetStatus(UiText.Get("Inventarul este disponibil în această sesiune. Salvarea listei pe acest PC a eșuat."), true);
    }

    private bool RecordInventory(Profile profile, Inventory inventory, bool automatic = false, bool observed = true)
    {
        if (inventory.Monitor is { Entries: { Length: > 0 } journal } snapshot)
            inventory = inventory with { Monitor = snapshot with { Entries = HistoryQueue.Resolve(inventory, journal) } };
        var previous = _inventories.GetValueOrDefault(profile);
        var sessionsChanged = inventory.ActiveUsers is { } users &&
            (previous?.ActiveUsers is not { } previousUsers ||
             !previousUsers.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(users));
        if (sessionsChanged || inventory.RegisteredConnections is { } registrations &&
            (previous?.RegisteredConnections is not { } previousRegistrations ||
             !previousRegistrations.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(registrations)))
            profile.NextSharedPrinterCheck = default;
        if (profile.SharedPrinterActivations.Count > 0)
        {
            var registered = inventory.RegisteredConnections?.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var attempt in profile.SharedPrinterActivations.Where(attempt =>
                         registered?.Contains(attempt.Key) == false ||
                         (sessionsChanged || inventory.ActiveUsers is { Length: 0 }) && attempt.Value.Confirmed).ToArray())
                profile.SharedPrinterActivations.Remove(attempt.Key);
        }
        _inventories[profile] = inventory;
        if (profile.Portal is not null)
        {
            if (inventory.Monitor is not { State: "Running" or "RunningV2" or "RunningV3" or "RunningNoLog" }) profile.Printing.Clear();
            else if (inventory.Monitor.Entries is { } events)
                profile.Printing = events.Where(item => item.JobId.HasValue && item.Status == "Se imprimă")
                    .Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (observed && inventory.Monitor is { State: "Running" or "RunningV2" or "RunningV3" or "RunningNoLog" } monitor)
                ObserveCompletions(profile, monitor.Entries);
        }
        else if (observed && profile == _local) ObserveCompletions(profile, null);
        profile.InventoryRefreshFailure = null;
        var readable = HasPrinterInventory(inventory);
        var readAt = DateTimeOffset.Now;
        if (readable)
        {
            profile.LastInventoryReadAt = readAt;
        }
        if (observed && (readable && inventory.Spooler == "Running" || inventory.Monitor?.Entries is not null))
            QueuePrinterHistory(profile, inventory, readAt, readable && inventory.Spooler == "Running");
        if (profile.Portal is not { } portal) return true;
        var latest = portal with { AgentOnline = true, KitAvailable = true };
        if (inventory.RegisteredConnections is { } connections &&
            (portal.RegisteredConnections is null || !portal.RegisteredConnections.SequenceEqual(connections)))
            latest = latest with { RegisteredConnections = connections };
        if (inventory.RegisteredConnections is { } current && portal.SharedPrinterConfirmations is { Count: > 0 } remembered)
        {
            var known = current.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (remembered.Keys.Any(connection => !known.Contains(connection)))
                latest = latest with
                {
                    SharedPrinterConfirmations = remembered.Where(entry => known.Contains(entry.Key))
                        .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase)
                };
        }
        if (readable && (!automatic || !portal.HasInventory || portal.Machine != inventory.Machine ||
                         !portal.Printers.SequenceEqual(inventory.Printers)))
            latest = latest with { Machine = inventory.Machine, ReadAt = readAt, Printers = inventory.Printers };
        if (automatic && latest == portal) return true;
        profile.Portal = latest;
        try
        {
            if (automatic) _portalStore.SaveExisting(latest);
            else _portalStore.Save(latest);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return false;
        }
    }

    private async Task SyncSavedPortalsAsync(CancellationToken cancellationToken)
    {
        var groups = _profiles.Where(profile => profile.Portal is { HasInventory: true, AgentOnline: not false, KitAvailable: not false } &&
                                                profile.Target is null)
            .Select(profile => (Profile: profile, Device: MeshDevice.FromLink(profile.Portal!.Link)))
            .GroupBy(entry => PortalCredentialStore.Scope(entry.Device)).ToArray();
        using var concurrency = new SemaphoreSlim(3);
        var attempted = 0;
        var updated = 0;
        var failed = 0;
        try
        {
            await Task.WhenAll(groups.Select(async group =>
            {
                await concurrency.WaitAsync(cancellationToken);
                try
                {
                    if (_changedCredentialScopes.Contains(group.Key) || _meshDirectoryAuthRequired.Contains(group.Key)) return;
                    PortalCredential? login;
                    try { login = _credentialStore.Read(group.Key); }
                    catch (Exception ex) when (ex is Win32Exception or JsonException)
                    {
                        foreach (var entry in group) entry.Profile.PortalSyncIssue = UiText.Get("Datele de acces salvate nu pot fi citite din Windows.");
                        attempted += group.Count();
                        failed += group.Count();
                        return;
                    }
                    if (login is null) return;
                    attempted += group.Count();
                    _portalSyncStatus = UiText.Get("Se actualizează inventarele din portal…");
                    if (AllPrinters.IsChecked == true) ApplyFilter();
                    string? portalIssue = null;
                    foreach (var (profile, device) in group)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (_changedCredentialScopes.Contains(group.Key)) break;
                        if (!PendingPortal(profile)) continue;
                        if (portalIssue is not null)
                        {
                            profile.PortalSyncIssue = portalIssue;
                            failed++;
                            continue;
                        }

                        ITarget? target = null;
                        try
                        {
                            target = await _connectSavedPortal(login.ForDevice(device), profile.Portal!.KitFolder,
                                login.User, login.Password, cancellationToken);
                            var inventory = (await target.SendAsync(new("inventory"), cancellationToken)).Read<Inventory>();
                            if (_changedCredentialScopes.Contains(group.Key) || !PendingPortal(profile)) continue;
                            if (!HasPrinterInventory(inventory))
                            {
                                if (target is MeshCentralTarget source && inventory.Monitor?.Entries is not null)
                                    QueuePrinterHistory(profile, inventory, DateTimeOffset.Now, includeLive: false, source);
                                throw new InvalidOperationException();
                            }
                            profile.Target = target;
                            target = null;
                            profile.PortalSyncIssue = RecordInventory(profile, inventory, automatic: true)
                                ? null : UiText.Get("Inventarul a fost citit. Copia locală nu a putut fi actualizată.");
                            updated++;
                            if (profile == _target)
                            {
                                UpdateTargetActions();
                                UpdateInventoryTimer();
                                UpdateInstallMode();
                                ApplyInventory(inventory);
                            }
                            else if (AllPrinters.IsChecked == true) ApplyFilter();
                        }
                        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                        {
                            if (!PendingPortal(profile) || _changedCredentialScopes.Contains(group.Key)) continue;
                            if (target is null && ex is not ArgumentException)
                                portalIssue = ex is InvalidOperationException && ex.Message.Contains("[PC-AUTH-2FA]", StringComparison.Ordinal)
                                    ? UiText.Get("Portalul cere un cod în doi pași. Reconectează-te manual.")
                                    : UiText.Get("Portalul nu a deschis sesiunea cu datele de acces salvate. Reconectează manual pentru diagnostic.");
                            profile.PortalSyncIssue = portalIssue ?? UiText.Get("Stația nu a returnat inventarul. Verifică stația și kitul în portal.");
                            failed++;
                        }
                        finally { (target as IDisposable)?.Dispose(); }
                    }
                }
                finally { concurrency.Release(); }
            }));
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested) { return; }
        if (cancellationToken.IsCancellationRequested) return;
        _portalSyncStatus = attempted == 0 ? null
            : failed == 0 ? UiText.Format($"Actualizate automat  {updated}") : UiText.Format($"Actualizate automat  {updated} · De verificat  {failed}");
        ApplyFilter();

        bool PendingPortal(Profile profile) => profile.Target is null && _profiles.Contains(profile);
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RunAsync(UiText.Get("Se actualizează inventarul…"), async () =>
    {
        _target.NextSharedPrinterCheck = default;
        if (_target.Portal is null) { await RefreshAsync(); return; }
        await ReadSelectedPortalAsync(_target, retryOffline: true);
    });
    private Task RefreshAfterChangeAsync() => _target.Target is TerminalTarget ? Task.CompletedTask : RefreshAsync();

    private void ApplyInventory(Inventory? inventory)
    {
        _inventory = inventory;
        var printers = inventory?.Printers ?? [];
        var unreadable = !HasPrinterInventory(inventory);
        TotalCount.Text = unreadable ? "—" : printers.Length.ToString();
        ReadyCount.Text = unreadable ? "—" : printers.Count(printer => printer.DisplayStatus == "Gata").ToString();
        SpoolerStatus.Text = inventory?.Spooler switch
        {
            "Running" => UiText.Get("Pornit"), "Stopped" => UiText.Get("Oprit"), "Paused" => UiText.Get("În pauză"),
            "StartPending" => UiText.Get("Pornește…"), "StopPending" => UiText.Get("Se oprește…"), null => "—", var state => state
        };
        StartSpoolerFromInventory.Visibility = _target.Target is not null && inventory?.Spooler == "Stopped"
            ? Visibility.Visible : Visibility.Collapsed;
        SpoolerServiceAction.Content = inventory?.Spooler == "Stopped" ? UiText.Get("Pornește Spooler") : UiText.Get("Repornește Spooler");
        var spoolerAction = inventory?.Spooler == "Stopped" ? UiText.Get("Pornește Print Spooler") : UiText.Get("Repornește Print Spooler");
        PrinterSpoolerAction.ToolTip = spoolerAction;
        System.Windows.Automation.AutomationProperties.SetName(PrinterSpoolerAction, spoolerAction);
        ActiveName.Text = inventory?.Machine ?? _target.Portal?.MeshName ?? _target.Portal?.Machine ?? _target.Label;
        ActiveMode.Text = _target.Target is null ? UiText.Get("Portal · Reconectare necesară") : inventory is null || _target == _demo
            ? _target.Mode : $"{_target.Mode} · {(inventory.Admin ? "Administrator" : UiText.Get("Cont standard"))}";
        ActiveName.ToolTip = inventory?.Account;
        PortGrid.ItemsSource = inventory?.Ports;
        DriverGrid.ItemsSource = inventory?.Drivers;
        ReplaceChoices(NewDriver, inventory?.Drivers.Select(driver => driver.Name).Distinct().Order().ToArray() ?? []);
        ReplaceChoices(ExistingPort, inventory?.Ports.Select(port => port.Name).Order().ToArray() ?? []);
        var diagnosisName = (DiagnosticPrinter.SelectedItem as Printer)?.Name;
        DiagnosticPrinter.ItemsSource = new[] { new Printer(UiText.Get("Întregul calculator"), "", "", "", null, false, false, false, null) }
            .Concat(printers).ToArray();
        DiagnosticPrinter.SelectedItem = DiagnosticPrinter.Items.Cast<Printer>().FirstOrDefault(printer => printer.Name == diagnosisName);
        if (DiagnosticPrinter.SelectedIndex < 0) DiagnosticPrinter.SelectedIndex = 0;
        var cleanupName = (CleanupPrinter.SelectedItem as Printer)?.Name;
        CleanupPrinter.ItemsSource = printers;
        CleanupPrinter.SelectedItem = printers.FirstOrDefault(printer => printer.Name == cleanupName);
        InvalidatePlan();
        ApplyFilter();
        if (inventory is null) return;
        var status = $"{inventory.Machine}  ·  {DateTime.Now:HH:mm:ss}  ·  {inventory.Account}";
        SetStatus(inventory.Warnings.Length == 0 ? status : $"{status}  ·  {UiText.Get(inventory.Warnings[0])}", inventory.Warnings.Length > 0);
        _ = ReadSharedSessionConnectionsAsync(_target, inventory);
    }

    private static void ReplaceChoices(ComboBox box, string[] choices)
    {
        var previous = box.Text;
        box.ItemsSource = choices;
        box.Text = previous;
    }

    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (_initialized) ApplyFilter();
    }

    private void InventoryScopeChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        _inventoryViewRevision++;
        if (InventoryPage.Visibility == Visibility.Visible) ShowPage(0);
        ApplyFilter();
        if (InventoryPageOpen && AllPrinters.IsChecked == true) RequestInventoryRefresh();
    }

    private IEnumerable<PrinterRow> RowsFor(Profile profile)
    {
        if (_inventories.TryGetValue(profile, out var live))
        {
            if (HasPrinterInventory(live))
            {
                var failed = profile.InventoryRefreshFailure is not null;
                var users = failed ? null : FormatPrinterUsers(live.ActiveUsers);
                return PrinterRows(profile, live.Printers, live.RegisteredConnections ?? profile.Portal?.RegisteredConnections,
                    live.Machine, failed ? profile.LastInventoryReadAt : null, users);
            }
            if (profile.Portal is null && live.RegisteredConnections is { Length: > 0 })
                return PrinterRows(profile, [], live.RegisteredConnections, live.Machine, null, FormatPrinterUsers(live.ActiveUsers));
        }
        if (profile.Portal is { } saved)
            return PrinterRows(profile, saved.Printers, saved.RegisteredConnections, saved.Machine, saved.ReadAt, null);
        return [];
    }

    private static IEnumerable<PrinterRow> PrinterRows(Profile profile, Printer[] printers, string[]? registrations,
        string machine, DateTimeOffset? savedAt, (string Names, int Count)? users)
    {
        foreach (var printer in printers)
        {
            var display = savedAt is null && profile.Printing.Contains(printer.Name)
                ? printer with { Status = printer.Status + ", Printing" } : printer;
            var completed = savedAt is null && profile.RecentPrints.Visible(printer.Name, Environment.TickCount64)
                && display.DisplayStatus == "Gata";
            var test = savedAt is null && !completed && display.DisplayStatus == "Gata" ? profile.TestState(printer.Name) : null;
            yield return new PrinterRow(profile, display, machine, savedAt, users, Completed: completed, TestState: test);
        }
        var known = printers.Select(printer => printer.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var connections = registrations ?? [];
        var displayed = savedAt is null
            ? connections.Concat(profile.SharedPrinterRemovalNotices.Keys) : connections;
        foreach (var connection in displayed.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsSharedPrinterAddress(connection) || known.Contains(connection)) continue;
            var activation = savedAt is null ? profile.SharedPrinterActivations.GetValueOrDefault(connection) : null;
            var removal = savedAt is null ? profile.SharedPrinterRemovalNotices.GetValueOrDefault(connection) : null;
            if (activation is { Confirmed: true, QueueName: { } queue } &&
                known.Contains(connection[..(connection.LastIndexOf('\\') + 1)] + queue)) continue;
            var registration = new Printer(connection, "", "", "Unknown", null, false, false, false, null);
            yield return new PrinterRow(profile, registration, machine, savedAt, users, RegistrationOnly: true,
                Activation: activation, RemovalNotice: removal,
                TestState: activation?.Confirmed == true && removal is null ? profile.TestState(connection) : null);
        }
    }

    private static (string Names, int Count)? FormatPrinterUsers(string[]? activeUsers)
    {
        if (activeUsers is null) return null;
        var names = activeUsers.Where(user => !string.IsNullOrWhiteSpace(user))
            .Select(user => user[(user.LastIndexOf('\\') + 1)..].Split('@', 2)[0])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return (string.Join(", ", names), names.Length);
    }

    private void ApplyFilter()
    {
        var selected = PrinterGrid.SelectedItem as PrinterRow;
        var query = SearchBox.Text.Trim();
        var all = AllPrinters.IsChecked == true;
        var rows = all
            ? _profiles.Where(profile => profile != _demo).SelectMany(RowsFor).ToArray()
            : RowsFor(_target).ToArray();
        var visible = rows.Where(row => (all && row.Users?.Names.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true) ||
            new[] { row.Printer.Name, row.Machine, row.Printer.Driver, row.Printer.Port }
                .Any(field => field.Contains(query, StringComparison.CurrentCultureIgnoreCase)))
            .OrderBy(row => row.Machine).ThenBy(row => row.Printer.Name).ToArray();
        PrinterMachineColumn.Visibility = PrinterUserColumn.Visibility = all ? Visibility.Visible : Visibility.Collapsed;
        SearchBox.ToolTip = all ? UiText.Get("Caută după imprimantă, calculator, utilizator, driver sau port")
            : UiText.Get("Caută după imprimantă, calculator, driver sau port");
        if (PrinterGrid.ItemsSource is not PrinterRow[] previous || !previous.SequenceEqual(visible))
        {
            PrinterGrid.ItemsSource = visible;
            PrinterGrid.SelectedItem = visible.FirstOrDefault(row => row.Profile == selected?.Profile && row.Printer.Name == selected.Printer.Name);
            if (PrinterGrid.SelectedItem is null && visible.Length > 0) PrinterGrid.SelectedIndex = 0;
        }
        UpdatePrinterDetails();
        if (all)
        {
            TotalCount.Text = rows.Length.ToString();
            ReadyCount.Text = rows.Count(row => row.SavedAt is null && row.Printer.DisplayStatus == "Gata").ToString();
        }
        else
        {
            TotalCount.Text = rows.Length > 0 || HasPrinterInventory(_inventory) ? rows.Length.ToString() : "—";
            ReadyCount.Text = HasPrinterInventory(_inventory) && _target.InventoryRefreshFailure is null
                ? rows.Count(row => row.Printer.DisplayStatus == "Gata").ToString() : "—";
        }
        InventoryHint.Text = visible.Length > 0
            ? visible.Any(row => row.SavedAt is not null)
                ? UiText.Format($"{visible.Length} afișate · Stările salvate provin din ultima citire reușită.")
                : UiText.Format($"{visible.Length} afișate · Starea este raportată de Windows.")
            : query.Length > 0 ? UiText.Get("Nicio imprimantă nu corespunde căutării.")
            : !all && _inventory?.Warnings.FirstOrDefault() is { } warning ? UiText.Get(warning)
            : !all && _target.Target is null ? UiText.Get("Reconectează stația pentru a citi inventarul.")
            : UiText.Get("Nu sunt cozi de imprimare de afișat.");
        if (all && _portalSyncStatus is not null) InventoryHint.Text = $"{_portalSyncStatus} · {InventoryHint.Text}";
        InventoryHint.ToolTip = InventoryHint.Text;
    }

    private void PrinterChanged(object sender, SelectionChangedEventArgs e) => UpdatePrinterDetails();

    private void UpdatePrinterDetails()
    {
        if (!_initialized) return;
        var row = PrinterGrid.SelectedItem as PrinterRow;
        var item = row?.Printer;
        var manage = row is not null && !row.RegistrationOnly && row.Profile == _target && row.SavedAt is null &&
            AllPrinters.IsChecked != true && _target.Target is not null;
        var manageSession = CanManageSharedPrinterSession(row);
        var removeShared = row is not null && RegisteredConnectionForRemoval(row) is not null;
        var canManage = manage || manageSession;
        PrinterActions.IsEnabled = canManage;
        PrinterActions.Visibility = canManage ? Visibility.Visible : Visibility.Collapsed;
        LocalPrinterActions.Visibility = manage && _target == _local ? Visibility.Visible : Visibility.Collapsed;
        PrinterCleanupAction.Visibility = manage || removeShared && manageSession ? Visibility.Visible : Visibility.Collapsed;
        PrinterCleanupAction.ToolTip = removeShared ? UiText.Get("Elimină conexiunea partajată de pe acest PC") : UiText.Get("Pregătește eliminarea");
        System.Windows.Automation.AutomationProperties.SetName(PrinterCleanupAction, PrinterCleanupAction.ToolTip.ToString());
        PausePrinterAction.ToolTip = manageSession ? UiText.Get("Pune coada partajată pe pauză pe gazdă") : UiText.Get("Pune coada pe pauză");
        ResumePrinterAction.ToolTip = manageSession ? UiText.Get("Reia imprimarea cozii partajate pe gazdă") : UiText.Get("Reia imprimarea");
        SharePrinterAction.Visibility = manage && SupportsSharedPrinting(_target.Target) ? Visibility.Visible : Visibility.Collapsed;
        var shareLabel = item?.Shared == true ? UiText.Get("Vezi adresa imprimantei partajate") : UiText.Get("Partajează imprimanta");
        SharePrinterAction.ToolTip = shareLabel;
        System.Windows.Automation.AutomationProperties.SetName(SharePrinterAction, shareLabel);
        RestoreIppDriver.Visibility = manage && _target == _local && item is not null &&
            item.Port.StartsWith("WSD-", StringComparison.OrdinalIgnoreCase) &&
            !item.Driver.Equals("Microsoft IPP Class Driver", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;
        OpenPrinterTarget.Visibility = row is { RegistrationOnly: false } && !manage ? Visibility.Visible : Visibility.Collapsed;
        var openPrinterLabel = row?.Profile.Portal is not null && row.SavedAt is not null
            ? UiText.Get("Reconectează și deschide") : UiText.Get("Deschide calculatorul");
        OpenPrinterTarget.ToolTip = openPrinterLabel;
        System.Windows.Automation.AutomationProperties.SetName(OpenPrinterTarget, openPrinterLabel);
        var registered = row is { RegistrationOnly: true };
        var hasHistory = row is not null && row.Profile != _demo;
        PrinterHistoryAction.Visibility = hasHistory && canManage ? Visibility.Visible : Visibility.Collapsed;
        ReadOnlyPrinterHistoryAction.Visibility = hasHistory && !canManage ? Visibility.Visible : Visibility.Collapsed;
        var confirmed = row?.Activation?.Confirmed == true;
        var canAccessRegistration = row is not null && CanAccessRegisteredPrinter(row);
        var canActivate = canAccessRegistration && !confirmed;
        RegisteredPrinterActions.Visibility = registered ? Visibility.Visible : Visibility.Collapsed;
        RemoveRegisteredPrinter.Visibility = removeShared && !manageSession ? Visibility.Visible : Visibility.Collapsed;
        ActivateRegisteredPrinter.Visibility = confirmed ? Visibility.Collapsed : Visibility.Visible;
        ActivateRegisteredPrinter.IsEnabled = canActivate;
        DiagnoseSharedConnection.IsEnabled = canAccessRegistration;
        DiagnoseSharedConnection.Visibility = manageSession ? Visibility.Collapsed : Visibility.Visible;
        RestartSpoolerBeforeActivation.Visibility = !confirmed && row?.Profile.Target is WindowsTarget ? Visibility.Visible : Visibility.Collapsed;
        RestartSpoolerBeforeActivation.IsEnabled = canActivate;
        ActivateRegisteredPrinter.ToolTip = canActivate ? UiText.Get("Aplică imprimanta în sesiunile Windows deja deschise")
            : UiText.Get("Reconectează calculatorul prin Mesh sau WinRM pentru a activa imprimanta în sesiunea utilizatorului.");
        PrinterActivationMessage.Text = row?.RemovalNotice ?? row?.Activation?.Message ?? "";
        PrinterActivationMessage.Visibility = PrinterActivationMessage.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (registered && !canAccessRegistration && row!.Profile.Portal is not null)
            OpenPrinterTarget.Visibility = Visibility.Visible;
        SelectedName.Text = item?.Name ?? UiText.Get("Alege o imprimantă");
        RenderPrinterInfo(row);
        var shareAddress = row is null ? null : SharedPrinterAddressFor(row);
        PrinterShareAddress.Text = shareAddress ?? "";
        PrinterShareAddress.ToolTip = shareAddress;
        PrinterShareAddress.Visibility = shareAddress is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RenderPrinterInfo(PrinterRow? row)
    {
        var details = SelectedInfo.Inlines;
        details.Clear();
        if (row is null) return;

        var printer = row.Printer;
        var labelColor = (Brush)FindResource("Ink");
        var valueColor = (Brush)FindResource("PrinterDetailValue");
        var stateColor = new SolidColorBrush((Color)ColorConverter.ConvertFromString(row.StateColor));
        AddLine("Calculator", row.Machine);
        AddLine(row.Users is { Count: > 1 } ? "Utilizatori conectați" : "Utilizator conectat", row.UserLabel);
        if (row.SavedAt is { } readAt) AddLine("Ultima citire", readAt.LocalDateTime.ToString("g"));
        AddLine(null, row.Profile.InventoryRefreshFailure?.Reason ?? row.Profile.PortalSyncIssue);
        AddLine("Stare", row.SavedAt is null || row.RegistrationOnly ? row.DisplayStatus : UiText.Get(printer.DisplayStatus), stateColor);
        AddLine("Driver", printer.Driver);
        AddLine("Port", printer.Port);
        if (printer.Default) AddLine(null, UiText.Get("Imprimantă implicită"));
        if (printer.Shared) AddLine(null, UiText.Get("Partajată"));
        AddLine("Locație", printer.Location);

        void AddLine(string? label, string? value, Brush? foreground = null)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            if (details.Count > 0) details.Add(new LineBreak());
            if (label is not null)
                details.Add(new Run(UiText.Get(label)) { FontWeight = FontWeights.SemiBold, Foreground = labelColor });
            var result = new Run(label is null ? value : "  " + value);
            if (foreground is not null || label is not null) result.Foreground = foreground ?? valueColor;
            details.Add(result);
        }
    }

    private Printer SelectedPrinter() => PrinterGrid.SelectedItem is PrinterRow row &&
        !row.RegistrationOnly && row.Profile == _target && row.SavedAt is null && AllPrinters.IsChecked != true
            ? row.Printer : throw new InvalidOperationException(UiText.Get("Deschide calculatorul și selectează imprimanta."));

    private bool CanManageSharedPrinterSession(PrinterRow? row) =>
        row is { RegistrationOnly: true, Activation.Confirmed: true, SavedAt: null } &&
        row.Profile == _target && AllPrinters.IsChecked != true && SupportsSharedPrinting(row.Profile.Target) &&
        SharedPrinting.ValidConnectionAddress(row.Printer.Name);

    private static PrintRequest SharedSessionRequest(PrinterRow row, string operation, PrintJob? job = null) =>
        new(operation, Name: row.Activation?.QueueName, Address: row.Printer.Name,
            JobId: job?.Id ?? 0, Document: job?.Document, JobUser: job?.User);

    private void SelectPrinter(string name) => PrinterGrid.SelectedItem =
        PrinterGrid.Items.OfType<PrinterRow>().FirstOrDefault(row => row.Profile == _target && row.Printer.Name == name);

    private async void QueueActionClick(object sender, RoutedEventArgs e)
    {
        var op = ((Button)sender).Uid;
        await RunAsync(UiText.Get("Se trimite comanda către imprimantă…"), async () =>
        {
            var row = PrinterGrid.SelectedItem as PrinterRow;
            var inSession = CanManageSharedPrinterSession(row);
            if (op == "test")
            {
                var printer = inSession ? row!.Printer : SelectedPrinter();
                var message = await SendTestPageAsync(row!, async () =>
                {
                    if (_target == _local && !inSession)
                    {
                        await RunPrintUiAsync("/k", printer.Name);
                        return UiText.Get("Comanda pentru pagina de test a fost transmisă către Windows. Verifică lucrările din coadă.");
                    }
                    var test = inSession ? SharedSessionRequest(row!, SharedPrinting.SessionTest) : new PrintRequest("test", printer.Name);
                    return string.Join(" ", (await RequestAsync<Output>(test)).Lines);
                });
                SetStatus(message);
                if (!inSession && _target != _local && _target.Target is not TerminalTarget) RequestInventoryRefresh();
                return;
            }
            var request = inSession ? SharedSessionRequest(row!, op switch
            {
                "pause" => SharedPrinting.SessionPause,
                "resume" => SharedPrinting.SessionResume,
                _ => throw new InvalidOperationException(UiText.Get("Comanda pentru coada partajată nu este disponibilă."))
            }) : new PrintRequest(op, SelectedPrinter().Name);
            var result = await RequestAsync<Output>(request);
            if (!inSession) await RefreshAfterChangeAsync();
            SetStatus(string.Join(" ", result.Lines));
        });
    }

    private async void JobsClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(UiText.Get("Se citesc lucrările…"), async () =>
        {
            var row = PrinterGrid.SelectedItem as PrinterRow;
            var inSession = CanManageSharedPrinterSession(row);
            var printer = inSession ? row!.Printer : SelectedPrinter();
            var listRequest = inSession ? SharedSessionRequest(row!, SharedPrinting.SessionJobs) : new PrintRequest("jobs", printer.Name);
            var jobs = await RequestAsync<Jobs>(listRequest);
            var dialogue = new Window { Title = UiText.Get("Coada · ") + printer.Name, Owner = this, Width = 680, Height = 410,
                MinWidth = 460, MinHeight = 300, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = FontFamily };
            var layout = new DockPanel { Margin = new Thickness(16) };
            var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(footer, Dock.Bottom);
            layout.Children.Add(footer);
            var cancelJob = new Button { Content = UiText.Get("Anulează lucrarea"), HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(cancelJob, Dock.Right);
            footer.Children.Add(cancelJob);
            var description = new TextBlock { Text = UiText.Format($"{jobs.JobsList.Length} lucrări"), VerticalAlignment = VerticalAlignment.Center };
            footer.Children.Add(description);
            var list = new DataGrid { ItemsSource = jobs.JobsList };
            foreach (var (header, path, size) in new[] { ("ID", "Id", 57), ("Document", "Document", 250), (UiText.Get("Utilizator"), "User", 120), (UiText.Get("Stare"), "Status", 100) })
                list.Columns.Add(new DataGridTextColumn { Header = header, Binding = new System.Windows.Data.Binding(path), Width = size });
            layout.Children.Add(list);
            cancelJob.Click += async (_, _) =>
            {
                if (list.SelectedItem is not PrintJob job) { description.Text = UiText.Get("Selectează o lucrare."); return; }
                if (MessageBox.Show(dialogue, UiText.Format($"Anulezi lucrarea «{job.Document}»?"), UiText.Get("Anulare lucrare"), MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                cancelJob.IsEnabled = false;
                try
                {
                    var request = inSession ? SharedSessionRequest(row!, SharedPrinting.SessionCancelJob, job) :
                        new PrintRequest("cancelJob", printer.Name, JobId: job.Id, Document: job.Document, JobUser: job.User);
                    await RequestAsync<Output>(request);
                    if (_target.Target is TerminalTarget)
                        list.ItemsSource = list.Items.Cast<PrintJob>().Where(item => item.Id != job.Id).ToArray();
                    else
                        list.ItemsSource = (await RequestAsync<Jobs>(listRequest)).JobsList;
                    description.Text = UiText.Format($"Lucrarea #{job.Id} a fost anulată.");
                }
                catch (Exception ex) { description.Text = ex.Message; }
                finally { cancelJob.IsEnabled = true; }
            };
            dialogue.Content = layout;
            dialogue.ShowDialog();
            if (!inSession) await RefreshAfterChangeAsync();
        });
    }

    private void InstallModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized) UpdateInstallMode();
    }

    private void SourceModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized) return;
        SourcePath.Clear();
        ResetPackageModels();
        ManualDriver.IsExpanded = false;
        UpdateInstallMode();
    }

    private bool PackageOnDestination => _target.Target is TerminalTarget or MeshCentralTarget;
    private bool UsesLocalArchive => _target.Target is WindowsTarget { IsLocal: true } || _target == _demo || PackageOnDestination;

    private void UpdateInstallMode()
    {
        var source = SourceMode.SelectedIndex;
        NetworkDiscovery.IsEnabled = _target == _local;
        SharedPrinterPanel.Visibility = SupportsSharedPrinting(_target.Target) ? Visibility.Visible : Visibility.Collapsed;
        PrepareManufacturerAfterDiscovery.IsEnabled = _target == _local;
        PrivateDriveSource.IsEnabled = !PackageOnDestination;
        SourceFields.Visibility = source > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomaticFields.Visibility = source == 0 ? Visibility.Visible : Visibility.Collapsed;
        DetectUsb.Visibility = SupportsUsbDiscovery(_target.Target) ? Visibility.Visible : Visibility.Collapsed;
        if (!UsbDiscoveryActive) UsbPrinterPicker.Visibility = Visibility.Collapsed;
        ScheduleUsbScan();
        AutomaticModelHelp.Text = _target == _local && PortMode.SelectedIndex == 0
            ? UiText.Get("Conectează imprimanta prin USB pentru a completa modelul și portul raportate de Windows.")
            : UiText.Get("Alege un driver instalat sau scrie modelul imprimantei.");
        PackagePathFields.Visibility = source == PrivateDriveMode ? Visibility.Collapsed : Visibility.Visible;
        PrivateDriveFields.Visibility = source == PrivateDriveMode ? Visibility.Visible : Visibility.Collapsed;
        FileSource.Content = PackageOnDestination ? UiText.Get("Fișier ZIP sau INF pe calculatorul administrat") : UiText.Get("Fișier ZIP sau INF din PC / Drive sincronizat");
        BrowsePackage.Visibility = (source is 1 or 2) && !PackageOnDestination ? Visibility.Visible : Visibility.Collapsed;
        OpenDrive.Visibility = source == 2 ? Visibility.Visible : Visibility.Collapsed;
        SourceLabel.Text = source switch
        {
            1 => UiText.Get("Calea fișierului ZIP sau INF"),
            PrivateDriveMode => UiText.Get("Pachetul din Google Drive"),
            _ => UiText.Get("Linkul către fișierul ZIP")
        };
        PackageHelp.Text = SourceMode.SelectedIndex switch
        {
            1 when PackageOnDestination => UiText.Get("Indică o cale de pe calculatorul administrat. Folosește kitul Terminal 1.5.2 pentru ZIP-uri de peste 32 MiB."),
            1 => UiText.Get("Poți alege un ZIP sau INF din Explorator, inclusiv din Drive pentru desktop."),
            2 when PackageOnDestination => UiText.Get("Folosește un ZIP disponibil fără autentificare. Pentru un ZIP privat, descarcă-l pe calculatorul administrat și alege sursa Fișier."),
            2 => UiText.Get("Lipește linkul unui ZIP disponibil fără autentificare. Pentru un folder sau fișier privat, deschide Drive și alege fișierul sincronizat ori descărcat."),
            PrivateDriveMode => UiText.Get("În browser, conectează-te la Google și alege ZIP-ul din folderul privat. PrintControl preia pachetul ales."),
            _ => UiText.Get("Folosește linkul HTTPS direct către arhiva ZIP furnizată de producător.")
        };
        TcpFields.Visibility = PortMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        ExistingPortFields.Visibility = PortMode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void NetworkDiscoveryClick(object sender, RoutedEventArgs e)
    {
        if (_target != _local) return;
        await RunAsync(UiText.Get("Alege imprimanta detectată în asistentul Windows…"), async () =>
        {
            HashSet<string>? previous = null;
            var snapshot = await _local.Target!.SendAsync(new("inventory"));
            if (snapshot.Ok)
            {
                var inventory = snapshot.Read<Inventory>();
                if (!inventory.Warnings.Any(warning => warning.StartsWith("Inventar imprimante:", StringComparison.Ordinal)))
                    previous = new(inventory.Printers.Select(printer => printer.Name), StringComparer.OrdinalIgnoreCase);
            }
            await RunPrintUiAsync("/il");
            await RefreshAsync();
            if (previous is null)
            {
                ShowPage(0);
                SetStatus(UiText.Get("Inventarul a fost actualizat. Selectează noua imprimantă și apasă Driver original."));
                return;
            }
            var additions = (_inventory?.Printers ?? []).Where(printer => !previous.Contains(printer.Name)).ToArray();
            if (additions.Length == 0) return;
            ShowPage(0);
            SearchBox.Clear();
            var added = additions[0];
            AllPrinters.IsChecked = false;
            SelectPrinter(added.Name);
            if (additions.Length == 1 && PrepareManufacturerAfterDiscovery.IsChecked == true)
                await PrepareOriginalDriverAsync(added);
            else
                SetStatus(additions.Length == 1 ? UiText.Format($"Imprimanta «{added.Name}» a fost adăugată de Windows.") :
                    UiText.Format($"Windows a adăugat {additions.Length} imprimante. Poți selecta fiecare coadă și folosi Driver original."));
        });
    }

    private static async Task RunPrintUiAsync(string option, string? printerName = null)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "rundll32.exe"));
        start.ArgumentList.Add(Path.Combine(Environment.SystemDirectory, "printui.dll") + ",PrintUIEntry");
        start.ArgumentList.Add(option);
        if (printerName is not null)
        {
            start.ArgumentList.Add("/n");
            start.ArgumentList.Add(printerName);
        }
        using var dialog = Process.Start(start) ?? throw new InvalidOperationException(UiText.Get("Fereastra de imprimare Windows nu a pornit."));
        await dialog.WaitForExitAsync();
        if (dialog.ExitCode != 0) throw new InvalidOperationException(UiText.Get("Windows a raportat o eroare în fereastra de imprimare."));
    }

    private async void NativePrinterDialogClick(object sender, RoutedEventArgs e)
    {
        if (_target != _local) return;
        await OpenNativePrinterSettingsAsync(SelectedPrinter(), ((Button)sender).Uid, RunPrintUiAsync);
    }

    private async Task OpenNativePrinterSettingsAsync(Printer printer, string option, Func<string, string?, Task> openDialog)
    {
        SetStatus(UiText.Format($"Setările Windows pentru «{printer.Name}» sunt deschise într-o fereastră separată."));
        try
        {
            await openDialog(option, printer.Name);
            await RefreshAfterNativeSettingsAsync();
        }
        catch (Exception ex)
        {
            if (!_windowLifetime.IsCancellationRequested && !_busy && _target == _local) SetStatus(ex.Message, true);
        }
    }

    private Task RefreshAfterNativeSettingsAsync()
    {
        if (_windowLifetime.IsCancellationRequested || _target != _local) return Task.CompletedTask;
        if (!_busy) return RunAsync(UiText.Get("Se actualizează inventarul după setările Windows…"), RefreshAsync);
        _nativeSettingsRefreshPending = true;
        return Task.CompletedTask;
    }

    private async void ManufacturerDriverClick(object sender, RoutedEventArgs e)
    {
        if (_target != _local) return;
        var printer = SelectedPrinter();
        await RunAsync(UiText.Get("Se verifică driverul original…"), async () =>
        {
            var result = await PrepareOriginalDriverAsync(printer);
            if (result.UseCanonSetup)
            {
                await InstallWithCanonSetupAsync(result.PreparedDriver ?? printer.Name);
                return;
            }
            if (result.PreparedDriver is not { } driver || result.CompatiblePortTypes is not { Length: > 0 } ports) return;
            var port = result.SuggestedPort;
            if (port is null && result.BlockedPort is not null) return;
            var choices = string.Join(" sau ", ports);
            if (port is null && !Confirm(UiText.Format($"Deschizi formularul pentru o coadă separată cu driverul {driver}? Alege un port {choices} al imprimantei."), UiText.Get("Driver original"))) return;
            SourceMode.SelectedIndex = 0;
            PortMode.SelectedIndex = 0;
            ExistingPort.Text = port ?? "";
            TcpAddress.Clear();
            NewDriver.Text = driver;
            NewPrinter.Text = $"{driver} (driver original)";
            _originalDriverSetup = (driver, ports, result.BlockedPort ?? "");
            ShowPage(1);
            ShowInstallResult(port is null
                ? UiText.Format($"Alege portul {choices} al acestei imprimante. Dacă alegi un port TCP/IP RAW nou, verifică adresa și portul configurate pe imprimantă.")
                : UiText.Format($"Driverul {driver} și portul {port} sunt selectate. Apasă «Instalează imprimanta» pentru a crea coada cu driverul original."));
        });
    }

    private async void RestoreIppDriverClick(object sender, RoutedEventArgs e)
    {
        if (_target.Target is not WindowsTarget { IsLocal: true } target) return;
        var printer = SelectedPrinter();
        if (!Confirm(UiText.Format($"Restabilești Microsoft IPP Class Driver pentru «{printer.Name}»?"), UiText.Get("Restabilire IPP"))) return;
        await RunAsync(UiText.Get("Se restabilește driverul IPP…"), async () =>
        {
            var result = (await target.RestoreIppDriverAsync(printer)).Read<Output>();
            await RefreshAsync();
            SetStatus(string.Join(" ", result.Lines));
        });
    }

    private async Task<DiscoveredDriverResult> PrepareOriginalDriverAsync(Printer printer)
    {
        SetStatus(UiText.Format($"Se verifică driverul original pentru «{printer.Name}»…"));
        var target = (WindowsTarget)_local.Target!;
        var result = (await target.PrepareDiscoveredDriverAsync(printer)).Read<DiscoveredDriverResult>();
        if (result.NeedsModel)
        {
            var dialog = new DriverModelDialog(printer, result.ModelChoices ?? [], result.Lines.Length > 1 ? result.Lines[^2] : null) { Owner = this };
            if (dialog.ShowDialog() != true)
            {
                SetStatus(UiText.Get("Alege modelul exact pentru a pregăti driverul original."));
                return result;
            }
            result = (await target.PrepareDiscoveredDriverAsync(printer, dialog.Model)).Read<DiscoveredDriverResult>();
        }
        await RefreshAsync();
        SetStatus(string.Join(" ", result.Lines));
        if (TryDriverSupportUri(result.SupportPage, out var support) &&
            MessageBox.Show(this, UiText.Get("Deschizi pagina oficială a producătorului pentru a alege pachetul INF sau ZIP?"),
                UiText.Get("Driver original"), MessageBoxButton.YesNo, MessageBoxImage.Information, MessageBoxResult.No) == MessageBoxResult.Yes)
        {
            Process.Start(new ProcessStartInfo(support!.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        return result;
    }

    private void PackagePathChanged(object sender, TextChangedEventArgs e)
    {
        if (_initialized) ResetPackageModels();
    }

    private void ResetPackageModels()
    {
        _driverArchive?.Dispose();
        _driverArchive = null;
        _driverModels = null;
        PrivateDriveFile.Text = "";
        PackageResult.Text = "";
        ShowInstallResult("");
        PackageChoices.Visibility = Visibility.Collapsed;
        PackageModel.ItemsSource = null;
        ModelSearch.Clear();
        ManualDriverName.Clear();
        InfPath.Clear();
    }

    private void ConfigureDriveClick(object sender, RoutedEventArgs e) => ConfigureGoogleDrive();

    private bool ConfigureGoogleDrive()
    {
        var picker = new OpenFileDialog
        {
            Title = UiText.Get("Alege configurația OAuth Google pentru Desktop app"),
            Filter = UiText.Get("Configurație OAuth (*.json)|*.json"),
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return false;
        try
        {
            _driveClient = GoogleDrivePicker.DesktopClient.Read(picker.FileName);
            SetStatus(UiText.Get("Configurația Google Drive a fost încărcată pentru această sesiune."));
            return true;
        }
        catch (Exception ex)
        {
            PackageResult.Text = ex is System.Text.Json.JsonException ? UiText.Get("Fișierul ales nu este o configurație JSON OAuth validă.") : ex.Message;
            SetStatus(PackageResult.Text, error: true);
            return false;
        }
    }

    private async void PickPrivateDriveClick(object sender, RoutedEventArgs e)
    {
        if (_driveClient is null && !ConfigureGoogleDrive()) return;
        await RunAsync(UiText.Get("Alege fișierul ZIP în fereastra Google Drive din browser…"), async () =>
        {
            using var operation = new CancellationTokenSource();
            _drivePickCancellation = operation;
            CancelDrivePick.Visibility = Visibility.Visible;
            DriverPackage.Archive? pendingArchive = null;
            try
            {
                var (name, archive) = await GoogleDrivePicker.Desktop.PickZipAsync(_driveClient!,
                    () => SetStatus(UiText.Get("Se descarcă pachetul ales din Google Drive…")), operation.Token, UsesLocalArchive);
                pendingArchive = archive;
                var models = await Task.Run(archive.Inspect, operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                ResetPackageModels();
                _driverArchive = archive;
                pendingArchive = null;
                _driverModels = models;
                PrivateDriveFile.Text = name;
                ShowPackageModels(models);
                SetStatus(PackageResult.Text);
            }
            catch (OperationCanceledException) { SetStatus(UiText.Get("Selecția din Google Drive a fost anulată.")); }
            catch (Exception ex) { PackageResult.Text = UiText.Get(ex.Message); throw; }
            finally
            {
                pendingArchive?.Dispose();
                _drivePickCancellation = null;
                CancelDrivePick.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void CancelDrivePickClick(object sender, RoutedEventArgs e) => _drivePickCancellation?.Cancel();

    private void OpenDriveClick(object sender, RoutedEventArgs e)
    {
        var url = SourcePath.Text.Trim();
        if (url.Length == 0) url = "https://drive.google.com/";
        if (!DriverPackage.TryDriveLink(url, out var drive))
        {
            PackageResult.Text = UiText.Get("Introdu un link HTTPS către Google Drive sau lasă câmpul gol.");
            return;
        }
        try { Process.Start(new ProcessStartInfo(drive.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { PackageResult.Text = UiText.Get(ex.Message); }
    }

    private async void BrowsePackageClick(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = UiText.Get("Pachete de imprimantă (*.inf;*.zip)|*.inf;*.zip"), CheckFileExists = true };
        if (picker.ShowDialog(this) != true) return;
        SourceMode.SelectedIndex = (int)TerminalDriverKind.File;
        SourcePath.Text = picker.FileName;
        await ReadModelsAsync();
    }

    private async void ReadModelsClick(object sender, RoutedEventArgs e) => await ReadModelsAsync();

    private Task ReadModelsAsync() => RunAsync(UiText.Get("Se citesc modelele din pachet…"), async () =>
    {
        try
        {
            await InspectPackageAsync();
            SetStatus(PackageResult.Text);
        }
        catch (Exception ex) { PackageResult.Text = UiText.Get(ex.Message); throw; }
    });

    private async Task InspectPackageAsync()
    {
        _driverArchive?.Dispose();
        _driverArchive = null;
        _driverModels = null;
        PackageChoices.Visibility = Visibility.Collapsed;
        PackageModel.ItemsSource = null;
        ModelSearch.Clear();
        var source = GetPackageSource(null);

        if (PackageOnDestination && source.Kind == TerminalDriverKind.File)
        {
            var reply = await ExchangeTerminalAsync(new(TerminalBridge.InspectPackage), source);
            if (!reply.Ok && reply.Error == "Comanda PrintControl este invalidă.")
                throw new InvalidOperationException(UiText.Get("Actualizează kitul Terminal de pe calculatorul administrat la 1.4 pentru a citi modelele din pachet."));
            _driverModels = reply.Read<DriverPackageModels>();
        }
        else
        {
            _driverArchive = await DriverPackage.ReadAsync(source.Kind, source.Path, UsesLocalArchive);
            _driverModels = await Task.Run(_driverArchive.Inspect);
        }

        ShowPackageModels(_driverModels);
    }

    private void ShowPackageModels(DriverPackageModels models)
    {
        var count = models.Models.Length;
        PackageResult.Text = count switch
        {
            0 => UiText.Get("Nu am găsit modele de imprimantă pentru această versiune de Windows. Verifică pachetul sau folosește completarea manuală."),
            1 => UiText.Get("Am selectat singurul model găsit în pachet."),
            _ => UiText.Format($"Am găsit {count} modele. Alege modelul imprimantei.")
        };
        PackageChoices.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ModelSearch.Visibility = count > 1 ? Visibility.Visible : Visibility.Collapsed;
        FilterPackageModels();
    }

    private void ModelSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_initialized) FilterPackageModels();
    }

    private void FilterPackageModels()
    {
        var selected = PackageModel.SelectedItem as DriverPackageModel;
        var query = ModelSearch.Text.Trim();
        var choices = (_driverModels?.Models ?? []).Where(model => model.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        PackageModel.ItemsSource = choices;
        PackageModel.SelectedItem = choices.Length == 1 ? choices[0] : choices.FirstOrDefault(model => model == selected);
    }

    private TerminalDriverSource GetPackageSource(string? inf)
    {
        var source = SourcePath.Text.Trim();
        if (source.Length == 0) throw new InvalidOperationException(UiText.Get("Indică sursa pachetului de driver."));
        return new((TerminalDriverKind)SourceMode.SelectedIndex, source, inf);
    }

    private Task<Reply> ExchangeTerminalAsync(PrintRequest request, TerminalDriverSource? source) => _target.Target switch
    {
        TerminalTarget terminal => Task.FromResult(terminal.Exchange(request, source)),
        MeshCentralTarget portal => portal.ExchangeAsync(request, source),
        _ => throw new InvalidOperationException(UiText.Get("Alege calculatorul conectat prin Terminal sau Portal."))
    };

    private async Task<(string Driver, string? Inf)> SelectPackageDriverAsync()
    {
        if (SourceMode.SelectedIndex == PrivateDriveMode && _driverArchive is null)
            throw new InvalidOperationException(UiText.Get("Alege un ZIP prin Google Drive înainte de instalare."));
        if (ManualDriver.IsExpanded && !string.IsNullOrWhiteSpace(ManualDriverName.Text))
            return (ManualDriverName.Text.Trim(), InfPath.Text.Trim());

        if (_driverModels is null) await InspectPackageAsync();
        if (PackageModel.SelectedItem is DriverPackageModel model) return (model.Name, model.Inf);
        throw new InvalidOperationException(_driverModels!.Models.Length == 0 ? PackageResult.Text : UiText.Get("Alege modelul imprimantei din lista pachetului."));
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(UiText.Get("Se pregătește instalarea…"), async () =>
        {
            try
            {
                ShowInstallResult("");
                if (_target == _demo) throw new InvalidOperationException(UiText.Get("Selectează o destinație reală pentru instalare."));
                var usesTcpAddress = PortMode.SelectedIndex == 1;
                var address = usesTcpAddress ? NetworkPrinting.NormalizeAddress(TcpAddress.Text.Trim()) : null;
                if (usesTcpAddress && address is null)
                    throw new InvalidOperationException(UiText.Get("Introdu adresa IP sau numele DNS al imprimantei."));
                var tcpText = TcpNumber.Text.Trim();
                var detectPort = usesTcpAddress && tcpText.Length == 0;
                var number = 9100;
                if (usesTcpAddress && !detectPort && (!int.TryParse(tcpText, out number) || number is < 1 or > 65535))
                    throw new InvalidOperationException(UiText.Get("Indică adresa imprimantei și un port TCP între 1 și 65535."));
                var automatic = SourceMode.SelectedIndex == 0;
                var (driver, inf) = automatic ? (NewDriver.Text.Trim(), null) : await SelectPackageDriverAsync();
                var existingPort = ExistingPort.Text.Trim();
                var port = usesTcpAddress ? null : existingPort;
                var usbPort = PortMode.SelectedIndex == 0 &&
                    (existingPort.Length == 0 || Regex.IsMatch(existingPort, @"\AUSB[0-9]+\z", RegexOptions.IgnoreCase));
                var usbDevice = UsbPrinterPicker.SelectedItem as UsbPrinter;
                if (_target == _local && automatic && usbPort && (driver.Length == 0 || driver == usbDevice?.Model))
                {
                    if (!string.IsNullOrWhiteSpace(NewPrinter.Text))
                        throw new InvalidOperationException(UiText.Get("Lasă numele cozii gol pentru instalarea USB automată."));
                    SetStatus(UiText.Get("Se verifică imprimanta USB și se pregătește driverul…"));
                    var usb = (await ((WindowsTarget)_local.Target!).InstallDetectedUsbAsync(usbDevice?.InstanceId, existingPort,
                        _windowLifetime.Token)).Read<CanonUsbResult>();
                    if (usb.Status == "Installed") await RefreshAsync();
                    var details = string.Join(Environment.NewLine, usb.Lines);
                    ShowInstallResult(details);
                    SetStatus(details, error: usb.Status == "SetupRequired");
                    return;
                }
                if (detectPort)
                {
                    SetStatus(UiText.Format($"Se detectează imprimanta de la {address}…"));
                    var detected = await RequestAsync<NetworkPrinterProbe>(
                        new(NetworkPrinting.Probe, Address: address, AutoDriver: automatic && driver.Length == 0));
                    if (driver.Length == 0 && string.IsNullOrWhiteSpace(detected.Driver) && detected.IppPath is { } ippPath)
                    {
                        await InstallDetectedIppAsync(address!, ippPath, detected.Model);
                        return;
                    }
                    if (detected.RawPort is not int rawPort)
                        throw new InvalidOperationException(UiText.Get(detected.MultipleRawPorts
                            ? "Au răspuns mai multe porturi RAW configurate. Alege un port existent sau introdu numărul portului."
                            : driver.Length != 0 ? "Imprimanta nu răspunde pe un port RAW detectabil. Verifică portul sau, pentru IPP, lasă modelul gol."
                            : "Nu am detectat un serviciu de imprimare compatibil. Verifică adresa sau introdu manual portul RAW."));
                    if (driver.Length == 0 && string.IsNullOrWhiteSpace(detected.Driver))
                        throw new InvalidOperationException(UiText.Format($"Portul RAW {rawPort} răspunde. Alege modelul imprimantei sau un driver disponibil."));
                    if (driver.Length == 0) driver = detected.Driver!;
                    number = rawPort;
                    if (!string.IsNullOrWhiteSpace(detected.ExistingPort))
                    {
                        port = detected.ExistingPort;
                        address = null;
                    }
                }
                if (driver.Length == 0) throw new InvalidOperationException(UiText.Get("Alege un driver instalat sau indică modelul imprimantei."));
                if (!detectPort && _target == _local && Regex.IsMatch(Regex.Replace(driver, @"[\s_/-]+", ""),
                    @"\A(?:(?:Canon)?(?:iSENSYS|imageCLASS)?LBP6030[BW]?|CanonLBP603060406018L)\z", RegexOptions.IgnoreCase))
                {
                    if (!automatic && _driverArchive is null)
                    {
                        var source = GetPackageSource(inf);
                        _driverArchive = await DriverPackage.ReadAsync(source.Kind, source.Path, localInstall: true);
                    }
                    var archive = automatic ? null : _driverArchive;
                    var directInf = SourceMode.SelectedIndex == 1 &&
                        Path.GetExtension(SourcePath.Text.Trim()).Equals(".inf", StringComparison.OrdinalIgnoreCase);
                    var useUsb = usbPort && string.IsNullOrWhiteSpace(NewPrinter.Text);
                    var infOnly = directInf || (automatic && usbPort);
                    if (infOnly && !useUsb)
                        throw new InvalidOperationException(UiText.Get("Pentru instalarea Canon din INF, alege tipul «Port existent, inclusiv USB» și lasă numele imprimantei gol. Poți lăsa portul necompletat pentru detectare automată."));
                    if (useUsb)
                    {
                        SetStatus(UiText.Get("Se verifică imprimanta Canon conectată prin USB și se pregătește driverul…"));
                        var usb = (await ((WindowsTarget)_local.Target!).InstallCanonUsbAsync(driver,
                            existingPort, archive, inf)).Read<CanonUsbResult>();
                        var details = string.Join(Environment.NewLine, usb.Lines);
                        if (usb.Status == "Installed") await RefreshAsync();
                        ShowInstallResult(details);
                        SetStatus(details, error: infOnly && usb.Status == "SetupRequired");
                        if (usb.Status != "SetupRequired" || infOnly) return;
                        await InstallWithCanonSetupAsync(driver, archive, details);
                        return;
                    }
                    await InstallWithCanonSetupAsync(driver, archive);
                    return;
                }
                if (port is not null && port.Length == 0) throw new InvalidOperationException(UiText.Get("Alege un port de pe destinație."));
                if (automatic && _originalDriverSetup is { } prepared && driver.Equals(prepared.Driver, StringComparison.OrdinalIgnoreCase))
                {
                    var monitor = _inventory?.Ports.FirstOrDefault(item => item.Name.Equals(port, StringComparison.OrdinalIgnoreCase))?.Monitor;
                    var matchingPort = monitor == "WSD Port" && prepared.PortTypes.Contains("WSD") ||
                        monitor == "EpsonNet Print Port" && prepared.PortTypes.Contains("EpsonNet") ||
                        (usesTcpAddress || monitor == "Standard TCP/IP Port") && prepared.PortTypes.Contains("TCP/IP");
                    if (!matchingPort || string.Equals(port, prepared.PreviousPort, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException(
                        UiText.Format($"Alege portul compatibil al imprimantei ({string.Join(" sau ", prepared.PortTypes)})."));
                }
                var name = string.IsNullOrWhiteSpace(NewPrinter.Text) ? driver.Replace('\\', '-').Replace('/', '-') : NewPrinter.Text.Trim();
                var request = new PrintRequest("install", name, Driver: driver, Port: port, Address: address, TcpPort: number,
                    AutoDriver: automatic);
                Output result;
                if (PackageOnDestination)
                {
                    result = (await ExchangeTerminalAsync(request, automatic ? null : GetPackageSource(inf))).Read<Output>();
                }
                else
                {
                    DriverPackage.Archive? localArchive = null;
                    if (!automatic && !(await RequestAsync<DriverStatus>(new("driverStatus", Driver: driver))).Installed)
                    {
                        SetStatus(UiText.Get("Se pregătește pachetul de driver…"));
                        var archive = _driverArchive;
                        if (archive is null)
                        {
                            var source = GetPackageSource(inf);
                            archive = await DriverPackage.ReadAsync(source.Kind, source.Path, UsesLocalArchive);
                            _driverArchive = archive;
                        }
                        if (UsesLocalArchive) localArchive = archive;
                        else
                        {
                            var (package, selectedInf) = await Task.Run(() => archive.Prepare(inf));
                            request = request with { Package = package, Inf = selectedInf };
                        }
                    }
                    SetStatus(automatic ? UiText.Get("Se caută driverul pe destinație și se configurează imprimanta…") : UiText.Get("Se instalează pe destinație…"));
                    result = localArchive is null ? await RequestAsync<Output>(request) :
                        (await ((WindowsTarget)_target.Target!).InstallArchiveAsync(request, localArchive, inf)).Read<Output>();
                }
                ShowInstallResult(string.Join(Environment.NewLine, result.Lines.Select(UiText.Get)));
                _originalDriverSetup = null;
                await RefreshAfterChangeAsync();
                SetStatus(UiText.Format($"Imprimanta «{name}» a fost instalată pe {_inventory?.Machine ?? _target.Label}."));
            }
            catch (Exception ex)
            {
                ShowInstallResult(UiText.Get(ex.Message));
                SetStatus(InstallResult.Text, error: true);
            }
        });
    }

    private async Task InstallDetectedIppAsync(string address, string path, string? model)
    {
        var name = NewPrinter.Text.Trim();
        if (name.Length == 0)
        {
            var detectedName = Regex.Replace(model ?? "", @"[\\/,:*?""<>|\x00-\x1F]", "-").Trim(' ', '-');
            name = detectedName.Length == 0 ? $"IPP {address.Replace(':', '-')}" : detectedName;
        }
        SetStatus(UiText.Get("Se instalează imprimanta prin IPP…"));
        var installed = await RequestAsync<InstalledNetworkPrinter>(new(NetworkPrinting.InstallIpp, name, Port: path, Address: address));
        ShowInstallResult(UiText.Format($"Imprimanta «{installed.Name}» a fost instalată prin IPP. Driver: {installed.Driver}."));
        _originalDriverSetup = null;
        await RefreshAfterChangeAsync();
        SetStatus(InstallResult.Text);
    }

    private sealed record NetworkPrinterProbe(int? RawPort, string? ExistingPort, string? Driver, string? IppPath,
        string? Model, bool MultipleRawPorts);
    private sealed record InstalledNetworkPrinter(string Name, string Driver, string Port);

    private async Task InstallWithCanonSetupAsync(string model, DriverPackage.Archive? archive = null, string? reason = null)
    {
        var prompt = UiText.Get("Deschizi instalatorul oficial Canon? Pentru o conexiune USB, scoate cablul înainte de instalare și reconectează-l când îți cere instalatorul.");
        if (!Confirm(reason is null ? prompt : $"{reason}\n\n{prompt}", UiText.Get("Instalator Canon"))) return;
        SetStatus(UiText.Get("Se pregătește instalatorul oficial. Finalizează instalarea în fereastra Canon."));
        var result = (await ((WindowsTarget)_local.Target!).InstallCanonWithSetupAsync(model, archive: archive)).Read<Output>();
        await RefreshAsync();
        ShowInstallResult(string.Join(Environment.NewLine, result.Lines.Select(UiText.Get)));
        SetStatus(string.Join(" ", result.Lines));
    }

    private void ShowInstallResult(string message)
    {
        const string supportMarker = " [PC-DRIVER-SUPPORT] ";
        var index = message.LastIndexOf(supportMarker, StringComparison.Ordinal);
        DriverSupport.Tag = null;
        DriverSupport.Visibility = Visibility.Collapsed;
        if (index >= 0 && TryDriverSupportUri(message[(index + supportMarker.Length)..], out var uri))
        {
            DriverSupport.Tag = uri;
            DriverSupport.Visibility = Visibility.Visible;
            message = message[..index];
        }
        InstallResult.Text = message;
    }

    private static bool TryDriverSupportUri(string? address, out Uri? uri) =>
        Uri.TryCreate(address, UriKind.Absolute, out uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Host is "asia.canon" or "support.hp.com" or "support.brother.com" or
            "www.support.xerox.com" or "download-center.epson.com" or "www.epson.eu";

    private void DriverSupportClick(object sender, RoutedEventArgs e)
    {
        if (DriverSupport.Tag is not Uri uri) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) { SetStatus(ex.Message, error: true); }
    }

    private async void PrinterDiagnosticClick(object sender, RoutedEventArgs e)
    {
        if (CanManageSharedPrinterSession(PrinterGrid.SelectedItem as PrinterRow))
        {
            DiagnoseSharedConnectionClick(sender, e);
            return;
        }
        var printer = SelectedPrinter();
        ShowPage(2);
        DiagnosticPrinter.SelectedItem = printer;
        await RunAsync(UiText.Get("Se verifică imprimanta…"), () => DiagnoseAsync(printer.Name));
    }

    private async void DiagnoseClick(object sender, RoutedEventArgs e) =>
        await RunAsync(UiText.Get("Se verifică serviciul și jurnalele…"), () =>
            DiagnoseAsync(DiagnosticPrinter.SelectedIndex > 0 ? (DiagnosticPrinter.SelectedItem as Printer)?.Name : null));

    private async Task DiagnoseAsync(string? printer)
    {
        var report = await RequestAsync<Output>(new("diagnostic", printer));
        DiagnosticResult.Text = string.Join(Environment.NewLine + Environment.NewLine, report.Lines.Select(UiText.Get));
        SetStatus(UiText.Get("Raportul de diagnostic este disponibil."));
    }

    private async void RestartClick(object sender, RoutedEventArgs e)
    {
        var profile = _target;
        if (_busy || profile.Target is not { } destination) return;
        if (_target == _local && !_administrator)
        {
            if (Confirm(UiText.Get("Pentru a controla serviciul Print Spooler, deschizi PrintControl cu drepturi de administrator?"), UiText.Get("Drepturi de administrator")))
                ElevateClick(sender, e);
            return;
        }
        var stopped = _inventory?.Spooler == "Stopped";
        var title = stopped ? UiText.Get("Pornire Spooler") : UiText.Get("Repornire Spooler");
        var message = stopped ? UiText.Format($"Pornești serviciul Print Spooler pe {ActiveName.Text}?")
            : UiText.Format($"Repornești serviciul Print Spooler pe {ActiveName.Text}? Lucrările active pot fi întrerupte.");
        if (!Confirm(message, title)) return;
        if (_target != profile || profile.Target != destination)
        {
            SetStatus(UiText.Get("Destinația s-a schimbat. Selectează din nou calculatorul pentru Print Spooler."), true);
            return;
        }
        await RunAsync(stopped ? UiText.Get("Se pornește serviciul…") : UiText.Get("Se repornește serviciul…"), async () =>
        {
            var result = (await destination.SendAsync(new("restartSpooler"))).Read<Output>();
            await RefreshAfterChangeAsync();
            if (_target.Target is TerminalTarget || HasPrinterInventory(_inventory)) SetStatus(string.Join(" ", result.Lines));
        });
    }

    private async void SaveReportClick(object sender, RoutedEventArgs e)
    {
        var picker = new SaveFileDialog { FileName = $"PrintControl-{DateTime.Now:yyyy-MM-dd}.txt", Filter = UiText.Get("Raport text|*.txt") };
        if (picker.ShowDialog(this) == true)
            await RunAsync(UiText.Get("Se salvează raportul…"), async () =>
            {
                await File.WriteAllTextAsync(picker.FileName, DiagnosticResult.Text);
                SetStatus(UiText.Get("Raport salvat la ") + picker.FileName);
            });
    }

    private void PrinterCleanupClick(object sender, RoutedEventArgs e)
    {
        if (PrinterGrid.SelectedItem is PrinterRow row && RegisteredConnectionForRemoval(row) is not null)
        {
            RemoveRegisteredPrinterClick(sender, e);
            return;
        }
        var printer = SelectedPrinter();
        ShowPage(3);
        RemoveAll.IsChecked = false;
        CleanupPrinter.SelectedItem = printer;
    }

    private void CleanupChanged(object sender, RoutedEventArgs e)
    {
        if (_initialized) InvalidatePlan();
    }

    private void InvalidatePlan()
    {
        if (_approvedPlan is not null) CleanupResult.Text = UiText.Get("Generează o previzualizare pentru selecția curentă.");
        _approvedPlan = null;
        ExecuteCleanup.IsEnabled = false;
        CleanupPrinter.IsEnabled = RemoveAll.IsChecked != true;
        CleanStore.IsEnabled = CleanDrivers.IsChecked == true;
    }

    private async void PreviewClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(UiText.Get("Se verifică dependențele…"), async () =>
        {
            InvalidatePlan();
            var name = CleanupPrinter.Text.Trim();
            var all = RemoveAll.IsChecked == true;
            if (!all && name.Length == 0) throw new InvalidOperationException(UiText.Get("Alege o imprimantă, scrie numele ei exact sau selectează toate imprimantele."));
            var request = new PrintRequest("preview", all ? null : name, all, CleanPorts.IsChecked == true, CleanDrivers.IsChecked == true,
                CleanStore.IsChecked == true, CleanRegistry.IsChecked == true);
            var preview = await RequestAsync<Preview>(request);
            var plan = preview.Plan;
            CleanupResult.Text = string.Join(Environment.NewLine,
                new[] { UiText.Format($"Destinație: {ActiveName.Text}"), UiText.Format($"Cozi ({plan.Queues.Length}): ") + string.Join(", ", plan.Queues.Select(q => q.Name)),
                    UiText.Format($"Porturi ({plan.Ports.Length}): ") + string.Join(", ", plan.Ports),
                    UiText.Format($"Drivere ({plan.Drivers.Length}): ") + string.Join(", ", plan.Drivers.Select(d => $"{d.Name} [{d.Environment}]")),
                    plan.Devices is { Length: > 0 } devices ? UiText.Format($"Asocieri PnP ({devices.Length}): ") + string.Join(", ", devices) : "",
                    plan.RemoveStore ? UiText.Get("Vor fi solicitate și eliminările pachetelor din Driver Store.") : "",
                    plan.CleanRegistry ? UiText.Format($"Chei de coadă verificate după eliminare: {plan.Registry.Length}") : ""
                }.Where(line => line.Length > 0));
            _approvedPlan = request with { Op = "cleanup", PlanToken = preview.Token };
            ExecuteCleanup.IsEnabled = true;
            SetStatus(UiText.Get("Previzualizarea este gata. Verifică lista înainte de eliminare."));
        });
    }

    private async void CleanupClick(object sender, RoutedEventArgs e)
    {
        if (_approvedPlan is not { } request) return;
        var scope = request.All ? UiText.Get("toate cozile din plan") : UiText.Format($"coada «{request.Name}»");
        if (!Confirm(UiText.Format($"Elimini {scope} de pe {ActiveName.Text} și elementele indicate în previzualizare? Lucrările rămase în aceste cozi vor fi pierdute."),
            UiText.Get("Confirmă eliminarea"))) return;
        await RunAsync(UiText.Get("Se execută planul de curățare…"), async () =>
        {
            var result = await RequestAsync<Output>(request);
            InvalidatePlan();
            await RefreshAfterChangeAsync();
            CleanupResult.Text = string.Join(Environment.NewLine, result.Lines);
            SetStatus(result.Partial ? UiText.Get("Curățare parțială. Consultă rezultatul fiecărui element.") : UiText.Get("Curățarea s-a terminat."), result.Partial);
        });
    }

    private async void RemovePortClick(object sender, RoutedEventArgs e)
    {
        if (PortGrid.SelectedItem is not PrintPort { Unused: true } port)
        { SetStatus(UiText.Get("Alege un port nefolosit eligibil."), true); return; }
        if (!Confirm(UiText.Format($"Elimini portul «{port.Name}» de pe {ActiveName.Text}?"), UiText.Get("Eliminare port"))) return;
        await RunAsync(UiText.Get("Se elimină portul…"), async () =>
        {
            var result = await RequestAsync<Output>(new("removePort", port.Name));
            await RefreshAfterChangeAsync();
            SetStatus(string.Join(" ", result.Lines));
        });
    }

    private bool Confirm(string text, string title) =>
        WithMeshDirectoryPaused(() =>
            MessageBox.Show(this, text, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);

    private async void TargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized && !_changing && TargetPicker.SelectedItem is Profile profile) await SwitchAsync(profile);
    }

    private bool TargetMatchesSearch(object item) => item is Profile profile &&
        (profile == _target || MatchesTarget(profile, TargetSearch.Text.Trim()));

    private bool MatchesTarget(Profile profile, string search)
    {
        if (search.Length == 0) return true;
        var fields = new[] { profile.Label, profile.Mode, profile.Portal?.Machine, profile.Portal?.MeshName, profile.Portal?.Dns,
            _inventories.GetValueOrDefault(profile)?.Machine };
        return fields.Any(value => value?.Contains(search, StringComparison.CurrentCultureIgnoreCase) == true);
    }

    private void TargetSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!_initialized) return;
        UpdateTargetPicker();
        if (_busy || TargetSearch.Text.Trim().Length == 0)
        {
            TargetSuggestionsPopup.IsOpen = false;
            return;
        }
        UpdateTargetSuggestions();
        TargetSuggestionsPopup.IsOpen = true;
        _ = RefreshSavedMeshDirectoryAsync(MeshPickerFreshness);
    }

    private void TargetSearchLostFocus(object sender, KeyboardFocusChangedEventArgs e) => TargetSuggestionsPopup.IsOpen = false;

    private void ClearTargetSearchClick(object sender, RoutedEventArgs e)
    {
        TargetSearch.Clear();
        TargetSearch.Focus();
    }

    private void TargetSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            TargetSearch.Clear();
            e.Handled = true;
        }
        else if ((e.Key is Key.Down or Key.Up) && TargetSearch.Text.Trim().Length > 0)
        {
            if (!TargetSuggestionsPopup.IsOpen)
            {
                UpdateTargetSuggestions();
                TargetSuggestionsPopup.IsOpen = true;
            }
            if (TargetSuggestions.Items.Count > 0)
            {
                var start = TargetSuggestions.SelectedIndex;
                TargetSuggestions.SelectedIndex = start < 0 && e.Key == Key.Up ? TargetSuggestions.Items.Count - 1
                    : Math.Clamp(start + (e.Key == Key.Down ? 1 : -1), 0, TargetSuggestions.Items.Count - 1);
                TargetSuggestions.ScrollIntoView(TargetSuggestions.SelectedItem);
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && TargetSuggestionsPopup.IsOpen &&
            (TargetSuggestions.SelectedItem ?? (TargetSuggestions.Items.Count == 1 ? TargetSuggestions.Items[0] : null)) is Profile match)
        {
            ChooseTargetSuggestion(match);
            e.Handled = true;
        }
    }

    private void UpdateTargetSuggestions()
    {
        var search = TargetSearch.Text.Trim();
        var matches = _profiles.Where(profile => MatchesTarget(profile, search)).ToArray();
        if (TargetSuggestions.ItemsSource is Profile[] previous && previous.SequenceEqual(matches)) return;
        var selected = TargetSuggestions.SelectedItem;
        TargetSuggestions.ItemsSource = matches;
        TargetSuggestions.SelectedItem = selected;
    }

    private void TargetSuggestionClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { Content: Profile match })
        {
            e.Handled = true;
            ChooseTargetSuggestion(match);
        }
    }

    private void ChooseTargetSuggestion(Profile profile)
    {
        TargetSuggestionsPopup.IsOpen = false;
        TargetSuggestions.SelectedIndex = -1;
        TargetPicker.SelectedItem = profile;
    }

    private void UpdateTargetPicker()
    {
        _changing = true;
        try
        {
            _profileView.Refresh();
            TargetPicker.SelectedItem = _target;
        }
        finally { _changing = false; }
        if (TargetSuggestionsPopup.IsOpen) UpdateTargetSuggestions();
        if (SharedHostSuggestions.Visibility == Visibility.Visible) UpdateSharedHostSuggestions();
    }

    private async Task SwitchAsync(Profile profile)
    {
        await RunAsync(UiText.Format($"Se citește inventarul de pe {profile.Label}…"), async () =>
        {
            if (profile.Portal is not null) { await ReadSelectedPortalAsync(profile); return; }
            SetTarget(profile);
            if (profile.Target is not null) await RefreshAsync();
        });
    }

    private CancellationTokenSource PortalReadDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        return deadline;
    }

    private async Task ReadSelectedPortalAsync(Profile profile, bool retryOffline = false)
    {
        using var deadline = PortalReadDeadline();
        var previousTarget = profile.Target;
        CloseBrokenPortal(profile);
        try
        {
            var inventory = profile.Target is not { } connected
                ? await OpenDirectoryStationAsync(profile, deadline.Token, retryOffline)
                : (await connected.SendAsync(new("inventory"), deadline.Token)).Read<Inventory>();
            if (profile != _target || profile.Target != previousTarget) SetTarget(profile);
            if (inventory is not null) AcceptInventory(inventory);
            else if (profile.PortalSyncIssue is { } issue) SetStatus(issue, true);
            else if (profile.Portal?.AgentOnline == false) SetStatus(UiText.Get("Agentul Mesh a fost raportat offline la ultima actualizare."));
            else SetStatus(UiText.Get("Folosește Reconectează pentru a reautoriza citirea inventarului."));
        }
        catch (Exception ex) when (!_windowLifetime.IsCancellationRequested)
        {
            var reason = deadline.IsCancellationRequested ? PortalReadTimeoutMessage : ex.Message;
            profile.InventoryRefreshFailure = (DateTimeOffset.Now.AddSeconds(30), reason);
            profile.PortalSyncIssue = reason;
            CloseBrokenPortal(profile);
            if (profile != _target || profile.Target != previousTarget) SetTarget(profile);
            else ApplyFilter();
            SetStatus(reason, true);
        }
    }

    private static void CloseBrokenPortal(Profile profile)
    {
        if (profile.Target is not MeshCentralTarget { IsConnected: false } mesh) return;
        profile.Target = null;
        mesh.Dispose();
    }

    private void SetTarget(Profile profile)
    {
        _inventoryViewRevision++;
        if (profile != _target)
        {
            RestartSpoolerBeforeActivation.IsChecked = false;
            ResetSharedPrinterChoices();
            _originalDriverSetup = null;
            SourcePath.Clear();
            ResetPackageModels();
            NewDriver.Text = "";
            _autoUsbModel = _autoUsbPort = null;
            UsbPrinterPicker.ItemsSource = null;
        }
        _target = profile;
        if (PackageOnDestination && SourceMode.SelectedIndex == PrivateDriveMode) SourceMode.SelectedIndex = 0;
        UpdateTargetPicker();
        AllPrinters.IsChecked = false;
        UpdateTargetActions();
        ApplyInventory(null);
        if (profile.Target is null)
        {
            ShowPage(0);
            var message = profile.Portal?.AgentOnline == false
                ? UiText.Get("Stația este în lista Mesh. Agentul a fost raportat offline la ultima actualizare.")
                : UiText.Get("Stație salvată. Reconectează pentru a citi imprimantele sau instalează kitul din Conexiuni.");
            SetStatus(profile.PortalSyncIssue ?? message);
        }
        ShowInstallResult("");
        DiagnosticResult.Text = UiText.Get("Selectează o coadă sau rulează diagnosticul calculatorului.");
        CleanupResult.Text = UiText.Get("Previzualizarea afișează elementele vizate.");
        ExistingPort.Text = "";
        RemoveAll.IsChecked = false;
        UpdateInstallMode();
        UpdateInventoryTimer();
    }

    private void UpdateTargetActions()
    {
        RefreshButton.ToolTip = _target.Target is null ? UiText.Get("Reîncearcă citirea inventarului prin portal cu datele salvate")
            : UiText.Get("Actualizează inventarul calculatorului selectat");
        ReconnectButton.Visibility = _target.Portal is null ? Visibility.Collapsed : Visibility.Visible;
        NavInstall.IsEnabled = NavDiagnostic.IsEnabled = NavCleanup.IsEnabled = _target.Target is not null;
    }

    private async void LocalPrintersShortcutClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        TargetSearch.Clear();
        SearchBox.Clear();
        ShowPage(0);
        await SwitchAsync(_local);
    }

    private async void ConnectLocalClick(object sender, RoutedEventArgs e) { ShowPage(0); await SwitchAsync(_local); }
    private async void DemoClick(object sender, RoutedEventArgs e) { ShowPage(0); await SwitchAsync(_demo); }

    private async void ConnectTerminalClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(UiText.Get("Se așteaptă inventarul din terminal…"), async () =>
        {
            var terminal = new TerminalTarget(this, TerminalClipboard.IsChecked == true);
            var inventory = (await terminal.SendAsync(new("inventory"))).Read<Inventory>();
            var profile = new Profile($"Terminal · {inventory.Machine}", UiText.Get("Terminal manual"), terminal);
            _profiles.Add(profile);
            SetTarget(profile);
            AcceptInventory(inventory);
            ShowPage(0);
        });
    }

    private async void ConnectMeshPortalClick(object sender, RoutedEventArgs e) => await ConnectPortalAsync();

    private async void MeshKitClick(object sender, RoutedEventArgs e)
    {
        var dialog = new MeshKitDialog { Owner = this };
        var portal = _target.Portal;
        if (portal is not null)
        {
            dialog.ForStation(MeshDevice.FromLink(portal.Link), portal.Machine);
            if (_target.Target is MeshCentralTarget { IsConnected: true } mesh)
                dialog.AllowRemoteInstall(mesh.InstallKitAsync);
            else
                dialog.OfferStationSelection();
        }
        else
            dialog.OfferStationSelection();
        ShowPortalSetup(dialog);
        if (dialog.Installed && portal is not null) SetPortalKitState(MeshDevice.FromLink(portal.Link), available: true);
        if (dialog.SelectStationRequested || dialog.EditCredentialsRequested)
            await ConnectPortalAsync(portal, kitDriveLink: dialog.DriveLink, editKitCredentials: dialog.EditCredentialsRequested);
    }

    private async void ReconnectPortalClick(object sender, RoutedEventArgs e) => await ConnectPortalAsync(_target.Portal);

    private async void OpenPrinterTargetClick(object sender, RoutedEventArgs e)
    {
        if (PrinterGrid.SelectedItem is not PrinterRow row) return;
        if (row.SavedAt is not null && row.Profile.Portal is { } portal)
        {
            await ConnectPortalAsync(portal, row.Printer.Name);
            return;
        }
        await SwitchAsync(row.Profile);
        if (_target == row.Profile) SelectPrinter(row.Printer.Name);
    }

    private async Task ConnectPortalAsync(PortalProfile? saved = null, string? selectPrinter = null, string? kitDriveLink = null,
        bool editKitCredentials = false)
    {
        if (_busy) return;
        var setup = CreatePortalDialog(saved);
        if (kitDriveLink is not null) setup.PrepareKitInstallation(kitDriveLink, editKitCredentials);
        if (!ShowPortalSetup(setup)) return;
        if (setup.DirectoryResult is not null)
        {
            await ApplyDirectoryResultAsync(setup);
            return;
        }
        if (setup.Device is not { } device) return;
        var folder = setup.AgentFolder;
        var login = new PortalCredential(setup.User.Trim(), setup.Password, device.Endpoint.Query);
        var otp = setup.Otp;
        var remember = setup.RememberCredential;
        var prepared = setup.PreparedTarget;
        setup.ClearSecrets();
        await RunAsync(UiText.Get("Se verifică accesul la stație prin portal…"), async () =>
        {
            using var deadline = PortalReadDeadline();
            MeshCentralTarget? mesh = null;
            try
            {
                mesh = prepared ?? await MeshCentralTarget.ConnectAsync(device, folder, login.User, login.Password, otp, deadline.Token);
                var inventory = (await mesh.SendAsync(new("inventory"), deadline.Token)).Read<Inventory>();
                var link = PortalProfile.LinkFor(device);
                RegisterMeshDirectory(link);
                var old = _profiles.FirstOrDefault(profile => profile.Portal?.Link == link);
                var portal = old?.Portal ?? new PortalProfile(link, folder, inventory.Machine, DateTimeOffset.Now, []);
                var profile = new Profile($"Portal · {inventory.Machine}", "Portal", mesh)
                {
                    Portal = portal with { KitFolder = folder }
                };
                if (old is null) _profiles.Add(profile);
                else
                {
                    _changing = true;
                    _profiles[_profiles.IndexOf(old)] = profile;
                    _changing = false;
                    _inventories.Remove(old);
                    (old.Target as IDisposable)?.Dispose();
                }
                SetTarget(profile);
                AcceptInventory(inventory);
                try
                {
                    var scope = PortalCredentialStore.Scope(device);
                    RememberPortalLogin(scope, login, remember && string.IsNullOrWhiteSpace(otp));
                    if (remember && string.IsNullOrWhiteSpace(otp))
                    {
                        SetStatus(UiText.Get("Datele de acces sunt salvate în Windows pentru reconectarea automată la acest portal."));
                    }
                    else if (remember)
                    {
                        SetStatus(UiText.Get("Utilizatorul a fost reținut. Portalul a cerut autentificare în doi pași."));
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or ArgumentException)
                {
                    SetStatus(UiText.Get("Stația este conectată. Windows nu a putut salva datele de acces."), true);
                }
                ShowPage(0);
                if (selectPrinter is not null && saved?.Link == link) SelectPrinter(selectPrinter);
            }
            catch (Exception ex)
            {
                mesh?.Dispose();
                if (_windowLifetime.IsCancellationRequested) return;
                if (deadline.IsCancellationRequested)
                {
                    SetStatus(PortalReadTimeoutMessage, true);
                    return;
                }
                if (ex.Message.Contains(MeshCentralTarget.MissingKitCode, StringComparison.Ordinal))
                    SetPortalKitState(device, available: false);
                MessageBox.Show(this, UiText.Get(ex.Message), UiText.Get("Conectare prin portal · Diagnostic"), MessageBoxButton.OK, MessageBoxImage.Information);
                throw;
            }
        });
    }

    private void ConnectionModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized) UpdateConnectionMode();
    }

    private void UpdateConnectionMode()
    {
        var viaAgent = ConnectionMode.SelectedIndex == 2;
        EndpointLabel.Text = viaAgent ? UiText.Get("URL releu") : UiText.Get("Nume DNS al calculatorului");
        AccountLabel.Text = viaAgent ? UiText.Get("ID agent") : UiText.Get(@"Cont Windows (opțional, de exemplu DOMENIU\utilizator)");
        SecretLabel.Text = viaAgent ? UiText.Get("Cheie operator") : UiText.Get("Parolă (pentru contul introdus)");
        WinRmPortFields.Visibility = viaAgent ? Visibility.Collapsed : Visibility.Visible;
        TlsFields.Visibility = viaAgent ? Visibility.Visible : Visibility.Collapsed;
        WinRmPort.Text = ConnectionMode.SelectedIndex == 1 ? "5985" : "5986";
        ConnectionHelp.Text = ConnectionMode.SelectedIndex switch
        {
            0 => UiText.Get("Folosește un listener WinRM HTTPS configurat și un certificat de încredere."),
            1 => UiText.Get("Folosește numele DNS al unui calculator accesibil prin Kerberos."),
            _ => UiText.Get("Agentul trebuie să fie înscris și pornit pe calculatorul administrat.")
        };
        Endpoint.Clear();
        RemoteAccount.Clear();
        RemoteSecret.Clear();
        TlsFingerprint.Clear();
    }

    private async void ConnectClick(object sender, RoutedEventArgs e)
    {
        await RunAsync(UiText.Get("Se verifică legătura cu destinația…"), async () =>
        {
            var address = Endpoint.Text.Trim();
            var account = RemoteAccount.Text.Trim();
            var secret = RemoteSecret.Password;
            Profile profile;
            if (ConnectionMode.SelectedIndex == 2)
            {
                var fingerprint = TlsFingerprint.Text.Trim();
                profile = new($"Agent · {account}", "Agent", new RelayTarget(address, account, secret,
                    fingerprint.Length == 0 ? null : fingerprint));
            }
            else
            {
                if (!Regex.IsMatch(address, @"\A[A-Za-z0-9][A-Za-z0-9.-]{0,252}\z") ||
                    !int.TryParse(WinRmPort.Text, out var port) || port is < 1 or > 65535)
                    throw new ArgumentException(UiText.Get("Verifică numele DNS și portul WinRM."));
                if (account.Length == 0 && secret.Length > 0) throw new ArgumentException(UiText.Get("Introdu și numele contului Windows."));
                var kerberos = ConnectionMode.SelectedIndex == 1;
                profile = new(address, kerberos ? "WinRM Kerberos" : "WinRM HTTPS",
                    new WindowsTarget(new(address, port, kerberos, account, secret)));
            }
            var inventory = (await profile.Target!.SendAsync(new("inventory"))).Read<Inventory>();
            _profiles.Add(profile);
            SetTarget(profile);
            AcceptInventory(inventory);
            RemoteSecret.Clear();
            ShowPage(0);
        });
    }

    private void ElevateClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            if (Environment.GetCommandLineArgs().Contains("--demo")) start.Arguments = "--demo";
            using var elevated = Process.Start(start) ?? throw new InvalidOperationException(UiText.Get("Windows nu a pornit PrintControl ca administrator."));
            Close();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { SetStatus(UiText.Get("Pornirea ca administrator a fost anulată.")); }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private sealed record DiscoveredDriverResult(string[] Lines, string? PreparedDriver, string[]? CompatiblePortTypes,
        bool NeedsModel, string[]? ModelChoices, string? SupportPage, bool UseCanonSetup, string? SuggestedPort, string? BlockedPort);

    private sealed record CanonUsbResult(string Status, string[] Lines);
    private sealed record UsbDiscovery(UsbPrinter[] Devices);
    private sealed record UsbPrinter(string InstanceId, string? Model, string? Port)
    {
        public string Label => (string.IsNullOrWhiteSpace(Model) ? InstanceId : Model) +
            (string.IsNullOrWhiteSpace(Port) ? "" : $" · {Port}");
    }

    private sealed class Profile(string label, string mode, ITarget? target) : INotifyPropertyChanged
    {
        private PortalProfile? _portal;
        public string Label => Portal is { } portal ? $"Portal · {portal.MeshName ?? portal.Machine}" : label;
        public string Mode { get; } = mode;
        public ITarget? Target { get; set; } = target;
        public PortalProfile? Portal
        {
            get => _portal;
            set
            {
                if (_portal == value) return;
                _portal = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
            }
        }
        public string MeshState => Portal is { } portal ? PortalProfile.RowState(portal.AgentOnline, portal.VerifiedKit) : "";
        public string? MeshHint => Portal is { } portal ? PortalProfile.RowHint(portal.AgentOnline, portal.VerifiedKit) : null;
        public event PropertyChangedEventHandler? PropertyChanged;
        public string? PortalSyncIssue { get; set; }
        public HashSet<string> Printing { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public RecentPrints RecentPrints { get; } = new();
        public (string Name, string State, long Until)? TestNotice { get; set; }
        public string? TestState(string name) => TestNotice is { } notice && notice.Until > Environment.TickCount64 &&
            StringComparer.OrdinalIgnoreCase.Equals(name, notice.Name) ? notice.State : null;
        public DateTimeOffset? LastInventoryReadAt { get; set; }
        public (DateTimeOffset RetryAt, string Reason)? InventoryRefreshFailure { get; set; }
        public Dictionary<string, PrinterActivationNotice> SharedPrinterActivations { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> SharedPrinterRemovalNotices { get; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ReadingSharedPrinterSessions { get; set; }
        public DateTimeOffset NextSharedPrinterCheck { get; set; }
        public override string ToString() => Label;
    }

    private sealed record PrinterActivationNotice(bool Confirmed, string Message, string? QueueName = null);

    private sealed record PrinterRow(Profile Profile, Printer Printer, string Machine, DateTimeOffset? SavedAt,
        (string Names, int Count)? Users = null, bool RegistrationOnly = false, PrinterActivationNotice? Activation = null,
        string? RemovalNotice = null, bool Completed = false, string? TestState = null)
    {
        public string UserLabel => Users switch { null => UiText.Get("Necunoscut"), (_, 0) => UiText.Get("Niciunul"), (var names, _) => names };
        public string DisplayStatus => TestState is not null ? UiText.Get(TestState) :
            RegistrationOnly ? RemovalNotice is not null ? UiText.Get("Eliminare incompletă") :
            Activation?.Confirmed == true ? UiText.Get("Activare confirmată") :
            SavedAt is not null && Profile.Portal?.SharedPrinterConfirmations?.ContainsKey(Printer.Name) == true
                ? UiText.Get("Activare confirmată anterior") : UiText.Get("Conexiune înregistrată") :
            Completed ? UiText.Get("Imprimare finalizată") :
            SavedAt is null ? UiText.Get(Printer.DisplayStatus) :
            Profile.InventoryRefreshFailure is null ? UiText.Get("Inventar salvat") : UiText.Get("Ultima citire");
        public string StateColor => TestState is not null ? TestPage.Color(TestState) :
            RemovalNotice is not null ? "#A64920" : SavedAt is not null ? "#66758C" :
            Completed || RegistrationOnly && Activation?.Confirmed == true ? "#14785C" : Printer.StateColor;
        public string JobLabel => SavedAt is null ? Printer.JobLabel : "—";
    }
}
