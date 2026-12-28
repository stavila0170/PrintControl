using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using PrintControl;

try
{
    switch (args)
    {
        case ["configurare", var file, var id]:
            Enroll(file, id);
            break;
        case ["releu", var file]:
            await RelayAsync(file);
            break;
        case ["releu-lan", var file, var ip, .. var portArgs] when portArgs.Length <= 1:
            if (!IPAddress.TryParse(ip, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
                address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast) ||
                !int.TryParse(portArgs.FirstOrDefault() ?? "7443", out var port) || port is < 1 or > 65535)
                throw new ArgumentException("Indică adresa IPv4 a calculatorului și, opțional, un port valid.");
            await RelayAsync(file, address, port);
            break;
        case ["agent", var url, var id]:
            await AgentAsync(url, id);
            break;
        case ["agent", var url, var id, var fingerprint]:
            await AgentAsync(url, id, fingerprint);
            break;
        default:
            Console.WriteLine("""
                PrintControl Transport
                  configurare <config.json> <id-agent>   Generează chei și adaugă agentul.
                  releu <config.json>                    Pornește releul.
                  releu-lan <config.json> <IPv4> [port]   Pornește HTTPS pe o adresă LAN (port implicit 7443).
                  agent <url> <id-agent> [amprentă-TLS]   Conectează acest calculator.
                """);
            break;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    Environment.ExitCode = 1;
}

static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(secret)));

static void Enroll(string file, string id)
{
    if (!Protocol.ValidId(id)) throw new ArgumentException("ID invalid. Folosește 1–48 litere ASCII, cifre, _ sau -.");
    var path = Path.GetFullPath(file);
    var config = File.Exists(path) ? ReadConfig(path) : new RelayConfig("", new(StringComparer.Ordinal));
    if (config.Agents.ContainsKey(id)) throw new InvalidOperationException("ID-ul este deja configurat.");
    string? operatorKey = config.OperatorHash.Length == 0 ? Protocol.NewSecret() : null;
    var agentKey = Protocol.NewSecret();
    config.Agents.Add(id, Hash(agentKey));
    var updated = config with { OperatorHash = operatorKey is null ? config.OperatorHash : Hash(operatorKey) };
    var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    File.WriteAllText(temporary, JsonSerializer.Serialize(updated, new JsonSerializerOptions(Protocol.Json) { WriteIndented = true }));
    File.Move(temporary, path, overwrite: true);
    Console.WriteLine($"Agent: {id}");
    if (operatorKey is not null) Console.WriteLine($"Cheia operatorului: {operatorKey}");
    Console.WriteLine($"Cheia agentului: {agentKey}");
    Console.WriteLine("Păstrează cheile în gestiunea ta de parole. Configurația conține amprentele cheilor.");
}

static RelayConfig ReadConfig(string path) =>
    JsonSerializer.Deserialize<RelayConfig>(File.ReadAllText(path), Protocol.Json) ?? throw new InvalidDataException("Configurație invalidă.");

