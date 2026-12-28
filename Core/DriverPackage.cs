using System.IO.Compression;
using System.Text.RegularExpressions;

namespace PrintControl;

public static class DriverPackage
{
    private const long MaxLocalPackage = 1L << 30;
    private const long MaxLocalExpanded = 4L << 30;
    private const long MaxTransferExpanded = 256L << 20;
    private static readonly HttpClient Drive = Protocol.Client(TimeSpan.FromMinutes(2));
    private static readonly string[] GoogleHosts = ["drive.google.com", "drive.usercontent.google.com"];

    public static bool IsCloud(string source) => source.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public static async Task<(string Base64, string? Inf)> LoadAsync(string source, string? inf, CancellationToken token = default)
    {
        using var package = await ReadAsync(IsCloud(source) ? TerminalDriverKind.Drive : TerminalDriverKind.File, source, token);
        return package.Prepare(inf);
    }

    public static async Task<(string Base64, string? Inf)> DownloadVendorAsync(string source, string? inf, CancellationToken token = default)
    {
        using var package = await ReadAsync(TerminalDriverKind.Vendor, source, token);
        return package.Prepare(inf);
    }

    public static Task<Archive> ReadAsync(TerminalDriverKind kind, string source, CancellationToken token = default) =>
        ReadAsync(kind, source, false, token);

