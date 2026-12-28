function AssertTransferredCatalog($inf) {
    $catalog = Get-PrintControlDriverCatalog $inf (LocalPrintEnvironment)
    if (-not $catalog) {
        throw 'INF-ul nu indică un catalog de semnătură valid pentru arhitectura stației.'
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $catalog.FullName -ErrorAction Stop
    if ($signature.Status -ne 'Valid') { throw "Windows nu validează semnătura catalogului driverului ($($signature.Status))." }
}

function ExportSharedQueueDriver($request, [string]$root) {
    if (-not $request.ShareName -or $request.ShareName.Length -gt 256 -or -not $request.Driver -or $request.Driver.Length -gt 512) {
        throw 'Transferul necesită numele exact al cozii partajate și al driverului ei.'
    }
    $queue = Get-PrintControlSharedQueue $request.ShareName
    if ($queue.DriverName -ne $request.Driver) {
        throw 'Gazda nu mai raportează același driver pentru coada partajată selectată.'
    }
    $environment = LocalPrintEnvironment
    $drivers = @(Get-PrinterDriver -ErrorAction Stop | Where-Object {
        $_.Name -eq $request.Driver -and $_.PrinterEnvironment -eq $environment
    })
    if ($drivers.Count -ne 1 -or -not $drivers[0].InfPath) { throw 'Gazda nu identifică un singur INF instalat pentru driverul selectat.' }
    $driverInf = (Get-PrintControlDriverInf $drivers[0]).FullName
    $package = Get-PrintControlInstalledDriverPackage $request.Driver
    $packages = @(Get-WindowsDriver -Online -ErrorAction Stop | Where-Object {
        $_.OriginalFileName -eq $driverInf
    })
    if ($packages.Count -ne 1 -or $packages[0].Driver -notmatch '^oem\d+\.inf$' -or
        -not $packages[0].OriginalFileName -or $packages[0].Inbox) {
        throw 'Pachetul exact al imprimantei nu poate fi exportat din Driver Store pe gazdă.'
    }
    if (Test-Path -LiteralPath $root) { throw 'Folderul de export există deja.' }
    $files = [IO.Directory]::CreateDirectory((Join-Path $root 'package')).FullName
    $result = & (Get-NativeWindowsTool 'pnputil.exe') /export-driver $packages[0].Driver $files | Out-String
    if ($LASTEXITCODE -ne 0) { throw "PnPUtil nu a putut exporta pachetul de pe ${env:COMPUTERNAME} în folderul de transfer ($LASTEXITCODE). $($result.Trim())" }
    $entries = @(Get-ChildItem -LiteralPath $files -File -Force -Recurse -ErrorAction Stop)
    $expectedInf = [IO.Path]::GetFileName($packages[0].OriginalFileName)
    $infs = @($entries | Where-Object Name -eq $expectedInf)
    if ($infs.Count -ne 1) { throw 'Exportul nu conține un singur INF exact al driverului instalat.' }
    if ($entries.Count -gt 4096 -or ($entries | Measure-Object -Property Length -Sum).Sum -gt 256MB -or
        ($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint })) {
        throw 'Pachetul exportat depășește limitele de transfer sau conține fișiere redirecționate.'
    }
    AssertTransferredCatalog $infs[0]
    $exported = Get-PrintControlPackageFingerprint $infs[0] $environment
    if ($exported.InfSha256 -ne $package.InfSha256 -or $exported.CatalogSha256 -ne $package.CatalogSha256) {
        throw 'Pachetul exportat diferă de driverul înregistrat pentru coada partajată.'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = Join-Path $root 'driver.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($files, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $length = (Get-Item -LiteralPath $zip).Length
    if ($length -le 0 -or $length -gt 128MB) { throw 'Pachetul de driver depășește 128 MiB.' }
    @{
        Driver = "$($drivers[0].Name)"; Environment = $environment; Length = $length
        Sha256 = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash; Package = $package
        Inf = $infs[0].FullName.Substring($files.Length + 1); Directory = $root
    }
}

function BeginDriverImport($manifest, [string]$root) {
    if ($manifest.Environment -ne (LocalPrintEnvironment)) { throw 'Arhitectura driverului de pe gazdă nu se potrivește cu destinatarul.' }
    if (-not $manifest.Driver -or $manifest.Driver.Length -gt 512 -or $manifest.Length -le 0 -or $manifest.Length -gt 128MB -or
        $manifest.Sha256 -notmatch '\A[0-9a-f]{64}\z' -or -not $manifest.Inf -or $manifest.Inf.Length -gt 512) {
        throw 'Metadatele pachetului exportat sunt invalide.'
    }
    if ($manifest.Package.Driver -ne $manifest.Driver -or $manifest.Package.Environment -ne $manifest.Environment -or
        $manifest.Package.CatalogSha256 -notmatch '\A[0-9a-f]{64}\z') { throw 'Amprenta pachetului semnat lipsește.' }
    if (Test-PrintControlDriverPackage $manifest.Package) { return @{ AlreadyInstalled = $true } }
    if (Test-Path -LiteralPath $root) { throw 'Folderul de recepție există deja.' }
    $null = [IO.Directory]::CreateDirectory($root)
    [IO.File]::WriteAllText((Join-Path $root 'manifest.json'), (ConvertTo-Json -InputObject $manifest -Compress))
    @{ AlreadyInstalled = $false; Directory = $root }
}

function InstallTransferredDriver($package, $inf) {
    try {
        RegisterInfDriver $package.Driver $inf $package.Environment
        if (Test-PrintControlDriverPackage $package) { return }
    } catch {
        $registrationFailure = $_.Exception.Message
    }
    $staged = @(Get-WindowsDriver -Online -ErrorAction Stop | Where-Object {
        $_.OriginalFileName -and [IO.Path]::GetFileName($_.OriginalFileName) -eq $inf.Name -and
        [IO.File]::Exists($_.OriginalFileName) -and
        (Get-FileHash -LiteralPath $_.OriginalFileName -Algorithm SHA256).Hash -eq $package.InfSha256
    } | Where-Object {
        (Get-PrintControlPackageFingerprint (Get-Item -LiteralPath $_.OriginalFileName) $package.Environment).CatalogSha256 -eq $package.CatalogSha256
    })
    if ($staged.Count -ne 1) { throw "Driver Store nu a confirmat pachetul exact transferat. $registrationFailure" }
    if (-not ('PrintControl.DriverPackageInstaller' -as [type])) {
        Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
namespace PrintControl
{
    public static class DriverPackageInstaller
    {
        [DllImport("winspool.drv", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int InstallPrinterDriverFromPackageW(string server, string inf, string driver, string environment, uint flags);
    }
}
'@
    }
    $code = [PrintControl.DriverPackageInstaller]::InstallPrinterDriverFromPackageW(
        $null, $staged[0].OriginalFileName, $package.Driver, $package.Environment, 0)
    if ($code -ne 0 -and -not (Test-PrintControlDriverPackage $package)) {
        throw ("Windows a respins înregistrarea pachetului transferat (0x{0:X8}). {1}" -f $code, $registrationFailure)
    }
}

function FinishDriverImport([string]$root, [string]$archive = 'driver.zip') {
    $manifest = Get-Content -LiteralPath (Join-Path $root 'manifest.json') -Raw | ConvertFrom-Json
    $zip = Get-Item -LiteralPath (Join-Path $root $archive) -ErrorAction Stop
    if ($zip.Length -ne $manifest.Length -or (Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash -ne $manifest.Sha256) {
        throw 'Integritatea pachetului transferat nu a putut fi confirmată.'
    }
    $files = ExpandPackage $null $root $zip.FullName 256MB
    $path = [IO.Path]::GetFullPath((Join-Path $files $manifest.Inf))
    if (-not $path.StartsWith($files + '\', [StringComparison]::OrdinalIgnoreCase) -or [IO.Path]::GetExtension($path) -ne '.inf') {
        throw 'Calea INF din pachetul transferat este invalidă.'
    }
    $inf = Get-Item -LiteralPath $path -ErrorAction Stop
    AssertTransferredCatalog $inf
    $copied = Get-PrintControlPackageFingerprint $inf $manifest.Environment
    if ($copied.InfSha256 -ne $manifest.Package.InfSha256 -or $copied.CatalogSha256 -ne $manifest.Package.CatalogSha256) {
        throw 'INF-ul sau catalogul diferă de pachetul exportat de pe gazdă.'
    }
    if (-not (Test-PrintControlDriverPackage $manifest.Package)) { InstallTransferredDriver $manifest.Package $inf }
    if (-not (Test-PrintControlDriverPackage $manifest.Package)) {
        throw 'Windows nu a confirmat înregistrarea pachetului exact transferat.'
    }
    $version = if ($manifest.Package.Version) { " $($manifest.Package.Version)" }
    @{ Lines = @("Driverul «$($manifest.Driver)»$version a fost instalat din pachetul semnat de pe gazdă.") }
}

function DriverTransfer($request) {
    $root = TransferDirectory $request.Id
    switch ($request.Step) {
        'export' { ExportSharedQueueDriver $request $root }
        'read' { ReadDriverTransferChunk $request $root }
        'begin' { BeginDriverImport $request.Manifest $root }
        'write' { WriteDriverTransferChunk $request $root }
        'install' { FinishDriverImport $root }
        'installFiles' { FinishDriverImport $root 'driver-mesh.zip' }
        'cleanup' {
            if (Test-Path -LiteralPath $root -PathType Container) { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction Stop }
            @{ Cleaned = $true }
        }
        default { throw 'Etapă necunoscută pentru transferul de driver.' }
    }
}
