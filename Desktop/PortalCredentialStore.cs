using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PrintControl;

internal sealed class PortalCredential(string user, string password, string query)
{
    public string User { get; } = user;
    public string Password { get; } = password;
    public string Query { get; } = query;

    internal Uri ForEndpoint(Uri endpoint) => new UriBuilder(endpoint) { Query = Query }.Uri;

    internal MeshDevice ForDevice(MeshDevice device) =>
        device with { Endpoint = ForEndpoint(device.Endpoint) };
}

internal sealed class PortalCredentialStore(string prefix = "PrintControl/Portal/")
{
    internal static string Scope(MeshDevice device) => device.Endpoint.GetLeftPart(UriPartial.Path);
    private string TargetName(string scope) => prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    private string UserTargetName(string scope) => TargetName(scope) + "/User";

    internal string? ReadUser(string scope)
    {
        var blob = WindowsCredentialStore.Read(UserTargetName(scope));
        if (blob is null) return null;
        try { return Encoding.UTF8.GetString(blob); }
        finally { CryptographicOperations.ZeroMemory(blob); }
    }

    internal void SaveUser(string scope, string user)
    {
        var blob = Encoding.UTF8.GetBytes(user);
        try { WindowsCredentialStore.Save(UserTargetName(scope), blob); }
        finally { CryptographicOperations.ZeroMemory(blob); }
    }

    internal PortalCredential? Read(string scope)
    {
        var blob = WindowsCredentialStore.Read(TargetName(scope));
        if (blob is null) return null;
        try
        {
            var login = JsonSerializer.Deserialize<PortalCredential>(blob);
            return login is not null && !string.IsNullOrWhiteSpace(login.User) &&
                !string.IsNullOrEmpty(login.Password) && login.Query is not null ? login : null;
        }
        finally { CryptographicOperations.ZeroMemory(blob); }
    }

    internal void Save(string scope, PortalCredential login)
    {
        if (string.IsNullOrWhiteSpace(login.User) || string.IsNullOrEmpty(login.Password))
            throw new ArgumentException(UiText.Get("Introdu utilizatorul și parola portalului."));
        var blob = JsonSerializer.SerializeToUtf8Bytes(login);
        try { WindowsCredentialStore.Save(TargetName(scope), blob); }
        finally { CryptographicOperations.ZeroMemory(blob); }
    }

    internal void Delete(string scope)
    {
        WindowsCredentialStore.Delete(TargetName(scope));
        WindowsCredentialStore.Delete(UserTargetName(scope));
    }
}