    public static async Task<Archive> ReadAsync(TerminalDriverKind kind, string source, bool localInstall, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(source)) throw new InvalidDataException("Alege un fișier sau introdu linkul pachetului.");
        return kind switch
        {
            TerminalDriverKind.File => await Task.Run(() => LoadLocalAsync(source, localInstall, token), token),
            TerminalDriverKind.Drive => await DownloadAsync(source, localInstall, token),
            TerminalDriverKind.Vendor => await DownloadVendorArchiveAsync(source, localInstall, token),
            _ => throw new InvalidDataException("Sursa driverului este invalidă.")
        };
    }

    public static Task<Archive> ReadZipAsync(Stream stream, CancellationToken token = default) =>
        ReadZipAsync(stream, false, token);

    public static async Task<Archive> ReadZipAsync(Stream stream, bool localInstall, CancellationToken token = default)
    {
        var folder = Directory.CreateTempSubdirectory("PrintControl-ZIP-");
        try
        {
            var path = Path.Combine(folder.FullName, "driver.zip");
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                var buffer = new byte[65536];
                int count;
                while ((count = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
                {
                    CheckSize(file.Length + count, localInstall);
                    await file.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
            }
            return new Archive(folder, localInstall);
        }
        catch { DeleteTempFolder(folder); throw; }
    }

    public static void CheckSize(long? size, bool localInstall)
    {
        if (size > (localInstall ? MaxLocalPackage : Protocol.MaxPackage))
            throw new InvalidDataException(localInstall ? "Pachetul ZIP depășește 1 GiB." :
                "Pachetul ZIP depășește limita de transfer de 32 MiB. Folosește un pachet mai mic sau o cale accesibilă pe calculatorul administrat.");
    }

    private static async Task<Archive> DownloadVendorArchiveAsync(string source, bool localInstall, CancellationToken token)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var url) || !HttpsDownload(url))
            throw new InvalidDataException("Indică linkul HTTPS direct către arhiva ZIP a producătorului.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(localInstall ? 10 : 2));
        for (var redirect = 0; redirect < 6; redirect++)
        {
            using var response = await Drive.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is Uri location)
            {
                url = new Uri(url, location);
                if (!HttpsDownload(url)) throw new InvalidDataException("Linkul a fost redirecționat către o adresă neacceptată.");
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType == "text/html")
                throw new InvalidDataException("Folosește un link direct către arhiva ZIP a producătorului.");
            CheckSize(response.Content.Headers.ContentLength, localInstall);
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            return await ReadZipAsync(stream, localInstall, deadline.Token);
        }
        throw new InvalidDataException("Prea multe redirecționări pentru pachetul de driver.");
    }

    private static bool HttpsDownload(Uri url) => url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort &&
        url.UserInfo.Length == 0 && !url.IsLoopback && url.HostNameType == UriHostNameType.Dns;

    public sealed class Archive : IDisposable
    {
        private readonly DirectoryInfo _folder;
        private readonly long _size;
        private readonly string[] _infs;
        private readonly string? _preferredInf;

        internal Archive(DirectoryInfo folder, bool localInstall, string? preferredInf = null)
        {
            _folder = folder;
            FilePath = Path.Combine(folder.FullName, "driver.zip");
            _size = new FileInfo(FilePath).Length;
            CheckSize(_size, localInstall);
            _preferredInf = preferredInf;
            using var zip = Open();
            if (zip.Entries.Count > 4096 || zip.Entries.Sum(entry => entry.Length) > ExpandedLimit(localInstall))
                throw new InvalidDataException($"Arhiva depășește 4.096 de intrări sau {(localInstall ? "4 GiB" : "256 MiB")} extrași.");
            _infs = zip.Entries.Where(IsInf).Select(InfPath).ToArray();
            if (_infs.Length == 0) throw new InvalidDataException("Arhiva nu conține fișiere INF. Alege un pachet de driver care include INF-ul.");
        }

        internal string FilePath { get; }

        public (string Base64, string Inf) Prepare(string? inf)
        {
            CheckSize(_size, false);
            var path = ResolveInf(inf);
            return (Convert.ToBase64String(File.ReadAllBytes(FilePath)), path);
        }

        internal string ResolveInf(string? inf)
        {
            inf = _preferredInf ?? inf;
            if (string.IsNullOrWhiteSpace(inf))
                inf = _infs.Length == 1 ? _infs[0] : throw new InvalidDataException("Alege un model sau indică INF-ul din arhivă.");
            var path = inf.Trim().Replace('\\', '/');
            if (_infs.Count(candidate => candidate.Equals(path, StringComparison.OrdinalIgnoreCase)) != 1)
                throw new InvalidDataException("Calea INF nu identifică un singur fișier din ZIP.");
            return path;
        }

        public DriverPackageModels Inspect()
        {
            using var zip = Open();
            var folder = Directory.CreateTempSubdirectory("PrintControl-INF-");
            try
            {
                var models = new List<DriverPackageModel>();
                var index = 0;
                foreach (var entry in zip.Entries.Where(IsInf))
                {
                    var relative = InfPath(entry);
                    if (_preferredInf is not null && !relative.Equals(_preferredInf, StringComparison.OrdinalIgnoreCase)) continue;
                    if (relative.Length > 512 || entry.Length is 0 or > 4 * 1024 * 1024) continue;
                    if (_infs.Count(inf => inf.Equals(relative, StringComparison.OrdinalIgnoreCase)) != 1) continue;
                    var path = Path.Combine(folder.FullName, $"{++index}.inf");
                    using (var input = entry.Open())
                    using (var output = new FileStream(path, FileMode.CreateNew))
                    {
                        var buffer = new byte[65536];
                        int count;
                        while ((count = input.Read(buffer)) > 0)
                        {
                            if (output.Length + count > entry.Length) throw new InvalidDataException("Dimensiunea INF-ului din arhivă este invalidă.");
                            output.Write(buffer, 0, count);
                        }
                        if (output.Length != entry.Length) throw new InvalidDataException("Fișierul INF din arhivă este incomplet.");
                    }
                    foreach (var model in PrinterInf.ReadModels(path))
                    {
                        models.Add(new(model, relative));
                        if (models.Count > 4096) throw new InvalidDataException("Pachetul conține prea multe modele. Alege INF-ul individual.");
                    }
                }
                return new(models.Distinct().OrderBy(model => model.Name).ThenBy(model => model.Inf).ToArray());
            }
            finally { DeleteTempFolder(folder); }
        }

        private ZipArchive Open()
        {
            var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            try { return new(stream, ZipArchiveMode.Read); }
            catch (Exception ex)
            {
                stream.Dispose();
                if (ex is InvalidDataException) throw new InvalidDataException("Fișierul nu este o arhivă ZIP validă. Alege pachetul ZIP al driverului.", ex);
                throw;
            }
        }

        public void Dispose() => DeleteTempFolder(_folder);
        private static bool IsInf(ZipArchiveEntry item) => item.FullName.EndsWith(".inf", StringComparison.OrdinalIgnoreCase);
        private static string InfPath(ZipArchiveEntry item) => item.FullName.Replace('\\', '/');
    }

    private static async Task<Archive> LoadLocalAsync(string source, bool localInstall, CancellationToken token)
    {
        var file = new FileInfo(source);
        if (!file.Exists) throw new FileNotFoundException("Pachetul driverului nu există.", source);
        if (file.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            CheckSize(file.Length, localInstall);
            using var stream = file.OpenRead();
            return await ReadZipAsync(stream, localInstall, token);
        }
        if (!file.Extension.Equals(".inf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Alege un INF sau un ZIP de la producător.");
        var folder = file.Directory ?? throw new InvalidDataException("Folderul driverului nu există.");
        if (folder.Parent is null) throw new InvalidDataException("Mută pachetul INF într-un folder dedicat.");
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var files = folder.EnumerateFiles("*", options).Take(4097).ToArray();
        if (files.Length > 4096 || files.Sum(item => item.Length) > ExpandedLimit(localInstall))
            throw new InvalidDataException("Folosește un folder dedicat pachetului driverului sau un ZIP.");
        if (files.Any(item => item.Extension.Equals(".inf", StringComparison.OrdinalIgnoreCase) && item.Length == 0))
            throw new InvalidDataException("Pachetul conține un INF gol.");
        var snapshot = Directory.CreateTempSubdirectory("PrintControl-ZIP-");
        try
        {
            var path = Path.Combine(snapshot.FullName, "driver.zip");
            using (var buffer = new FileStream(path, FileMode.CreateNew))
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create))
            {
                foreach (var item in files)
                {
                    token.ThrowIfCancellationRequested();
                    zip.CreateEntryFromFile(item.FullName, Path.GetRelativePath(folder.FullName, item.FullName).Replace('\\', '/'));
                    CheckSize(buffer.Length, localInstall);
                }
            }
            return new Archive(snapshot, localInstall, file.Name);
        }
        catch { DeleteTempFolder(snapshot); throw; }
    }

    public static Uri DriveDownloadUri(string source)
    {
        if (!TryDriveLink(source, out var url)) throw new InvalidDataException("Introdu un link HTTPS către Google Drive.");
        if (url.AbsolutePath.Contains("/folders/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Acesta este un folder Drive. Deschide-l în Drive și alege linkul fișierului ZIP sau descarcă pachetul.");
        var fileId = Regex.Match(url.AbsolutePath, @"/file/d/([\w-]+)(?:/|$)").Groups[1].Value;
        if (fileId.Length == 0) fileId = Query(url, "id");
        if (!Regex.IsMatch(fileId, @"\A[a-zA-Z0-9_-]{6,160}\z")) throw new InvalidDataException("Copiază din Drive linkul de distribuire al fișierului ZIP.");
        var key = Query(url, "resourcekey");
        var suffix = key.Length > 0 ? "&resourcekey=" + Uri.EscapeDataString(key) : "";
        return new Uri($"https://drive.usercontent.google.com/download?id={fileId}&export=download&confirm=t{suffix}");
    }

    private static async Task<Archive> DownloadAsync(string source, bool localInstall, CancellationToken token)
    {
        var url = DriveDownloadUri(source);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(localInstall ? 10 : 2));
        for (var redirect = 0; redirect < 5; redirect++)
        {
            using var response = await Drive.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is Uri location)
            {
                url = new Uri(url, location);
                if (!Allowed(url))
                    throw new InvalidDataException("Drive cere autentificare. Deschide linkul în Drive și alege ZIP-ul descărcat sau sincronizat.");
                continue;
            }
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType == "text/html")
                throw new InvalidDataException($"Drive nu a furnizat fișierul (HTTP {(int)response.StatusCode}). Pentru un ZIP privat sau o descărcare blocată, alege fișierul din Drive sincronizat sau descarcă-l din browser.");
            CheckSize(response.Content.Headers.ContentLength, localInstall);
            using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            return await ReadZipAsync(stream, localInstall, deadline.Token);
        }
        throw new InvalidDataException("Redirecționare Google Drive indisponibilă.");
    }

    private static bool Allowed(Uri url) => url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort &&
        url.UserInfo.Length == 0 && GoogleHosts.Contains(url.Host);

    public static bool TryDriveLink(string value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri) =>
        Uri.TryCreate(value, UriKind.Absolute, out uri) && Allowed(uri);

    private static string Query(Uri url, string name) =>
        url.Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2))
            .Where(parts => parts.Length == 2 && parts[0].Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(parts => Uri.UnescapeDataString(parts[1])).FirstOrDefault() ?? "";

    private static long ExpandedLimit(bool localInstall) => localInstall ? MaxLocalExpanded : MaxTransferExpanded;

    private static void DeleteTempFolder(DirectoryInfo folder)
    {
        try { folder.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
