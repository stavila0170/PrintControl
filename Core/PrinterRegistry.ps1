function LocalPrintEnvironment {
    $architecture = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }
    switch ($architecture) {
        'AMD64' { 'Windows x64' }
        'x86' { 'Windows NT x86' }
        'ARM64' { 'Windows ARM64' }
        default { throw "Windows nu a raportat o arhitectură de imprimare acceptată ($architecture)." }
    }
}

function Get-PrintControlDriverInf($driver) {
    $path = [string]$driver.InfPath
    if (-not $path) { throw 'Windows nu a raportat INF-ul driverului înregistrat.' }
    $leaf = [IO.Path]::GetFileName($path)
    if ($leaf -match '^oem\d+\.inf$') {
        $package = Get-WindowsDriver -Online -Driver $leaf -ErrorAction Stop
        $path = [string]$package.OriginalFileName
    }
    if (-not $path) { throw 'INF-ul driverului nu a fost găsit în Driver Store.' }
    Get-Item -LiteralPath $path -ErrorAction Stop
}

function Get-PrintControlDriverCatalog($inf, [string]$environment) {
    $suffix = switch ($environment) {
        'Windows x64' { '.NTamd64' }
        'Windows NT x86' { '.NTx86' }
        'Windows ARM64' { '.NTarm64' }
        default { throw 'Arhitectura pachetului de imprimare nu este acceptată.' }
    }
    $catalogs = @{}
    foreach ($line in (Get-Content -LiteralPath $inf.FullName -ErrorAction Stop)) {
        if ($line -match '^\s*CatalogFile(?<suffix>\.[a-z0-9.]+)?\s*=\s*"?(?<file>[^";]+?)"?\s*(?:;.*)?$') {
            $catalogs[[string]$Matches['suffix']] = $Matches['file'].Trim()
        }
    }
    $catalog = $catalogs[$suffix]
    if (-not $catalog) { $catalog = $catalogs['.NT'] }
    if (-not $catalog) { $catalog = $catalogs[''] }
    if ($catalog -and [IO.Path]::GetFileName($catalog) -eq $catalog -and $catalog -match '^[^:]+\.cat$') {
        Get-Item -LiteralPath (Join-Path $inf.DirectoryName $catalog) -ErrorAction SilentlyContinue
    }
}

function Get-PrintControlPackageFingerprint($inf, [string]$environment) {
    $catalog = Get-PrintControlDriverCatalog $inf $environment
    @{
        InfSha256 = (Get-FileHash -LiteralPath $inf.FullName -Algorithm SHA256).Hash
        CatalogSha256 = if ($catalog) { (Get-FileHash -LiteralPath $catalog.FullName -Algorithm SHA256).Hash }
    }
}

function Get-PrintControlInstalledDriverPackage([string]$name) {
    $environment = LocalPrintEnvironment
    $drivers = @(Get-PrinterDriver -ErrorAction Stop |
        Where-Object { $_.Name -eq $name -and $_.PrinterEnvironment -eq $environment })
    if (-not $drivers.Count) { return }
    if ($drivers.Count -ne 1) { throw 'Windows a raportat mai multe pachete pentru același driver.' }
    $inf = Get-PrintControlDriverInf $drivers[0]
    $package = Get-PrintControlPackageFingerprint $inf $environment
    $package.Driver = [string]$drivers[0].Name
    $package.Environment = $environment
    $package.Version = if ((Get-Content -LiteralPath $inf.FullName -Raw) -match '(?im)^\s*DriverVer\s*=\s*[^,\r\n]+,\s*([\d.]{1,32})') { $Matches[1] }
    $package
}

function Test-PrintControlDriverPackage($package) {
    if (-not $package.Driver -or $package.Driver.Length -gt 512 -or $package.Driver -match '[\x00-\x1f\x7f-\x9f]' -or
        $package.InfSha256 -notmatch '\A[0-9a-f]{64}\z' -or
        ($package.CatalogSha256 -and $package.CatalogSha256 -notmatch '\A[0-9a-f]{64}\z')) {
        throw 'Datele pachetului pentru imprimanta partajată sunt invalide.'
    }
    if ($package.Environment -ne (LocalPrintEnvironment)) {
        throw 'Arhitectura driverului de pe gazdă nu se potrivește cu destinatarul.'
    }
    try { $local = Get-PrintControlInstalledDriverPackage $package.Driver }
    catch { return $false }
    [bool]($local -and $local.InfSha256 -eq $package.InfSha256 -and $local.CatalogSha256 -eq $package.CatalogSha256)
}

function Get-PrintControlRegisteredConnections {
    $root = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Print\Connections'
    try {
        if (-not (Test-Path -LiteralPath $root -ErrorAction Stop)) { return ,@() }
        $connections = @(foreach ($entry in (Get-ChildItem -LiteralPath $root -ErrorAction Stop)) {
            $connection = [string]$entry.GetValue('Printer')
            if (-not $connection -and $entry.PSChildName -match '^,,([^,]+),([^,]+)$') {
                $connection = "\\$($Matches[1])\$($Matches[2])"
            }
            if ($connection -match '^\\\\[^\\]+\\[^\\]+$') { $connection }
        })
        return ,$connections
    } catch { return $null }
}

function Get-PrintControlShareNames {
    $root = 'HKLM:\SYSTEM\CurrentControlSet\Control\Print\Printers'
    try {
        $shares = @(foreach ($entry in (Get-ChildItem -LiteralPath $root -ErrorAction Stop)) {
            $share = $entry.GetValue('Share Name')
            $name = $entry.GetValue('Name')
            if ($name -and $share) { @{ Name = [string]$name; ShareName = [string]$share } }
        })
        return ,$shares
    } catch { return $null }
}

function Get-PrintControlSharedQueue([string]$shareName) {
    $root = 'HKLM:\SYSTEM\CurrentControlSet\Control\Print\Printers'
    try {
        $registryQueues = @(foreach ($entry in (Get-ChildItem -LiteralPath $root -ErrorAction Stop)) {
            if ($entry.GetValue('Share Name') -eq $shareName -and ($entry.GetValue('Attributes') -band 8)) {
                @{ Name = [string]$entry.GetValue('Name'); ShareName = $shareName; DriverName = [string]$entry.GetValue('Printer Driver') }
            }
        })
    } catch { $registryQueues = @() }
    if ($registryQueues.Count -eq 1 -and $registryQueues[0].Name -and $registryQueues[0].DriverName) { return $registryQueues[0] }
    if ($registryQueues.Count -gt 1) { throw 'Gazda are mai multe cozi cu acest nume de partajare.' }

    # Fall back to the spooler if the local registry did not report the driver.
    $queues = @(Get-Printer -ErrorAction Stop | Where-Object { $_.Shared -and $_.ShareName -eq $shareName -and $_.DriverName })
    if ($queues.Count -ne 1) { throw 'Gazda nu a raportat un singur driver pentru partajarea selectată.' }
    @{ Name = [string]$queues[0].Name; ShareName = $shareName; DriverName = [string]$queues[0].DriverName }
}
