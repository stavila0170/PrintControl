using System.IO.Compression;
using System.Net.WebSockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrintControl;

public sealed record MeshDevice(Uri Endpoint, string NodeId)
{
    public static MeshDevice FromLink(string link)
    {
        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.UserInfo.Length != 0 || string.IsNullOrEmpty(url.Host))
            throw new ArgumentException("Introdu linkul HTTPS al fișei calculatorului din portal.");
        var query = url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2)).Where(part => part.Length == 2)
            .ToLookup(part => part[0], part => Uri.UnescapeDataString(part[1]), StringComparer.OrdinalIgnoreCase);
        var ids = query["gotonode"].Concat(query["nodeid"]).Concat(query["node"]).Distinct().ToArray();
        if (ids.Length != 1 || !ValidNode(ids[0]))
            throw new ArgumentException("Linkul trebuie să identifice o singură stație din portal. Deschide fișa stației și copiază adresa completă.");
        return new MeshDevice(PortalEndpoint(url), ids[0]);
    }

    public static Uri PortalEndpoint(string address)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            url.UserInfo.Length != 0 || string.IsNullOrEmpty(url.Host))
            throw new ArgumentException("Introdu adresa HTTPS a portalului MeshCentral.");
        return PortalEndpoint(url);
    }

    private static Uri PortalEndpoint(Uri url)
    {
        var path = url.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/control.ashx", StringComparison.Ordinal))
            path += "/control.ashx";
        var key = url.Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2))
            .FirstOrDefault(part => part.Length == 2 && part[0].Equals("key", StringComparison.OrdinalIgnoreCase));
        return new UriBuilder(url)
        {
            Scheme = "wss", Path = path, Fragment = "",
            Query = key is null ? "" : "key=" + Uri.EscapeDataString(Uri.UnescapeDataString(key[1]))
        }.Uri;
    }

    internal static bool ValidNode(string node) =>
        Regex.IsMatch(node, @"\A(?:node/[A-Za-z0-9._-]*/)?[A-Za-z0-9+@_$=-]{8,128}\z");
}

public sealed record MeshStation(MeshDevice Device, string Name, string Dns, bool Online);

public sealed partial class MeshCentralTarget : ITarget, IDisposable
{
    public const string MissingKitCode = "PC-KIT-MISSING";
    private readonly ClientWebSocket _socket;
    private readonly HttpMessageInvoker _http;
    private readonly MeshDevice _device;
    private readonly string _kitFolder;
    private readonly string? _domain;
    private readonly SemaphoreSlim _gate = new(1);
    private string? _machine;

    public bool IsConnected => _socket.State == WebSocketState.Open;

    private MeshCentralTarget(ClientWebSocket socket, HttpMessageInvoker http, MeshDevice device, string kitFolder, string? domain)
    {
        _socket = socket;
        _http = http;
        _device = device;
        _kitFolder = kitFolder;
        _domain = domain;
    }

    public static Task<MeshCentralTarget> ConnectAsync(MeshDevice device, string folder, string user, string password, string otp) =>
        ConnectAsync(device, folder, user, password, otp, CancellationToken.None);

    public static async Task<MeshCentralTarget> ConnectAsync(MeshDevice device, string folder, string user, string password, string otp,
        CancellationToken cancellationToken)
    {
        if (!MeshDevice.ValidNode(device.NodeId))
            throw new ArgumentException("Fișa calculatorului conține o destinație invalidă.");
        folder = ValidFolder(folder);
        var (socket, http, domain) = await OpenSessionAsync(device.Endpoint, user, password, otp, cancellationToken);
        return new MeshCentralTarget(socket, http, device, folder, domain);
    }