static async Task RelayAsync(string file, IPAddress? address = null, int port = 7443)
{
    var config = ReadConfig(file);
    if (!Protocol.ValidSecret(config.OperatorHash) || config.Agents.Count == 0 ||
        config.Agents.Any(pair => !Protocol.ValidId(pair.Key) || !Protocol.ValidSecret(pair.Value)))
        throw new InvalidDataException("Configurația releului este invalidă.");
    var slots = config.Agents.ToDictionary(pair => pair.Key, _ => new AgentSlot(), StringComparer.Ordinal);
    var builder = WebApplication.CreateBuilder(Array.Empty<string>());
    using var certificate = address is null ? null : LanCertificate.Open(address);
    if (address is null && string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
        builder.WebHost.UseUrls("http://127.0.0.1:5088");
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.AddServerHeader = false;
        options.Limits.MaxRequestBodySize = Protocol.MaxBody;
        if (address is not null && certificate is not null)
            options.Listen(address, port, listen => listen.UseHttps(certificate));
    });
    builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
    var app = builder.Build();
    app.Use(async (context, next) =>
    {
        if (!context.Request.IsHttps && (context.Connection.RemoteIpAddress is not IPAddress peer || !IPAddress.IsLoopback(peer)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        context.Response.Headers.CacheControl = "no-store";
        await next(context);
    });

    app.MapPost("/operator/{id}", async (string id, HttpContext http) =>
    {
        if (!Authorized(http, config.OperatorHash)) return Results.Unauthorized();
        if (!slots.TryGetValue(id, out var slot)) return Result(Reply.Fail("Agentul nu este înscris."), 404);
        var request = await http.Request.ReadFromJsonAsync<PrintRequest>(Protocol.Json, http.RequestAborted);
        if (request is null || !Protocol.Valid(request)) return Result(Reply.Fail("Cerere invalidă."), 400);
        Pending current;
        lock (slot)
        {
            var now = DateTimeOffset.UtcNow;
            if (now - slot.LastSeen > TimeSpan.FromSeconds(12) && slot.Current?.Delivered != true)
                return Result(Reply.Fail("Agentul este offline. Pornește agentul și verifică adresa releului."), 503);
            if (slot.Current is not null) return Result(Reply.Fail("Agentul procesează deja o cerere."), 409);
            current = new Pending(new Delivery(Guid.NewGuid(), request));
            slot.Current = current;
        }
        _ = ExpireAsync(slot, current);
        try { return Result(await current.Completion.Task.WaitAsync(http.RequestAborted)); }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            lock (slot)
            {
                if (slot.Current == current && !current.Delivered)
                {
                    slot.Current = null;
                    current.Completion.TrySetCanceled();
                }
            }
            return Results.StatusCode(499);
        }
    });
    app.MapGet("/agent/{id}/next", (string id, HttpContext http) =>
    {
        if (!config.Agents.TryGetValue(id, out var hash) || !Authorized(http, hash)) return Results.Unauthorized();
        var slot = slots[id];
        lock (slot)
        {
            slot.LastSeen = DateTimeOffset.UtcNow;
            if (slot.Current is not { Delivered: false } current) return Results.NoContent();
            current.Delivered = true;
            return Results.Json(current.Delivery, Protocol.Json);
        }
    });
    app.MapPost("/agent/{id}/result/{job:guid}", async (string id, Guid job, HttpContext http) =>
    {
        if (!config.Agents.TryGetValue(id, out var hash) || !Authorized(http, hash)) return Results.Unauthorized();
        var result = await http.Request.ReadFromJsonAsync<Reply>(Protocol.Json, http.RequestAborted);
        if (result is null) return Results.BadRequest();
        var slot = slots[id];
        lock (slot)
        {
            slot.LastSeen = DateTimeOffset.UtcNow;
            if (slot.LastCompleted == job) return Results.NoContent();
            if (slot.Current is not { Delivered: true } current || current.Delivery.Id != job) return Results.NotFound();
            slot.Current = null;
            slot.LastCompleted = job;
            current.Completion.TrySetResult(result);
            return Results.NoContent();
        }
    });
    if (address is not null && certificate is not null)
    {
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            Console.WriteLine($"Adresă releu LAN: https://{address}:{port}");
            Console.WriteLine($"Amprentă TLS SHA-256: {certificate.GetCertHashString(HashAlgorithmName.SHA256)}");
        });
    }
    await app.RunAsync();
}

static async Task ExpireAsync(AgentSlot slot, Pending current)
{
    await Task.WhenAny(current.Completion.Task, Task.Delay(TimeSpan.FromSeconds(15)));
    lock (slot)
    {
        if (slot.Current != current) return;
        if (!current.Delivered)
        {
            slot.Current = null;
            current.Completion.TrySetResult(Reply.Fail("Agentul nu a preluat cererea."));
            return;
        }
    }
    await Task.WhenAny(current.Completion.Task, Task.Delay(Protocol.JobTimeout));
    lock (slot)
    {
        if (slot.Current != current) return;
        slot.Current = null;
        current.Completion.TrySetResult(Reply.Fail("Rezultatul agentului nu a sosit. Verifică inventarul înainte de a repeta operația."));
    }
}

