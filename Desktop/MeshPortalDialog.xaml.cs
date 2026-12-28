using System.Windows;
using System.ComponentModel;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Windows.Controls;

namespace PrintControl;

public partial class MeshPortalDialog : Window
{
    public MeshPortalDialog()
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height - 32;
        KitFolder.Text = PortalProfile.DefaultKitFolder;
        PortalUser.TextChanged += (_, _) => UpdateSavedPasswordHint();
        ContentRendered += LoadStationsOnOpen;
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _lookup?.Dispose();
        };
    }

    internal MeshPortalDialog(PortalProfile profile) : this()
    {
        DeviceLink.Text = profile.Link;
        KitFolder.Text = profile.KitFolder;
        _reconnectLink = profile.Link;
        _reconnectQuery = !string.IsNullOrWhiteSpace(profile.Dns) ? profile.Dns : profile.MeshName ?? profile.Machine;
        StationSearch.Text = _reconnectQuery;
        StationPicker.Visibility = Visibility.Visible;
        StationList.Visibility = Visibility.Collapsed;
        ContentRendered += (_, _) =>
        {
            if (PortalUser.Text.Length > 0) PortalPassword.Focus();
            else PortalUser.Focus();
        };
    }

    private Action<string>? _deleteCredential;
    private readonly string? _reconnectLink;
    private readonly string? _reconnectQuery;
    private Func<string, string?>? _readUser;
    private Func<MeshDevice, bool?>? _kitState;
    private string? _userScope;
    private string? _autofilledUser;
    private string? _savedCredentialUser;
    private Action<string, PortalCredential, bool>? _rememberLogin;
    private readonly CancellationTokenSource _lifetime = new();
    private Func<Uri, PortalCredential?>? _readCredential;
    private Func<Uri, string, string, string, CancellationToken, Task<MeshCentralTarget.PortalInventory>> _discover =
        MeshCentralTarget.DiscoverAsync;
    private MeshCentralTarget.PortalInventory? _lookup;
    private Login? _lookupLogin;
    private Login? _acceptedLogin;
    private string? _autofilledLink;
    private bool _filtering;
    private bool _loadingStations;
    private bool _directoryOnly;
    private bool _requireFreshPassword;
    private string _kitLink = "";

    private sealed record Login(Uri Endpoint, string User, string Password, string Otp);
    private sealed record StationChoice(MeshStation Station, bool? KitAvailable)
    {
        public string Label => Station.Name +
            (Station.Dns.Length == 0 || Station.Dns.Equals(Station.Name, StringComparison.OrdinalIgnoreCase)
                ? "" : $" ({Station.Dns})") + (Station.Online ? " · Online" : " · Offline");
        public string MeshState => PortalProfile.RowState(Station.Online, KitAvailable);
        public string MeshHint => PortalProfile.RowHint(Station.Online, KitAvailable);
    }

    internal void ConfigureLookup(string? lastLink, Func<Uri, PortalCredential?> readCredential,
        Func<Uri, string, string, string, CancellationToken, Task<MeshCentralTarget.PortalInventory>>? discover = null)
    {
        _readCredential = readCredential;
        if (discover is not null) _discover = discover;
        if (string.IsNullOrEmpty(DeviceLink.Text) && lastLink is not null)
            DeviceLink.Text = PortalProfile.AddressFor(MeshDevice.PortalEndpoint(lastLink));
    }

    internal void ConfigureDirectory(Func<MeshDevice, bool?> kitState, bool directoryOnly)
    {
        _kitState = kitState;
        _directoryOnly = directoryOnly;
        if (!directoryOnly) return;
        Title = UiText.Get("Actualizează lista Mesh");
        PortalDialogTitle.Text = Title;
        PortalHelp.Text = UiText.Get("Introdu adresa portalului și autentifică-te pentru a actualiza lista de calculatoare.");
        StationOptions.Visibility = ReadInventory.Visibility = Visibility.Collapsed;
        ReadInventory.IsDefault = false;
        ReadStations.Style = (Style)FindResource("Primary");
        ReadStations.IsDefault = true;
    }

    internal void ConfigureSavedUser(Func<string, string?> readUser, Action<string> deleteCredential,
        Action<string, PortalCredential, bool> rememberLogin)
    {
        _readUser = readUser;
        _deleteCredential = deleteCredential;
        _rememberLogin = rememberLogin;
        PopulatePortalUser();
    }

    private void PortalAddressChanged(object sender, RoutedEventArgs e) => PopulatePortalUser();

    internal void PrepareKitInstallation(string driveLink, bool editCredentials = false)
    {
        _kitLink = driveLink;
        PortalHelp.Text = UiText.Get("Alege stația, apoi apasă «Instalează kitul pe stația aleasă…».");
        _requireFreshPassword = editCredentials;
        UpdateSavedPasswordHint();
    }

    private void PopulatePortalUser()
    {
        if (_readUser is null) return;
        Uri? endpoint;
        try { endpoint = MeshDevice.PortalEndpoint(DeviceLink.Text); }
        catch (ArgumentException) { endpoint = null; }
        var scope = endpoint?.GetLeftPart(UriPartial.Path);
        if (_userScope == scope) return;
        if (_userScope is not null)
        {
            if (PortalUser.Text == _autofilledUser) PortalUser.Clear();
            PortalPassword.Clear();
            PortalOtp.Clear();
            SaveCredential.IsChecked = true;
            _requireFreshPassword = false;
        }
        _userScope = scope;
        _autofilledUser = null;
        _savedCredentialUser = null;
        ForgetCredential.Visibility = Visibility.Collapsed;
        UpdateSavedPasswordHint();
        if (scope is null || endpoint is null) return;
        try
        {
            var saved = _readCredential?.Invoke(endpoint);
            var lastUser = _readUser(scope);
            _savedCredentialUser = saved?.User;
            if (lastUser is not null || saved is not null) ForgetCredential.Visibility = Visibility.Visible;
            if (PortalUser.Text.Length == 0 && (lastUser ?? saved?.User) is { } user)
                PortalUser.Text = _autofilledUser = user;
        }
        catch (Exception ex) when (ex is Win32Exception or JsonException) { }
        UpdateSavedPasswordHint();
    }

    private void UpdateSavedPasswordHint() => PasswordSavedHint.Visibility =
        !_requireFreshPassword && _savedCredentialUser is not null &&
        string.Equals(PortalUser.Text.Trim(), _savedCredentialUser, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;

    public MeshDevice? Device { get; private set; }
    public string AgentFolder => KitFolder.Text.Trim();
    public string User => _acceptedLogin?.User ?? PortalUser.Text;
    public string Password => _acceptedLogin?.Password ?? PortalPassword.Password;
    public string Otp => _acceptedLogin?.Otp ?? PortalOtp.Password;
    internal MeshCentralTarget? PreparedTarget { get; private set; }
    internal IReadOnlyList<MeshStation>? DirectoryResult { get; private set; }
    internal Uri? AcceptedPortal => _acceptedLogin?.Endpoint;
    internal event Action<MeshDevice>? KitInstalled;
    internal bool RememberCredential => SaveCredential.IsChecked == true;
    internal void ClearSecrets()
    {
        PortalPassword.Clear();
        PortalOtp.Clear();
        _acceptedLogin = null;
        _lookupLogin = null;
    }

    private Login ReadLogin(Uri endpoint)
    {
        var user = PortalUser.Text.Trim();
        var password = PortalPassword.Password;
        var otp = PortalOtp.Password;
        if (!_requireFreshPassword && string.IsNullOrEmpty(password) && ReadSavedLogin(endpoint, user, otp) is { } saved)
            return saved;
        if (user.Length == 0 || string.IsNullOrEmpty(password))
            throw new ArgumentException(UiText.Get("Introdu datele contului tău în portal."));
        return new Login(endpoint, user, password, otp);
    }

    private Login? ReadSavedLogin(Uri endpoint, string user, string otp)
    {
        if (_readCredential?.Invoke(endpoint) is not { } saved ||
            (user.Length > 0 && !string.Equals(user, saved.User, StringComparison.OrdinalIgnoreCase)))
            return null;
        if (endpoint.Query.Length == 0)
        {
            endpoint = new UriBuilder(endpoint) { Query = saved.Query }.Uri;
        }
        return new Login(endpoint, saved.User, saved.Password, otp);
    }

    private async void LoadStationsOnOpen(object? sender, EventArgs e)
    {
        ContentRendered -= LoadStationsOnOpen;
        if (!_requireFreshPassword && !string.IsNullOrWhiteSpace(DeviceLink.Text))
            await ReadStationsAsync(useSavedLogin: true);
    }

    private async void ReadStationsClick(object sender, RoutedEventArgs e) => await ReadStationsAsync(useSavedLogin: false);

    private async Task ReadStationsAsync(bool useSavedLogin)
    {
        if (_loadingStations || _lifetime.IsCancellationRequested) return;
        try
        {
            var endpoint = MeshDevice.PortalEndpoint(DeviceLink.Text);
            var login = useSavedLogin ? ReadSavedLogin(endpoint, PortalUser.Text.Trim(), "") : ReadLogin(endpoint);
            if (login is null) return;
            SetStationLoading(true);
            _lookup?.Dispose();
            _lookup = null;
            _lookupLogin = null;
            StationList.Visibility = Visibility.Collapsed;
            ImportDirectory.Visibility = Visibility.Collapsed;
            StationPicker.Visibility = _reconnectLink is null ? Visibility.Collapsed : Visibility.Visible;
            FormError.Text = UiText.Get("Se citește lista calculatoarelor…");
            var lookup = await _discover(login.Endpoint, login.User, login.Password, login.Otp, _lifetime.Token);
            if (_lifetime.IsCancellationRequested) { lookup.Dispose(); return; }
            _lookup = lookup;
            _lookupLogin = login;
            if (_directoryOnly)
            {
                AcceptDirectory();
                return;
            }
            StationPicker.Visibility = Visibility.Visible;
            StationList.Visibility = Visibility.Visible;
            ImportDirectory.Visibility = _kitState is null ? Visibility.Collapsed : Visibility.Visible;
            ImportDirectory.IsEnabled = lookup.IsComplete;
            FilterStations();
            if (!useSavedLogin) RememberVerifiedLogin(login);
            StationSearch.Focus();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or WebSocketException or JsonException or System.IO.IOException or Win32Exception)
        {
            if (!_lifetime.IsCancellationRequested)
            {
                if (ex.Message.Contains("[PC-AUTH-CREDENTIALS]", StringComparison.Ordinal))
                {
                    _requireFreshPassword = true;
                    UpdateSavedPasswordHint();
                }
                FormError.Text = UiText.Get(ex.Message);
            }
        }
        finally { if (!_lifetime.IsCancellationRequested) SetStationLoading(false); }
    }

    private void RememberVerifiedLogin(Login login)
    {
        if (_rememberLogin is null) return;
        var remember = RememberCredential && string.IsNullOrWhiteSpace(login.Otp);
        try
        {
            _rememberLogin(login.Endpoint.GetLeftPart(UriPartial.Path), new(login.User, login.Password, login.Endpoint.Query), remember);
            ForgetCredential.Visibility = Visibility.Visible;
            if (!remember) return;
            _savedCredentialUser = login.User;
            _requireFreshPassword = false;
            UpdateSavedPasswordHint();
        }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException)
        {
            FormError.Text += " " + UiText.Get("Windows nu a putut salva datele de acces.");
        }
    }

    private void SetStationLoading(bool loading)
    {
        _loadingStations = loading;
        foreach (var control in new Control[] { ReadStations, ReadInventory, DeviceLink, PortalUser, PortalPassword,
                                                PortalOtp, SaveCredential, ForgetCredential, InstallKit })
            control.IsEnabled = !loading;
        ImportDirectory.IsEnabled = !loading && _lookup is { IsComplete: true };
    }

    private void InstallKitClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var device = MeshDevice.FromLink(DeviceLink.Text);
            if (device.Endpoint.Query.Length == 0 && _lookupLogin is { } lookup &&
                lookup.Endpoint.GetLeftPart(UriPartial.Path) == device.Endpoint.GetLeftPart(UriPartial.Path))
                device = device with { Endpoint = lookup.Endpoint };
            var station = (StationList.SelectedItem as StationChoice)?.Station;
            var dialog = new MeshKitDialog { Owner = this, DriveLink = _kitLink };
            dialog.ForStation(device, station?.Device.NodeId == device.NodeId ? station.Name : null);
            Login? successfulLogin = null;
            dialog.AllowRemoteInstall(async (driveLink, progress, token) =>
            {
                var login = ReadLogin(device.Endpoint);
                var destination = device with { Endpoint = login.Endpoint };
                if (_lookupLogin == login && _lookup is { IsConnected: true } inventory &&
                    inventory.Stations.Any(item => item.Device == destination))
                {
                    await inventory.InstallKitAsync(destination, driveLink, progress, token);
                }
                else
                {
                    using var target = await MeshCentralTarget.ConnectAsync(destination, PortalProfile.DefaultKitFolder,
                        login.User, login.Password, login.Otp, token);
                    await target.InstallKitAsync(driveLink, progress, token);
                }
                successfulLogin = login;
            });
            dialog.ShowDialog();
            _kitLink = dialog.DriveLink;
            if (dialog.Installed && successfulLogin is { } accepted)
            {
                _requireFreshPassword = false;
                KitInstalled?.Invoke(device with { Endpoint = accepted.Endpoint });
                RememberVerifiedLogin(accepted);
            }
            if (dialog.EditCredentialsRequested)
            {
                PortalOtp.Clear();
                if (dialog.SecondFactorRequired) PortalOtp.Focus();
                else
                {
                    _requireFreshPassword = true;
                    PortalPassword.Clear();
                    PortalPassword.Focus();
                    UpdateSavedPasswordHint();
                }
                FormError.Text = UiText.Get(dialog.SecondFactorRequired
                    ? "Introdu un cod nou în doi pași, apoi redeschide instalarea kitului."
                    : "Pentru instalarea directă, introdu datele acceptate de MeshCentral sau perechea unui token emis de portal.");
            }
        }
        catch (ArgumentException ex) { FormError.Text = UiText.Get(ex.Message); }
    }

    private void StationSearchChanged(object sender, TextChangedEventArgs e) => FilterStations();

    private void FilterStations()
    {
        if (_lookup is null) return;
        var query = StationSearch.Text.Trim();
        var matches = _lookup.Stations
            .Where(station => station.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                              station.Dns.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(station => new StationChoice(station, _kitState?.Invoke(station.Device)))
            .ToArray();
        _filtering = true;
        StationList.ItemsSource = matches;
        _filtering = false;
        var exact = matches.Where(choice => choice.Station.Name.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                                            choice.Station.Dns.Equals(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        var reconnect = string.Equals(query, _reconnectQuery, StringComparison.OrdinalIgnoreCase)
            ? matches.FirstOrDefault(choice => PortalProfile.LinkFor(choice.Station.Device) == _reconnectLink) : null;
        if (reconnect is not null)
            StationList.SelectedItem = reconnect;
        else if (query.Length > 0 && exact.Length == 1)
            StationList.SelectedItem = exact[0];
        else if (DeviceLink.Text == _autofilledLink && _lookupLogin is { } lookup)
        {
            DeviceLink.Text = PortalProfile.AddressFor(lookup.Endpoint, keepKey: true);
            _autofilledLink = null;
        }
        FormError.Text = matches.Length == 0 ? UiText.Get("Nu s-au găsit calculatoare.") :
            UiText.Format($"{matches.Length} din {_lookup.Stations.Count} calculatoare. Alege stația dorită.");
        if (!_lookup.IsComplete)
            FormError.Text += UiText.Get(" Portalul a trimis o listă incompletă. Importul este indisponibil.");
    }

    private void ImportDirectoryClick(object sender, RoutedEventArgs e) => AcceptDirectory();

    private void AcceptDirectory()
    {
        if (_lookup is not { IsComplete: true } inventory || _lookupLogin is not { } login)
        {
            FormError.Text = UiText.Get("Portalul a trimis o listă incompletă. Lista din PrintControl a fost păstrată.");
            return;
        }
        DirectoryResult = inventory.Stations;
        _acceptedLogin = login;
        DialogResult = true;
    }

    private void StationSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_filtering || StationList.SelectedItem is not StationChoice choice) return;
        var device = choice.Station.Device;
        var query = "gotonode=" + Uri.EscapeDataString(device.NodeId);
        if (device.Endpoint.Query.Length > 0) query += "&" + device.Endpoint.Query[1..];
        DeviceLink.Text = _autofilledLink = new UriBuilder(PortalProfile.LinkFor(device)) { Query = query }.Uri.AbsoluteUri;
    }

    private void Accept(object sender, RoutedEventArgs e)
    {
        try
        {
            var device = MeshDevice.FromLink(DeviceLink.Text);
            var login = ReadLogin(device.Endpoint);
            device = device with { Endpoint = login.Endpoint };
            if (_lookupLogin == login)
                PreparedTarget = _lookup?.TakeTarget(device, AgentFolder);
            _acceptedLogin = login;
            Device = device;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or Win32Exception) { FormError.Text = UiText.Get(ex.Message); }
    }

    private void ForgetCredentialClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_userScope is not { } scope) return;
            _deleteCredential?.Invoke(scope);
            if (PortalUser.Text == _autofilledUser) PortalUser.Clear();
            _autofilledUser = null;
            _savedCredentialUser = null;
            UpdateSavedPasswordHint();
            PortalPassword.Clear();
            PortalOtp.Clear();
            _lookup?.Dispose();
            _lookup = null;
            _lookupLogin = null;
            StationPicker.Visibility = Visibility.Collapsed;
            ForgetCredential.Visibility = Visibility.Collapsed;
            SaveCredential.IsChecked = false;
            FormError.Text = UiText.Get("Datele de acces au fost șterse de pe acest PC.");
        }
        catch (Win32Exception)
        {
            FormError.Text = UiText.Get("Windows nu a putut șterge datele de acces salvate.");
        }
    }
}
