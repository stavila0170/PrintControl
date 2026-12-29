using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Text.RegularExpressions;

namespace PrintControl;

public partial class MainWindow
{
    private static bool SupportsSharedPrinting(ITarget? target) => target is WindowsTarget or MeshCentralTarget { IsConnected: true };

    private static bool IsSharedPrinterAddress(string? value) => value is { Length: > 4 } &&
        value.StartsWith(@"\\", StringComparison.Ordinal) && value[2..].Split('\\') is [{ Length: > 0 }, { Length: > 0 }];

    private static string HostForPrinterShare(Profile profile, string machine) =>
        SharedPrinting.ValidHost(profile.Portal?.Dns) ? profile.Portal!.Dns! : machine;

    private static string? SharedPrinterAddressFor(PrinterRow row) =>
        row.Printer.Shared && !string.IsNullOrWhiteSpace(row.Printer.ShareName)
            ? $@"\\{HostForPrinterShare(row.Profile, row.Machine)}\{row.Printer.ShareName}"
            : IsSharedPrinterAddress(row.Printer.Name) ? row.Printer.Name : null;

    private static bool CanAccessRegisteredPrinter(PrinterRow row) => row.RegistrationOnly && row.SavedAt is null &&
        SupportsSharedPrinting(row.Profile.Target) && SharedPrinting.ValidConnectionAddress(row.Printer.Name) &&
        !row.Profile.SharedPrinterRemovalNotices.ContainsKey(row.Printer.Name);