    private static string ValidFolder(string folder)
    {
        folder = folder.Trim();
        if (!Regex.IsMatch(folder, @"\A[A-Za-z]:\\[^\r\n\x00]+\z") || folder.Length > 230 ||
            folder.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new ArgumentException("Indică folderul local al kitului Transport de pe calculatorul administrat.");
        return Path.GetFullPath(folder);
    }

    public sealed class PortalInventory : IDisposable
    {
        private (ClientWebSocket Socket, HttpMessageInvoker Http, string? Domain)? _session;
        public IReadOnlyList<MeshStation> Stations { get; }
        public bool IsComplete { get; internal init; } = true;
        public bool IsConnected => _session?.Socket.State == WebSocketState.Open;

        public Task<string> UpdateExistingMonitorAsync(MeshStation station, CancellationToken token)
        {
            if (!IsComplete || !station.Online || !Stations.Contains(station) || _session is not { } session)
                throw new InvalidOperationException();
            return MeshCommandChannel.UpdateExistingMonitorAsync(session.Socket, station.Device.NodeId, token);
        }

        internal PortalInventory(ClientWebSocket socket, HttpMessageInvoker http, MeshStation[] stations)
            : this(socket, http, stations, null) { }

        internal PortalInventory(ClientWebSocket socket, HttpMessageInvoker http, MeshStation[] stations, string? domain)
        {
            _session = (socket, http, domain);
            Stations = Array.AsReadOnly(stations);
        }

        public MeshCentralTarget? TakeTarget(MeshDevice device, string folder)
        {
            if (_session is not { } session || !Stations.Any(station => station.Device == device))
                return null;
            var target = new MeshCentralTarget(session.Socket, session.Http, device, ValidFolder(folder), session.Domain);
            _session = null;
            return target;
        }

        public async Task InstallKitAsync(MeshDevice device, string driveLink, IProgress<MeshKitProgress> progress,
            CancellationToken cancellationToken)
        {
            if (_session is not { } session || !Stations.Any(station => station.Device == device))
                throw new InvalidOperationException("Alege stația din inventarul portalului conectat.");
            await InstallCheckedKitAsync(session.Socket, device.NodeId, driveLink, progress, cancellationToken);
        }

        public void Dispose()
        {
            if (_session is not { } session) return;
            _session = null;
            session.Socket.Dispose();
            session.Http.Dispose();
        }
    }

    public static async Task<PortalInventory> DiscoverAsync(Uri endpoint, string user, string password, string otp,
        CancellationToken cancellationToken)
    {
        var (socket, http, domain) = await OpenSessionAsync(endpoint, user, password, otp, cancellationToken);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var (stations, complete) = await MeshCommandChannel.ReadDirectoryAsync(socket, endpoint, deadline.Token);
            return new PortalInventory(socket, http, stations, domain) { IsComplete = complete };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            http.Dispose();
            throw new InvalidOperationException("Portalul nu a răspuns la citirea listei în 20 de secunde.");
        }
        catch
        {
            socket.Dispose();
            http.Dispose();
            throw;
        }
    }

