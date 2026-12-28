using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace PrintControl;

public enum TerminalDriverKind { File = 1, Drive = 2, Vendor = 3 }

public sealed record TerminalDriverSource(TerminalDriverKind Kind, string Path, string? Inf);
public sealed record TerminalCommand(int Version, Guid Id, string? Machine, PrintRequest Request, TerminalDriverSource? DriverSource);
public sealed record TerminalReply(int Version, Guid Id, string Machine, Reply Reply);

public static class TerminalBridge
{
    public const string CommandPrefix = @".\PrintControl-Terminal.cmd executa ";
    public const string InspectPackage = "inspectDriverPackage";
    private const int Version = 1;
    private const int MaxCommand = 6000;
    private const int MaxReply = 4 * 1024 * 1024;
    private const string Start = "PRINTCONTROL-BEGIN";
    private const string End = "PRINTCONTROL-END";

    public static TerminalCommand Command(string? machine, PrintRequest request, TerminalDriverSource? driverSource = null) =>
        new(Version, Guid.NewGuid(), machine, request, driverSource);

    public static string EncodeCommand(TerminalCommand command)
    {
        var encoded = Encode(command);
        if (encoded.Length > MaxCommand) throw new ArgumentException("Comanda depășește limita terminalului Windows.");
        return encoded;
    }

    public static TerminalCommand ReadCommand(string text)
    {
        var command = Decode<TerminalCommand>(text, MaxCommand, 32768);
        var inspect = command.Request == new PrintRequest(InspectPackage) && command.DriverSource is { Kind: TerminalDriverKind.File, Inf: null };
        if (command.Version != Version || command.Id == Guid.Empty || command.Request is null ||
            !(inspect || Protocol.Valid(command.Request)) || command.Request.Package is not null ||
            (command.Machine?.Length ?? 0) > 128 ||
            command.DriverSource is { } source && (!inspect && command.Request.Op != "install" ||
                !Enum.IsDefined(source.Kind) || string.IsNullOrWhiteSpace(source.Path) || source.Path.Length > 4096 ||
                (source.Inf?.Length ?? 0) > 512))
            throw new InvalidDataException("Comanda PrintControl este invalidă.");
        return command;
    }

    public static string FormatReply(TerminalReply reply)
    {
        var encoded = Encode(reply);
        var lines = new StringBuilder().AppendLine(Start);
        for (var index = 0; index < encoded.Length; index += 64)
            lines.AppendLine(encoded.Substring(index, Math.Min(64, encoded.Length - index)));
        return lines.Append(End).ToString();
    }

    public static TerminalReply ReadReply(string text, TerminalCommand command)
    {
        if (text.Length > MaxReply * 2) throw new InvalidDataException("Răspunsul copiat este prea mare.");
        var end = text.LastIndexOf(End, StringComparison.Ordinal);
        var start = end < 0 ? -1 : text.LastIndexOf(Start, end, StringComparison.Ordinal);
        if (start < 0) throw new InvalidDataException("Copiază blocul complet, inclusiv PRINTCONTROL-BEGIN și PRINTCONTROL-END.");
        start += Start.Length;
        var payload = string.Concat(text[start..end].Where(character => !char.IsWhiteSpace(character)));
        var reply = Decode<TerminalReply>(payload, MaxReply, MaxReply);
        if (reply.Version != Version || reply.Id != command.Id || reply.Reply is null || string.IsNullOrWhiteSpace(reply.Machine))
            throw new InvalidDataException("Răspunsul nu aparține comenzii afișate. Copiază rezultatul ultimei comenzi.");
        if (command.Machine is not null && !string.Equals(command.Machine, reply.Machine, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Răspunsul provine de la {reply.Machine}. Destinația aleasă este {command.Machine}.");
        return reply;
    }

    public static async Task<TerminalReply> ExecuteAsync(TerminalCommand command, ITarget worker, string receipts)
    {
        var machine = Environment.MachineName;
        if (command.Machine is not null && !string.Equals(command.Machine, machine, StringComparison.OrdinalIgnoreCase))
            return Wrap(Reply.Fail($"Comanda este destinată calculatorului {command.Machine}. Terminalul curent este pe {machine}."));

        if (command.Request.Op is "inventory" or "diagnostic" or "jobs" or "preview" or "driverStatus" or InspectPackage or NetworkPrinting.Probe)
            return Wrap(await ExecuteRequestAsync());

        Directory.CreateDirectory(receipts);
        var receipt = Path.Combine(receipts, command.Id.ToString("N"));
        var result = receipt + ".json";
        try
        {
            using var started = new FileStream(receipt + ".started", FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        }
        catch (IOException) when (File.Exists(receipt + ".started"))
        {
            if (!File.Exists(result))
                return Wrap(Reply.Fail("Comanda a fost deja pornită. Verifică rezultatul din terminal sau actualizează inventarul."));
            var saved = JsonSerializer.Deserialize<TerminalReply>(await File.ReadAllTextAsync(result), Protocol.Json);
            return saved ?? Wrap(Reply.Fail("Rezultatul anterior este incomplet. Actualizează inventarul."));
        }

        var response = Wrap(await ExecuteRequestAsync());
        await File.WriteAllTextAsync(receipt + ".tmp", JsonSerializer.Serialize(response, Protocol.Json));
        File.Move(receipt + ".tmp", result);
        return response;

        TerminalReply Wrap(Reply reply) => new(Version, command.Id, machine, reply);

        async Task<Reply> ExecuteRequestAsync()
        {
            try
            {
                var request = command.Request;
                if (command.DriverSource is { } source)
                {
                    var local = worker is WindowsTarget { IsLocal: true };
                    if (request.Op == InspectPackage)
                    {
                        using var archive = await DriverPackage.ReadAsync(source.Kind, source.Path, local);
                        return new Reply(true, JsonSerializer.SerializeToElement(archive.Inspect(), Protocol.Json), null);
                    }
                    var status = (await worker.SendAsync(new("driverStatus", Driver: request.Driver))).Read<DriverStatus>();
                    if (!status.Installed)
                    {
                        using var archive = await DriverPackage.ReadAsync(source.Kind, source.Path, local);
                        if (local) return await ((WindowsTarget)worker).InstallArchiveAsync(request, archive, source.Inf);
                        var (package, inf) = archive.Prepare(source.Inf);
                        request = request with { Package = package, Inf = inf };
                    }
                }
                return await worker.SendAsync(request);
            }
            catch (Exception ex) { return Reply.Fail(ex.Message); }
        }
    }

    private static string Encode<T>(T value)
    {
        using var buffer = new MemoryStream();
        using (var zip = new BrotliStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            JsonSerializer.Serialize(zip, value, Protocol.Json);
        return Convert.ToBase64String(buffer.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static T Decode<T>(string text, int maxEncoded, int maxDecoded)
    {
        if (text.Length == 0 || text.Length > maxEncoded ||
            text.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-' && c != '_'))
            throw new InvalidDataException("Format PrintControl invalid.");
        var base64 = text.Replace('-', '+').Replace('_', '/').PadRight((text.Length + 3) / 4 * 4, '=');
        using var buffer = new MemoryStream(Convert.FromBase64String(base64));
        using var zip = new BrotliStream(buffer, CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = zip.Read(chunk)) > 0)
        {
            if (decoded.Length + read > maxDecoded) throw new InvalidDataException("Datele PrintControl depășesc limita de citire.");
            decoded.Write(chunk, 0, read);
        }
        return JsonSerializer.Deserialize<T>(decoded.ToArray(), Protocol.Json)
            ?? throw new InvalidDataException("Date PrintControl incomplete.");
    }
}
