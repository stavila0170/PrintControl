using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text.Json;

namespace PrintControl;

internal sealed record MeshFilesAuthorization(string Browser, string Agent);

// The MeshCentral Files session uses binary data frames and separate acknowledgements.
internal sealed class MeshDriverFiles(WebSocket socket) : IDisposable
{
    private const int UploadBlock = 64 * 1024;
    private const int UploadWindow = 16;
    private readonly byte[] _received = new byte[UploadBlock + 512];

    internal static async Task<MeshDriverFiles> ConnectAsync(Uri endpoint, HttpMessageInvoker http, CancellationToken token)
    {
        var client = new ClientWebSocket();
        try
        {
            await client.ConnectAsync(endpoint, http, token);
            var session = new MeshDriverFiles(client);
            while (true)
            {
                var frame = await session.ReceiveAsync(token);
                if (!frame.Span.SequenceEqual("c"u8) && !frame.Span.SequenceEqual("cr"u8)) continue;
                await session.SendAsync("5"u8.ToArray(), WebSocketMessageType.Text, token);
                return session;
            }
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    internal async Task DownloadAsync(string path, long length, Stream destination, Action<long> received, CancellationToken token)
    {
        var id = Guid.NewGuid().ToString("N");
        await SendJsonAsync(new { action = "download", sub = "start", id, path }, token);
        while (true)
        {
            using var message = JsonDocument.Parse(await ReceiveAsync(token));
            var root = message.RootElement;
            if (!Has(root, "action", "download") || !Has(root, "id", id)) continue;
            if (!Has(root, "sub", "start")) throw new IOException("Agentul Mesh nu a putut deschide arhiva pentru descărcare.");
            break;
        }
        await SendJsonAsync(new { action = "download", sub = "startack", id }, token);
        long offset = 0;
        while (true)
        {
            var frame = await ReceiveAsync(token);
            if (!frame.IsEmpty && frame.Span[0] == (byte)'{')
            {
                using var message = JsonDocument.Parse(frame);
                if (Has(message.RootElement, "action", "download") && Has(message.RootElement, "sub", "cancel"))
                    throw new IOException("Agentul Mesh a întrerupt descărcarea arhivei.");
                continue;
            }
            if (frame.Length < 4) throw new IOException("Agentul Mesh a trimis un bloc de fișier incomplet.");
            var flags = BinaryPrimitives.ReadUInt32BigEndian(frame.Span);
            if (flags is not (0x01000000 or 0x01000001))
                throw new IOException("Agentul Mesh a trimis un bloc de fișier necunoscut.");
            var bytes = frame[4..];
            offset += bytes.Length;
            if (offset > length || (flags == 0x01000001 && offset != length))
                throw new IOException("Dimensiunea arhivei Mesh diferă de cea a pachetului exportat.");
            await destination.WriteAsync(bytes, token);
            received(offset);
            if (flags == 0x01000001) return;
            await SendJsonAsync(new { action = "download", sub = "ack", id }, token);
        }
    }

    internal async Task UploadAsync(string directory, long length, Stream source, Action<long> confirmed, CancellationToken token)
    {
        var id = Guid.NewGuid().ToString("N");
        await SendJsonAsync(new { action = "upload", reqid = id, path = directory, name = "driver-mesh.zip", size = length }, token);
        await ExpectUploadAsync("uploadstart", id, token);
        var buffer = new byte[UploadBlock + 1];
        var counts = new int[UploadWindow];
        long sent = 0, accepted = 0;
        while (sent < length)
        {
            var frames = 0;
            for (; frames < counts.Length && sent < length; frames++)
            {
                var bytes = (int)Math.Min(length - sent, UploadBlock);
                await source.ReadExactlyAsync(buffer.AsMemory(1, bytes), token);
                var frame = buffer[1] is 0 or (byte)'{'
                    ? buffer.AsMemory(0, bytes + 1)
                    : buffer.AsMemory(1, bytes);
                await SendAsync(frame, WebSocketMessageType.Binary, token);
                counts[frames] = bytes;
                sent += bytes;
            }
            for (var index = 0; index < frames; index++)
            {
                await ExpectUploadAsync("uploadack", id, token);
                accepted += counts[index];
                confirmed(accepted);
            }
        }
        await SendJsonAsync(new { action = "uploaddone", reqid = id }, token);
        await ExpectUploadAsync("uploaddone", id, token);
    }

    private async Task ExpectUploadAsync(string action, string id, CancellationToken token)
    {
        while (true)
        {
            using var message = JsonDocument.Parse(await ReceiveAsync(token));
            var root = message.RootElement;
            if (Has(root, "action", "uploaderror") || Has(root, "action", "uploadcancel"))
                throw new IOException("Agentul Mesh nu a putut primi arhiva driverului.");
            if (Has(root, "action", action) && Has(root, "reqid", id)) return;
        }
    }

    private Task SendJsonAsync(object message, CancellationToken token) =>
        SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, token);

    private async Task SendAsync(ReadOnlyMemory<byte> message, WebSocketMessageType type, CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(TimeSpan.FromSeconds(12));
        await socket.SendAsync(message, type, true, idle.Token);
    }

    private async Task<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(TimeSpan.FromSeconds(12));
        var length = 0;
        while (length < _received.Length)
        {
            var frame = await socket.ReceiveAsync(_received.AsMemory(length), idle.Token);
            if (frame.MessageType == WebSocketMessageType.Close) throw new IOException("Sesiunea Mesh Files s-a închis.");
            length += frame.Count;
            if (frame.EndOfMessage) return _received.AsMemory(0, length);
        }
        throw new IOException("Agentul Mesh a trimis un bloc de fișier prea mare.");
    }

    private static bool Has(JsonElement message, string key, string value) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty(key, out var property) &&
        property.ValueKind == JsonValueKind.String && property.ValueEquals(value);

    public void Dispose() => socket.Dispose();
}
