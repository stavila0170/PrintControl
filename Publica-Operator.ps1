param(
    [string]$OutputFolder = (Join-Path $PSScriptRoot '..\..\outputs'),
    [switch]$SkipDesktopShortcut,
    [switch]$NoRestore
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$out = (New-Item -ItemType Directory -Path $OutputFolder -Force).FullName
$buildParent = (Get-Item -LiteralPath $PSScriptRoot).Parent.FullName
$staging = (New-Item -ItemType Directory -Path (Join-Path $buildParent ('Publicare-Operator-' + [guid]::NewGuid().ToString('N')))).FullName

try {
    $package = (New-Item -ItemType Directory -Path (Join-Path $staging 'Pachet')).FullName
    $operator = Join-Path $package 'Operator'
    $project = Join-Path $PSScriptRoot 'Desktop\Desktop.csproj'
    $publishArguments = @($project, '-c', 'Release', '--runtime', 'win-x64', '--self-contained', 'true', '-o', $operator,
        '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:EnableCompressionInSingleFile=true',
        '-m:1', '/nr:false', '-p:UseSharedCompilation=false',
        '-p:DebugType=None', '-p:DebugSymbols=false')
    if ($NoRestore) { $publishArguments += '--no-restore' }
    dotnet publish @publishArguments
    if ($LASTEXITCODE -ne 0) { throw 'Publicarea PrintControl a esuat.' }

    $payload = @(Get-ChildItem -LiteralPath $operator -Force)
    if ($payload.Count -ne 1 -or $payload[0].PSIsContainer -or $payload[0].Name -ne 'PrintControl.exe') {
        throw 'Folderul Operator trebuie sa contina doar PrintControl.exe, cu runtime-ul inclus.'
    }

    $app = $payload[0]
    $version = ($app.VersionInfo.ProductVersion -split '\+')[0]
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Versiunea executabilului PrintControl nu este valida.' }
    $name = "PrintControl-$version-Operator-Windows-x64"
    $releaseFolder = Join-Path $out $name
    $releaseArchive = Join-Path $out "$name.zip"
    if ((Test-Path -LiteralPath $releaseFolder) -or (Test-Path -LiteralPath $releaseArchive)) {
        throw "Versiunea $version este deja publicata sau exista local. Publica folosind urmatorul numar de versiune."
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GHID-PORTAL.md') -Destination $package
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'GHID-DRIVE-PRIVAT.md') -Destination (Join-Path $package 'GHID-PRINTCONTROL.md')
    $archive = Join-Path $staging "$name.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($package, $archive, [IO.Compression.CompressionLevel]::Optimal, $false)
    if ((Get-Item -LiteralPath $package).Parent.FullName -ne $staging -or
        [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($releaseFolder)) -ne $out) {
        throw 'Calea de publicare a versiunii este invalida.'
    }
    Move-Item -LiteralPath $package -Destination $releaseFolder
    Move-Item -LiteralPath $archive -Destination $releaseArchive
    Write-Output $releaseArchive

    if (-not $SkipDesktopShortcut) {
        & (Join-Path $PSScriptRoot 'Actualizeaza-ScurtaturaOperator.ps1') (Join-Path $releaseFolder 'Operator\PrintControl.exe')
    }
}
finally {
    $created = Get-Item -LiteralPath $staging -ErrorAction SilentlyContinue
    if ($created -and $created.Parent.FullName -eq $buildParent -and
        $created.Name -match '^Publicare-Operator-[a-f0-9]{32}$' -and
        -not ($created.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $created.FullName -Recurse -Force
    }
}
