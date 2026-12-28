using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Web;

namespace PrintControl;

internal sealed class GoogleDrivePicker(HttpClient http, Action<Uri> openBrowser)
{
    private const string Scope = "https://www.googleapis.com/auth/drive.file";
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(45)
    };

    public static GoogleDrivePicker Desktop { get; } = new(Client, uri =>
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose());

    public sealed class DesktopClient
    {
        internal string Id { get; }
        internal string? Secret { get; }

        private DesktopClient(string id, string? secret) => (Id, Secret) = (id, secret);

        public static DesktopClient Read(string path)
        {
            using var file = File.OpenRead(path);
            if (file.Length > 64 * 1024) throw new InvalidDataException(UiText.Get("Fișierul JSON OAuth este prea mare."));
            using var json = JsonDocument.Parse(file);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("installed", out var installed) || installed.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(UiText.Get("Alege fișierul JSON al unui client OAuth Google de tip Desktop app."));
            var id = ReadString(installed, "client_id");
            var secret = ReadString(installed, "client_secret");
            if (id is null || id.Length > 256 || !Regex.IsMatch(id, @"\A[A-Za-z0-9_-]+\.apps\.googleusercontent\.com\z") || secret is { Length: > 512 })
                throw new InvalidDataException(UiText.Get("Fișierul JSON nu conține o configurație validă pentru un client desktop Google."));
            return new(id, secret);
        }
    }

    public async Task<(string Name, DriverPackage.Archive Archive)> PickZipAsync(DesktopClient client, Action onDownload,
        CancellationToken cancellationToken, bool localInstall = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(localInstall ? 15 : 4));
        try
        {
            var (code, id, redirect, verifier) = await AuthorizeAsync(client, deadline.Token);
            var accessToken = await ExchangeCodeAsync(client, code, redirect, verifier, deadline.Token);
            var endpoint = "https://www.googleapis.com/drive/v3/files/" + Uri.EscapeDataString(id);

            using var metadata = await DriveGetAsync(endpoint + "?supportsAllDrives=true&fields=name,size,capabilities(canDownload)",
                accessToken, UiText.Get("la verificarea fișierului"), deadline.Token);
            using var info = await ReadJsonAsync(metadata, deadline.Token);
            var file = info.RootElement;
            var name = ReadString(file, "name");
            if (name is null || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(UiText.Get("Selectează un fișier ZIP care conține INF-ul și fișierele driverului."));
            if (file.TryGetProperty("capabilities", out var capabilities) &&
                capabilities.TryGetProperty("canDownload", out var canDownload) && canDownload.ValueKind == JsonValueKind.False)
                throw new InvalidOperationException(UiText.Get("Contul ales nu are permisiunea de a descărca acest fișier din Drive. [PC-DRIVE-DOWNLOAD]"));
            if (long.TryParse(ReadString(file, "size"), out var size)) DriverPackage.CheckSize(size, localInstall);

            onDownload();
            using var media = await DriveGetAsync(endpoint + "?supportsAllDrives=true&alt=media", accessToken, UiText.Get("la descărcarea ZIP-ului"), deadline.Token);
            DriverPackage.CheckSize(media.Content.Headers.ContentLength, localInstall);
            await using var content = await media.Content.ReadAsStreamAsync(deadline.Token);
            return (name, await DriverPackage.ReadZipAsync(content, localInstall, deadline.Token));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested &&
            (deadline.IsCancellationRequested || ex.InnerException is TimeoutException))
        {
            throw new TimeoutException(UiText.Get("Timpul pentru selecția sau descărcarea din Google Drive a expirat."));
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException(UiText.Get("Conexiunea la serviciile Google a eșuat. Verifică accesul la internet de pe calculatorul tău."));
        }
    }

    private async Task<(string Code, string Id, string Redirect, string Verifier)> AuthorizeAsync(DesktopClient client, CancellationToken token)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        listener.Start();
        try
        {
            var redirect = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/";
            var state = Base64Url(RandomNumberGenerator.GetBytes(32));
            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            using var query = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = client.Id,
                ["redirect_uri"] = redirect,
                ["response_type"] = "code",
                ["scope"] = Scope,
                ["state"] = state,
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256",
                ["prompt"] = "consent",
                ["trigger_onepick"] = "true"
            });
            openBrowser(new Uri("https://accounts.google.com/o/oauth2/v2/auth?" + await query.ReadAsStringAsync(token)));

            while (true)
            {
                using var connection = await listener.AcceptTcpClientAsync(token);
                var result = await ReadCallbackAsync(connection, redirect, state, token);
                if (result is null) continue;
                if (result["error"] == "access_denied") throw new OperationCanceledException(UiText.Get("Selecția din Google Drive a fost anulată."));
                if (result["error"] is not null) throw new InvalidOperationException(UiText.Get("Google a refuzat autorizarea. Verifică aplicația OAuth și permisiunile contului."));
                if (result.GetValues("code") is not [var code] || string.IsNullOrWhiteSpace(code) ||
                    result.GetValues("picked_file_ids") is not [var id] || !Regex.IsMatch(id, @"\A[A-Za-z0-9_-]{1,200}\z"))
                    throw new InvalidOperationException(UiText.Get("Google Picker nu a returnat un fișier. Alege un pachet ZIP din folderul privat."));
                return (code, id, redirect, verifier);
            }
        }
        finally { listener.Stop(); }
    }

    private static async Task<NameValueCollection?> ReadCallbackAsync(TcpClient connection, string redirect, string state, CancellationToken token)
    {
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        requestTimeout.CancelAfter(TimeSpan.FromSeconds(4));
        var requestToken = requestTimeout.Token;
        try
        {
            await using var stream = connection.GetStream();
            var request = new byte[8192];
            var length = 0;
            NameValueCollection? query = null;
            while (length < request.Length)
            {
                var read = await stream.ReadAsync(request.AsMemory(length), requestToken);
                if (read == 0) break;
                length += read;
                if (request.AsSpan(0, length).IndexOf("\r\n\r\n"u8) < 0) continue;
                var firstLine = Encoding.ASCII.GetString(request, 0, request.AsSpan(0, length).IndexOf("\r\n"u8));
                var parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 3 && parts[0] == "GET" && parts[1].StartsWith("/?", StringComparison.Ordinal))
                {
                    var values = HttpUtility.ParseQueryString(new Uri(redirect + parts[1][1..]).Query);
                    if (values.GetValues("state") is [var nonce] && nonce == state) query = values;
                }
                break;
            }

            var status = query is null ? "400 Bad Request" : "200 OK";
            var message = query is null ? "Cerere nerecunoscuta." : "Poti reveni in PrintControl.";
            var response = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {message.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n{message}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), requestToken);
            return query;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (IOException) { return null; }
        catch (UriFormatException) { return null; }
    }

    private async Task<string> ExchangeCodeAsync(DesktopClient client, string code, string redirect, string verifier, CancellationToken token)
    {
        var values = new Dictionary<string, string>
        {
            ["client_id"] = client.Id,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirect,
            ["code_verifier"] = verifier
        };
        if (!string.IsNullOrEmpty(client.Secret)) values["client_secret"] = client.Secret;
        using var form = new FormUrlEncodedContent(values);
        using var response = await http.PostAsync("https://oauth2.googleapis.com/token", form, token);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException(UiText.Get("Google nu a validat codul OAuth. Verifică fișierul JSON al clientului Desktop app și reîncearcă."));
        using var json = await ReadJsonAsync(response, token);
        var data = json.RootElement;
        var accessToken = ReadString(data, "access_token");
        if (string.IsNullOrWhiteSpace(accessToken) || ReadString(data, "scope") != Scope)
            throw new InvalidOperationException(UiText.Get("Google nu a acordat accesul așteptat la fișierul selectat."));
        return accessToken;
    }

    private async Task<HttpResponseMessage> DriveGetAsync(string url, string accessToken, string stage, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            var diagnosis = await ReadDriveErrorAsync(response, token);
            var (code, hint) = diagnosis ?? (response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => ("PC-DRIVE-401", UiText.Get("Alege din nou ZIP-ul și autorizează accesul în Google Picker.")),
                HttpStatusCode.Forbidden => ("PC-DRIVE-403", UiText.Get("Google nu a furnizat un motiv specific. Verifică dacă Google Drive API este activ în proiectul OAuth și dacă poți descărca ZIP-ul cu același cont.")),
                HttpStatusCode.NotFound => ("PC-DRIVE-404", UiText.Get("Verifică dacă ai ales fișierul original și dacă acest cont îl poate accesa în Drive.")),
                HttpStatusCode.TooManyRequests => ("PC-DRIVE-LIMIT", UiText.Get("Google a limitat temporar numărul de cereri. Încearcă din nou peste câteva minute.")),
                _ => ($"PC-DRIVE-{(int)response.StatusCode}", UiText.Get("Încearcă din nou alegerea fișierului din Google Picker."))
            });
            throw new InvalidOperationException(UiText.Format($"Google Drive a răspuns cu HTTP {(int)response.StatusCode} {stage}. {hint} [{code}]"));
        }
    }

    private static async Task<(string Code, string Hint)?> ReadDriveErrorAsync(HttpResponseMessage response, CancellationToken token)
    {
        const int limit = 32 * 1024;
        if (response.Content.Headers.ContentLength > limit) return null;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var buffer = new byte[limit + 1];
            var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, token);
            if (length > limit) return null;
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length));
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("error", out var error) ||
                error.ValueKind != JsonValueKind.Object) return null;

            foreach (var field in new[] { "details", "errors" })
            {
                if (!error.TryGetProperty(field, out var entries) || entries.ValueKind != JsonValueKind.Array) continue;
                foreach (var entry in entries.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    (string Code, string Hint)? diagnosis = ReadString(entry, "reason") switch
                    {
                        "SERVICE_DISABLED" or "accessNotConfigured" => ("PC-DRIVE-API", UiText.Get("Verifică dacă Google Drive API este activ în același proiect Google Cloud care a emis JSON-ul OAuth.")),
                        "appNotAuthorizedToFile" => ("PC-DRIVE-APP", UiText.Get("Accesul de la Google Picker nu acoperă acest fișier. Alege ZIP-ul original și confirmă selecția cu același cont.")),
                        "insufficientFilePermissions" => ("PC-DRIVE-ACCESS", UiText.Get("Contul nu are drepturile cerute pentru acest ZIP. Verifică dacă îl poți descărca din Drive cu același cont.")),
                        "fileNotDownloadable" or "download_restricted_for_revision" => ("PC-DRIVE-DOWNLOAD", UiText.Get("Drive nu permite descărcarea acestui element. Verifică dacă este ZIP-ul original și dacă ai drept de descărcare.")),
                        "domainPolicy" or "SECURITY_POLICY_VIOLATED" => ("PC-DRIVE-POLICY", UiText.Get("Politica organizației restricționează accesul aplicației. Administratorul Google Workspace poate verifica dacă accesul este permis.")),
                        "ACCESS_TOKEN_SCOPE_INSUFFICIENT" or "insufficientPermissions" => ("PC-DRIVE-SCOPE", UiText.Get("Permisiunea OAuth nu este suficientă. Reia selecția din Google Picker și confirmă accesul la ZIP.")),
                        "rateLimitExceeded" or "userRateLimitExceeded" => ("PC-DRIVE-LIMIT", UiText.Get("Google a limitat temporar numărul de cereri. Încearcă din nou peste câteva minute.")),
                        "dailyLimitExceeded" => ("PC-DRIVE-QUOTA", UiText.Get("Proiectul Google Cloud a atins limita zilnică pentru Drive API.")),
                        _ => null
                    };
                    if (diagnosis.HasValue) return diagnosis;
                }
            }
        }
        catch (JsonException) { }
        catch (IOException) { }
        catch (HttpRequestException) { }
        return null;
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token);
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
