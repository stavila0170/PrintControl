using System.Reflection;
using System.Text.RegularExpressions;

namespace PrintControl;

public sealed record SharedPrinter(string Name, string ShareName, string? DriverName = null)
{
    public string? Spooler { get; init; }
    public SharedDriverPackage? DriverPackage { get; init; }
}
public sealed record SharedDriverPackage(string Driver, string Environment, string InfSha256, string? CatalogSha256, string? Version)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Driver is { Length: > 0 and <= 512 } && !Driver.Any(char.IsControl) &&
        Environment is "Windows x64" or "Windows NT x86" or "Windows ARM64" &&
        IsHash(InfSha256) && (CatalogSha256 is null || IsHash(CatalogSha256)) &&
        (Version is null || Version.Length <= 32 && !Version.Any(char.IsControl));

    internal bool SameAs(SharedDriverPackage? other) => other is not null &&
        string.Equals(Driver, other.Driver, StringComparison.OrdinalIgnoreCase) && Environment == other.Environment &&
        string.Equals(InfSha256, other.InfSha256, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(CatalogSha256, other.CatalogSha256, StringComparison.OrdinalIgnoreCase);

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
public sealed record SharedDriverCheck(bool Matches);
public sealed record SharedPrinterList(SharedPrinter[] Printers);
public sealed record SharedPrinterResult(string Machine, string ShareName, string Message, int ActivatedCount = 0);
public sealed record SharedPrinterActivationResult(int ActivatedCount, string Message, long? ErrorCode = null);
public sealed record SharedPrinterSessionConnections(string[] Connections, bool Complete);
public sealed record SharedPrinterRemovalResult(bool RegistrationRemoved, bool Complete, string Message);
public sealed record SharedPrinterDiagnostic(string Machine, string Connection, string[] Lines)
{
    public string[]? InstalledDrivers { get; init; }
}

public static class SharedPrinting
{
    public const string List = "listSharedPrinters";
    public const string ResolveDriver = "resolveSharedPrinterDriver";
    public const string ResolveDriverPackage = "resolveSharedPrinterDriverPackage";
    public const string CheckDriverPackage = "checkSharedPrinterDriverPackage";
    public const string Share = "sharePrinter";
    public const string Connect = "connectSharedPrinter";
    public const string Activate = "activateRegisteredPrinter";
    public const string DiagnoseConnection = "diagnoseSharedPrinterConnection";
    public const string PrepareDriver = "prepareSharedPrinterDriver";
    public const string SessionTest = "sharedPrinterTest";
    public const string SessionJobs = "sharedPrinterJobs";
    public const string SessionPause = "sharedPrinterPause";
    public const string SessionResume = "sharedPrinterResume";
    public const string SessionCancelJob = "sharedPrinterCancelJob";
    public const string SessionConnections = "sharedPrinterSessionConnections";
    public const string RemoveConnection = "removeSharedPrinterConnection";

    internal static readonly string Script = ReadScript();

    public static bool ValidHost(string? host) => host is { Length: > 0 and <= 253 } &&
        Regex.IsMatch(host, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?)*\z");

    public static bool ValidShareName(string? name) => name is { Length: > 0 and <= 80 } &&
        name == name.Trim() && name is not ("." or "..") &&
        !name.Any(character => char.IsControl(character) || "\\/:*?\"<>|,;=+[]".Contains(character));

    public static bool ValidConnectionAddress(string? address) => address is { Length: > 4 and <= 512 } &&
        address.StartsWith(@"\\", StringComparison.Ordinal) && address[2..].Split('\\') is [var host, var share] &&
        ValidHost(host) && share.Length > 0 && share is not ("." or "..") &&
        !share.Any(character => char.IsControl(character) || character == '/');

    internal static bool IsOperation(string? op) => op is List or ResolveDriver or ResolveDriverPackage or CheckDriverPackage
        or Share or Connect or Activate or PrepareDriver or DiagnoseConnection
        or SessionTest or SessionJobs or SessionPause or SessionResume or SessionCancelJob or SessionConnections or RemoveConnection;

    internal static bool Valid(PrintRequest request) => request.Op switch
    {
        List => request == new PrintRequest(List, Address: request.Address) &&
            (request.Address is null || ValidHost(request.Address)),
        ResolveDriver or ResolveDriverPackage => request == new PrintRequest(request.Op) { ShareName = request.ShareName } &&
            ValidConnectionAddress($@"\\host\{request.ShareName}"),
        CheckDriverPackage => request == new PrintRequest(CheckDriverPackage) { DriverPackage = request.DriverPackage } &&
            request.DriverPackage?.IsValid == true,
        Share => request == new PrintRequest(Share, request.Name) { ShareName = request.ShareName } &&
            request.Name is { Length: > 0 and <= 512 } && !request.Name.Any(char.IsControl) &&
            (request.ShareName is null || ValidShareName(request.ShareName)),
        Connect => request == new PrintRequest(Connect, Name: request.Name, All: request.All, Address: request.Address)
            { ShareName = request.ShareName, DriverPackage = request.DriverPackage } &&
            ValidHost(request.Address) && ValidShareName(request.ShareName) &&
            (request.DriverPackage is null ? request.Name is null : request.All && ValidExactDriver(request)),
        Activate => request == new PrintRequest(Activate, Name: request.Name, Address: request.Address)
            { RestartSpooler = request.RestartSpooler, DriverPackage = request.DriverPackage } &&
            ValidConnectionAddress(request.Address) &&
            (request.DriverPackage is null ? request.Name is null : !request.RestartSpooler && ValidExactDriver(request)),
        DiagnoseConnection => request == new PrintRequest(DiagnoseConnection, Address: request.Address) &&
            ValidConnectionAddress(request.Address),
        SessionConnections => request == new PrintRequest(SessionConnections, Name: request.Name, Address: request.Address) &&
            (request.Address is null ? request.Name is null : ValidSessionQueue(request)),
        SessionTest or SessionJobs or SessionPause or SessionResume or RemoveConnection =>
            request == new PrintRequest(request.Op, Name: request.Name, Address: request.Address) && ValidSessionQueue(request),
        SessionCancelJob =>
            request == new PrintRequest(request.Op, Name: request.Name, Address: request.Address,
                JobId: request.JobId, Document: request.Document, JobUser: request.JobUser) &&
            ValidSessionQueue(request) && request.JobId > 0 &&
            request.Document is { Length: <= 1024 } && request.JobUser is { Length: <= 512 } &&
            !request.Document.Contains('\0') && !request.JobUser.Contains('\0'),
        PrepareDriver => request == new PrintRequest(PrepareDriver, Driver: request.Driver) &&
            request.Driver is { Length: > 0 and <= 512 } && !request.Driver.Any(char.IsControl) &&
            !string.IsNullOrWhiteSpace(request.Driver),
        _ => false
    };

    private static bool ValidExactDriver(PrintRequest request) => request.DriverPackage?.IsValid == true &&
        request.Name is { Length: > 0 and <= 512 } && !request.Name.Any(char.IsControl) && !request.Name.Contains('\\');

    private static bool ValidSessionQueue(PrintRequest request) => ValidConnectionAddress(request.Address) &&
        (request.Name is null || request.Name is { Length: > 0 and <= 512 } &&
            !request.Name.Any(char.IsControl) && !request.Name.Contains('\\'));

    private static string ReadScript()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Core.SharedPrinting.ps1")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("# PRINTCONTROL_SESSION_HELPERS",
            WindowsTarget.ActiveUserLookup + "\n" + WindowsTarget.PrinterRegistry, StringComparison.Ordinal)
            .Replace("# PRINTCONTROL_SESSION_ACTIVATION", WindowsTarget.Resource("SharedPrinterSession.ps1")
                .Replace("# PRINTCONTROL_PRINTER_NATIVE", WindowsTarget.Resource("SharedPrinterNative.cs.txt").TrimEnd(), StringComparison.Ordinal),
                StringComparison.Ordinal)
            .Replace("# PRINTCONTROL_CONNECTION_DIAGNOSTIC", WindowsTarget.Resource("PrinterConnectionDiagnostic.ps1"),
                StringComparison.Ordinal);
    }
}
