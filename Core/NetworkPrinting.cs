using System.Net;
using System.Text.RegularExpressions;

namespace PrintControl;

public static class NetworkPrinting
{
    public const string Probe = "probeNetworkPrinter";
    public const string InstallIpp = "installIppPrinter";
    internal static readonly string Script = WindowsTarget.Resource("NetworkPrinter.ps1");

    public static bool IsOperation(string operation) => operation is Probe or InstallIpp;

    public static string? NormalizeAddress(string address)
    {
        if (address.Length is 0 or > 253 || address.Contains('%')) return null;
        if (IPAddress.TryParse(address, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                !address.Contains(':') && address.Count(character => character == '.') != 3) return null;
            return ip.ToString();
        }

        return Regex.IsMatch(address, @"\A[A-Za-z0-9][A-Za-z0-9.-]*\z") &&
            Uri.CheckHostName(address) == UriHostNameType.Dns ? address : null;
    }

    internal static bool Valid(PrintRequest request)
    {
        if (request.Address is not { } address || NormalizeAddress(address) != address) return false;
        if (request.Op == Probe)
            return request == new PrintRequest(Probe, Address: address, AutoDriver: request.AutoDriver);

        return request.Op == InstallIpp && request.Name is { Length: > 0 and <= 512 } name &&
            name.IndexOfAny(['/', '\\', ',', '\0', '\r', '\n']) < 0 && request.Port is "/ipp/print" or "/ipp/printer" &&
            request == new PrintRequest(InstallIpp, name, Port: request.Port, Address: address);
    }
}