    private string? RegisteredConnectionForRemoval(PrinterRow row)
    {
        if (row.SavedAt is not null || row.Profile != _target || AllPrinters.IsChecked == true ||
            !SupportsSharedPrinting(row.Profile.Target) || !IsSharedPrinterAddress(row.Printer.Name)) return null;
        if (row.RegistrationOnly)
            return SharedPrinting.ValidConnectionAddress(row.Printer.Name) ? row.Printer.Name : null;
        var registrations = _inventories.GetValueOrDefault(row.Profile)?.RegisteredConnections ??
                            row.Profile.Portal?.RegisteredConnections ?? [];
        var candidates = registrations.Concat(row.Profile.SharedPrinterRemovalNotices.Keys)
            .Where(SharedPrinting.ValidConnectionAddress).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var exact = candidates.FirstOrDefault(address => string.Equals(address, row.Printer.Name, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        var aliases = candidates.Where(address => SessionContainsSharedQueue(address,
            KnownSharedQueue(row.Profile, address), [row.Printer.Name])).Take(2).ToArray();
        return aliases.Length == 1 ? aliases[0] : null;
    }

    private static Dictionary<string, string?> SharedConfirmations(PortalProfile portal) =>
        new(portal.SharedPrinterConfirmations ?? [], StringComparer.OrdinalIgnoreCase);

    private bool SaveSharedConfirmations(Profile profile, Dictionary<string, string?> confirmations)
    {
        if (profile.Portal is not { } portal) return true;
        var next = portal with { SharedPrinterConfirmations = confirmations };
        profile.Portal = next;
        try
        {
            _portalStore.SaveExisting(next);
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
            return false;
        }
    }

    private bool RememberSharedConfirmation(Profile profile, string connection, string? queueName)
    {
        if (profile.Portal is not { } portal) return true;
        var confirmations = SharedConfirmations(portal);
        if (confirmations.TryGetValue(connection, out var previous) && (queueName is null || previous == queueName)) return true;
        confirmations[connection] = queueName;
        return SaveSharedConfirmations(profile, confirmations);
    }

    private string? KnownSharedQueue(Profile profile, string connection)
    {
        if (profile.SharedPrinterActivations.GetValueOrDefault(connection)?.QueueName is { } current) return current;
        if (profile.Portal?.SharedPrinterConfirmations?.GetValueOrDefault(connection) is { } saved) return saved;
        var parts = connection[2..].Split('\\');
        var host = FindSharedPrinterHost(parts[0]);
        var printers = host is null ? [] : _inventories.GetValueOrDefault(host)?.Printers ?? host.Portal?.Printers ?? [];
        return printers.FirstOrDefault(printer => printer.Shared &&
            string.Equals(printer.ShareName, parts[1], StringComparison.OrdinalIgnoreCase))?.Name;
    }

    private static bool SessionContainsSharedQueue(string connection, string? queue, IEnumerable<string> sessionNames)
    {
        var expected = connection[2..].Split('\\');
        foreach (var name in sessionNames)
        {
            if (!IsSharedPrinterAddress(name) || name.Any(char.IsControl)) continue;
            var actual = name[2..].Split('\\');
            var sameHost = string.Equals(expected[0], actual[0], StringComparison.OrdinalIgnoreCase) ||
                Uri.CheckHostName(expected[0]) == UriHostNameType.Dns && Uri.CheckHostName(actual[0]) == UriHostNameType.Dns &&
                (!expected[0].Contains('.') || !actual[0].Contains('.')) &&
                string.Equals(expected[0].Split('.')[0], actual[0].Split('.')[0], StringComparison.OrdinalIgnoreCase);
            if (sameHost && (string.Equals(expected[1], actual[1], StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(queue, actual[1], StringComparison.OrdinalIgnoreCase))) return true;
        }
        return false;
    }

    private async Task ReadSharedSessionConnectionsAsync(Profile profile, Inventory inventory)
    {
        if (_busy || !InventoryPageOpen || profile != _target || profile.ReadingSharedPrinterSessions ||
            profile.Target is not MeshCentralTarget { IsConnected: true } mesh || inventory.ActiveUsers is not { Length: > 0 } ||
            DateTimeOffset.Now < profile.NextSharedPrinterCheck) return;
        var connections = (inventory.RegisteredConnections ?? profile.Portal?.RegisteredConnections ?? [])
            .Where(SharedPrinting.ValidConnectionAddress).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (connections.Length == 0) return;

        profile.ReadingSharedPrinterSessions = true;
        profile.NextSharedPrinterCheck = DateTimeOffset.Now.AddMinutes(1);
        var revision = _inventoryViewRevision;
        try
        {
            var request = connections.Length == 1
                ? new PrintRequest(SharedPrinting.SessionConnections, Name: KnownSharedQueue(profile, connections[0]), Address: connections[0])
                : new PrintRequest(SharedPrinting.SessionConnections);
            var reply = await mesh.SendAsync(request, _windowLifetime.Token);
            var session = reply.Read<SharedPrinterSessionConnections>();
            if (_busy || profile != _target || profile.Target != mesh || revision != _inventoryViewRevision ||
                _windowLifetime.IsCancellationRequested)
            {
                profile.NextSharedPrinterCheck = default;
                return;
            }
            var inventoryNow = _inventories.GetValueOrDefault(profile);
            if (inventoryNow?.ActiveUsers is not { Length: > 0 } users ||
                !users.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(inventory.ActiveUsers))
            {
                profile.NextSharedPrinterCheck = default;
                return;
            }
            var live = (inventoryNow.RegisteredConnections ?? profile.Portal?.RegisteredConnections ?? [])
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var saved = profile.Portal is { } portal ? SharedConfirmations(portal) : [];
            var save = false;
            foreach (var connection in connections.Where(live.Contains))
            {
                var alias = KnownSharedQueue(profile, connection);
                if (SessionContainsSharedQueue(connection, alias, session.Connections ?? []))
                {
                    if (profile.SharedPrinterActivations.GetValueOrDefault(connection)?.Confirmed != true)
                        profile.SharedPrinterActivations[connection] = new PrinterActivationNotice(true,
                            UiText.Get("Windows a reconfirmat imprimanta în sesiunea utilizatorului."), alias);
                    if (!saved.TryGetValue(connection, out var previous) || previous is null && alias is not null)
                    {
                        saved[connection] = alias;
                        save = true;
                    }
                }
                else if (session.Complete && profile.SharedPrinterActivations.GetValueOrDefault(connection)?.Confirmed == true)
                    profile.SharedPrinterActivations.Remove(connection);
            }
            if (save && !SaveSharedConfirmations(profile, saved))
                SetStatus(UiText.Get("Windows a confirmat conexiunea. Salvarea confirmării pe acest PC a eșuat."), true);
            ApplyFilter();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or
            System.Net.WebSockets.WebSocketException or OperationCanceledException or System.Text.Json.JsonException)
        {
            profile.NextSharedPrinterCheck = DateTimeOffset.Now.AddSeconds(30);
        }
        finally { profile.ReadingSharedPrinterSessions = false; }
    }

    private string DescribePrinterActivation(Profile destination, string connection, SharedPrinterActivationResult result)
    {
        if (result.ErrorCode is not (10 or 1805 or 3019)) return result.Message;
        var parts = connection[2..].Split('\\');
        var source = FindSharedPrinterHost(parts[0]);
        if (source is null) return result.Message;
        var sourceInventory = _inventories.GetValueOrDefault(source);
        var queues = sourceInventory?.Printers ?? source.Portal?.Printers ?? [];
        var queue = queues.FirstOrDefault(printer => printer.Shared &&
            string.Equals(printer.ShareName, parts[1], StringComparison.OrdinalIgnoreCase));
        if (queue is null || string.IsNullOrWhiteSpace(queue.Driver)) return result.Message;
        var sourceDriver = sourceInventory?.Drivers.FirstOrDefault(driver => string.Equals(driver.Name, queue.Driver, StringComparison.OrdinalIgnoreCase));
        var environment = string.IsNullOrWhiteSpace(sourceDriver?.Environment) ? "" : $" ({sourceDriver.Environment})";
        var detail = UiText.Format($" Gazda raportează driverul «{queue.Driver}»{environment}.");
        if (_inventories.TryGetValue(destination, out var local) &&
            !local.Warnings.Any(warning => warning.StartsWith("Inventar drivere:", StringComparison.Ordinal)) &&
            !local.Drivers.Any(driver => string.Equals(driver.Name, queue.Driver, StringComparison.OrdinalIgnoreCase)))
            detail += UiText.Format($" Driverul exact nu apare în inventarul de pe {local.Machine}.");
        return result.Message + detail;
    }

    private async void ActivateRegisteredPrinterClick(object sender, RoutedEventArgs e)
    {
        if (_busy || PrinterGrid.SelectedItem is not PrinterRow row || row.Activation?.Confirmed == true || !CanAccessRegisteredPrinter(row) ||
            row.Profile.Target is not { } target) return;

        var profile = row.Profile;
        var connection = row.Printer.Name;
        var restartSpooler = target is WindowsTarget && RestartSpoolerBeforeActivation.IsChecked == true;
        RestartSpoolerBeforeActivation.IsChecked = false;
        await RunAsync(UiText.Format($"Se activează imprimanta pe {row.Machine}…"), async () =>
        {
            SharedPrinterActivationResult result;
            string? driverMessage = null;
            SharedPrinter? exactQueue = null;
            try
            {
                if (target is MeshCentralTarget mesh)
                {
                    var parts = connection[2..].Split('\\');
                    (exactQueue, driverMessage) = await PrepareExactSharedDriverAsync(mesh, parts[0], parts[1]);
                }
                SetStatus(UiText.Format($"Se conectează imprimanta în sesiunea utilizatorului de pe {row.Machine}…"));
                result = (await target.SendAsync(new PrintRequest(SharedPrinting.Activate, Name: exactQueue?.Name, Address: connection)
                    { RestartSpooler = restartSpooler, DriverPackage = exactQueue?.DriverPackage }, _windowLifetime.Token))
                    .Read<SharedPrinterActivationResult>();
            }
            catch (Exception ex) when (!_windowLifetime.IsCancellationRequested)
            {
                profile.SharedPrinterActivations[connection] = new PrinterActivationNotice(false,
                    driverMessage is null ? ex.Message : $"{driverMessage} {ex.Message}");
                ApplyFilter();
                throw;
            }
            var confirmed = result.ActivatedCount > 0;
            var message = DescribePrinterActivation(profile, connection, result);
            if (driverMessage is not null) message = $"{driverMessage} {message}";
            profile.SharedPrinterActivations[connection] = new PrinterActivationNotice(confirmed, message, exactQueue?.Name);
            var stored = !confirmed || RememberSharedConfirmation(profile, connection, exactQueue?.Name);
            ApplyFilter();
            SetStatus(stored ? message : UiText.Format($"{message} Salvarea confirmării pe acest PC a eșuat."), !confirmed || !stored);
        });
    }

    private async void RemoveRegisteredPrinterClick(object sender, RoutedEventArgs e)
    {
        if (_busy || PrinterGrid.SelectedItem is not PrinterRow row || RegisteredConnectionForRemoval(row) is not { } connection ||
            row.Profile.Target is not { } destination) return;
        var profile = row.Profile;
        var alias = KnownSharedQueue(profile, connection);
        if (!Confirm(UiText.Format($"Elimini conexiunea {connection} de pe {row.Machine} pentru toți utilizatorii? ") +
                     UiText.Get("Imprimanta de pe gazdă și driverul disponibil pe PC se păstrează."), UiText.Get("Elimină imprimanta partajată"))) return;
        if (_target != profile || profile.Target != destination) return;

        await RunAsync(UiText.Format($"Se elimină conexiunea de pe {row.Machine}…"), async () =>
        {
            var result = (await destination.SendAsync(new PrintRequest(SharedPrinting.RemoveConnection,
                Name: alias, Address: connection), _windowLifetime.Token)).Read<SharedPrinterRemovalResult>();
            if (result.RegistrationRemoved)
            {
                profile.SharedPrinterActivations.Remove(connection);
                if (result.Complete) profile.SharedPrinterRemovalNotices.Remove(connection);
                else profile.SharedPrinterRemovalNotices[connection] = result.Message;
                if (_inventories.GetValueOrDefault(profile) is { } current)
                {
                    var registrations = current.RegisteredConnections ?? profile.Portal?.RegisteredConnections ?? [];
                    var inventory = current with
                    {
                        RegisteredConnections = registrations.Where(name => !string.Equals(name, connection, StringComparison.OrdinalIgnoreCase)).ToArray(),
                        Printers = current.Printers.Where(printer => !SessionContainsSharedQueue(connection, alias, [printer.Name])).ToArray()
                    };
                    AcceptInventory(inventory, observed: false);
                }
                else ApplyFilter();
            }
            SetStatus(result.Message, !result.Complete);
        });
    }

    private async Task<(SharedPrinter? Queue, string Message)> PrepareExactSharedDriverAsync(
        MeshCentralTarget destination, string host, string shareName)
    {
        var source = FindSharedPrinterHost(host);
        if (source?.Portal is null && source?.Target is not MeshCentralTarget)
            return (null, UiText.Format($"Gazda {host} nu este identificată în lista Mesh. Se încearcă activarea cu driverul disponibil pe destinatar."));

        ITarget? opened = null;
        try
        {
            if (source.Portal is not null)
            {
                try { opened = await OpenSharedDriverHostAsync(source.Portal, host); }
                catch (Exception) when (source.Target is MeshCentralTarget { IsConnected: true } &&
                    !_windowLifetime.IsCancellationRequested) { }
            }
            if ((opened ?? source.Target) is not MeshCentralTarget { IsConnected: true } meshSource ||
                meshSource.SameNodeAs(destination))
                throw new InvalidOperationException(UiText.Format($"Deschide o conexiune Mesh cu gazda {host} pentru a verifica pachetul exact."));

            SetStatus(UiText.Format($"Se verifică pachetul driverului pentru «{shareName}» de pe {host}…"));
            var queue = await ResolveSharedQueueAsync(meshSource, host, shareName, includePackage: true);
            if (queue.DriverPackage is not { IsValid: true } package ||
                !string.Equals(package.Driver, queue.DriverName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(UiText.Format($"Gazda {host} nu a confirmat amprenta pachetului de driver."));

            var preparation = (await destination.SendAsync(new PrintRequest(SharedPrinting.CheckDriverPackage)
                { DriverPackage = package }, _windowLifetime.Token)).Read<SharedDriverCheck>();
            var version = package.Version is { Length: > 0 } number ? $" {number}" : "";
            if (preparation.Matches)
                return (queue, UiText.Format($"Pachetul driverului «{package.Driver}»{version} corespunde pachetului de pe {host}."));
            if (package.CatalogSha256 is null)
                throw new InvalidOperationException(UiText.Format($"Pachetul driverului «{package.Driver}» de pe {host} nu are un catalog care să poată fi verificat pentru transfer."));
            return (queue, await CopySharedDriverAsync(meshSource, destination, shareName, package.Driver, package));
        }
        finally { (opened as IDisposable)?.Dispose(); }
    }

    private async void DiagnoseSharedConnectionClick(object sender, RoutedEventArgs e)
    {
        if (_busy || PrinterGrid.SelectedItem is not PrinterRow row || !CanAccessRegisteredPrinter(row) ||
            row.Profile.Target is not { } target) return;

        var connection = row.Printer.Name;
        await RunAsync(UiText.Format($"Se verifică accesul la imprimanta partajată de pe {row.Machine}…"), async () =>
        {
            var parts = connection[2..].Split('\\');
            var host = CheckSharedPrinterHostAsync(parts[0], parts[1]);
            var destination = target.SendAsync(new(SharedPrinting.DiagnoseConnection, Address: connection), _windowLifetime.Token);
            await Task.WhenAll(host, destination);
            var result = (await destination).Read<SharedPrinterDiagnostic>();
            var source = await host;
            var lines = new List<string> { UiText.Format($"De pe {result.Machine} către {result.Connection}"), "" };
            lines.AddRange(result.Lines.Select(UiText.Get));
            lines.Add("");
            if (source.Queue is { DriverName: { } driver } queue)
            {
                var spooler = queue.Spooler switch { "Running" => UiText.Get("pornit"), "Stopped" => UiText.Get("oprit"), _ => UiText.Get("stare neconfirmată") };
                lines.Add(UiText.Format($"Gazda {parts[0]} a confirmat partajarea. Spooler {spooler}."));
                lines.Add(UiText.Format($"Driverul cerut de partajare: {driver}."));
                lines.Add(result.InstalledDrivers switch
                {
                    null => UiText.Format($"Windows nu a confirmat lista driverelor de pe {result.Machine}."),
                    var installed when installed.Contains(driver, StringComparer.OrdinalIgnoreCase) =>
                        UiText.Format($"Driverul exact este înregistrat pe {result.Machine}."),
                    _ => UiText.Format($"Driverul exact lipsește din lista de pe {result.Machine}.")
                });
            }
            else lines.Add(UiText.Format($"Verificarea separată a gazdei {parts[0]}: {source.Error}"));

            var report = string.Join(Environment.NewLine, lines);
            SetStatus(UiText.Format($"Verificarea accesului de pe {result.Machine} s-a încheiat."));
            MessageBox.Show(this, report, UiText.Get("Acces la imprimanta partajată"), MessageBoxButton.OK, MessageBoxImage.Information);
        });
    }

    private async Task<(SharedPrinter? Queue, string? Error)> CheckSharedPrinterHostAsync(string host, string shareName)
    {
        var profile = FindSharedPrinterHost(host);
        ITarget? opened = null;
        try
        {
            var target = profile?.Target;
            if (profile?.Portal is { } portal)
            {
                try { opened = await OpenSharedDriverHostAsync(portal, host); }
                catch (Exception) when (SupportsSharedPrinting(target) && !_windowLifetime.IsCancellationRequested) { }
                target = opened ?? target;
            }
            if (!SupportsSharedPrinting(target)) return (null, UiText.Get("conectează gazda în PrintControl pentru verificarea directă."));

            return (await ResolveSharedQueueAsync(target!, host, shareName), null);
        }
        catch (Exception ex) when (!_windowLifetime.IsCancellationRequested)
        {
            return (null, ex.Message);
        }
        finally { (opened as IDisposable)?.Dispose(); }
    }

    private async Task<string> PrepareSharedDriverAsync(MeshCentralTarget destination, string host, string shareName,
        string? driverName)
    {
        var source = FindSharedPrinterHost(host);
        ITarget? opened = null;
        try
        {
            var hostTarget = source?.Target;
            try
            {
                if (string.IsNullOrWhiteSpace(driverName))
                {
                    SetStatus(UiText.Format($"Se citește driverul pentru «{shareName}» de pe {host}…"));
                    if (source is null)
                    {
                        var shares = await ReadSharedDriverListAsync(null, destination, host, allowActiveDestination: false);
                        driverName = shares.SingleOrDefault(printer =>
                            string.Equals(printer?.ShareName, shareName, StringComparison.OrdinalIgnoreCase))?.DriverName;
                    }
                    else
                    {
                        // A separate Mesh session avoids waiting behind the host's background inventory.
                        if (source.Portal is not null)
                        {
                            try { opened = await OpenSharedDriverHostAsync(source.Portal, host); }
                            catch (Exception) when (SupportsSharedPrinting(hostTarget) && !_windowLifetime.IsCancellationRequested) { }
                            hostTarget = opened ?? hostTarget;
                        }
                        if (!SupportsSharedPrinting(hostTarget) || hostTarget == destination)
                            throw new InvalidOperationException(UiText.Format($"Reconectează gazda {host} prin portal."));
                        driverName = (await ResolveSharedQueueAsync(hostTarget!, host, shareName)).DriverName;
                    }
                }
            }
            catch (Exception ex) when (!_windowLifetime.IsCancellationRequested)
            {
                return UiText.Format($"Driverul exact nu a putut fi citit de pe {host}. {ex.Message}");
            }
            if (string.IsNullOrWhiteSpace(driverName)) return UiText.Get("Gazda nu a raportat driverul exact al cozii partajate.");

            string preparationFailure;
            try
            {
                SetStatus(UiText.Format($"Se verifică driverul «{driverName}» pe calculatorul destinatar…"));
                var preparation = await destination.SendAsync(new(SharedPrinting.PrepareDriver, Driver: driverName), _windowLifetime.Token);
                return string.Join(" ", preparation.Read<Output>().Lines);
            }
            catch (Exception ex) when (!_windowLifetime.IsCancellationRequested)
            {
                preparationFailure = ex.Message;
            }

            try
            {
                if (!destination.IsConnected)
                    throw new InvalidOperationException(UiText.Get("Reconectează calculatorul destinatar la portal și încearcă din nou."));
                if (hostTarget is not MeshCentralTarget { IsConnected: true })
                {
                    (opened as IDisposable)?.Dispose();
                    hostTarget = opened = await OpenSharedDriverHostAsync(source?.Portal, host);
                }
                if (hostTarget is not MeshCentralTarget { IsConnected: true } meshSource)
                    throw new InvalidOperationException(UiText.Format($"Pentru a prelua driverul, conectează și gazda {host} prin Mesh."));

                return await CopySharedDriverAsync(meshSource, destination, shareName, driverName);
            }
            catch (Exception ex) when (!_windowLifetime.IsCancellationRequested)
            {
                return UiText.Format($"Driverul nu a putut fi pregătit pe destinatar. {preparationFailure} Transfer prin Mesh: {ex.Message}");
            }
        }
        finally
        {
            (opened as IDisposable)?.Dispose();
        }
    }

    private async Task<string> CopySharedDriverAsync(MeshCentralTarget source, MeshCentralTarget destination, string shareName,
        string driver, SharedDriverPackage? expected = null)
    {
        var watch = Stopwatch.StartNew();
        var transfer = new DriverTransferStatus();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Render()
        {
            var percent = transfer.Percent;
            BusyIndicator.IsIndeterminate = percent is null;
            BusyIndicator.Value = percent ?? 0;
            SetStatus(transfer.Describe(watch.Elapsed));
        }
        timer.Tick += (_, _) => Render();
        var progress = new Progress<MeshDriverTransferProgress>(snapshot =>
        {
            if (!timer.IsEnabled) return;
            transfer.Update(snapshot, watch.Elapsed);
            Render();
        });
        timer.Start();
        Render();
        try { return await MeshDriverTransfer.CopyAsync(source, destination, shareName, driver, progress, _windowLifetime.Token, expected); }
        finally
        {
            timer.Stop();
            BusyIndicator.IsIndeterminate = true;
            BusyIndicator.Value = 0;
        }
    }

    private async Task<ITarget?> OpenSharedDriverHostAsync(PortalProfile? portal, string host)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try { return await OpenPrinterDiscoverySessionAsync(portal, deadline.Token, retryOffline: true); }
        catch (OperationCanceledException) when (!_windowLifetime.IsCancellationRequested)
        {
            throw new TimeoutException(UiText.Format($"Sesiunea Mesh cu gazda {host} nu s-a deschis în 15 secunde."));
        }
    }

    private async Task<SharedPrinter> ResolveSharedQueueAsync(ITarget target, string host, string shareName, bool includePackage = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var operation = includePackage ? SharedPrinting.ResolveDriverPackage : SharedPrinting.ResolveDriver;
            var reply = await target.SendAsync(new PrintRequest(operation) { ShareName = shareName }, deadline.Token);
            var queue = reply.Read<SharedPrinter>();
            if (!string.Equals(queue.ShareName, shareName, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(queue.DriverName))
                throw new InvalidOperationException(UiText.Format($"Gazda nu a confirmat driverul partajării «{shareName}»."));
            return queue;
        }
        catch (Exception ex) when (deadline.IsCancellationRequested && !_windowLifetime.IsCancellationRequested)
        {
            throw new TimeoutException(UiText.Format($"Agentul de pe {host} nu a confirmat driverul partajării «{shareName}» în 25 de secunde."), ex);
        }
    }

    private async Task<SharedPrinter[]> ReadSharedDriverListAsync(Profile? source, ITarget destination, string host,
        bool allowActiveDestination)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        ITarget? opened = null;
        try
        {
            try
            {
                var hostTarget = source?.Target;
                if (!SupportsSharedPrinting(hostTarget))
                    hostTarget = opened = await OpenPrinterDiscoverySessionAsync(source?.Portal, deadline.Token);
                if (SupportsSharedPrinting(hostTarget) && hostTarget != destination)
                    return (await hostTarget!.SendAsync(new(SharedPrinting.List), deadline.Token)).Read<SharedPrinterList>().Printers;
            }
            catch (Exception) when (!deadline.IsCancellationRequested) { }
            finally
            {
                (opened as IDisposable)?.Dispose();
                opened = null;
            }

            var profile = _profiles.FirstOrDefault(profile => profile.Target == destination);
            try { opened = await OpenPrinterDiscoverySessionAsync(profile?.Portal, deadline.Token); }
            catch (Exception) when (!deadline.IsCancellationRequested && allowActiveDestination) { }
            var discovery = opened ?? (allowActiveDestination ? destination : null);
            return discovery is null ? [] : (await discovery.SendAsync(new(SharedPrinting.List, Address: host), deadline.Token))
                .Read<SharedPrinterList>().Printers;
        }
        catch (Exception ex) when (deadline.IsCancellationRequested && !_windowLifetime.IsCancellationRequested)
        {
            throw new TimeoutException(UiText.Format($"Gazda {host} nu a returnat lista imprimantelor partajate în 15 secunde."), ex);
        }
        finally
        {
            (opened as IDisposable)?.Dispose();
        }
    }

    private async Task<ITarget?> OpenPrinterDiscoverySessionAsync(PortalProfile? portal, CancellationToken token,
        bool retryOffline = false)
    {
        if (portal is null || portal.AgentOnline == false && !retryOffline) return null;
        var device = MeshDevice.FromLink(portal.Link);
        var login = _credentialStore.Read(PortalCredentialStore.Scope(device));
        return login is null ? null : await _connectSavedPortal(login.ForDevice(device), portal.KitFolder, login.User, login.Password, token);
    }

    private void SharedPrinterHostChanged(object sender, TextChangedEventArgs e)
    {
        if (!_initialized) return;
        ResetSharedPrinterChoices();
        UpdateSharedHostSuggestions();
    }

    private void UpdateSharedHostSuggestions()
    {
        var search = SharedPrinterHost.Text.Trim();
        var hosts = new List<SharedHostOption>();
        if (search.Length > 0)
        {
            foreach (var profile in _profiles)
            {
                if (profile == _target || profile == _demo) continue;
                var machine = _inventories.GetValueOrDefault(profile)?.Machine ?? profile.Portal?.Machine ??
                    (profile == _local ? Environment.MachineName : profile.Label);
                var aliases = new[] { profile.Portal?.Dns, machine, profile.Portal?.MeshName, profile.Portal?.Machine };
                var address = aliases.FirstOrDefault(SharedPrinting.ValidHost);
                if (address is null || !aliases.Any(alias => alias?.Contains(search, StringComparison.OrdinalIgnoreCase) == true)) continue;
                var name = profile.Portal?.MeshName ?? machine;
                hosts.Add(new SharedHostOption(name == address ? name : $"{name} ({address})", address));
            }
        }
        SharedHostSuggestions.ItemsSource = hosts.DistinctBy(host => host.Address, StringComparer.OrdinalIgnoreCase)
            .OrderBy(host => host.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
        SharedHostSuggestions.Visibility = SharedHostSuggestions.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SharedPrinterHostKeyDown(object sender, KeyEventArgs e)
    {
        if (SharedHostSuggestions.Visibility != Visibility.Visible) return;
        if (e.Key is Key.Down or Key.Up)
        {
            var index = SharedHostSuggestions.SelectedIndex;
            SharedHostSuggestions.SelectedIndex = index < 0 && e.Key == Key.Up ? SharedHostSuggestions.Items.Count - 1
                : Math.Clamp(index + (e.Key == Key.Down ? 1 : -1), 0, SharedHostSuggestions.Items.Count - 1);
            SharedHostSuggestions.ScrollIntoView(SharedHostSuggestions.SelectedItem);
        }
        else if (e.Key == Key.Enter && (SharedHostSuggestions.SelectedItem ??
                     (SharedHostSuggestions.Items.Count == 1 ? SharedHostSuggestions.Items[0] : null)) is SharedHostOption option)
            ChooseSharedPrinterHost(option);
        else if (e.Key == Key.Escape) SharedHostSuggestions.Visibility = Visibility.Collapsed;
        else return;
        e.Handled = true;
    }

    private void SharedHostSuggestionClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBoxItem { Content: SharedHostOption option }) return;
        e.Handled = true;
        ChooseSharedPrinterHost(option);
    }

    private void ChooseSharedPrinterHost(SharedHostOption option)
    {
        SharedPrinterHost.Text = option.Address;
        SharedPrinterHost.CaretIndex = option.Address.Length;
        SharedHostSuggestions.Visibility = Visibility.Collapsed;
        SharedPrinterHost.Focus();
    }

    private void ResetSharedPrinterChoices()
    {
        SharedPrinterChoices.ItemsSource = null;
        SharedPrinterChoices.Visibility = Visibility.Collapsed;
        SharedPrinterResultText.Text = "";
    }

    private async void ConnectSharedPrinterClick(object sender, RoutedEventArgs e)
    {
        if (_target.Target is not { } destination || !SupportsSharedPrinting(destination)) return;
        var profile = _target;
        var host = SharedPrinterHost.Text.Trim();
        SharedHostSuggestions.Visibility = Visibility.Collapsed;
        var choice = SharedPrinterChoices.SelectedItem as SharedPrinter;
        await RunAsync(UiText.Format($"Se caută imprimante partajate pentru {profile.Label}…"), async () =>
        {
            try
            {
                if (!SharedPrinting.ValidHost(host)) throw new ArgumentException(UiText.Get("Introdu numele DNS sau adresa IPv4 a calculatorului gazdă."));
                var source = FindSharedPrinterHost(host);
                if (source == profile) throw new InvalidOperationException(UiText.Get("Alege sus calculatorul care va folosi imprimanta. Hostname-ul introdus este al gazdei."));

                if (choice is null)
                {
                    if (SharedPrinterChoices.Visibility == Visibility.Visible)
                        throw new InvalidOperationException(UiText.Get("Alege o imprimantă din listă, apoi apasă din nou butonul de conectare."));

                    var printers = await ReadSharedDriverListAsync(source, destination, host, allowActiveDestination: true);
                    if (printers.Length == 0)
                        throw new InvalidOperationException(UiText.Format($"{host} nu are imprimante partajate. Selectează gazda în PrintControl și folosește butonul Partajează imprimanta."));
                    if (printers.Length > 1)
                    {
                        SharedPrinterChoices.ItemsSource = printers;
                        SharedPrinterChoices.Visibility = Visibility.Visible;
                        SharedPrinterResultText.Text = UiText.Format($"{host} are {printers.Length} imprimante partajate. Alege una, apoi apasă din nou butonul de conectare.");
                        SetStatus(SharedPrinterResultText.Text);
                        return;
                    }
                    choice = printers[0];
                }

                if (_target != profile || profile.Target != destination) throw new InvalidOperationException(UiText.Get("Destinația s-a schimbat. Alege din nou calculatorul care va folosi imprimanta."));
                SharedPrinter? exactQueue = null;
                string? driverMessage = null;
                if (destination is MeshCentralTarget mesh)
                {
                    (exactQueue, driverMessage) = await PrepareExactSharedDriverAsync(mesh, host, choice.ShareName);
                    if (exactQueue is null)
                        driverMessage = $"{driverMessage} {await PrepareSharedDriverAsync(mesh, host, choice.ShareName, choice.DriverName)}";
                }
                if (_target != profile || profile.Target != destination) throw new InvalidOperationException(UiText.Get("Destinația s-a schimbat. Alege din nou calculatorul care va folosi imprimanta."));
                SetStatus(UiText.Format($"Se conectează {choice.ShareName} pe {profile.Label}…"));
                var reply = await destination.SendAsync(new PrintRequest(SharedPrinting.Connect, Name: exactQueue?.Name, Address: host)
                    { ShareName = choice.ShareName, DriverPackage = exactQueue?.DriverPackage }, _windowLifetime.Token);
                var result = reply.Read<SharedPrinterResult>();
                var connection = $@"\\{host}\{result.ShareName}";
                var message = driverMessage is null ? result.Message : $"{driverMessage} {result.Message}";
                if (_target == profile)
                {
                    if (destination is MeshCentralTarget)
                    {
                        profile.SharedPrinterActivations[connection] =
                            new PrinterActivationNotice(result.ActivatedCount > 0, message, exactQueue?.Name);
                        if (result.ActivatedCount > 0 && !RememberSharedConfirmation(profile, connection, exactQueue?.Name))
                            message += UiText.Get(" Salvarea confirmării pe acest PC a eșuat.");
                    }
                    if (_target == _local) await RefreshAfterChangeAsync();
                    else
                    {
                        var current = _inventories.GetValueOrDefault(profile) ?? new Inventory(result.Machine, "",
                            true, "Unknown", profile.Portal?.Printers ?? [], [], [], []);
                        var registered = current.RegisteredConnections ?? profile.Portal?.RegisteredConnections ?? [];
                        AcceptInventory(current with
                        {
                            RegisteredConnections = registered.Append(connection).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                        }, observed: false);
                    }
                    ShowPage(0);
                    var selectedName = exactQueue is not null && _inventories.GetValueOrDefault(profile)?.Printers is { } queues &&
                        queues.Any(printer => string.Equals(printer.Name, $@"\\{host}\{exactQueue.Name}", StringComparison.OrdinalIgnoreCase))
                        ? $@"\\{host}\{exactQueue.Name}" : connection;
                    SelectPrinter(selectedName);
                    if (PrinterGrid.SelectedItem is null && SearchBox.Text.Length > 0)
                    {
                        SearchBox.Clear();
                        SelectPrinter(selectedName);
                    }
                }
                SharedPrinterResultText.Text = message;
                SetStatus(message);
            }
            catch (Exception ex)
            {
                SharedPrinterResultText.Text = UiText.Get(ex.Message);
                throw;
            }
        });
    }

    private sealed record SharedHostOption(string Label, string Address);

    private Profile? FindSharedPrinterHost(string host)
    {
        var matches = _profiles.Where(profile => profile != _demo && new[]
        {
            profile == _local ? Environment.MachineName : null, profile.Portal?.Dns, profile.Portal?.Machine,
            _inventories.GetValueOrDefault(profile)?.Machine, profile.Portal is null ? profile.Label : null
        }.Any(value => string.Equals(value, host, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        if (matches.Length != 0 || host.Contains('.')) return matches.Length == 1 ? matches[0] : null;

        var prefix = host + ".";
        var dnsMatches = _profiles.Where(profile => profile.Portal?.Dns is { } dns &&
            Uri.CheckHostName(dns) == UriHostNameType.Dns && dns.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (dnsMatches.Length != 0) return dnsMatches.Length == 1 ? dnsMatches[0] : null;

        var meshMatches = _profiles.Where(profile =>
            string.Equals(profile.Portal?.MeshName, host, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return meshMatches.Length == 1 ? meshMatches[0] : null;
    }

    private async void SharePrinterClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _target.Target is not { } target || !SupportsSharedPrinting(target)) return;
        var profile = _target;
        var printer = SelectedPrinter();
        string? shareName = null;
        if (!printer.Shared)
        {
            var suggest = Regex.Replace(printer.Name, @"[^\p{L}\p{N} _-]", "-").Trim();
            var dialog = new SharedPrinterNameDialog(profile.Label, printer.Name, suggest[..Math.Min(80, suggest.Length)].Trim()) { Owner = this };
            if (!WithMeshDirectoryPaused(() => dialog.ShowDialog() == true)) return;
            shareName = dialog.ShareName;
        }
        if (_target != profile || profile.Target != target) return;
        await RunAsync(UiText.Format($"Se verifică partajarea pe {profile.Label}…"), async () =>
        {
            var reply = await target.SendAsync(new PrintRequest(SharedPrinting.Share, printer.Name)
                { ShareName = shareName }, _windowLifetime.Token);
            var result = reply.Read<SharedPrinterResult>();
            var host = HostForPrinterShare(profile, result.Machine);
            SharedPrinterHost.Text = host;
            SharedHostSuggestions.Visibility = Visibility.Collapsed;
            SharedPrinterPanel.IsExpanded = true;
            if (_target == profile && _inventories.TryGetValue(profile, out var current))
                AcceptInventory(current with
                {
                    Printers = current.Printers.Select(queue => queue.Name == printer.Name
                        ? queue with { Shared = true, ShareName = result.ShareName } : queue).ToArray()
                }, observed: false);
            SetStatus($@"{UiText.Get(result.Message)} \\{host}\{result.ShareName}");
        });
    }
}