    private static async Task<(ClientWebSocket, HttpMessageInvoker, string?)> OpenSessionAsync(Uri endpoint,
        string user, string password, string otp, CancellationToken cancellationToken)
    {
        if (endpoint.Scheme != "wss" || endpoint.UserInfo.Length != 0 ||
            !endpoint.AbsolutePath.EndsWith("/control.ashx", StringComparison.Ordinal))
            throw new ArgumentException("Adresa de control a portalului este invalidă.");
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password))
            throw new ArgumentException("Introdu utilizatorul și parola sau perechea de autentificare emisă de portal.");

        var socket = new ClientWebSocket();
        var http = new HttpMessageInvoker(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        try
        {
            var header = $"{Base64(user.Trim())},{Base64(password)}";
            if (!string.IsNullOrWhiteSpace(otp)) header += "," + Base64(otp.Trim());
            socket.Options.SetRequestHeader("x-meshauth", header);
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
            socket.Options.CollectHttpResponseDetails = true;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                try { await socket.ConnectAsync(endpoint, http, deadline.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException("Conexiunea HTTPS cu portalul a depășit timpul de 15 secunde. [PC-HTTPS-TIMEOUT]");
                }
                catch (WebSocketException ex)
                {
                    var status = (int)socket.HttpStatusCode;
                    var message = status switch
                    {
                        401 => "Portalul cere o autentificare acceptată pentru aplicații.",
                        403 => "Portalul sau proxy-ul acestuia a refuzat conexiunea WebSocket.",
                        404 => "Adresa de control nu a fost găsită. Verifică linkul complet al fișei din portal.",
                        502 or 503 or 504 => "Portalul sau proxy-ul acestuia nu a putut stabili conexiunea WebSocket.",
                        >= 300 and < 400 => "Portalul a redirecționat conectarea. Verifică adresa fișei și metoda de autentificare.",
                        _ => "Nu s-a putut deschide conexiunea WebSocket securizată către portal."
                    };
                    var code = status is > 0 and not 101 ? $"HTTP-{status}" : ex.WebSocketErrorCode.ToString();
                    throw new InvalidOperationException($"{message} [PC-HTTPS-{code}]", ex);
                }
            }
            string? domain;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                try { domain = await MeshCommandChannel.WaitForLoginAsync(socket, deadline.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException("Conexiunea s-a deschis, dar portalul nu a confirmat autentificarea. [PC-AUTH-TIMEOUT]");
                }
                catch (WebSocketException ex)
                {
                    throw new InvalidOperationException(
                        MeshCommandChannel.SocketFailure(socket, ex, "AUTH", "înainte de confirmarea autentificării"), ex);
                }
            }
            return (socket, http, domain);
        }
        catch
        {
            socket.Dispose();
            http.Dispose();
            throw;
        }
    }

    public Task<Reply> SendAsync(PrintRequest request, CancellationToken cancellationToken = default)
        => ExchangeAsync(request, null, cancellationToken);

    public Task<Reply> DiscoverUsbPrintersAsync(CancellationToken cancellationToken) =>
        SendAsync(new(WindowsTarget.DiscoverUsb), cancellationToken);

    public static string KitInstallScript(string driveLink) => KitInstallScript(driveLink, null);

    internal static string KitInstallScript(string driveLink, Guid? progressId)
    {
        var url = DriverPackage.DriveDownloadUri(driveLink.Trim()).AbsoluteUri.Replace("'", "''");
        using var script = typeof(MeshCentralTarget).Assembly.GetManifestResourceStream("PrintControl.InstallKitFromDrive.ps1")!;
        using var reader = new StreamReader(script);
        return reader.ReadToEnd()
            .Replace("__DRIVE_DOWNLOAD_URL__", $"'{url}'", StringComparison.Ordinal)
            .Replace("__MESH_PROGRESS_ARGUMENT__", progressId is Guid id ? $" -ProgressId '{id:N}'" : "", StringComparison.Ordinal);
    }

    public async Task InstallKitAsync(string driveLink, IProgress<MeshKitProgress> progress, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try { await InstallCheckedKitAsync(_socket, _device.NodeId, driveLink, progress, cancellationToken); }
        finally { _gate.Release(); }
    }

    private static async Task InstallCheckedKitAsync(WebSocket socket, string nodeId, string driveLink,
        IProgress<MeshKitProgress> progress, CancellationToken cancellationToken)
    {
        if (socket.State != WebSocketState.Open)
            throw new InvalidOperationException("Reconectează stația la portal înainte de instalare.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var agentReady = false;
        try
        {
            var agentTimeout = TimeSpan.FromSeconds(15);
            deadline.CancelAfter(agentTimeout);
            progress.Report(new("Se verifică dacă agentul Mesh poate rula PowerShell…", agentTimeout));
            await MeshCommandChannel.CheckKitAgentAsync(socket, nodeId, deadline.Token);
            agentReady = true;
            var installationTimeout = TimeSpan.FromMinutes(6);
            deadline.CancelAfter(installationTimeout);
            progress.Report(new("Agentul a răspuns. Se așteaptă rezultatul instalării kitului…", installationTimeout));
            await MeshCommandChannel.InstallKitAsync(socket, nodeId, driveLink, progress, deadline.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Abort();
            throw new InvalidOperationException(agentReady
                ? "Agentul nu a returnat rezultatul în 6 minute. Verifică starea kitului înainte de a repeta."
                : "Agentul Mesh nu a răspuns la verificarea PowerShell în 15 secunde. " +
                  "Dacă o încercare anterioară a rămas blocată, repornește serviciul Mesh Agent pe stație.");
        }
        catch (WebSocketException ex)
        {
            var message = MeshCommandChannel.SocketFailure(socket, ex, "KIT", "în timpul instalării kitului");
            socket.Abort();
            throw new InvalidOperationException(message, ex);
        }
    }

    public async Task<Reply> ExchangeAsync(PrintRequest request, TerminalDriverSource? source = null, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_socket.State != WebSocketState.Open)
                return Reply.Fail("Conexiunea cu portalul s-a închis. Reconectează calculatorul din Conexiuni.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(request.Op switch
            {
                "inventory" => TimeSpan.FromSeconds(45),
                NetworkPrinting.Probe => TimeSpan.FromSeconds(35),
                WindowsTarget.DiscoverUsb => TimeSpan.FromSeconds(25),
                "usbList" or "usbEnable" or "usbDisable" or "usbRestart" or "usbCycle" => TimeSpan.FromSeconds(60),
                SharedPrinting.DiagnoseConnection => TimeSpan.FromSeconds(50),
                SharedPrinting.ResolveDriverPackage or SharedPrinting.CheckDriverPackage => TimeSpan.FromSeconds(25),
                SharedPrinting.SessionConnections => TimeSpan.FromSeconds(35),
                SharedPrinting.RemoveConnection => TimeSpan.FromSeconds(85),
                SharedPrinting.Activate when request.DriverPackage is not null => TimeSpan.FromSeconds(85),
                SharedPrinting.Connect when request.DriverPackage is not null => TimeSpan.FromSeconds(120),
                SharedPrinting.SessionTest or SharedPrinting.SessionJobs or SharedPrinting.SessionPause or
                    SharedPrinting.SessionResume or SharedPrinting.SessionCancelJob => TimeSpan.FromSeconds(65),
                "install" => TimeSpan.FromMinutes(source is null ? 7 : 21),
                SharedPrinting.PrepareDriver => TimeSpan.FromMinutes(5),
                TerminalBridge.InspectPackage => TimeSpan.FromMinutes(3),
                _ => TimeSpan.FromMinutes(4)
            });
            if (source is null && WindowsTarget.ValidUsb(request))
                return await MeshCommandChannel.UsbAsync(_socket, _device.NodeId, _machine, request, deadline.Token);
            if (request.Op == WindowsTarget.DiscoverUsb)
            {
                if (source is not null || request != new PrintRequest(WindowsTarget.DiscoverUsb))
                    return Reply.Fail("Cerere de detectare USB invalidă.");
                return await MeshCommandChannel.RunPrintWorkerAsync(_socket, _device.NodeId, _machine, request, deadline.Token);
            }
            if (SharedPrinting.IsOperation(request.Op))
            {
                if (request.Op == SharedPrinting.Connect) request = request with { All = true };
                if (source is not null || !SharedPrinting.Valid(request)) return Reply.Fail("Cerere de imprimare partajată invalidă.");
                return await MeshCommandChannel.SharedPrintingAsync(_socket, _device.NodeId, _machine, request, deadline.Token);
            }
            if (NetworkPrinting.IsOperation(request.Op))
            {
                if (source is not null || !NetworkPrinting.Valid(request)) return Reply.Fail("Cerere de instalare prin IP invalidă.");
                return await MeshCommandChannel.NetworkPrinterAsync(_socket, _device.NodeId, _machine, request, deadline.Token);
            }
            var command = TerminalBridge.Command(_machine, request, source);
            var result = await MeshCommandChannel.PrintAsync(_socket, _device.NodeId, _kitFolder, command, deadline.Token, _historyRevision);
            if (result.Reply.Ok) _machine ??= result.Machine;
            return result.Reply;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _socket.Abort();
            return Reply.Fail("Portalul nu a returnat răspunsul în timpul alocat. Dacă ai cerut o modificare, verifică starea înainte de a o repeta.");
        }
        catch (WebSocketException ex)
        {
            var message = MeshCommandChannel.SocketFailure(_socket, ex, "CMD", "în timpul cererii către calculator");
            _socket.Abort();
            return Reply.Fail(message);
        }
        finally { _gate.Release(); }
    }

    public bool SameNodeAs(MeshCentralTarget other) =>
        string.Equals(_device.NodeId.Split('/')[^1], other._device.NodeId.Split('/')[^1], StringComparison.Ordinal) &&
        Uri.Compare(_device.Endpoint, other._device.Endpoint, UriComponents.HttpRequestUrl & ~UriComponents.Query,
            UriFormat.UriEscaped, StringComparison.Ordinal) == 0;

    internal async Task<Reply> SendDriverTransferAsync(DriverTransferRequest request, CancellationToken cancellationToken,
        Action<MeshFilesAuthorization>? authorizeFiles = null)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!IsConnected) return Reply.Fail("Reconectează stația la portalul Mesh pentru a transfera driverul.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(request.Step is "export" or "install" or "installFiles"
                ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(25));
            return await MeshCommandChannel.DriverTransferAsync(_socket, _device.NodeId, _machine, request, deadline.Token, authorizeFiles);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _socket.Abort();
            return Reply.Fail("Agentul Mesh nu a confirmat etapa de transfer a driverului în timpul alocat.");
        }
        catch (WebSocketException ex)
        {
            var message = MeshCommandChannel.SocketFailure(_socket, ex, "DRIVER-TRANSFER", "în timpul transferului driverului");
            _socket.Abort();
            return Reply.Fail(message);
        }
        finally { _gate.Release(); }
    }

    internal async Task<MeshDriverFiles> OpenDriverFilesAsync(MeshFilesAuthorization authorization, CancellationToken token)
    {
        var node = _device.NodeId.Contains('/') ? _device.NodeId : _domain is null ? "" : $"node/{_domain}/{_device.NodeId}";
        if (!MeshDevice.ValidNode(node) || !node.StartsWith("node/", StringComparison.Ordinal))
            throw new InvalidOperationException("Portalul nu a identificat domeniul calculatorului pentru transferul de fișiere.");
        var id = Guid.NewGuid().ToString("N");
        var endpoint = _device.Endpoint;
        var path = endpoint.AbsolutePath[..^"control.ashx".Length] + "meshrelay.ashx";
        var route = $"p=5&nodeid={Uri.EscapeDataString(node)}&id={id}";
        var browser = new UriBuilder(endpoint)
        {
            Path = path,
            Query = $"browser=1&{route}&auth={Uri.EscapeDataString(authorization.Browser)}" +
                (endpoint.Query.Length > 1 ? $"&{endpoint.Query[1..]}" : "")
        };
        var command = JsonSerializer.SerializeToUtf8Bytes(new
        {
            action = "msg", type = "tunnel", nodeid = node, usage = 5,
            value = $"*{path}?{route}&rauth={Uri.EscapeDataString(authorization.Agent)}", responseid = id
        });
        await _gate.WaitAsync(token);
        try { await _socket.SendAsync(command.AsMemory(), WebSocketMessageType.Text, true, token); }
        finally { _gate.Release(); }
        return await MeshDriverFiles.ConnectAsync(browser.Uri, _http, token);
    }

    public void Dispose()
    {
        _socket.Dispose();
        _http.Dispose();
    }

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
}

