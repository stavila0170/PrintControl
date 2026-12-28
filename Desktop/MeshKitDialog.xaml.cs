using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PrintControl;

public partial class MeshKitDialog : Window
{
    private readonly string _credentialTarget;
    private string? _savedLink;
    private Uri? _stationTerminal;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Stopwatch _installationClock = new();
    private readonly DispatcherTimer _waitingTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private TimeSpan? _replyDeadline;
    private MeshKitDownload? _download;
    private TimeSpan _lastDownloadAdvance;
    private Func<string, IProgress<MeshKitProgress>, CancellationToken, Task>? _remoteInstall;
    private bool _installing;

    internal bool SelectStationRequested { get; private set; }
    internal bool EditCredentialsRequested { get; private set; }
    internal bool SecondFactorRequired { get; private set; }
    internal bool Installed { get; private set; }
    internal string DriveLink
    {
        get => ArchiveLink.Text.Trim();
        set { if (value.Length > 0) ArchiveLink.Text = value; }
    }

    public MeshKitDialog() : this("PrintControl/MeshKit/LastDriveLink") { }

    internal MeshKitDialog(string credentialTarget)
    {
        _credentialTarget = credentialTarget;
        InitializeComponent();
        try
        {
            var blob = WindowsCredentialStore.Read(_credentialTarget);
            if (blob is not null)
            {
                try { _savedLink = Encoding.UTF8.GetString(blob); }
                finally { CryptographicOperations.ZeroMemory(blob); }
                _ = DriverPackage.DriveDownloadUri(_savedLink);
                ArchiveLink.Text = _savedLink;
                RememberLink.IsChecked = true;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException)
        {
            ShowResult(UiText.Get("Windows nu a putut încărca linkul salvat."), "StatusError");
        }
        RememberLink.Unchecked += (_, _) => ForgetLink();
        _waitingTimer.Tick += (_, _) => UpdateWaitingTime();
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _waitingTimer.Stop();
            _lifetime.Cancel();
        };
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_installing)
        {
            e.Cancel = true;
            return;
        }
        SaveRememberedLink();
    }

    internal void ForStation(MeshDevice device, string? name)
    {
        var node = Uri.EscapeDataString(device.NodeId.Split('/')[^1])
            .Replace("%24", "$", StringComparison.Ordinal).Replace("%40", "@", StringComparison.Ordinal);
        var query = $"node={node}&gotonode={node}&viewmode=12";
        if (device.Endpoint.Query.Length > 0) query += "&" + device.Endpoint.Query[1..];
        _stationTerminal = new UriBuilder(PortalProfile.LinkFor(device)) { Query = query }.Uri;
        var label = name ?? $"{device.Endpoint.Host} · {Uri.UnescapeDataString(node)[..8]}…";
        StationInfo.Text = UiText.Format($"Stație selectată: {label}");
        StationInfo.Visibility = Visibility.Visible;
        CopyCommand.Content = UiText.Get("Copiază și deschide Terminalul");
    }

    private string SaveRememberedLink()
    {
        var link = DriveLink;
        if (RememberLink.IsChecked != true || link.Length == 0 || link == _savedLink) return "";
        try
        {
            _ = DriverPackage.DriveDownloadUri(link);
            var blob = Encoding.UTF8.GetBytes(link);
            try { WindowsCredentialStore.Save(_credentialTarget, blob); }
            finally { CryptographicOperations.ZeroMemory(blob); }
            _savedLink = link;
            return "";
        }
        catch (InvalidDataException) { return ""; }
        catch (Exception ex) when (ex is Win32Exception or ArgumentException)
        {
            return UiText.Get(" Windows nu a putut reține linkul.");
        }
    }

    private void ForgetLink()
    {
        try
        {
            WindowsCredentialStore.Delete(_credentialTarget);
            _savedLink = null;
            ShowResult(UiText.Get("Linkul salvat a fost șters."));
        }
        catch (Win32Exception) { ShowResult(UiText.Get("Windows nu a putut șterge linkul salvat."), "StatusError"); }
    }

    internal void AllowRemoteInstall(Func<string, IProgress<MeshKitProgress>, CancellationToken, Task> install)
    {
        _remoteInstall = install;
        InstallDirect.Visibility = Visibility.Visible;
        InstallDirect.IsDefault = true;
        CopyCommand.IsDefault = false;
        InstallInstructions.Text = UiText.Get("Instalarea directă folosește PowerShell prin Run Commands, cu drepturile agentului Mesh.");
    }

    internal void OfferStationSelection()
    {
        InstallDirect.Content = UiText.Get("Alege stația pentru instalare");
        InstallDirect.Visibility = Visibility.Visible;
    }

    internal static string CommandFor(string shareLink) => MeshCentralTarget.KitInstallScript(shareLink);

    private async void InstallDirectClick(object sender, RoutedEventArgs e)
    {
        if (_remoteInstall is null)
        {
            SelectStationRequested = true;
            Close();
            return;
        }
        var link = ArchiveLink.Text.Trim();
        try { _ = DriverPackage.DriveDownloadUri(link); }
        catch (InvalidDataException ex) { ShowResult(UiText.Get(ex.Message), "StatusError"); return; }
        SetInstalling(true);
        EditMeshAccess.Visibility = Visibility.Collapsed;
        SecondFactorRequired = false;
        var saveNote = SaveRememberedLink();
        var progress = new Progress<MeshKitProgress>(status =>
        {
            if (_lifetime.IsCancellationRequested || !_installing) return;
            if (status.ReplyTimeout is { } timeout) _replyDeadline = _installationClock.Elapsed + timeout;
            if (status.Download is { } download) UpdateDownload(download);
            ShowResult(UiText.Get(status.Message), "StatusProgress");
            UpdateWaitingTime();
        });
        try
        {
            ShowResult(UiText.Get("Se pregătește instalarea prin Mesh…"), "StatusProgress");
            await _remoteInstall(link, progress, _lifetime.Token);
            if (!_lifetime.IsCancellationRequested)
            {
                Installed = true;
                ShowResult(UiText.Get("Stația a confirmat instalarea kitului.") + saveNote, "StatusSuccess");
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or
                                     IOException or Win32Exception or JsonException)
        {
            if (!_lifetime.IsCancellationRequested)
            {
                ShowResult(UiText.Get(ex.Message) + saveNote, "StatusError");
                SecondFactorRequired = ex.Message.Contains("[PC-AUTH-2FA]", StringComparison.Ordinal);
                var credentialsRejected = ex.Message.Contains("[PC-AUTH-CREDENTIALS]", StringComparison.Ordinal);
                if (credentialsRejected && _stationTerminal is not null)
                    Result.Text += Environment.NewLine + UiText.Get("Dacă portalul folosește SSO, alege «Copiază și deschide Terminalul» și autentifică-te în browser.");
                if (SecondFactorRequired || credentialsRejected ||
                    ex.Message == UiText.Get("Introdu datele contului tău în portal.") ||
                    ex.Message == "Reconectează stația la portal înainte de instalare.")
                    EditMeshAccess.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (!_lifetime.IsCancellationRequested) SetInstalling(false);
        }
    }

    private void ShowResult(string message, string? color = null)
    {
        Result.Text = message;
        if (color is null) Result.ClearValue(TextBlock.ForegroundProperty);
        else Result.SetResourceReference(TextBlock.ForegroundProperty, color);
        Result.FontWeight = color is not null ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void SetInstalling(bool installing)
    {
        _installing = installing;
        InstallDirect.IsEnabled = ArchiveLink.IsEnabled = RememberLink.IsEnabled =
            CopyCommand.IsEnabled = SaveScript.IsEnabled = CloseButton.IsEnabled = !installing;
        CloseButton.ToolTip = installing ? UiText.Get("Așteaptă rezultatul instalării pentru a închide fereastra.") : null;
        WaitingProgress.Visibility = installing ? Visibility.Visible : Visibility.Collapsed;
        if (installing)
        {
            _replyDeadline = null;
            _download = null;
            DownloadBar.Value = 0;
            DownloadBar.IsIndeterminate = true;
            DownloadInfo.Visibility = Visibility.Collapsed;
            _installationClock.Restart();
            UpdateWaitingTime();
            _waitingTimer.Start();
        }
        else
        {
            _installationClock.Stop();
            _waitingTimer.Stop();
        }
    }

    private void UpdateDownload(MeshKitDownload download)
    {
        if (_download is null || download.DownloadedBytes > _download.DownloadedBytes)
            _lastDownloadAdvance = _installationClock.Elapsed;
        _download = download;
        DownloadBar.IsIndeterminate = download.TotalBytes is null;
        if (download.TotalBytes is long total)
        {
            DownloadBar.Maximum = total;
            DownloadBar.Value = download.DownloadedBytes;
        }
        DownloadInfo.Visibility = Visibility.Visible;
    }

    private void UpdateWaitingTime()
    {
        var elapsed = _installationClock.Elapsed;
        if (_download is { } download)
        {
            const double bytesPerMiB = 1024 * 1024;
            var receivedMiB = download.DownloadedBytes / bytesPerMiB;
            DownloadInfo.Text = download.TotalBytes is long total
                ? UiText.Format($"Descărcat {receivedMiB:0.00} din {total / bytesPerMiB:0.00} MiB · {download.DownloadedBytes * 100 / total}%")
                : UiText.Format($"Descărcat {receivedMiB:0.00} MiB · Total necunoscut");
            if (!download.Complete)
            {
                var age = (elapsed - _lastDownloadAdvance).ToString(@"mm\:ss");
                DownloadInfo.Text += download.DownloadedBytes == 0
                    ? UiText.Format($" · Așteaptă primii octeți de {age}")
                    : UiText.Format($" · Ultima creștere raportată acum {age}");
            }
        }
        var elapsedLabel = elapsed.ToString(@"mm\:ss");
        if (_replyDeadline is not { } deadline)
        {
            WaitingTime.Text = UiText.Format($"Timp scurs {elapsedLabel}");
            return;
        }
        var secondsLeft = Math.Max(0, Math.Ceiling((deadline - elapsed).TotalSeconds));
        var remainingLabel = TimeSpan.FromSeconds(secondsLeft).ToString(@"mm\:ss");
        WaitingTime.Text = UiText.Format($"Timp scurs {elapsedLabel} · Limită răspuns Mesh {remainingLabel}");
    }

    private void EditMeshAccessClick(object sender, RoutedEventArgs e)
    {
        EditCredentialsRequested = true;
        Close();
    }

    private void CopyCommandClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(CommandFor(ArchiveLink.Text));
            ShowResult(UiText.Get("Comanda a fost copiată.") + SaveRememberedLink());
            if (_stationTerminal is not null)
            {
                try
                {
                    Process.Start(new ProcessStartInfo(_stationTerminal.AbsoluteUri) { UseShellExecute = true });
                    Result.Text += UiText.Get(" Lipește comanda în Terminalul PowerShell deschis în portal.");
                }
                catch (Win32Exception) { Result.Text += " Browserul nu a putut fi deschis."; }
            }
        }
        catch (InvalidDataException ex) { ShowResult(UiText.Get(ex.Message), "StatusError"); }
        catch (ExternalException) { ShowResult(UiText.Get("Clipboard-ul este ocupat. Poți salva scriptul ca fișier."), "StatusError"); }
    }

    private void SaveScriptClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var script = CommandFor(ArchiveLink.Text);
            var dialog = new SaveFileDialog { FileName = "Instaleaza-PrintControl-prin-Mesh.ps1", Filter = "PowerShell (*.ps1)|*.ps1" };
            if (dialog.ShowDialog(this) != true) return;
            File.WriteAllText(dialog.FileName, script);
            ShowResult(UiText.Get("Scriptul a fost salvat.") + SaveRememberedLink());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        { ShowResult(UiText.Get(ex.Message), "StatusError"); }
    }
}
