using System.Text;
using PrintControl;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
var target = new WindowsTarget();
if (args is ["executa", var encoded])
{
    if (!await ExecuteEncodedAsync(encoded)) Environment.ExitCode = 1;
    return;
}
if (args is ["sesiune"])
{
    Console.WriteLine($"PrintControl · sesiune pe {Environment.MachineName}");
    Console.WriteLine("Lipește linia copiată din interfață. Scrie iesire pentru închidere.");
    while (true)
    {
        Console.Write("Cerere PrintControl> ");
        var line = Console.ReadLine()?.Trim();
        if (line is null || line.Equals("iesire", StringComparison.OrdinalIgnoreCase)) break;
        if (line.Length == 0) continue;
        if (!line.StartsWith(TerminalBridge.CommandPrefix, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Lipește comanda completă copiată din PrintControl.");
            continue;
        }
        Console.WriteLine();
        await ExecuteEncodedAsync(line[TerminalBridge.CommandPrefix.Length..]);
    }
    return;
}
if (args.Length > 0)
{
    Console.Error.WriteLine("Folosește PrintControl-Terminal.cmd pentru meniu, sesiune pentru mai multe cereri sau comanda din interfață.");
    Environment.ExitCode = 2;
    return;
}
Console.WriteLine($"PrintControl Terminal · {Environment.MachineName}");

while (true)
{
    Console.WriteLine("""

        1  Imprimante și stare
        2  Lucrări din coadă
        3  Pagină de test
        4  Pauză sau reluare
        5  Diagnostic
        6  Instalare imprimantă
        7  Curățare imprimante
        8  Porturi și drivere
        9  Repornire Spooler
        0  Ieșire
        """);
    Console.Write("Alege o opțiune: ");
    var choice = Console.ReadLine()?.Trim();
    if (choice is null or "0") return;

    try
    {
        switch (choice)
        {
            case "1":
                ShowInventory(await GetInventory());
                break;
            case "2":
                await ShowJobsAsync();
                break;
            case "3":
                var printer = await PickQueueAsync();
                Show(await Request<Output>(new("test", printer.Name)));
                break;
            case "4":
                await ChangeQueueAsync();
                break;
            case "5":
                await DiagnoseAsync();
                break;
            case "6":
                await InstallAsync();
                break;
            case "7":
                await CleanupAsync();
                break;
            case "8":
                ShowPortsAndDrivers(await GetInventory());
                break;
            case "9":
                if (Confirm("Repornești Spooler? Lucrările active pot fi întrerupte."))
                    Show(await Request<Output>(new("restartSpooler")));
                break;
            default:
                Console.WriteLine("Alege o opțiune între 0 și 9.");
                break;
        }
    }
    catch (EndOfStreamException) { return; }
    catch (Exception exception) { Console.Error.WriteLine("Eroare: " + exception.Message); }
}

async Task<bool> ExecuteEncodedAsync(string encodedCommand)
{
    try
    {
        var command = TerminalBridge.ReadCommand(encodedCommand);
        var state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrintControl", "Terminal");
        var response = await TerminalBridge.ExecuteAsync(command, target, state);
        Console.WriteLine(TerminalBridge.FormatReply(response));
        return true;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine("Eroare PrintControl: " + exception.Message);
        return false;
    }
}

async Task<T> Request<T>(PrintRequest request) => (await target.SendAsync(request)).Read<T>();

Task<Inventory> GetInventory() => Request<Inventory>(new("inventory"));

static Printer[] ShowInventory(Inventory inventory)
{
    var queues = inventory.Printers.OrderBy(item => item.Name).ToArray();
    Console.WriteLine($"{inventory.Machine} | Cont: {inventory.Account} | Spooler: {inventory.Spooler}");
    if (queues.Length == 0) Console.WriteLine("Inventarul a returnat zero cozi.");
    for (var index = 0; index < queues.Length; index++)
    {
        var item = queues[index];
        Console.WriteLine($"{index + 1,3}. {item.Name} | {item.DisplayStatus} | {item.Port} | Lucrări: {item.JobLabel}");
        Console.WriteLine($"     Driver: {item.Driver}");
    }
    foreach (var warning in inventory.Warnings) Console.WriteLine(warning);
    return queues;
}

static void ShowPortsAndDrivers(Inventory inventory)
{
    Console.WriteLine($"Porturi pe {inventory.Machine}");
    foreach (var port in inventory.Ports)
        Console.WriteLine($"  {port.Name} | {port.Address} | {port.Monitor}");
    Console.WriteLine("Drivere");
    foreach (var driver in inventory.Drivers)
        Console.WriteLine($"  {driver.Name} | {driver.Environment} | {driver.Manufacturer}");
    foreach (var warning in inventory.Warnings) Console.WriteLine(warning);
}

async Task<Printer> PickQueueAsync()
{
    var queues = ShowInventory(await GetInventory());
    if (queues.Length == 0) throw new InvalidOperationException("Inventarul nu conține cozi de selectat.");
    return PickQueue(queues, Ask("Numărul imprimantei"));
}

static Printer PickQueue(Printer[] queues, string selection)
{
    if (int.TryParse(selection, out var index) && index > 0 && index <= queues.Length) return queues[index - 1];
    throw new ArgumentException("Număr de imprimantă invalid.");
}

async Task ShowJobsAsync()
{
    var printer = await PickQueueAsync();
    var jobs = (await Request<Jobs>(new("jobs", printer.Name))).JobsList;
    if (jobs.Length == 0)
    {
        Console.WriteLine("Coada este goală.");
        return;
    }
    foreach (var job in jobs)
        Console.WriteLine($"  ID {job.Id} | {job.Document} | {job.User} | {job.Status} | Pagini: {job.Pages}");
    var choice = Ask("ID-ul lucrării pentru anulare, Enter pentru întoarcere");
    if (choice.Length == 0) return;
    if (!uint.TryParse(choice, out var id) || jobs.FirstOrDefault(item => item.Id == id) is not { } selected)
        throw new ArgumentException("Alege ID-ul unei lucrări din listă.");
    if (Confirm($"Anulezi lucrarea {selected.Id} din «{printer.Name}»?"))
        Show(await Request<Output>(new("cancelJob", printer.Name, JobId: selected.Id,
            Document: selected.Document, JobUser: selected.User)));
}

async Task ChangeQueueAsync()
{
    var printer = await PickQueueAsync();
    var operation = Ask("P pentru pauză sau R pentru reluare").ToUpperInvariant() switch
    {
        "P" => "pause",
        "R" => "resume",
        _ => throw new ArgumentException("Alege P sau R.")
    };
    Show(await Request<Output>(new(operation, printer.Name)));
}

async Task DiagnoseAsync()
{
    var queues = ShowInventory(await GetInventory());
    var selected = Ask("Numărul imprimantei sau Enter pentru diagnostic general");
    var name = selected.Length == 0 ? null : PickQueue(queues, selected).Name;
    Show(await Request<Output>(new("diagnostic", name)));
}

async Task InstallAsync()
{
    var inventory = await GetInventory();
    EnsureAdministrator(inventory);
    var source = Ask("Cale INF/ZIP, link HTTPS ZIP sau Enter pentru driverele de pe calculator").Trim('"');
    string driver;
    string? inf = null;
    var kind = DriverPackage.TryDriveLink(source, out _) ? TerminalDriverKind.Drive : DriverPackage.IsCloud(source)
        ? TerminalDriverKind.Vendor : TerminalDriverKind.File;
    if (source.Length > 0) Console.WriteLine("Se citesc modelele din pachet…");
    using var archive = source.Length == 0 ? null : await DriverPackage.ReadAsync(kind, source, localInstall: true);
    if (archive is null)
    {
        var drivers = inventory.Drivers.Select(item => item.Name).Distinct().Order().ToArray();
        var choice = ChooseDriver(drivers, "Numărul driverului sau denumirea completă pentru căutare automată");
        driver = int.TryParse(choice, out var selected) && selected >= 1 && selected <= drivers.Length ? drivers[selected - 1] : choice;
    }
    else
    {
        var models = archive.Inspect().Models;
        DriverPackageModel? model = null;
        if (models.Length == 1)
        {
            model = models[0];
            Console.WriteLine($"Model detectat: {model.Label}");
        }
        else if (models.Length > 1)
        {
            var query = Ask("O parte din denumirea modelului sau Enter pentru toate modelele");
            var matches = models.Where(item => item.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            if (matches.Length == 0) throw new ArgumentException("Niciun model nu corespunde căutării.");
            var choice = ChooseDriver(matches.Select(item => item.Label).ToArray(), "Numărul modelului");
            if (!int.TryParse(choice, out var selected) || selected < 1 || selected > matches.Length)
                throw new ArgumentException("Alege numărul unui model din listă.");
            model = matches[selected - 1];
        }
        driver = model?.Name ?? Required("Nu s-au detectat modele. Introdu numele driverului");
        inf = model?.Inf ?? Ask("Cale relativă INF, dacă ZIP-ul conține mai multe");
    }
    var name = Ask($"Nume coadă în Windows, Enter pentru «{driver}»");
    if (name.Length == 0) name = driver.Replace('\\', '-').Replace('/', '-');
    foreach (var port in inventory.Ports) Console.WriteLine($"  {port.Name} | {port.Address} | {port.Monitor}");
    var existingPort = Ask("Port existent, de exemplu USB001, sau Enter pentru TCP/IP");
    string? address = null;
    var tcpPort = 9100;
    if (existingPort.Length == 0)
    {
        address = Required("Adresă IP sau DNS a imprimantei");
        var answer = Ask("Port RAW TCP, Enter pentru 9100");
        if (answer.Length > 0 && (!int.TryParse(answer, out tcpPort) || tcpPort is < 1 or > 65535))
            throw new ArgumentException("Port TCP invalid.");
    }
    Console.WriteLine("Se configurează imprimanta…");
    var request = new PrintRequest("install", name, Driver: driver, Port: existingPort.Length > 0 ? existingPort : null,
        Address: address, TcpPort: tcpPort, AutoDriver: archive is null);
    var result = archive is null || (await Request<DriverStatus>(new("driverStatus", Driver: driver))).Installed
        ? await target.SendAsync(request) : await target.InstallArchiveAsync(request, archive, inf);
    Show(result.Read<Output>());
}

static string ChooseDriver(string[] drivers, string prompt)
{
    for (var index = 0; index < drivers.Length; index++) Console.WriteLine($"  {index + 1,3}. {drivers[index]}");
    return Required(prompt);
}

async Task CleanupAsync()
{
    var inventory = await GetInventory();
    EnsureAdministrator(inventory);
    var queues = ShowInventory(inventory);
    if (queues.Length == 0) return;
    var selected = Ask("Numărul imprimantei sau TOATE");
    var all = selected.Equals("TOATE", StringComparison.OrdinalIgnoreCase);
    var name = all ? null : PickQueue(queues, selected).Name;
    var ports = Confirm("Elimini și porturile asociate nefolosite?");
    var drivers = Confirm("Elimini și driverele asociate nefolosite?");
    var store = drivers && Confirm("Soliciți și eliminarea pachetelor din Driver Store?");
    var registry = Confirm("Elimini cheile rămase ale cozilor după export?");
    var request = new PrintRequest("preview", name, all, ports, drivers, store, registry);
    var preview = await Request<Preview>(request);
    Console.WriteLine($"Destinație: {inventory.Machine}");
    foreach (var queue in preview.Plan.Queues) Console.WriteLine($"  Coadă     {queue.Name}");
    foreach (var port in preview.Plan.Ports) Console.WriteLine($"  Port      {port}");
    foreach (var driver in preview.Plan.Drivers) Console.WriteLine($"  Driver    {driver.Name} · {driver.Environment}");
    foreach (var device in preview.Plan.Devices ?? []) Console.WriteLine($"  PnP       {device}");
    if (preview.Plan.RemoveStore) Console.WriteLine("  Solicită eliminarea pachetelor din Driver Store.");
    if (preview.Plan.CleanRegistry)
        foreach (var key in preview.Plan.Registry) Console.WriteLine($"  Registry  {key} · export dacă rămâne cheia");
    if (Confirm("Confirmi eliminarea elementelor din plan? Lucrările din cozile eliminate se pierd."))
        Show(await Request<Output>(request with { Op = "cleanup", PlanToken = preview.Token }));
}

static string Ask(string prompt)
{
    Console.Write(prompt + ": ");
    return Console.ReadLine()?.Trim() ?? throw new EndOfStreamException();
}

static string Required(string prompt)
{
    var value = Ask(prompt);
    return value.Length > 0 ? value : throw new ArgumentException("Valoarea este obligatorie.");
}

static bool Confirm(string message) => Ask(message + " Scrie DA pentru confirmare").Equals("DA", StringComparison.OrdinalIgnoreCase);

static void EnsureAdministrator(Inventory inventory)
{
    if (!inventory.Admin) throw new InvalidOperationException("Operația cere un terminal cu drepturi de administrator pe acest PC.");
}

static void Show(Output output)
{
    foreach (var line in output.Lines) Console.WriteLine(line);
    if (output.Partial) Console.WriteLine("Operația este parțială. Verifică elementele raportate cu eroare.");
}
