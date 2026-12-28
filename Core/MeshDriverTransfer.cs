using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrintControl;

internal sealed record DriverTransferRequest(string Step, string Id, string? ShareName = null, string? Driver = null,
    long Offset = 0, int Count = 0, string? Content = null, DriverTransferManifest? Manifest = null);
internal sealed record DriverTransferManifest(string Driver, string Environment, long Length, string Sha256, string Inf,
    string? Directory = null, SharedDriverPackage? Package = null);
internal sealed record DriverTransferChunk(string Content);
internal sealed record DriverTransferOffset(long Offset);
internal sealed record DriverTransferStart(bool AlreadyInstalled, string? Directory = null);

public sealed record MeshDriverTransferProgress(string Stage, long CopiedBytes = 0, long TotalBytes = 0);

public static class MeshDriverTransfer
{
    private const int ReadBlock = 512 * 1024;
    // One Base64 block plus the smaller transfer worker fits within the Mesh command limit.
    internal const int WriteBlock = 43 * 1024;
    private const int MaxPackage = 128 * 1024 * 1024;

    public static async Task<string> CopyAsync(MeshCentralTarget source, MeshCentralTarget destination, string shareName,
        string driver, IProgress<MeshDriverTransferProgress> progress, CancellationToken cancellationToken,
        SharedDriverPackage? expected = null)
    {
        if (source.SameNodeAs(destination) || string.IsNullOrWhiteSpace(shareName) || shareName.Length > 256 ||
            string.IsNullOrWhiteSpace(driver) || driver.Length > 512)
            throw new InvalidOperationException("Transferul necesită două stații distincte, partajarea exactă și driverul ei.");
        if (!source.IsConnected || !destination.IsConnected)
            throw new InvalidOperationException("Gazda și calculatorul destinatar trebuie să fie conectate prin Mesh.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var token = deadline.Token;
        var transfer = Guid.NewGuid().ToString("N");
        var importAttempted = false;
        try
        {
            MeshFilesAuthorization? sourceFiles = null, destinationFiles = null;
            progress.Report(new($"Se exportă driverul «{driver}» de pe gazdă"));
            var manifest = (await source.SendDriverTransferAsync(new("export", transfer, ShareName: shareName, Driver: driver),
                token, authorization => sourceFiles = authorization)).Read<DriverTransferManifest>();
            if (!string.Equals(manifest.Driver, driver, StringComparison.OrdinalIgnoreCase) ||
                manifest.Environment is not ("Windows x64" or "Windows NT x86" or "Windows ARM64") ||
                manifest.Length is <= 0 or > MaxPackage ||
                manifest.Sha256 is not { Length: 64 } || !Regex.IsMatch(manifest.Sha256, @"\A[0-9a-fA-F]+\z") ||
                string.IsNullOrWhiteSpace(manifest.Inf) || manifest.Inf.Length > 512 ||
                manifest.Package is not { IsValid: true, CatalogSha256: not null } ||
                !string.Equals(manifest.Package.Driver, manifest.Driver, StringComparison.OrdinalIgnoreCase) ||
                manifest.Package.Environment != manifest.Environment)
                throw new InvalidDataException("Gazda a returnat metadate invalide pentru driverul exportat.");
            if (expected is not null && !expected.SameAs(manifest.Package))
                throw new InvalidOperationException("Driverul de pe gazdă s-a schimbat în timpul operației. Încearcă din nou.");

            importAttempted = true;
            progress.Report(new("Se pregătește recepția pe destinatar"));
            var start = (await destination.SendDriverTransferAsync(new("begin", transfer, Manifest: manifest with { Directory = null }), token,
                    authorization => destinationFiles = authorization))
                .Read<DriverTransferStart>();
            if (start.AlreadyInstalled) return $"Driverul «{manifest.Driver}» este deja instalat pe destinatar.";

            var copiedWithFiles = sourceFiles is not null && destinationFiles is not null &&
                ValidTransferDirectory(manifest.Directory, transfer) && ValidTransferDirectory(start.Directory, transfer) &&
                await TryCopyThroughFilesAsync(source, destination, sourceFiles, destinationFiles, manifest, start.Directory!, progress, token);
            if (!copiedWithFiles)
                await CopyInCommandBlocksAsync(source, destination, transfer, manifest, progress, token);

            progress.Report(new($"Se verifică și se instalează driverul «{driver}» pe destinatar"));
            var installed = (await destination.SendDriverTransferAsync(new(copiedWithFiles ? "installFiles" : "install", transfer), token))
                .Read<Output>();
            return string.Join(" ", installed.Lines);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Transferul driverului prin Mesh a depășit 15 minute.");
        }
        finally
        {
            await Task.WhenAll(CleanAsync(source, transfer), importAttempted ? CleanAsync(destination, transfer) : Task.CompletedTask);
        }
    }

    private static bool ValidTransferDirectory(string? path, string transfer) => path is { Length: > 0 and <= 230 } &&
        Regex.IsMatch(path, @"\A[A-Za-z]:\\[^\r\n\x00:""<>|?*]+\z") &&
        path.EndsWith($@"\PrintControl Driver Transfers\{transfer}", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> TryCopyThroughFilesAsync(MeshCentralTarget source, MeshCentralTarget destination,
        MeshFilesAuthorization sourceAuth, MeshFilesAuthorization destinationAuth, DriverTransferManifest manifest,
        string directory, IProgress<MeshDriverTransferProgress> progress, CancellationToken token)
    {
        progress.Report(new("Se deschide canalul Mesh Files"));
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(token);
        opening.CancelAfter(TimeSpan.FromSeconds(8));
        var input = source.OpenDriverFilesAsync(sourceAuth, opening.Token);
        var output = destination.OpenDriverFilesAsync(destinationAuth, opening.Token);
        try
        {
            await Task.WhenAll(input, output);
            var temp = Path.Combine(Path.GetTempPath(), $"PrintControl-{Guid.NewGuid():N}.zip");
            await using var archive = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose);
            var downloadProgress = CreateFileProgress("Mesh Files · descărcare de pe gazdă", manifest.Length, progress);
            await (await input).DownloadAsync(Path.Combine(manifest.Directory!, "driver.zip"), manifest.Length, archive,
                downloadProgress, token);
            progress.Report(new("Se verifică arhiva primită de pe gazdă"));
            archive.Position = 0;
            var hash = await SHA256.HashDataAsync(archive, token);
            AssertHash(hash, manifest.Sha256);
            archive.Position = 0;
            var uploadProgress = CreateFileProgress("Mesh Files · copiere pe destinatar", manifest.Length, progress);
            await (await output).UploadAsync(directory, manifest.Length, archive, uploadProgress, token);
            return true;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is
            (OperationCanceledException or IOException or WebSocketException or JsonException or InvalidOperationException or
             HttpRequestException or UnauthorizedAccessException))
        {
            return false;
        }
        finally
        {
            if (input.IsCompletedSuccessfully) input.Result.Dispose();
            if (output.IsCompletedSuccessfully) output.Result.Dispose();
        }
    }

    private static Action<long> CreateFileProgress(string stage, long length, IProgress<MeshDriverTransferProgress> progress)
    {
        progress.Report(new(stage, TotalBytes: length));
        var lastUpdate = Stopwatch.GetTimestamp();
        return offset =>
        {
            if (offset != length && Stopwatch.GetElapsedTime(lastUpdate) < TimeSpan.FromMilliseconds(200)) return;
            lastUpdate = Stopwatch.GetTimestamp();
            progress.Report(new(stage, offset, length));
        };
    }

    private static async Task CopyInCommandBlocksAsync(MeshCentralTarget source, MeshCentralTarget destination, string transfer,
        DriverTransferManifest manifest, IProgress<MeshDriverTransferProgress> progress, CancellationToken token)
    {
        const string stage = "Run Commands · copiere pe destinatar";
        progress.Report(new(stage, TotalBytes: manifest.Length));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (long offset = 0; offset < manifest.Length;)
        {
            var requested = (int)Math.Min(ReadBlock, manifest.Length - offset);
            var response = (await source.SendDriverTransferAsync(new("read", transfer, Offset: offset, Count: requested),
                token)).Read<DriverTransferChunk>();
            if (response.Content is null || response.Content.Length != (requested + 2) / 3 * 4)
                throw new InvalidDataException("Gazda a returnat un bloc de driver de dimensiune incorectă.");
            var bytes = Convert.FromBase64String(response.Content);
            if (bytes.Length != requested) throw new InvalidDataException("Blocul de driver primit este incomplet.");
            hash.AppendData(bytes);

            for (var startIndex = 0; startIndex < bytes.Length;)
            {
                var count = Math.Min(WriteBlock, bytes.Length - startIndex);
                var content = Convert.ToBase64String(bytes, startIndex, count);
                var written = (await destination.SendDriverTransferAsync(new("write", transfer, Offset: offset,
                    Content: content), token)).Read<DriverTransferOffset>();
                if (written.Offset != offset + count)
                    throw new InvalidDataException("Destinatarul nu a confirmat poziția blocului de driver.");
                offset += count;
                startIndex += count;
                progress.Report(new(stage, offset, manifest.Length));
            }
        }
        AssertHash(hash.GetHashAndReset(), manifest.Sha256);
    }

    private static void AssertHash(byte[] hash, string expected)
    {
        if (!string.Equals(Convert.ToHexString(hash), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Integritatea pachetului de driver nu a putut fi confirmată.");
    }

    private static async Task CleanAsync(MeshCentralTarget target, string transfer)
    {
        if (!target.IsConnected) return;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { await target.SendDriverTransferAsync(new("cleanup", transfer), deadline.Token); }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException) { }
    }
}
