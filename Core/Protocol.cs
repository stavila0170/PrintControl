using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PrintControl;

public sealed record PrintRequest(string Op, string? Name = null, bool All = false, bool CleanPorts = false,
    bool CleanDrivers = false, bool RemoveStore = false, bool CleanRegistry = false, string? PlanToken = null,
    string? Driver = null, string? Port = null, string? Address = null, int TcpPort = 9100,
    string? Package = null, string? Inf = null, uint JobId = 0, string? Document = null, string? JobUser = null,
    bool AutoDriver = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalModel { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShareName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RestartSpooler { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SharedDriverPackage? DriverPackage { get; init; }
}

public sealed record Reply(bool Ok, JsonElement? Data, string? Error)
{
    public static Reply Fail(string message) => new(false, null, message);
    public T Read<T>() => Ok && Data is JsonElement value
        ? value.Deserialize<T>(Protocol.Json) ?? throw new InvalidDataException("Răspunsul nu conține date.")
        : throw new InvalidOperationException(Error ?? "Operația a eșuat.");
}

public sealed record Inventory(string Machine, string Account, bool Admin, string Spooler, Printer[] Printers,
    PrintPort[] Ports, Driver[] Drivers, string[] Warnings)
{
    public string[]? ActiveUsers { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MonitorSnapshot? Monitor { get; init; }
    public string[]? RegisteredConnections { get; init; }
}
public sealed record Printer(string Name, string Driver, string Port, string Status, int? JobCount,
    bool Offline, bool Default, bool Shared, string? Location)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(OptionalPrinterShareConverter))]
    public string? ShareName { get; init; }
    public string DisplayStatus
    {
        get
        {
            var flags = Status.Split(',', StringSplitOptions.TrimEntries);
            if (Offline || flags.Any(flag => flag is "Offline" or "NotAvailable" or "ServerUnknown")) return "Deconectată";
            if (flags.Contains("PaperJam")) return "Blocaj hârtie";
            if (flags.Contains("PaperOut")) return "Fără hârtie";
            if (flags.Contains("DoorOpen")) return "Capac deschis";
            if (flags.Contains("NoToner")) return "Fără toner";
            if (flags.Any(flag => flag is "Error" or "UserIntervention" or "OutOfMemory" or "PaperProblem")) return "Eroare";
            if (flags.Contains("Paused")) return "În pauză";
            if (flags.Contains("TonerLow")) return "Toner scăzut";
            if (flags.Contains("Printing")) return "Se imprimă";
            if (flags.Any(flag => flag is "Busy" or "Processing")) return "În lucru";
            return Status switch
            {
                "Normal" or "Idle" or "Ready" => "Gata",
                "Unknown" or "" => "Necunoscută",
                _ => Status
            };
        }
    }
    public string StateColor => ColorForStatus(DisplayStatus);

    public static string ColorForStatus(string status) => status switch
    {
        "Gata" => "#14785C",
        "Deconectată" or "Eroare" or "Blocaj hârtie" or "Fără hârtie" or "Capac deschis" or "Fără toner" => "#A73730",
        "În lucru" or "Se imprimă" or "Trimisă imprimantei" => "#1A5786",
        "Imprimată" => "#14785C",
        "În pauză" or "Toner scăzut" => "#A64920",
        _ => "#66758C"
    };
    public string JobLabel => JobCount?.ToString() ?? "—";
}

internal sealed class OptionalPrinterShareConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return reader.GetString();
        using var document = JsonDocument.ParseValue(ref reader);
        var value = document.RootElement;
        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 1) value = value[0];
        if (value.ValueKind == JsonValueKind.Object &&
            (value.TryGetProperty("value", out var wrapped) || value.TryGetProperty("Value", out wrapped)))
            value = wrapped;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}
public sealed record PrintPort(string Name, string? Address, string? Monitor, bool Unused);
public sealed record Driver(string Name, string? Environment, string? Manufacturer, string? Inf);
public sealed record Output(string[] Lines, bool Partial = false);
public sealed record PrintJob(uint Id, string Document, string User, string Status, uint Pages);
public sealed record Jobs(PrintJob[] JobsList);
public sealed record DriverStatus(bool Installed);
public sealed record Preview(CleanupPlan Plan, string Token);
public sealed record CleanupPlan(QueueEntry[] Queues, string[] Ports, DriverEntry[] Drivers, string[] Registry,
    bool RemoveStore, bool CleanRegistry, string[]? Devices = null);
