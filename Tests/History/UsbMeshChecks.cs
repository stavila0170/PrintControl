using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using PrintControl;

internal sealed class UsbMeshChecks : WebSocket
{
    private byte[] _response = [];
    private string _op = "";
    internal static void Run()
    {
        using var socket = new UsbMeshChecks();
        var method = typeof(MeshCommandChannel).GetMethod("UsbAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var valid = typeof(WindowsTarget).GetMethod("ValidUsb", BindingFlags.Static | BindingFlags.NonPublic)!;
        if ((bool)valid.Invoke(null,[new PrintRequest("usbList", PlanToken: new string('Z',64))])!)
            throw new Exception("Invalid USB stamp");
        foreach (var op in new[] { "usbList", "usbPoll", "usbEnable", "usbDisable", "usbRestart", "usbCycle" })
        {
            socket._op = op == "usbPoll" ? "usbList" : op;
            var request = op == "usbPoll" ? new PrintRequest("usbList", PlanToken: new string('A',64)) :
                op == "usbList" ? new PrintRequest(op) :
                new PrintRequest(op, @"USB\VID_1234&PID_5678\ABC", Driver: "usbprint", Port: "Hub 1 / 2", Address: "TEST-PC");
            if (op == "usbCycle")
            {
                if ((bool)valid.Invoke(null,[request])!) throw new Exception("Missing hub");
                request = request with { PlanToken = @"USB\ROOT_HUB30\TEST", TcpPort = 2 };
                if ((bool)valid.Invoke(null,[request with { TcpPort=0 }])!) throw new Exception("Invalid port");
            }
            if (!(bool)valid.Invoke(null,[request])! || (bool)valid.Invoke(null,[request with { All=true }])!)
                throw new Exception("USB request validation");
            var task = (Task<Reply>)method.Invoke(null,[socket,"testnodeid","TEST-PC",request,CancellationToken.None])!;
            if (task.GetAwaiter().GetResult().Read<JsonElement>().GetProperty("Machine").GetString() != "TEST-PC")
                throw new Exception("Mesh response mismatch");
        }
        Console.WriteLine("USB Mesh simulation passed");
    }

    public override Task SendAsync(ArraySegment<byte> data, WebSocketMessageType type, bool end, CancellationToken token)
    {
        using var doc = JsonDocument.Parse(data.AsMemory());
        var root = doc.RootElement;
        var command = root.GetProperty("cmds").GetString()!;
        var id = root.GetProperty("responseid").GetString();
        if (root.GetProperty("nodeids")[0].GetString() != "testnodeid" || command.Length > 65535 ||
            !command.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("TEST-PC"))))
            throw new Exception("Mesh destination mismatch");
        var payload = command.Split("$request = ")[1].Split('\'')[1];
        using var request = JsonDocument.Parse(Convert.FromBase64String(payload));
        if (request.RootElement.GetProperty("op").GetString() != _op) throw new Exception("Mesh operation mismatch");
        var result = $"PRINTCONTROL-SHARED-{id}:" +
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { ok=true, data=new { Machine="TEST-PC" } }));
        _response = JsonSerializer.SerializeToUtf8Bytes(new { action="runcommands", responseid=id, result });
        return Task.CompletedTask;
    }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
    {
        _response.AsSpan().CopyTo(buffer.AsSpan());
        return Task.FromResult(new WebSocketReceiveResult(_response.Length,WebSocketMessageType.Text,true));
    }
    public override WebSocketState State => WebSocketState.Open;
    public override string? SubProtocol => null;
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override void Abort() { }
    public override void Dispose() { }
    public override Task CloseAsync(WebSocketCloseStatus status, string? reason, CancellationToken token) => Task.CompletedTask;
    public override Task CloseOutputAsync(WebSocketCloseStatus status, string? reason, CancellationToken token) => Task.CompletedTask;
}
