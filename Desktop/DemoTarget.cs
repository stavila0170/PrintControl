using System.Text.Json;

namespace PrintControl;

internal sealed class DemoTarget : ITarget
{
    public static readonly Inventory Sample = new(UiText.Get("Atelier · Demo"), UiText.Get("Operator demonstrativ"), true, "Running",
    [
        new("Brother MFC-L2710DW", "Brother MFC-L2710DW series", "USB001", "Normal", 0, false, false, false, UiText.Get("Recepție")),
        new("Canon iR-ADV C3530", "Canon Generic Plus UFR II", "IP_192.0.2.34:9100", "Paused", 3, false, false, true, UiText.Get("Birou")),
        new("HP LaserJet Pro M404", "HP Universal Printing PCL 6", "IP_192.0.2.15:9100", "Normal", 0, false, true, true, UiText.Get("Etajul 1")),
        new("Microsoft Print to PDF", "Microsoft Print To PDF", "PORTPROMPT:", "Normal", 0, false, false, false, null),
        new("Zebra ZD421", "ZDesigner ZD421-203dpi ZPL", "IP_192.0.2.52:9100", "Offline", 1, true, false, false, UiText.Get("Depozit"))
    ],
    [
        new("USB001", null, "USB Monitor", false),
        new("IP_192.0.2.34:9100", "192.0.2.34", "Standard TCP/IP Port", false),
        new("IP_192.0.2.15:9100", "192.0.2.15", "Standard TCP/IP Port", false),
        new("PORTPROMPT:", null, "Local Port", false),
        new("IP_192.0.2.52:9100", "192.0.2.52", "Standard TCP/IP Port", false),
        new("IP_192.0.2.70:9100", "192.0.2.70", "Standard TCP/IP Port", true)
    ],
    [
        new("Brother MFC-L2710DW series", "Windows x64", "Brother", null),
        new("Canon Generic Plus UFR II", "Windows x64", "Canon", null),
        new("HP Universal Printing PCL 6", "Windows x64", "HP", null),
        new("Microsoft Print To PDF", "Windows x64", "Microsoft", null),
        new("ZDesigner ZD421-203dpi ZPL", "Windows x64", "Zebra", null)
    ], []) { ActiveUsers = [@"ATELIER\Operator"] };

    public Task<Reply> SendAsync(PrintRequest request, CancellationToken cancellationToken = default)
    {
        var data = request.Op switch
        {
            "inventory" => (object)Sample,
            "diagnostic" => new Output([UiText.Get("Atelier · date demonstrative"), "Spooler: Running",
                UiText.Get("Imprimantă vizată: ") + (request.Name ?? UiText.Get("întregul calculator")),
                UiText.Get("Jurnalul demonstrativ nu conține erori recente.")]),
            "jobs" => new Jobs(Sample.Printers.Any(item => item.Name == request.Name && item.JobCount > 0)
                ? [new PrintJob(1, UiText.Get("Raport atelier.pdf"), "Operator", "Paused", 2)] : []),
            "preview" => Preview(request),
            _ => null
        };
        return Task.FromResult(data is null
            ? Reply.Fail(UiText.Get("Date demonstrative. Selectează un calculator real pentru această comandă."))
            : new Reply(true, JsonSerializer.SerializeToElement(data, Protocol.Json), null));
    }

    private static Preview Preview(PrintRequest request)
    {
        var queues = Sample.Printers.Where(item => request.All || item.Name == request.Name).ToArray();
        return new Preview(new CleanupPlan(queues.Select(item => new QueueEntry(item.Name, item.Driver, item.Port)).ToArray(),
            request.CleanPorts ? queues.Where(item => item.Port.StartsWith("IP_")).Select(item => item.Port).ToArray() : [],
            request.CleanDrivers ? queues.Select(item => new DriverEntry(item.Driver, "Windows x64")).ToArray() : [],
            queues.Select(item => item.Name).ToArray(), request.RemoveStore && request.CleanDrivers, request.CleanRegistry), "demo");
    }
}