public static partial class MeshCommandChannel
{
    private const int MaxMessage = 5 * 1024 * 1024;
    private const int MaxCommand = 65_535;
    private static readonly Lazy<string> PrinterWorkerSource = new(() => CompressedPowerShell(WindowsTarget.Worker));
    private static readonly Lazy<string> SharedPrinterSource = new(() => CompressedPowerShell(SharedPrinting.Script));
    private static readonly Lazy<string> NetworkPrinterSource = new(() => CompressedPowerShell(NetworkPrinting.Script));
    private static readonly Lazy<string> DriverTransferBlockSource = new(() => CompressedPowerShell(
        WindowsTarget.Resource("RunDriverTransferBlocks.ps1").Replace("# PRINTCONTROL_DRIVER_TRANSFER",
            WindowsTarget.Resource("DriverTransferStorage.ps1"), StringComparison.Ordinal)));
    private static readonly JsonSerializerOptions ScriptPayloadJson = new(Protocol.Json)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<MeshStation[]> DevicesAsync(WebSocket socket, Uri endpoint, CancellationToken token) =>
        (await ReadDirectoryAsync(socket, endpoint, token)).Stations;

    internal static async Task<(MeshStation[] Stations, bool Complete)> ReadDirectoryAsync(
        WebSocket socket, Uri endpoint, CancellationToken token)
    {
        var id = Guid.NewGuid().ToString("N");
        var request = JsonSerializer.SerializeToUtf8Bytes(new { action = "nodes", responseid = id });
        await socket.SendAsync(request.AsMemory(), WebSocketMessageType.Text, true, token);
        var buffer = new byte[8192];
        using var data = new MemoryStream();
        while (true)
        {
            using var document = await ReceiveAsync(socket, buffer, data, token);
            var root = document.RootElement;
            var action = Property(root, "action");
            await HandleControlAsync(socket, root, action, token);
            if (action != "nodes" || Property(root, "responseid") != id) continue;
            if (Property(root, "result") is { } result && !result.Equals("ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Portalul a refuzat inventarul calculatoarelor.");
            if (!root.TryGetProperty("nodes", out var groups) || groups.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Portalul nu a returnat o listă de calculatoare.");
            var stations = new Dictionary<string, MeshStation>(StringComparer.Ordinal);
            var complete = true;
            foreach (var group in groups.EnumerateObject())
            {
                if (group.Value.ValueKind != JsonValueKind.Array) { complete = false; continue; }
                foreach (var device in group.Value.EnumerateArray())
                {
                    if (device.ValueKind != JsonValueKind.Object) { complete = false; continue; }
                    var fullId = Property(device, "_id");
                    if (fullId is null || !fullId.StartsWith("node/", StringComparison.Ordinal) || !MeshDevice.ValidNode(fullId))
                    { complete = false; continue; }
                    var node = fullId.Split('/')[2];
                    var dns = Property(device, "rname") ?? "";
                    var name = Property(device, "name");
                    if (string.IsNullOrWhiteSpace(name)) name = dns;
                    if (string.IsNullOrWhiteSpace(name)) name = node;
                    var online = device.TryGetProperty("conn", out var connected) && connected.ValueKind == JsonValueKind.Number &&
                        connected.TryGetInt32(out var flags) && (flags & 1) != 0;
                    stations.TryAdd(node, new MeshStation(new MeshDevice(endpoint, node), name, dns, online));
                }
            }
            return (stations.Values.OrderBy(station => station.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(station => station.Dns, StringComparer.OrdinalIgnoreCase).ToArray(), complete);
        }
    }

    public static async Task<string?> WaitForLoginAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[8192];
        using var data = new MemoryStream();
        string? domain = null;
        while (true)
        {
            using var document = await ReceiveAsync(socket, buffer, data, token);
            var root = document.RootElement;
            var action = Property(root, "action");
            await HandleControlAsync(socket, root, action, token);
            if (action == "serverinfo" && root.TryGetProperty("serverinfo", out var info) && info.ValueKind == JsonValueKind.Object)
                domain = Property(info, "domain");
            if (action == "userinfo" && root.TryGetProperty("userinfo", out var user) && user.ValueKind == JsonValueKind.Object)
                return domain;
        }
    }

    public static async Task<TerminalReply> PrintAsync(WebSocket socket, string nodeId, string kitFolder,
        TerminalCommand command, CancellationToken token, long historyRevision = 0)
    {
        var code = TerminalBridge.EncodeCommand(command);
        var path = Path.Combine(kitFolder, "PrintControl-Terminal.cmd").Replace("'", "''");
        var id = command.Id.ToString("N");
        var runKit = $"& '{path}' executa '{code}'";
        var userMarker = $"PRINTCONTROL-USERS-{id}:";
        var registryMarker = $"PRINTCONTROL-PRINT-REGISTRY-{id}:";
        var historyMarker = $"PRINTCONTROL-HISTORY-{id}:";
        var script = command.Request.Op == "inventory"
            ? WindowsTarget.ActiveUserLookup + "\n$activeUsers = Get-PrintControlActiveUsers\n" +
                $"if ($null -ne $activeUsers) {{ '{userMarker}' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(" +
                "(ConvertTo-Json -InputObject $activeUsers -Compress))) }\n" + WindowsTarget.PrinterRegistry +
                "\n$printRegistry = @{ Shares = (Get-PrintControlShareNames); Connections = (Get-PrintControlRegisteredConnections) }\n" +
                $"'{registryMarker}' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(" +
                "(ConvertTo-Json -InputObject $printRegistry -Depth 4 -Compress)))\n" +
                MonitorInventoryScript(kitFolder, historyMarker, historyRevision) + "\n" + runKit
            : runKit;
        var runner = $"if (Test-Path -LiteralPath '{path}' -PathType Leaf) {{ {script} }} " +
            $"else {{ '{MeshCentralTarget.MissingKitCode}' }}";
        if (command.Request.Op == "inventory") runner = PowerShellStdinBlock(runner);
        var result = await RunPowerShellAsync(socket, nodeId, runner, id, token);
        if (result.Trim() == MeshCentralTarget.MissingKitCode)
            throw new InvalidOperationException($"Kitul PrintControl lipsește din folderul configurat. [{MeshCentralTarget.MissingKitCode}]");
        if (result.Contains("PRINTCONTROL-BEGIN", StringComparison.Ordinal))
        {
            var reply = TerminalBridge.ReadReply(result, command);
            if (command.Request.Op != "inventory" || !reply.Reply.Ok) return reply;
            var users = ReadInventoryAddon<string[]>(result, userMarker);
            var registry = ReadInventoryAddon<PrinterRegistrySnapshot>(result, registryMarker);
            var monitor = ReadMonitor(result, historyMarker);
            if (users is null && registry is null && monitor is null) return reply;
            var inventory = reply.Reply.Read<Inventory>();
            var shares = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var share in registry?.Shares ?? [])
                if (!string.IsNullOrWhiteSpace(share?.Name) && !string.IsNullOrWhiteSpace(share.ShareName))
                    shares.TryAdd(share.Name, share.ShareName);
            inventory = inventory with
            {
                ActiveUsers = users ?? inventory.ActiveUsers,
                Monitor = monitor,
                RegisteredConnections = registry?.Connections ?? inventory.RegisteredConnections,
                Printers = shares.Count == 0 ? inventory.Printers : inventory.Printers.Select(printer =>
                    printer.Shared && string.IsNullOrWhiteSpace(printer.ShareName) && shares.TryGetValue(printer.Name, out var shareName)
                        ? printer with { ShareName = shareName }
                        : printer).ToArray()
            };
            return reply with { Reply = reply.Reply with { Data = JsonSerializer.SerializeToElement(inventory, Protocol.Json) } };
        }
        throw CommandFailure(result, "Comanda a rulat fără un bloc PrintControl valid. Verifică instalarea kitului și calea indicată pe PC-ul administrat.");
    }

    private sealed record PrinterRegistrySnapshot(SharedPrinter[]? Shares, string[]? Connections);

    private static T? ReadInventoryAddon<T>(string result, string marker) where T : class
    {
        var line = result.Split('\n').FirstOrDefault(value => value.StartsWith(marker, StringComparison.Ordinal));
        if (line is null || line.Length > 128 * 1024) return null;
        try { return JsonSerializer.Deserialize<T>(Convert.FromBase64String(line[marker.Length..].Trim()), Protocol.Json); }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }

    public static async Task<Reply> SharedPrintingAsync(WebSocket socket, string nodeId, string? machine,
        PrintRequest request, CancellationToken token)
    {
        if (!SharedPrinting.Valid(request)) return Reply.Fail("Cerere de imprimare partajată invalidă.");
        if (request.Op == SharedPrinting.Connect) request = request with { All = true };
        var source = request.Op == SharedPrinting.PrepareDriver
            ? PrinterWorkerSource.Value
            : SharedPrinterSource.Value;
        return await RunPrinterScriptAsync(socket, nodeId, machine, request, source, token);
    }

    internal static Task<Reply> DriverTransferAsync(WebSocket socket, string nodeId, string? machine,
        DriverTransferRequest request, CancellationToken token, Action<MeshFilesAuthorization>? authorizeFiles = null)
    {
        if (request.Step is not ("write" or "read"))
            return RunPrinterScriptAsync(socket, nodeId, machine, new { op = "transferSharedPrinterDriver", transfer = request },
                PrinterWorkerSource.Value, token, authorizeFiles: authorizeFiles);

        var chunk = request.Content;
        if (request.Step == "write" && (chunk is null || chunk.Length > (MeshDriverTransfer.WriteBlock + 2) / 3 * 4 ||
            !Regex.IsMatch(chunk, @"\A[A-Za-z0-9+/]+={0,2}\z")))
            return Task.FromResult(Reply.Fail("Blocul de driver nu este un pachet Base64 valid."));
        return RunPrinterScriptAsync(socket, nodeId, machine, request with { Content = null },
            DriverTransferBlockSource.Value, token, request.Step == "write" ? chunk : null);
    }

    internal static Task<Reply> RunPrintWorkerAsync(WebSocket socket, string nodeId, string? machine,
        object request, CancellationToken token) =>
        RunPrinterScriptAsync(socket, nodeId, machine, request, PrinterWorkerSource.Value, token);

    private static readonly Lazy<string> UsbSource = new(() => CompressedPowerShell(WindowsTarget.Resource("UsbDevices.ps1")));
    internal static Task<Reply> UsbAsync(WebSocket socket, string nodeId, string? machine,
        PrintRequest request, CancellationToken token) =>
        RunPrinterScriptAsync(socket, nodeId, machine, request, UsbSource.Value, token);

    internal static Task<Reply> NetworkPrinterAsync(WebSocket socket, string nodeId, string? machine,
        PrintRequest request, CancellationToken token) =>
        RunPrinterScriptAsync(socket, nodeId, machine, request, NetworkPrinterSource.Value, token);

    private static async Task<Reply> RunPrinterScriptAsync(WebSocket socket, string nodeId, string? machine,
        object request, string source, CancellationToken token, string? driverChunk = null,
        Action<MeshFilesAuthorization>? authorizeFiles = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var marker = $"PRINTCONTROL-SHARED-{id}:";
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request, ScriptPayloadJson));
        var expectedMachine = Convert.ToBase64String(Encoding.UTF8.GetBytes(machine ?? ""));
        var chunkArgument = driverChunk is null ? "" : $" -chunk '{driverChunk}'";
        var runner = PowerShellStdinBlock($"""
            {source}
            $request = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{payload}'))
            $machine = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{expectedMachine}'))
            $result = & ([ScriptBlock]::Create($source)) -payload $request -expectedMachine $machine{chunkArgument}
            '{marker}' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$result))
            """);
        var result = await RunPowerShellAsync(socket, nodeId, runner, id, token, authorizeFiles);
        var line = result.Split('\n').FirstOrDefault(value => value.StartsWith(marker, StringComparison.Ordinal));
        if (line is null) throw CommandFailure(result, "Mesh nu a returnat rezultatul comenzii PrintControl.");
        try
        {
            return JsonSerializer.Deserialize<Reply>(Convert.FromBase64String(line[marker.Length..].Trim()), Protocol.Json)
                ?? Reply.Fail("Răspunsul PrintControl nu a putut fi citit.");
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return Reply.Fail("Răspunsul PrintControl nu a putut fi citit.");
        }
    }

    private static string CompressedPowerShell(string worker)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(worker));
        var script = Convert.ToBase64String(buffer.ToArray());
        return $$"""
            $archive = [IO.MemoryStream]::new([Convert]::FromBase64String('{{script}}'))
            $gzip = [IO.Compression.GZipStream]::new($archive, [IO.Compression.CompressionMode]::Decompress)
            $reader = [IO.StreamReader]::new($gzip, [Text.Encoding]::UTF8)
            try { $source = $reader.ReadToEnd() } finally { $reader.Dispose() }
            """;
    }

    internal static async Task CheckKitAgentAsync(WebSocket socket, string nodeId, CancellationToken token)
    {
        const string ready = "PRINTCONTROL-KIT-READY";
        var result = await RunPowerShellAsync(socket, nodeId, $"'{ready}'", Guid.NewGuid().ToString("N"), token);
        if (result.Trim() == ready) return;
        throw CommandFailure(result, "Agentul Mesh a răspuns fără confirmarea pornirii PowerShell.");
    }

    internal static string KitCommandForPowerShellStdin(string script) =>
        PowerShellStdinBlock("try {\n" + script + "\n'PRINTCONTROL-KIT-OK' } catch { 'PRINTCONTROL-KIT-ERROR'; $_.Exception.Message }");

    // Mesh appends a newline and then exit. This newline leaves an empty line after the multiline block.
    private static string PowerShellStdinBlock(string script) => ("& { " + script + " }\n").ReplaceLineEndings("\r\n");

    internal static async Task InstallKitAsync(WebSocket socket, string nodeId, string driveLink,
        IProgress<MeshKitProgress> progress, CancellationToken token)
    {
        var progressId = Guid.NewGuid();
        var id = progressId.ToString("N");
        var script = MeshCentralTarget.KitInstallScript(driveLink, progressId);
        var command = KitCommandForPowerShellStdin(script);
        var telemetry = new MeshKitDownloadReader(id, update => progress.Report(new(
            update.Complete ? "Arhiva a fost descărcată. Se verifică și se instalează kitul…" : "Se descarcă kitul pe stația aleasă…",
            Download: update)));
        var result = await RunPowerShellAsync(socket, nodeId, command, id, token, onConsole: telemetry.Read);
        var lines = result.Replace("\r\n", "\n", StringComparison.Ordinal).Trim().Split('\n');
        if (lines[^1] == "PRINTCONTROL-KIT-OK") return;
        var error = Array.IndexOf(lines, "PRINTCONTROL-KIT-ERROR");
        if (error >= 0 && error + 1 < lines.Length)
        {
            var reason = lines[error + 1];
            throw new InvalidOperationException(reason[..Math.Min(reason.Length, 500)]);
        }
        throw CommandFailure(result, "Mesh nu a confirmat instalarea kitului. Verifică stația înainte de a repeta.");
    }

    private static async Task<string> RunPowerShellAsync(WebSocket socket, string nodeId, string command, string id,
        CancellationToken token, Action<MeshFilesAuthorization>? authorizeFiles = null, Action<string>? onConsole = null)
    {
        if (!MeshDevice.ValidNode(nodeId)) throw new ArgumentException("Destinația Mesh este invalidă.");
        if (command.Length > MaxCommand) throw new InvalidOperationException("Comanda depășește limita Mesh Run Commands.");
        var message = JsonSerializer.SerializeToUtf8Bytes(new
        {
            action = "runcommands", nodeids = new[] { nodeId }, type = 2,
            cmds = command, responseid = id, runAsUser = 0, reply = true
        });
        if (authorizeFiles is not null)
            await socket.SendAsync("{\"action\":\"authcookie\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token);
        await socket.SendAsync(message.AsMemory(), WebSocketMessageType.Text, true, token);

        var buffer = new byte[8192];
        using var data = new MemoryStream();
        while (true)
        {
            using var document = await ReceiveAsync(socket, buffer, data, token);
            var root = document.RootElement;
            var action = Property(root, "action");
            await HandleControlAsync(socket, root, action, token);
            if (authorizeFiles is not null && action == "authcookie" &&
                Property(root, "cookie") is { Length: > 0 and <= 4096 } browser &&
                Property(root, "rcookie") is { Length: > 0 and <= 4096 } agent)
                authorizeFiles(new(browser, agent));
            if (onConsole is not null && action == "msg" && Property(root, "type") == "console" &&
                Property(root, "nodeid") is { } source &&
                (nodeId.Contains('/') ? source == nodeId : source[(source.LastIndexOf('/') + 1)..] == nodeId) &&
                Property(root, "value") is { } console)
                onConsole(console);
            if (!string.Equals(Property(root, "responseid"), id, StringComparison.Ordinal) ||
                action != "runcommands" && (action != "msg" || Property(root, "type") != "runcommands"))
                continue;

            var result = Property(root, "result") ?? "";
            if (result.Trim().Equals("OK", StringComparison.OrdinalIgnoreCase)) continue;
            return result;
        }
    }

    private static InvalidOperationException CommandFailure(string result, string fallback) => new(result.Trim() switch
    {
        "Access denied" => "Contul nu are dreptul Run Commands pentru acest calculator.",
        "Agent not connected" => "Agentul MeshCentral al calculatorului este offline.",
        "Invalid nodeid" or "Invalid domain" => "Portalul nu găsește stația pentru acest cont. Verifică linkul fișei.",
        "Invalid command type" => "Agentul selectat nu acceptă comenzi Windows PowerShell.",
        _ => fallback
    });

    internal static string SocketFailure(WebSocket socket, WebSocketException exception, string stage, string timing)
    {
        var code = socket.CloseStatus is WebSocketCloseStatus status ? $"WS-{(int)status}" : exception.WebSocketErrorCode.ToString();
        return $"Portalul a întrerupt conexiunea {timing}. [PC-{stage}-{code}]";
    }

    private static async Task<JsonDocument> ReceiveAsync(WebSocket socket, byte[] buffer, MemoryStream data, CancellationToken token)
    {
        while (true)
        {
            data.SetLength(0);
            ValueWebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer.AsMemory(), token);
                if (part.MessageType == WebSocketMessageType.Close)
                    throw new WebSocketException("Portalul a închis sesiunea WebSocket.");
                if (data.Length + part.Count > MaxMessage)
                    throw new InvalidDataException("Portalul a trimis un mesaj prea mare. [PC-MESSAGE-SIZE]");
                data.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);
            if (part.MessageType == WebSocketMessageType.Text)
                return JsonDocument.Parse(data.GetBuffer().AsMemory(0, (int)data.Length));
        }
    }

    private static async Task HandleControlAsync(WebSocket socket, JsonElement root, string? action, CancellationToken token)
    {
        if (action == "ping")
            await socket.SendAsync("{\"action\":\"pong\"}"u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, token);
        if (action != "close") return;
        var reason = Property(root, "cause");
        var detail = Property(root, "msg");
        throw new InvalidOperationException((reason, detail) switch
        {
            (_, "tokenrequired") => "Portalul cere un cod valid de autentificare în doi pași. [PC-AUTH-2FA]",
            (_, "nokey") => "Portalul cere parametrul de acces din link. Folosește adresa completă a fișei. [PC-AUTH-LINK]",
            ("notools", _) => "Politica portalului interzice conectarea aplicațiilor pentru acest cont. [PC-AUTH-NOTOOLS]",
            ("invalidorigin", _) => "Portalul a refuzat originea conexiunii. Verifică adresa oficială cu administratorul. [PC-AUTH-ORIGIN]",
            ("emailvalidation", _) => "Portalul cere verificarea adresei de e-mail a contului. [PC-AUTH-EMAIL]",
            ("locked", _) or ("accountlocked", _) => "Portalul a blocat contul. Contactează administratorul. [PC-AUTH-LOCKED]",
            ("banned", _) => "Accesul este blocat temporar. Portalul a raportat prea multe încercări. [PC-AUTH-BANNED]",
            ("noauth", "noauth-2d") => "Portalul a refuzat datele contului pentru autentificarea din aplicație. [PC-AUTH-CREDENTIALS]",
            ("noauth", _) => "Portalul a refuzat autentificarea din aplicație. Verifică metoda de acces permisă contului. [PC-AUTH-REFUSED]",
            _ => "Portalul a refuzat sesiunea și a închis conexiunea. [PC-PORTAL-CLOSED]"
        });
    }

    private static string? Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
