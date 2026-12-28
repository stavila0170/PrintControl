using System.IO;
using System.Text.Json;

namespace PrintControl;

internal sealed record PortalProfile(string Link, string KitFolder, string Machine, DateTimeOffset ReadAt, Printer[] Printers)
{
    internal const string DefaultKitFolder = @"C:\Program Files\Print Control\Transport";
    public string? MeshName { get; init; }
    public string? Dns { get; init; }
    public bool? AgentOnline { get; init; }
    public bool? KitAvailable { get; init; }
    public string[]? RegisteredConnections { get; init; }
    public Dictionary<string, string?>? SharedPrinterConfirmations { get; init; }
    internal bool HasInventory => ReadAt != default;
    internal bool? VerifiedKit => KitAvailable ?? (HasInventory ? true : null);

    internal static string RowState(bool? online, bool? kit) =>
        online == false ? "Offline" : online == true && kit == true ? "Online" : "Unverified";

    internal static string RowHint(bool? online, bool? kit) =>
        $"{(online == true ? "Agent online" : online == false ? "Agent offline" : UiText.Get("Stare agent necunoscută"))} · " +
        (kit == true ? UiText.Get("Kit verificat") : kit == false ? UiText.Get("Kit lipsă în folderul configurat") : UiText.Get("Kit neverificat"));

    internal static string AddressFor(Uri endpoint, bool keepKey = false) => new UriBuilder(endpoint)
    {
        Scheme = Uri.UriSchemeHttps,
        Path = endpoint.AbsolutePath[..^"control.ashx".Length],
        Query = keepKey ? endpoint.Query : "",
        Fragment = ""
    }.Uri.AbsoluteUri;

    internal static string LinkFor(MeshDevice device) => new UriBuilder(AddressFor(device.Endpoint))
    {
        Query = "gotonode=" + Uri.EscapeDataString(device.NodeId.Split('/')[^1]),
        Fragment = ""
    }.Uri.AbsoluteUri;
}

internal sealed record PortalProfileSnapshot(PortalProfile[] Profiles, string? LastDirectoryPortal)
{
    public string[] DirectoryPortals { get; init; } = [];
}
internal sealed record PortalDirectoryChange(PortalProfile[] Profiles, int Added, int Removed);

internal sealed class PortalProfiles(string file)
{
    internal static PortalProfiles ForCurrentUser() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrintControl", "portal-profiles.json"));

    internal PortalProfile[] Load() => LoadSnapshot().Profiles;

    internal PortalProfileSnapshot LoadSnapshot()
    {
        if (!File.Exists(file)) return new([], null);
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var root = document.RootElement;
        var snapshot = root.ValueKind == JsonValueKind.Array
            ? new PortalProfileSnapshot(root.Deserialize<PortalProfile[]>(Protocol.Json) ?? [], null)
            : root.Deserialize<PortalProfileSnapshot>(Protocol.Json) ?? new([], null);
        var profiles = (snapshot.Profiles ?? [])
            .Where(profile => profile is not null && !string.IsNullOrWhiteSpace(profile.Link) &&
                !string.IsNullOrWhiteSpace(profile.KitFolder) && !string.IsNullOrWhiteSpace(profile.Machine) &&
                profile.Printers?.All(printer => printer is not null && printer.Name is not null &&
                    printer.Status is not null && printer.Driver is not null && printer.Port is not null) == true)
            .Select(profile => profile with
            {
                Link = PortalProfile.LinkFor(MeshDevice.FromLink(profile.Link)),
                SharedPrinterConfirmations = profile.SharedPrinterConfirmations?
                    .Where(entry => SharedPrinting.ValidConnectionAddress(entry.Key))
                    .DistinctBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase)
            })
            .DistinctBy(profile => profile.Link).ToArray();
        return snapshot with { Profiles = profiles, DirectoryPortals = snapshot.DirectoryPortals ?? [] };
    }

    internal void Save(PortalProfile profile) => SaveCore(profile, existingOnly: false);

    internal void SaveExisting(PortalProfile profile) => SaveCore(profile, existingOnly: true);

    private void SaveCore(PortalProfile profile, bool existingOnly)
    {
        var sanitized = profile with { Link = PortalProfile.LinkFor(MeshDevice.FromLink(profile.Link)) };
        Update(snapshot => snapshot with
        {
            Profiles = !existingOnly || snapshot.Profiles.Any(saved => saved.Link == sanitized.Link)
                ? snapshot.Profiles.Where(saved => saved.Link != sanitized.Link).Append(sanitized).ToArray()
                : snapshot.Profiles
        });
    }

    internal PortalDirectoryChange Synchronize(string scope, IReadOnlyList<MeshStation> stations, bool preferPortal)
    {
        var directory = stations.ToDictionary(station => PortalProfile.LinkFor(station.Device), StringComparer.Ordinal);
        if (stations.Any(station => PortalCredentialStore.Scope(station.Device) != scope))
            throw new InvalidOperationException(UiText.Get("Lista conține stații din alt portal."));

        PortalDirectoryChange? change = null;
        Update(snapshot =>
        {
            var previous = snapshot.Profiles.Where(profile => PortalCredentialStore.Scope(MeshDevice.FromLink(profile.Link)) == scope)
                .ToDictionary(profile => profile.Link, StringComparer.Ordinal);
            var current = directory.Select(entry =>
            {
                var (link, station) = entry;
                var profile = previous.GetValueOrDefault(link) ?? new PortalProfile(link, PortalProfile.DefaultKitFolder, station.Name, default, []);
                return profile with { MeshName = station.Name, Dns = station.Dns, AgentOnline = station.Online };
            }).ToArray();
            change = new PortalDirectoryChange(current, directory.Keys.Count(link => !previous.ContainsKey(link)),
                previous.Keys.Count(link => !directory.ContainsKey(link)));
            var address = PortalProfile.AddressFor(new Uri(scope));
            var profiles = current.Length == previous.Count && current.All(profile => previous.GetValueOrDefault(profile.Link) == profile)
                ? snapshot.Profiles
                : snapshot.Profiles.Where(profile => !previous.ContainsKey(profile.Link)).Concat(current).ToArray();
            return snapshot with
            {
                Profiles = profiles,
                LastDirectoryPortal = preferPortal ? address : snapshot.LastDirectoryPortal ?? address,
                DirectoryPortals = snapshot.DirectoryPortals.Contains(address, StringComparer.Ordinal)
                    ? snapshot.DirectoryPortals : [..snapshot.DirectoryPortals, address]
            };
        });
        return change!;
    }

    private void Update(Func<PortalProfileSnapshot, PortalProfileSnapshot> update)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var writeLock = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var snapshot = LoadSnapshot();
            var next = update(snapshot);
            if (ReferenceEquals(next.Profiles, snapshot.Profiles) && next.LastDirectoryPortal == snapshot.LastDirectoryPortal &&
                ReferenceEquals(next.DirectoryPortals, snapshot.DirectoryPortals)) return;
            File.WriteAllText(temporary, JsonSerializer.Serialize(next, Protocol.Json));
            File.Move(temporary, file, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