static IResult Result(Reply reply, int status = 200) => Results.Json(reply, Protocol.Json, statusCode: status);

static bool Authorized(HttpContext context, string expectedHash)
{
    var value = context.Request.Headers.Authorization.ToString();
    if (!value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
    var key = value[7..];
    return Protocol.ValidSecret(key) && CryptographicOperations.FixedTimeEquals(
        Convert.FromHexString(Hash(key)), Convert.FromHexString(expectedHash));
}

static async Task AgentAsync(string address, string id, string? fingerprint = null)
{
    if (!Protocol.ValidId(id)) throw new ArgumentException("ID agent invalid.");
    var root = Protocol.RelayUri(address);
    if (fingerprint is not null && root.Scheme != Uri.UriSchemeHttps)
        throw new ArgumentException("Amprenta TLS se folosește cu o adresă HTTPS.");
    using var client = Protocol.Client(TimeSpan.FromSeconds(30), fingerprint);
    Console.Write("Cheia agentului: ");
    var secret = ReadSecret();
    if (!Protocol.ValidSecret(secret)) throw new ArgumentException("Cheia agentului trebuie să conțină 64 de caractere hexazecimale.");
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
    var worker = new WindowsTarget();
    var state = "";
    Console.WriteLine($"Agent {id} · {Environment.MachineName} · Ctrl+C pentru oprire");
    try
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var response = await client.GetAsync(new Uri(root, $"agent/{id}/next"), stop.Token);
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new UnauthorizedAccessException("ID-ul sau cheia agentului a fost respinsă.");
                response.EnsureSuccessStatusCode();
                if (state != "conectat") Console.WriteLine("Conectat la releu.");
                state = "conectat";
                if (response.StatusCode != HttpStatusCode.NoContent)
                {
                    var next = await response.Content.ReadFromJsonAsync<Delivery>(Protocol.Json, stop.Token);
                    if (next is not null)
                    {
                        Reply reply;
                        try { reply = await worker.SendAsync(next.Request, stop.Token); }
                        catch (Exception ex) when (!stop.IsCancellationRequested) { reply = Reply.Fail(ex.Message); }
                        Console.WriteLine($"{DateTimeOffset.Now:g}  {next.Request.Op}  {(reply.Ok ? "terminată" : "eroare")}");
                        var endpoint = new Uri(root, $"agent/{id}/result/{next.Id}");
                        await SendResultAsync(client, endpoint, reply, stop.Token);
                    }
                }
            }
            catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException or JsonException) && !stop.IsCancellationRequested)
            {
                if (state != "offline") Console.Error.WriteLine("Conexiune întreruptă. " + ex.Message);
                state = "offline";
            }
            await Task.Delay(state == "conectat" ? 1200 : 3000, stop.Token);
        }
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
}

static async Task SendResultAsync(HttpClient client, Uri endpoint, Reply reply, CancellationToken token)
{
    for (var attempt = 1; ; attempt++)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(endpoint, reply, Protocol.Json, token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                Console.Error.WriteLine("Cererea a expirat în releu.");
                return;
            }
            response.EnsureSuccessStatusCode();
            return;
        }
        catch (Exception ex) when ((ex is HttpRequestException or TaskCanceledException) && attempt < 3 && !token.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(attempt), token);
        }
    }
}

static string ReadSecret()
{
    if (Console.IsInputRedirected) return Console.ReadLine()?.Trim() ?? "";
    var text = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) { Console.WriteLine(); return text.ToString().Trim(); }
        if (key.Key == ConsoleKey.Backspace && text.Length > 0) text.Length--;
        if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
    }
}

internal sealed record RelayConfig(string OperatorHash, Dictionary<string, string> Agents);
internal sealed class AgentSlot
{
    public DateTimeOffset LastSeen { get; set; }
    public Guid LastCompleted { get; set; }
    public Pending? Current { get; set; }
}
internal sealed class Pending(Delivery delivery)
{
    public Delivery Delivery { get; } = delivery;
    public bool Delivered { get; set; }
    public TaskCompletionSource<Reply> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