public sealed record QueueEntry(string Name, string Driver, string Port);
public sealed record DriverEntry(string Name, string Environment);
public sealed record Delivery(Guid Id, PrintRequest Request);

public static class Protocol
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const int MaxPackage = 32 * 1024 * 1024;
    public const int MaxBody = 46 * 1024 * 1024;
    public static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(7);
    private static readonly HashSet<string> Operations = new(StringComparer.Ordinal)
    {
        "inventory", "diagnostic", "jobs", "preview", "install", "cleanup", "pause", "resume", "test",
        "cancelJob", "restartSpooler", "removePort", "driverStatus"
    };

    public static bool ValidId(string? id) => id is not null && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,48}\z");
    public static bool ValidSecret(string? secret) => secret is not null && Regex.IsMatch(secret, @"\A[a-fA-F0-9]{64}\z");
    public static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    public static bool Valid(PrintRequest request) => NetworkPrinting.IsOperation(request.Op) ? NetworkPrinting.Valid(request) :
        request.Op is not null && Operations.Contains(request.Op) && request.OriginalModel is null && request.ShareName is null && !request.RestartSpooler &&
        (request.Package is null || (request.Op == "install" && request.Package.Length <= 44_739_244)) &&
        (request.Name?.Length ?? 0) <= 512 && (request.Driver?.Length ?? 0) <= 512 &&
        (request.Port?.Length ?? 0) <= 512 && (request.Inf?.Length ?? 0) <= 512;

    public static Uri RelayUri(string address)
    {
        if (Uri.TryCreate(address.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
            return uri;
        throw new ArgumentException("Introdu o adresă HTTPS a releului. HTTP este permis doar pe localhost.");
    }

    public static HttpClient Client(TimeSpan? timeout = null, string? fingerprint = null)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        if (fingerprint is not null)
        {
            if (!ValidSecret(fingerprint)) throw new ArgumentException("Amprenta TLS trebuie să aibă 64 de caractere hexazecimale.");
            var expected = Convert.FromHexString(fingerprint);
            handler.UseProxy = false;
            handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
                certificate is not null &&
                (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
                DateTime.UtcNow >= certificate.NotBefore.ToUniversalTime() &&
                DateTime.UtcNow <= certificate.NotAfter.ToUniversalTime() &&
                CryptographicOperations.FixedTimeEquals(expected, certificate.GetCertHash(HashAlgorithmName.SHA256));
        }
        return new HttpClient(handler) { Timeout = timeout ?? (JobTimeout + TimeSpan.FromSeconds(20)) };
    }
}

public interface ITarget
{
    Task<Reply> SendAsync(PrintRequest request, CancellationToken cancellationToken = default);
}

public sealed record DirectSettings(string HostName, int Port, bool Kerberos, string User, string Password);

public sealed class WindowsTarget(DirectSettings? remote = null) : ITarget
{
    internal const string DiscoverUsb = "discoverUsbPrinters";
    internal static readonly string ActiveUserLookup = Resource("ActiveUsers.ps1");
    internal static readonly string PrinterRegistry = Resource("PrinterRegistry.ps1");
    internal static readonly string Worker = Resource("PrintWorker.ps1").Replace("# ACTIVE_USER_LOOKUP",
        ActiveUserLookup + "\n    $result.ActiveUsers = Get-PrintControlActiveUsers\n" +
        "    $result.RegisteredConnections = Get-PrintControlRegisteredConnections", StringComparison.Ordinal)
        .Replace("# DRIVER_TRANSFER_HELPERS", PrinterRegistry + "\n" + Resource("DriverTransferStorage.ps1") + "\n" +
            Resource("DriverTransfer.ps1"), StringComparison.Ordinal);
    private static readonly string Launcher = Convert.ToBase64String(Encoding.Unicode.GetBytes(Resource("RunWorker.ps1")));

    internal static string Resource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Core." + name)
            ?? throw new InvalidOperationException("Resursă lipsă: " + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public bool IsLocal => remote is null;

    internal static bool ValidUsb(PrintRequest request) => request.Op == "usbList"
        ? request == new PrintRequest("usbList", PlanToken: request.PlanToken) &&
          (request.PlanToken == null || request.PlanToken.Length == 64 && request.PlanToken.All(Uri.IsHexDigit))
        : request.Op is "usbEnable" or "usbDisable" or "usbRestart" or "usbCycle" &&
          request.Name is { Length: > 0 and <= 512 } id && id.StartsWith(@"USB\VID_", StringComparison.OrdinalIgnoreCase) &&
          request.Address is { Length: > 0 and <= 63 } && request.Driver is { Length: > 0 and <= 128 } &&
          request.Port is { Length: <= 512 } &&
          (request.Op == "usbCycle"
            ? request.PlanToken is { Length: > 0 and <= 512 } hub && hub.StartsWith(@"USB\", StringComparison.OrdinalIgnoreCase)
              && request.TcpPort is >= 1 and <= 255 &&
              request == new PrintRequest(request.Op, id, Driver: request.Driver, Port: request.Port, Address: request.Address,
                  PlanToken: hub, TcpPort: request.TcpPort)
            : request == new PrintRequest(request.Op, id, Driver: request.Driver, Port: request.Port, Address: request.Address));

    public Task<Reply> DiscoverUsbPrintersAsync(CancellationToken cancellationToken) =>
        SendCoreAsync(new(DiscoverUsb), null, cancellationToken, localPreparation: true);

    public Task<Reply> InstallDetectedUsbAsync(string? instanceId, string? port, CancellationToken cancellationToken) =>
        IsLocal ? SendCoreAsync(new("installDetectedUsb", Name: instanceId, Port: port), null, cancellationToken, localPreparation: true)
            : Task.FromResult(Reply.Fail("Instalarea USB necesită acces local."));

    public Task<Reply> SendAsync(PrintRequest request, CancellationToken cancellationToken = default)
    {
        if (ValidUsb(request)) return SendCoreAsync(request, null, cancellationToken, localPreparation: true);
        if (request.Op == SharedPrinting.Connect && !IsLocal) request = request with { All = true };
        return SendCoreAsync(request, null, cancellationToken);
    }

    public Task<Reply> PrepareDiscoveredDriverAsync(Printer printer, CancellationToken cancellationToken = default) =>
        PrepareDiscoveredDriverAsync(printer, null, cancellationToken);

    public Task<Reply> PrepareDiscoveredDriverAsync(Printer printer, string? originalModel, CancellationToken cancellationToken = default)
    {
        if (!IsLocal || string.IsNullOrWhiteSpace(printer.Name) || string.IsNullOrWhiteSpace(printer.Driver) ||
            string.IsNullOrWhiteSpace(printer.Port) || printer.Name.Length > 512 || printer.Driver.Length > 512 ||
            printer.Port.Length > 512 || originalModel?.Length > 512)
            return Task.FromResult(Reply.Fail("Operația necesită o imprimantă locală identificată complet."));
        return SendCoreAsync(new PrintRequest("prepareDiscoveredDriver", printer.Name, Driver: printer.Driver, Port: printer.Port)
            { OriginalModel = originalModel },
            null, cancellationToken, localPreparation: true);
    }

    public Task<Reply> InstallArchiveAsync(PrintRequest request, DriverPackage.Archive archive, string? inf,
        CancellationToken cancellationToken = default)
    {
        if (!IsLocal || request.Op != "install" || request.Package is not null) return Task.FromResult(Reply.Fail("Pachetul pe disc necesită instalare locală."));
        return SendCoreAsync(request with { Inf = archive.ResolveInf(inf) }, archive.FilePath, cancellationToken);
    }

    public Task<Reply> InstallCanonWithSetupAsync(string model, CancellationToken cancellationToken = default,
        DriverPackage.Archive? archive = null) =>
        IsLocal && model.Length is > 0 and <= 512
            ? SendCoreAsync(new("installCanonSetup", Driver: model), archive?.FilePath, cancellationToken, localPreparation: true)
            : Task.FromResult(Reply.Fail("Instalatorul Canon necesită o sesiune Windows locală."));

    public Task<Reply> InstallCanonUsbAsync(string? model, string? port, DriverPackage.Archive? archive, string? inf,
        CancellationToken cancellationToken = default) =>
        IsLocal && (model is { Length: > 0 and <= 512 } || (model is null && archive is null))
            ? SendCoreAsync(new("installCanonUsb", Driver: model, Port: port, Inf: archive?.ResolveInf(inf)), archive?.FilePath,
                cancellationToken, localPreparation: true)
            : Task.FromResult(Reply.Fail("Instalarea Canon prin USB necesită acces local."));

    public Task<Reply> RestoreIppDriverAsync(Printer printer, CancellationToken cancellationToken = default) =>
        IsLocal ? SendCoreAsync(new("restoreIppDriver", printer.Name, Driver: printer.Driver, Port: printer.Port),
            null, cancellationToken, localPreparation: true)
        : Task.FromResult(Reply.Fail("Restaurarea IPP necesită o coadă locală."));

    private async Task<Reply> SendCoreAsync(PrintRequest request, string? localZip, CancellationToken cancellationToken, bool localPreparation = false)
    {
        var shared = SharedPrinting.IsOperation(request.Op);
        if (shared ? !SharedPrinting.Valid(request) : !localPreparation && !Protocol.Valid(request))
            return Reply.Fail("Cerere invalidă.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ValidUsb(request) ? TimeSpan.FromSeconds(60) :
            request.Op is DiscoverUsb or NetworkPrinting.Probe ? TimeSpan.FromSeconds(35) :
            TimeSpan.FromMinutes(request.Op == "installCanonSetup" ? 20 :
                localZip is not null ? 10 : request.AutoDriver || localPreparation ? 6.5 : 3.5));
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Launcher }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows PowerShell nu a pornit.");
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            var call = new
            {
                Script = ValidUsb(request) ? Resource("UsbDevices.ps1") :
                    NetworkPrinting.IsOperation(request.Op) ? NetworkPrinting.Script :
                    shared && request.Op != SharedPrinting.PrepareDriver ? SharedPrinting.Script : Worker,
                Payload = JsonSerializer.Serialize(request, Protocol.Json),
                LocalZip = localZip,
                remote?.HostName, remote?.Port, remote?.Kerberos, remote?.User, remote?.Password
            };
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(call, Protocol.Json).AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            var output = await stdout;
            var errors = await stderr;
            try { return JsonSerializer.Deserialize<Reply>(output, Protocol.Json) ?? Reply.Fail("Răspuns Windows gol."); }
            catch (JsonException) { return Reply.Fail(string.IsNullOrWhiteSpace(errors) ? "Windows a returnat date invalide." : errors.Trim()); }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Reply.Fail("Operația a depășit timpul alocat. Verifică starea înainte de a o repeta.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
        }
    }
}

public sealed class RelayTarget : ITarget
{
    private static readonly HttpClient DefaultClient = Protocol.Client();
    private readonly HttpClient _client;
    private readonly Uri _endpoint;
    private readonly string _key;

    public RelayTarget(string address, string id, string key, string? fingerprint = null)
    {
        if (!Protocol.ValidId(id) || !Protocol.ValidSecret(key))
            throw new ArgumentException("Verifică identificatorul agentului și cheia operatorului (64 de caractere hexazecimale).");
        var root = Protocol.RelayUri(address);
        if (fingerprint is not null && root.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Amprenta TLS se folosește cu o adresă HTTPS.");
        _client = fingerprint is null ? DefaultClient : Protocol.Client(fingerprint: fingerprint);
        _endpoint = new Uri(root, $"operator/{id}");
        _key = key;
    }

    public async Task<Reply> SendAsync(PrintRequest request, CancellationToken cancellationToken = default)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(request, Protocol.Json), Encoding.UTF8, "application/json")
        };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        using var response = await _client.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return Reply.Fail("Cheia operatorului a fost respinsă de releu.");
        try
        {
            return JsonSerializer.Deserialize<Reply>(await response.Content.ReadAsStringAsync(cancellationToken), Protocol.Json)
                ?? Reply.Fail("Răspuns gol de la releu.");
        }
        catch (JsonException) { return Reply.Fail($"Releul a răspuns cu HTTP {(int)response.StatusCode}."); }
    }
}
