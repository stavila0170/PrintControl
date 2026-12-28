param([string]$payload, [string]$requestFile, [string]$localZip, [string]$expectedMachine)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'
$staging = $null
$admin = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
$queueRegistry = 'HKLM:\SYSTEM\CurrentControlSet\Control\Print\Printers'

function Get-NativeWindowsTool([string]$name) {
    # Sysnative gives a 32-bit Mesh shell access to the native Windows tools.
    $directory = if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) { 'Sysnative' } else { 'System32' }
    $path = Join-Path ([Environment]::GetFolderPath('Windows')) "$directory\$name"
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Instrumentul Windows «$name» nu este disponibil pe ${env:COMPUTERNAME} la calea $path."
    }
    $path
}

function Queue($name) {
    $result = @(Get-Printer -ErrorAction Stop | Where-Object Name -eq $name)
    if ($result.Count -ne 1) { throw "Imprimanta nu există: $name" }
    $result[0]
}

function Port($name) {
    Get-PrinterPort -ErrorAction Stop | Where-Object Name -eq $name
}

function UnusedPort($port, $queues) {
    $used = @($queues | ForEach-Object { $_.PortName -split ',' } | ForEach-Object { $_.Trim() })
    $port.Name -notin $used -and (
        $port.PortMonitor -eq 'Standard TCP/IP Port' -or
        ($port.PortMonitor -eq 'Local Port' -and $port.Name -notmatch '^(COM\d+:?|LPT\d+:?|USB\d+|DOT4.*|FILE:|PORTPROMPT:|NUL:|SHRFAX:|Ne\d+:|RDP.*|TS\d+)$')
    )
}

function RegistryKey($name) {
    if ($name -notmatch '[\\/]' -and $name -notin @('.', '..')) {
        Get-ChildItem -LiteralPath $queueRegistry | Where-Object PSChildName -eq $name
    }
}

function QueueDeviceIds($name) {
    $key = RegistryKey $name
    if (-not $key) { return }
    $queue = Get-ItemProperty -LiteralPath $key.PSPath
    $device = (Get-ItemProperty -LiteralPath (Join-Path $key.PSPath 'PnPData') -ErrorAction SilentlyContinue).DeviceInstanceId
    if ($device -match '^SWD\\PRINTENUM\\(?:WSD-[A-F0-9-]{36}|\{[A-F0-9-]{36}\})$') { $device }
    if ($queue.QueueInstanceId -match '^\{[A-F0-9-]{36}\}$') { 'SWD\PRINTENUM\' + $queue.QueueInstanceId }
}

function StaleQueueDeviceIds($name) {
    $root = 'HKLM:\SYSTEM\CurrentControlSet\Enum\SWD\PRINTENUM'
    foreach ($key in (Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue)) {
        if ($key.PSChildName -notmatch '^\{[A-F0-9-]{36}\}$') { continue }
        $device = Get-ItemProperty -LiteralPath $key.PSPath
        if ($device.FriendlyName -eq $name -and 'PRINTENUM\LocalPrintQueue' -in @($device.HardwareID)) {
            'SWD\PRINTENUM\' + $key.PSChildName
        }
    }
}

function CleanupPortEligible($port, $queues) {
    if (UnusedPort $port $queues) { return $true }
    if (($port.Name -match '^WSD-[A-F0-9-]{36}$' -and $port.PortMonitor -eq 'WSD Port') -or
        $port.PortMonitor -in @('EpsonNet Print Port', 'Canon MFNP Port')) {
        return $port.Name -notin @($queues | ForEach-Object { $_.PortName -split '\s*,\s*' })
    }
    $false
}

function IsSystemPrinterDriver($driver) {
    $driver.Name -in @('Microsoft IPP Class Driver', 'Microsoft Print To PDF', 'Microsoft XPS Document Writer v4',
        'Microsoft enhanced Point and Print compatibility driver', 'Remote Desktop Easy Print') -or
        $driver.Manufacturer -match '^Microsoft(?: Corporation)?$'
}

function QueueAction($name, $method) {
    $null = Queue $name
    $item = Get-CimInstance -ClassName Win32_Printer | Where-Object Name -eq $name
    if (-not $item) { throw 'Coada nu este disponibilă prin Win32_Printer.' }
    $result = Invoke-CimMethod -InputObject $item -MethodName $method
    if ($result.ReturnValue -ne 0) { throw "Windows a returnat codul $($result.ReturnValue) pentru $method." }
}

function ReadPrintQueues {
    Add-Type -AssemblyName System.Printing
    $server = [System.Printing.LocalPrintServer]::new()
    $items = $null
    try {
        $defaultName = $null
        try { $defaultName = $server.DefaultPrintQueue.Name } catch {}
        $types = [System.Printing.EnumeratedPrintQueueTypes[]]@('Local', 'Connections')
        $items = $server.GetPrintQueues($types)
        foreach ($item in $items) {
            try {
                $status = $item.QueueStatus.ToString()
                $shareName = $null
                if ($item.IsShared) {
                    try { if ($item.ShareName -is [string]) { $shareName = "$($item.ShareName)" } } catch {}
                }
                @{
                    Name = $item.Name; Driver = $item.QueueDriver.Name; Port = $item.QueuePort.Name
                    Status = $(if ($status -eq 'None') { 'Unknown' } else { $status })
                    JobCount = $item.NumberOfJobs; Offline = $item.IsOffline; Default = $item.Name -eq $defaultName
                    Shared = $item.IsShared; Location = $item.Location
                    ShareName = $shareName
                }
            } finally { $item.Dispose() }
        }
    } finally {
        if ($items) { $items.Dispose() }
        $server.Dispose()
    }
}

function PrintServiceInventoryWarning($service) {
    if ($service.StartType -eq 'Disabled') { return 'Print Spooler este dezactivat în Windows. Verifică tipul de pornire în Servicii.' }
    if ($service.Status -eq 'Stopped') { return 'Print Spooler este oprit. Pornește serviciul pentru a afișa imprimantele.' }
    if ($service.Status -eq 'Paused') { return 'Print Spooler este în pauză. Verifică serviciul în Diagnostic.' }
    'Print Spooler își schimbă starea. Așteaptă câteva secunde și reîmprospătează inventarul.'
}

function IsPrintRpcUnavailable($failure) {
    if ($failure.FullyQualifiedErrorId -match '0x800706ba') { return $true }
    for ($exception = $failure.Exception; $null -ne $exception; $exception = $exception.InnerException) {
        if ($exception.HResult -eq 0x800706ba -or $exception.NativeErrorCode -eq 1722 -or
            $exception.Message -match '0x800706ba|RPC server is unavailable') { return $true }
    }
    $false
}

function Inventory {
    $service = Get-Service Spooler -ErrorAction Stop
    $result = @{
        Machine = $env:COMPUTERNAME; Account = [Security.Principal.WindowsIdentity]::GetCurrent().Name
        Admin = $admin; Spooler = $service.Status.ToString(); Printers = @(); Warnings = @(); Ports = @(); Drivers = @()
    }
    # ACTIVE_USER_LOOKUP
    if ($service.Status -ne 'Running') {
        $result.Warnings = @("Inventar imprimante: $(PrintServiceInventoryWarning $service)")
        return $result
    }
    $notes = [Collections.Generic.List[string]]::new()
    $printers = @()
    $ports = @()
    $drivers = @()
    $cim = @()
    $fallback = $false
    $displayPorts = @()
    $displayDrivers = @()
    try { $printers = @(Get-Printer -ErrorAction Stop) }
    catch {
        $fallback = $true
        $printManagementFailure = $_
        try { $items = @(ReadPrintQueues); $notes.Add('Inventar cozi disponibil prin Spooler. Interfața PrintManagement nu a răspuns.') }
        catch {
            $service = Get-Service Spooler -ErrorAction Stop
            $result.Spooler = $service.Status.ToString()
            if ($service.Status -ne 'Running') {
                $result.Warnings = @("Inventar imprimante: $(PrintServiceInventoryWarning $service)")
                return $result
            }
            $warning = if ((IsPrintRpcUnavailable $_) -or (IsPrintRpcUnavailable $printManagementFailure)) {
                    'Print Spooler rulează, dar imprimantele nu pot fi citite (RPC 1722). Rulează diagnosticul serviciului.'
                } else { $_.Exception.Message }
            $notes.Add("Inventar imprimante: $warning")
            $items = @()
        }
    }
    try { $ports = @(Get-PrinterPort -ErrorAction Stop) } catch { $notes.Add("Inventar porturi: $($_.Exception.Message)") }
    try { $drivers = @(Get-PrinterDriver -ErrorAction Stop) } catch { $notes.Add("Inventar drivere: $($_.Exception.Message)") }
    if (-not $fallback) {
        try { $cim = @(Get-CimInstance Win32_Printer) } catch { $notes.Add("Starea Win32: $($_.Exception.Message)") }
        $items = @(foreach ($printer in $printers) {
        $state = $cim | Where-Object Name -eq $printer.Name | Select-Object -First 1
        $jobs = $null
        try { $jobs = @(Get-PrintJob -PrinterObject $printer -ErrorAction Stop).Count } catch {}
        @{
            Name = $printer.Name; Driver = $printer.DriverName; Port = $printer.PortName
            Status = $printer.PrinterStatus.ToString(); JobCount = $jobs
            Offline = $state.WorkOffline -eq $true; Default = $state.Default -eq $true
            Shared = $printer.Shared; Location = $printer.Location
            ShareName = $(if ($printer.Shared -and $printer.ShareName -is [string]) { "$($printer.ShareName)" })
        }
        })
    }
    $displayPorts = @($ports | ForEach-Object {
        @{ Name = $_.Name; Address = $_.PrinterHostAddress; Monitor = $_.PortMonitor; Unused = (-not $fallback -and (UnusedPort $_ $printers)) }
    })
    $displayDrivers = @($drivers | ForEach-Object {
        @{ Name = $_.Name; Environment = $_.PrinterEnvironment; Manufacturer = $_.Manufacturer; Inf = $_.InfPath }
    })
    if (-not $displayPorts.Count) {
        $displayPorts = @($items | ForEach-Object { $_.Port } | Where-Object { $_ } | Sort-Object -Unique |
            ForEach-Object { @{ Name = $_; Unused = $false } })
    }
    if (-not $displayDrivers.Count) {
        $displayDrivers = @($items | ForEach-Object { $_.Driver } | Where-Object { $_ } | Sort-Object -Unique |
            ForEach-Object { @{ Name = $_ } })
    }
    $result.Printers = $items
    $result.Warnings = $notes.ToArray()
    $result.Ports = $displayPorts
    $result.Drivers = $displayDrivers
    $result
}

function Plan($request) {
    $queues = @(Get-Printer -ErrorAction Stop)
    $targets = if ($request.All) { $queues } else { $queues | Where-Object Name -eq $request.Name }
    $snapshot = @($targets | Sort-Object Name | ForEach-Object {
        [ordered]@{ Name = $_.Name; Driver = $_.DriverName; Port = $_.PortName }
    })
    if (-not $snapshot.Count -and -not $request.All -and $request.CleanRegistry) {
        $key = RegistryKey $request.Name
        if ($key) {
            $orphan = Get-ItemProperty -LiteralPath $key.PSPath
            $snapshot = @([ordered]@{ Name = $request.Name; Driver = [string]$orphan.'Printer Driver'; Port = [string]$orphan.Port })
        } elseif (@(StaleQueueDeviceIds $request.Name).Count) {
            $snapshot = @([ordered]@{ Name = $request.Name; Driver = ''; Port = '' })
        }
    }
    if (-not $snapshot.Count) { throw 'Nu există o coadă sau o asociere rămasă cu numele introdus.' }
    $left = @($queues | Where-Object Name -notin @($snapshot.Name))
    $inUseIds = @($left | ForEach-Object { QueueDeviceIds $_.Name })
    $sharedPorts = @($left | ForEach-Object { $_.PortName -split '\s*,\s*' })
    $devices = if ($request.CleanRegistry) {
        foreach ($target in $snapshot) {
            @(QueueDeviceIds $target.Name) + @(StaleQueueDeviceIds $target.Name) | Where-Object {
                $_ -notin $inUseIds -and ($_ -notmatch '^SWD\\PRINTENUM\\WSD-' -or $_.Substring(14) -notin $sharedPorts)
            }
        }
    }
    $relatedPorts = @($snapshot | ForEach-Object { $_.Port -split ',' } | ForEach-Object { $_.Trim() })
    $ports = if ($request.CleanPorts) {
        Get-PrinterPort -ErrorAction Stop | Where-Object { $_.Name -in $relatedPorts -and (CleanupPortEligible $_ $left) }
    }
    $drivers = if ($request.CleanDrivers) {
        Get-PrinterDriver -ErrorAction Stop | Where-Object {
            $_.Name -in @($snapshot.Driver) -and $_.Name -notin @($left.DriverName) -and -not (IsSystemPrinterDriver $_)
        }
    }
    [ordered]@{
        Queues = $snapshot
        Devices = @($devices | Sort-Object -Unique)
        Ports = @($ports | Sort-Object Name | ForEach-Object { $_.Name })
        Drivers = @($drivers | Sort-Object Name,PrinterEnvironment | ForEach-Object {
            [ordered]@{ Name = $_.Name; Environment = $_.PrinterEnvironment }
        })
        Registry = @($snapshot.Name | Where-Object { $_ -notmatch '[\\/]' -and $_ -notin @('.', '..') })
        RemoveStore = [bool]($request.CleanDrivers -and $request.RemoveStore)
        CleanRegistry = [bool]$request.CleanRegistry
    }
}

function PlanToken($plan) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $plan -Depth 12 -Compress))
        [Convert]::ToBase64String($sha.ComputeHash($bytes))
    } finally { $sha.Dispose() }
}

function Note($list, $label, [scriptblock]$action) {
    try { & $action; $list.Add("OK | $label") }
    catch { $list.Add("EROARE | ${label}: $($_.Exception.Message)") }
}

function ExportAndRemoveRegistry($name, $log) {
    $key = RegistryKey $name
    if (-not $key) { $log.Add("OK | Windows a curățat cheia cozii $name."); return }
    $backupDir = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'PrintControl\RegistryBackups'
    $null = New-Item -ItemType Directory -Force -Path $backupDir
    $backup = Join-Path $backupDir "$([Guid]::NewGuid().ToString('N')).reg"
    $nativeKey = $key.Name -replace '^HKEY_LOCAL_MACHINE', 'HKLM'
    $null = & (Join-Path $env:SystemRoot 'System32\reg.exe') export $nativeKey $backup
    if ($LASTEXITCODE -ne 0) { throw 'Exportul cheii din registry a eșuat.' }
    if (@(Get-Printer -ErrorAction Stop | Where-Object Name -eq $name).Count) { throw 'Coada există din nou.' }
    Remove-Item -LiteralPath $key.PSPath -Recurse -Force
    $log.Add("Copie registry: $backup")
}

function Cleanup($request) {
    $plan = Plan $request
    if ((PlanToken $plan) -cne $request.PlanToken) { throw 'Inventarul s-a schimbat. Generează o previzualizare nouă.' }
    $log = [Collections.Generic.List[string]]::new()
    foreach ($target in $plan.Queues) {
        Note $log "Coadă $($target.Name)" {
            $item = Get-Printer -ErrorAction Stop | Where-Object Name -eq $target.Name
            if (-not $item) { return }
            if ($item.DriverName -ne $target.Driver -or $item.PortName -ne $target.Port) { throw 'Configurația s-a schimbat.' }
            Get-PrintJob -PrinterObject $item -ErrorAction Stop | ForEach-Object {
                Remove-PrintJob -InputObject $_ -Confirm:$false -ErrorAction Stop
            }
            Remove-Printer -InputObject $item -Confirm:$false -ErrorAction Stop
            for ($attempt = 0; $attempt -lt 8; $attempt++) {
                if (-not (Get-Printer -ErrorAction Stop | Where-Object Name -eq $target.Name)) { return }
                Start-Sleep -Milliseconds 300
            }
            throw 'Coada a rămas prezentă în Windows. Verifică rezultatul înainte să repeți eliminarea.'
        }
    }
    foreach ($id in $plan.Devices) {
        Note $log "Asociere PnP $id" {
            $live = @(Get-Printer -ErrorAction Stop)
            if ($id -in @($live | ForEach-Object { @(QueueDeviceIds $_.Name) + @(StaleQueueDeviceIds $_.Name) }) -or
                ($id -match '^SWD\\PRINTENUM\\WSD-' -and $id.Substring(14) -in @($live | ForEach-Object { $_.PortName -split '\s*,\s*' }))) {
                throw 'Asocierea este folosită în continuare de o coadă.'
            }
            $key = 'HKLM:\SYSTEM\CurrentControlSet\Enum\' + $id
            if (Test-Path -LiteralPath $key) {
                $message = & (Get-NativeWindowsTool 'pnputil.exe') /remove-device $id | Out-String
                if ($LASTEXITCODE -ne 0) { throw "PnPUtil: $message" }
                if (Get-PnpDevice -InstanceId $id -ErrorAction SilentlyContinue) {
                    throw 'Windows afișează încă dispozitivul. Deconectează-l înainte de a repeta eliminarea.'
                }
            }
        }
    }
    foreach ($name in $plan.Ports) {
        Note $log "Port $name" {
            $item = Port $name
            if ($item) {
                if (-not (CleanupPortEligible $item @(Get-Printer -ErrorAction Stop))) { throw 'Portul este utilizat sau rezervat.' }
                Remove-PrinterPort -InputObject $item -Confirm:$false -ErrorAction Stop
                if (Port $name) { throw 'Windows afișează încă portul.' }
            }
        }
    }
    foreach ($driver in $plan.Drivers) {
        Note $log "Driver $($driver.Name) · $($driver.Environment)" {
            if (@(Get-Printer -ErrorAction Stop | Where-Object DriverName -eq $driver.Name).Count) { throw 'Driverul este folosit de o coadă.' }
            $item = Get-PrinterDriver -ErrorAction Stop | Where-Object { $_.Name -eq $driver.Name -and $_.PrinterEnvironment -eq $driver.Environment }
            if ($item) {
                if (IsSystemPrinterDriver $item) { throw 'Driverul aparține Windows.' }
                $removeStore = $plan.RemoveStore
                if ($removeStore -and $item.InfPath -and @(Get-PrinterDriver -ErrorAction Stop | Where-Object {
                    $_.InfPath -eq $item.InfPath -and ($_.Name -ne $item.Name -or $_.PrinterEnvironment -ne $item.PrinterEnvironment)
                }).Count) {
                    $removeStore = $false
                    $log.Add("PĂSTRAT | Pachetul $($driver.Name) este partajat de alt driver.")
                }
                Remove-PrinterDriver -InputObject $item -RemoveFromDriverStore:$removeStore -Confirm:$false -ErrorAction Stop
                if (Get-PrinterDriver -ErrorAction Stop | Where-Object { $_.Name -eq $driver.Name -and $_.PrinterEnvironment -eq $driver.Environment }) {
                    throw 'Windows afișează încă driverul.'
                }
            }
        }
    }
    if ($plan.CleanRegistry) {
        foreach ($name in $plan.Registry) {
            Note $log "Registry $name" {
                if (@(Get-Printer -ErrorAction Stop | Where-Object Name -eq $name).Count) { throw 'Coada există în continuare.' }
                ExportAndRemoveRegistry $name $log
            }
        }
    }
    @{ Lines = $log.ToArray(); Partial = @($log | Where-Object { $_ -like 'EROARE*' }).Count -gt 0 }
}

function ExpandPackage($data, $root, $archiveFile, [long]$localExpandedLimit = 4GB) {
    Add-Type -AssemblyName System.IO.Compression
    $expandedLimit = 256MB
    if ($archiveFile) {
        if ($PSSenderInfo -or (Get-Item -LiteralPath $archiveFile).Length -gt 1GB) { throw 'Pachetul local depășește 1 GiB sau nu este disponibil local.' }
        $zipPath = $archiveFile
        $expandedLimit = $localExpandedLimit
    } else {
        if ($data.Length -gt 44739244) { throw 'Pachetul depășește limita de transfer de 32 MiB.' }
        $zipPath = Join-Path $root 'driver.zip'
        $bytes = [Convert]::FromBase64String($data)
        if ($bytes.Length -gt 32MB) { throw 'Pachetul depășește limita de transfer de 32 MiB.' }
        [IO.File]::WriteAllBytes($zipPath, $bytes)
    }
    $extract = [IO.Directory]::CreateDirectory((Join-Path $root 'files')).FullName
    $zipStream = [IO.File]::Open($zipPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::Read -bor [IO.FileShare]::Delete))
    $buffer = [byte[]]::new(65536)
    $archive = $null
    try {
        $archive = [IO.Compression.ZipArchive]::new($zipStream)
        if ($archive.Entries.Count -gt 4096) { throw 'Pachetul conține prea multe fișiere.' }
        $total = [long]0
        foreach ($entry in $archive.Entries) {
            $parts = $entry.FullName -split '[\\/]'
            $total += $entry.Length
            if ($total -gt $expandedLimit -or $entry.FullName -match '^[\\/]|:' -or
                @($parts | Where-Object { $_ -in @('..', '.') -or $_ -match '[. ]$|[<>|?*"\x00-\x1f]|^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)' }).Count) {
                throw 'Arhiva depășește limita de extragere sau conține o cale invalidă.'
            }
            $destination = [IO.Path]::GetFullPath((Join-Path $extract $entry.FullName))
            if (-not $destination.StartsWith($extract + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Cale ZIP invalidă.' }
            if ($entry.Name) {
                $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
                $source = $entry.Open()
                try {
                    $output = [IO.File]::Open($destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
                    try {
                        $remaining = $entry.Length
                        while (($count = $source.Read($buffer, 0, $buffer.Length)) -gt 0) {
                            if ($count -gt $remaining) { throw 'Dimensiunea unui fișier ZIP nu corespunde arhivei.' }
                            $output.Write($buffer, 0, $count)
                            $remaining -= $count
                        }
                        if ($remaining -ne 0) { throw 'Un fișier ZIP este incomplet.' }
                    } finally { $output.Dispose() }
                    [IO.File]::SetLastWriteTimeUtc($destination, $entry.LastWriteTime.UtcDateTime)
                } finally { $source.Dispose() }
            }
        }
    } finally {
        if ($archive) { $archive.Dispose() }
        $zipStream.Dispose()
    }
    $extract
}

function FindDriver($name) {
    Get-PrinterDriver -ErrorAction Stop | Where-Object Name -eq $name | Select-Object -First 1
}

function DriverModelKey([string]$name) {
    ($name -replace '[\s_/-]+', '').ToUpperInvariant()
}

function FindManufacturerDriver([string]$name) {
    if ((LocalPrintEnvironment) -ne 'Windows x64') { return }
    $key = DriverModelKey $name
    if ($key -match '^EPSONL15150(SERIES)?$' -or $name -match '^(?:PSA_|(?:USBPRINT|WSDPRINT)\\)EPSONL15150_SeriesC0C1$') {
        return @{
            Name = 'EPSON L15150 Series'
            PackageLabel = 'Epson L15150 3.60'
            Url = 'https://ftp.epson.com/latin/drivers/inkjet/L15150_X64_360_LA.exe'
            Length = 37095880L
            Sha256 = 'DF103651757310B2FD9A444C3BB2F7D122B7F32BCEA4E872D06EF340C4801778'
            Folder = 'WINX64'
            Inf = 'E_WF1WVE.INF'
            Zip = $true
            Wsd = $true
            Tcp = $true
            EpsonNet = $true
        }
    }
    if ($key -match '^(?:CANON)?(?:(?:ISENSYS|IMAGECLASS)?MF(?:440(?:SERIES)?|441DW|445DW|449X)|GENERICPLUSUFRII)$' -or
        $name -match '^(?:(?:PSA_|(?:USBPRINT|WSDPRINT)\\))?CanonMF440_Series_UF785C$') {
        return @{
            Name = 'Canon Generic Plus UFR II'
            PackageLabel = 'Canon Generic Plus UFR II 3.50'
            Url = 'https://gdlp01.c-wss.com/gds/5/0100013105/01/GPlus_UFRII_Driver_V350_W64_00.exe'
            Length = 41437328L
            Sha256 = '56805E5AB1E823622A9356418CFC27308460079677E3D7602F07094FF11AB605'
            Folder = 'Driver'
            Inf = 'CNLB0MA64.INF'
            Wsd = $true
            Tcp = $true
        }
    }
    $canon6030UsbId = 'USBPRINT\CanonLBP6030/6040/60589C'
    if ($key -match '^(CANON)?(ISENSYS|IMAGECLASS)?LBP6030(B|W)?$' -or $key -eq 'CANONLBP603060406018L' -or $name -eq $canon6030UsbId) {
        return @{
            Name = 'Canon LBP6030/6040/6018L'
            PackageLabel = 'Canon UFRII LT 21.11'
            Url = 'https://gdlp01.c-wss.com/gds/9/0100010589/02/LBP6030_V2111_WP_EN.exe'
            Length = 71090416L
            Sha256 = '6FE711504E1738EE8C3DB4816E4F36EE9528219A26929F2F438702E23B2B42EC'
            Folder = 'UFRII/uk_eng/x64/Driver'
            Inf = 'CNLB0KA64.INF'
            InfSha256 = '02384CAF914EB3A58BFCAB7D6EEDCAA3203C10A79278EDF8A38150173EAFCB6B'
            Catalog = 'cnlb0k.cat'
            CatalogSha256 = '582F1E8D80883DB1A06664153314CD82538BDCED1078A619E69F170D734D62B0'
            SetupFolder = 'UFRII/uk_eng/x64'
            SetupTreeHash = '5B8CA9D5E0F657B67323A7F7A6E547B446BC514E4F3305CBB0AE87808EAC2A78'
            UsbHardwareId = $canon6030UsbId
        }
    }
    if ($key -match '^(CANON)?(ISENSYS|LASERSHOT)?LBP(3010B?|3018B?|3050)$' -or $key -eq 'CANONLBP3010LBP3018LBP3050') {
        return @{
            Name = 'Canon LBP3010/LBP3018/LBP3050'
            PackageLabel = 'Canon CAPT pentru LBP3010/3018/3050'
            Url = 'https://gdlp01.c-wss.com/gds/0/0100001330/07/LBP3010_3018_3050_R150_V110_W64_uk_EN_1.exe'
            Length = 12471872L
            Sha256 = '69E07EE41C34020FFC8A3EBFAB0D0B2DAF9FC9182A3AAD0BB2DA94247AD2FB3B'
            Folder = 'Driver'
            Inf = 'CNAB8STD.INF'
        }
    }
    if ($key -match '^(CANON)?(ISENSYS|LASERSHOT)?LBP2900B?$') {
        return @{
            Name = 'Canon LBP2900'
            PackageLabel = 'Canon CAPT pentru LBP2900'
            Url = 'https://gdlp01.c-wss.com/gds/2/0100002782/04/LBP2900_R150_V330_W64_uk_EN_2.exe'
            Length = 11464256L
            Sha256 = '953571B89810BA5644A79E42B9CF9AA38E0AC12F7D183B64D588F6C281341096'
            Folder = 'x64/Driver'
            Inf = 'CNAB4STD.INF'
        }
    }
    if ($key -match '^(CANON)?(ISENSYS|LASERSHOT)?LBP(6000|6018B?)$' -or $key -eq 'CANONLBP6000LBP6018') {
        return @{
            Name = 'Canon LBP6000/LBP6018'
            PackageLabel = 'Canon CAPT pentru LBP6000/6018'
            Url = 'https://gdlp01.c-wss.com/gds/3/0100002983/04/LBP6000_6018_R150_V110_W64_uk_EN_1.exe'
            Length = 13848128L
            Sha256 = 'F4C439144BB07A16AF059D1D3080CDDAB0F49FC3A3342DD751FB1A65F5B988A0'
            Folder = 'Driver'
            Inf = 'CNABCSTD.INF'
        }
    }
    if ($key -match '^HPLASERJET(1018|1022)$') {
        return @{
            Name = "HP LaserJet $($Matches[1])"
            PackageLabel = 'HP LaserJet 1018/1020/1022 Host Based'
            Url = 'https://ftp.hp.com/pub/softlib/software12/COL22208/bi-58529-4/lj1018_1020_1022-HB-pnp-win64-en.exe'
            Length = 3204296L
            Sha256 = 'D6D4393576030F1B253316F4C6C9B7AF3B122244B0A4FCE98E3B11B11A19172D'
            Inf = 'HPLJ1020.INF'
        }
    }
    if ($key -match '^SAMSUNGML2160(SERIES)?$') {
        return @{
            Name = 'Samsung ML-2160 Series'
            PackageLabel = 'Samsung ML-2160 SPL 3.13'
            Url = 'https://ftp.hp.com/pub/softlib/software13/printers/SS/ML-2160/ML-2160_Series_WIN_SPL_V3.13.12.02.35_CDV1.26.exe'
            Length = 35414824L
            Sha256 = '2C73BB53D0A9C33387A4E7BEACD364AA3278823363C01395485285E693DE29CC'
            ArchiveOffset = 1452316L
            Folder = 'Printer/SPL'
            Inf = 'ssj1m.inf'
            Wsd = $true
        }
    }

    if ($key -notmatch '^(CANON|ISENSYS|IMAGECLASS|IMAGERUNNER|IR)' -and $key -notin @('MF3010', 'LBP456W')) { return }
    $model = $key -replace '^CANON', '' -replace '^(ISENSYS|IMAGECLASS|IMAGERUNNER|IR)', ''
    $driverName = switch -Regex ($model) {
        '^MF3010$' { 'Canon MF3010'; break }
        '^LBP456W$' { 'Canon LBP456 UFRII LT'; break }
        '^C1028$' { 'Canon iR C1028/1030 UFRII LT'; break }
        '^MF9280CDN$' { 'Canon MF9200 Series UFRII LT'; break }
        '^2320L$' { 'Canon iR2318/2320 UFRII LT'; break }
        '^2420L$' { 'Canon iR2420 UFRII LT'; break }
        '^2422L$' { 'Canon iR2422 UFRII LT'; break }
        '^2520W?$' { 'Canon iR2520 UFRII LT'; break }
        '^(2525(I|W)?|2530(I|W|WI)?)$' { 'Canon iR2525/2530 UFRII LT'; break }
        '^(2535|2545)(I|W)?$' { 'Canon iR2535/2545 UFRII LT'; break }
        '^(1730I?|1740I|1750I)$' { 'Canon iR1730/1740/1750 UFRII LT'; break }
        '^1435(IF|I)?$' { 'Canon iR1435 UFRII LT'; break }
        '^(2002N?|2202N)$' { 'Canon iR2002/2202 UFRII LT'; break }
        '^(2004N?|2204(F|N))$' { 'Canon iR2004/2204 UFRII LT'; break }
        '^(2006N|2206N?)$' { 'Canon iR2006/2206 UFRII LT'; break }
    }
    if ($driverName) {
        return @{
            Name = $driverName
            PackageLabel = 'Canon UFRII LT 31.10'
            Url = 'https://gdlp01.c-wss.com/gds/1/0100011971/04/UFRIILT_Driver_V3110_W64_00.exe'
            Length = 23468176L
            Sha256 = 'BDA43CBB5B5A17F8150EB1BCA7BCE7C465ADB52DBC39CC8BF21E60BA28DBCFE4'
            Folder = 'Driver'
            Inf = 'CNLB0MA64.INF'
        }
    }
}

function FindCanonSupportPage([string]$name) {
    if ($name -notmatch '^(Canon|i-SENSYS|imageCLASS|imageRUNNER)\s') { return }
    $model = $name -replace '^Canon\s+', '' -replace '^(i-SENSYS|imageCLASS|imageRUNNER)\s+', ''
    if ($model -notmatch '^[A-Z0-9](?:[A-Z0-9 .-]{1,27})[A-Z0-9]$' -or $model -notmatch '\d') { return }
    $query = [Uri]::EscapeDataString($model)
    $search = 'https://asia.canon/en/support/search?segment=consumer&q=' + $query
    try {
        $reply = Invoke-RestMethod -Uri ("https://asia.canon/asia/en/support/suggest?query=$query") -MaximumRedirection 0 -TimeoutSec 7 -ErrorAction Stop
        $key = DriverModelKey $model
        $matches = @($reply.data | Where-Object {
            $_ -is [string] -and $_ -match '^[A-Z0-9][A-Z0-9 /.-]{0,100}$' -and
            ($key -in @([regex]::Matches($_, '[A-Za-z]*[0-9][A-Za-z0-9]*').Value | ForEach-Object { DriverModelKey $_ }))
        } | Select-Object -Unique)
        if ($reply.success -and $matches.Count -eq 1) {
            return 'https://asia.canon/en/support/' + [Uri]::EscapeDataString(($matches[0] -replace '/', '__')) + '/model'
        }
    } catch {
        # A support lookup failure must not replace the driver-not-found diagnosis.
    }
    $search
}

function FindManufacturerSupportPage([string]$name) {
    $canon = FindCanonSupportPage $name
    if ($canon) { return $canon }
    switch -Regex ($name) {
        '^Samsung\s+ML[- ]?2160\b' { return 'https://support.hp.com/ph-en/drivers/samsung-ml-2160-laser-printer-series/17156959' }
        '^(HP|Samsung)\s+' { return 'https://support.hp.com/us-en/drivers' }
        '^Brother\s+HL[- ]?1110\b' { return 'https://support.brother.com/g/b/downloadtop.aspx?c=gb&lang=en&prod=hl1110_us_eu_as' }
        '^Brother\s+' { return 'https://support.brother.com/g/b/productsearch.aspx?c=gb&lang=en&content=dl' }
        '^Xerox\s+Phaser\s+3020\b' { return 'https://www.support.xerox.com/en-us/product/phaser-3020/downloads' }
        '^Xerox\s+' { return 'https://www.support.xerox.com/en-us' }
        '^Epson\b.*\b((?:WF-)?[ML]\d{3,5})\b' {
            return 'https://download-center.epson.com/softwares/?device_id=' + [Uri]::EscapeDataString($Matches[1] + ' Series') + '&os=WIN11&region=GB'
        }
        '^Epson\s+' { return 'https://www.epson.eu/en_EU/support' }
    }
}

function DownloadManufacturerDriver($package, $path) {
    Add-Type -AssemblyName System.Net.Http
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(3))
    $response = $null
    $source = $null
    $output = $null
    try {
        $response = $client.GetAsync([uri]$package.Url, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $deadline.Token).GetAwaiter().GetResult()
        if (-not $response.IsSuccessStatusCode) { throw "Producătorul a răspuns cu HTTP $([int]$response.StatusCode)." }
        $length = $response.Content.Headers.ContentLength
        if ($null -ne $length -and $length -ne $package.Length) { throw 'Dimensiunea pachetului publicat s-a schimbat.' }
        $source = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
        $output = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
        $buffer = [byte[]]::new(65536)
        while (($count = $source.ReadAsync($buffer, 0, $buffer.Length, $deadline.Token).GetAwaiter().GetResult()) -gt 0) {
            if ($output.Length + $count -gt $package.Length) { throw 'Pachetul depășește dimensiunea verificată.' }
            $output.Write($buffer, 0, $count)
        }
        if ($output.Length -ne $package.Length) { throw 'Pachetul descărcat este incomplet.' }
    } catch {
        throw "Descărcarea pentru $($package.PackageLabel) a eșuat. $($_.Exception.GetBaseException().Message)"
    } finally {
        if ($output) { $output.Dispose() }
        if ($source) { $source.Dispose() }
        if ($response) { $response.Dispose() }
        $deadline.Dispose()
        $client.Dispose()
    }
}

function ExtractVerifiedDriverInf($package, $archive, $root) {
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256 -ErrorAction Stop).Hash -ne $package.Sha256) {
        throw "Pachetul $($package.PackageLabel) diferă de versiunea verificată. Alege manual pachetul oficial."
    }
    if ($package.Zip) {
        $files = ExpandPackage $null $root $archive
        return Get-Item -LiteralPath (Join-Path (Join-Path $files $package.Folder) $package.Inf) -ErrorAction Stop
    }
    $tar = Get-NativeWindowsTool 'tar.exe'
    if ($package.ArchiveOffset) {
        $container = Join-Path $root 'manufacturer-driver.7z'
        $file = [IO.File]::OpenRead($archive)
        try {
            $file.Position = $package.ArchiveOffset
            $content = [IO.File]::Open($container, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
            try { $file.CopyTo($content) } finally { $content.Dispose() }
        } finally { $file.Dispose() }
        $archive = $container
    }
    $destination = [IO.Directory]::CreateDirectory((Join-Path $root 'manufacturer')).FullName
    $arguments = @('-xf', $archive, '-C', $destination)
    if ($package.Folder) { $arguments += $package.Folder }
    $log = & $tar @arguments | Out-String
    if ($LASTEXITCODE -ne 0) { throw "Extragerea pachetului $($package.PackageLabel) a eșuat. $log" }
    $driverFolder = if ($package.Folder) { Join-Path $destination $package.Folder } else { $destination }
    $inf = Join-Path $driverFolder $package.Inf
    Get-Item -LiteralPath $inf -ErrorAction Stop
}

function InstallUpdateDriver($name, $root, $originalName, [bool]$hasManufacturerPackage, [string[]]$hardwareIds, [bool]$exactNameOnly = $false) {
    if ($PSSenderInfo) {
        if ($hasManufacturerPackage) { return }
        throw 'Windows Update nu poate descărca drivere prin WinRM. Folosește agentul sau indică un pachet ZIP.'
    }
    try {
        $session = New-Object -ComObject Microsoft.Update.Session
        if (-not $session) { throw 'Windows Update nu a inițializat sesiunea de căutare.' }
        $session.ClientApplicationID = 'PrintControl'
        $searcher = $session.CreateUpdateSearcher()
        if (-not $searcher) { throw 'Windows Update nu a furnizat serviciul de căutare.' }
        $search = $searcher.Search("IsInstalled=0 and IsHidden=0 and Type='Driver'")
        if (-not $search) { throw 'Windows Update nu a răspuns la căutarea driverelor.' }
    } catch {
        if ($hasManufacturerPackage) { return }
        throw
    }
    $keys = @((DriverModelKey $name), (DriverModelKey $originalName))
    $keys = @($keys | Where-Object { $_ })
    $deviceKeys = @($hardwareIds | ForEach-Object { $_ -replace '^(?:PSA_|(?:USBPRINT|WSDPRINT|LPTENUM|DOT4PRT)\\)', '' } |
        Where-Object { $_ -match '^[A-Za-z0-9_/-]{4,200}$' })
    $printerUpdates = @($search.Updates | Where-Object {
        $_.DriverClass -eq 'Printer' -and $_.DriverModel -and $_.DriverModel -notmatch '^(Microsoft|Generic / Text Only)'
    })
    if ($exactNameOnly) {
        $matches = @($printerUpdates | Where-Object DriverModel -eq $name)
    } else {
        $matches = @($printerUpdates | Where-Object {
            ([string]$_.DriverHardwareID -replace '^(?:PSA_|(?:USBPRINT|WSDPRINT|LPTENUM|DOT4PRT)\\)', '') -in $deviceKeys
        })
        if (-not $matches.Count) {
            $matches = @($printerUpdates | Where-Object {
                (DriverModelKey $_.DriverModel) -in $keys -or (DriverModelKey "$($_.DriverManufacturer) $($_.DriverModel)") -in $keys
            })
        }
    }
    if (-not $matches.Count) { return }
    $update = $matches | Sort-Object DriverVerDate -Descending | Select-Object -First 1
    if ($matches.Count -gt 1 -and ($matches | Group-Object -Property DriverHardwareID, DriverManufacturer, DriverModel).Count -gt 1) {
        if ($hasManufacturerPackage) { return }
        throw 'Windows Update oferă mai multe variante pentru acest model. Indică pachetul exact al producătorului.'
    }
    if (-not $update.EulaAccepted -or $update.InstallationBehavior.CanRequestUserInput) {
        if ($hasManufacturerPackage) { return }
        throw 'Driverul necesită o interacțiune în Windows Update. Folosește Windows Update pe destinație sau furnizează un pachet ZIP.'
    }
    $updates = New-Object -ComObject Microsoft.Update.UpdateColl
    $null = $updates.Add($update)
    if (-not $update.IsDownloaded) {
        $download = $session.CreateUpdateDownloader()
        if (-not $download) { throw 'Windows Update nu a inițializat descărcarea driverului.' }
        $download.Updates = $updates
        $result = $download.Download()
        if ($result.ResultCode -ne 2) { throw "Descărcarea din Windows Update a eșuat (stare $($result.ResultCode))." }
    }
    try {
        if ($update.BundledUpdates.Count -eq 0) { $null = $update.CopyFromCache($root, $false) }
        else {
            for ($i = 0; $i -lt $update.BundledUpdates.Count; $i++) {
                $childFolder = [IO.Directory]::CreateDirectory((Join-Path $root "update-$i")).FullName
                $null = $update.BundledUpdates.Item($i).CopyFromCache($childFolder, $false)
            }
        }
    } catch {
        # Windows Update can still install using its own verified download cache.
    }
    $installer = $session.CreateUpdateInstaller()
    if (-not $installer) { throw 'Windows Update nu a inițializat instalarea driverului.' }
    $installer.Updates = $updates
    $installer.AllowSourcePrompts = $false
    $result = $installer.Install()
    if ($result.ResultCode -ne 2) { throw "Windows Update nu a instalat driverul (stare $($result.ResultCode))." }
    if ($result.RebootRequired) { throw 'Driverul a fost instalat. Windows solicită repornirea PC-ului înainte de configurarea cozii.' }
    if (FindDriver $name) { return $name }
    $registeredName = [string]$update.DriverModel
    if (-not (FindDriver $registeredName)) { Add-PrinterDriver -Name $registeredName -ErrorAction Stop }
    $registeredName
}

function ResolvePackageInf($data, [string]$selectedInf, $root, $archiveFile) {
    $files = ExpandPackage $data $root $archiveFile
    $infs = @(Get-ChildItem -LiteralPath $files -Recurse -File -Filter '*.inf' | Where-Object {
        -not $selectedInf -or ($_.FullName.Substring($files.Length + 1).Replace('\','/') -eq $selectedInf.Replace('\','/'))
    })
    if ($infs.Count -ne 1) { throw 'Alege un singur INF. Pentru un ZIP cu mai multe INF-uri, indică exact calea relativă.' }
    $infs[0]
}

function RegisterPackageDriver($request, $root, $archiveFile) {
    $inf = ResolvePackageInf $request.Package $request.Inf $root $archiveFile
    RegisterInfDriver $request.Driver $inf
}

function AddStagedPrinterDriver([string]$name, $package, [string]$environment) {
    function ReadRegisteredDriver {
        Get-PrinterDriver -ErrorAction Stop | Where-Object {
            $_.Name -eq $name -and $_.PrinterEnvironment -eq $environment
        }
    }
    try { Add-PrinterDriver -Name $name -InfPath $package.OriginalFileName -ErrorAction Stop }
    catch {
        $infFailure = $_.Exception.Message
        if (-not @(ReadRegisteredDriver).Count) {
            try { Add-PrinterDriver -Name $name -ErrorAction Stop }
            catch { throw "Cu INF-ul pregătit: $infFailure. După numele «$name»: $($_.Exception.Message)" }
        }
    }
    $registered = @(ReadRegisteredDriver)
    if ($registered.Count -ne 1 -or -not $registered[0].InfPath) {
        throw "Windows nu a confirmat INF-ul folosit de driverul «$name» pentru $environment."
    }
    $actualInf = [string]$registered[0].InfPath
    if ($actualInf -ne $package.OriginalFileName -and [IO.Path]::GetFileName($actualInf) -ne $package.Driver) {
        throw "Windows a înregistrat «$name» dintr-un alt pachet decât INF-ul pregătit."
    }
}

function RegisterInfDriver($name, $inf, [string]$environment) {
    $content = Get-Content -LiteralPath $inf.FullName -Raw
    if ($content -notmatch '(?im)^\s*Class\s*=\s*"?Printer(?:"|\s|;|$)' -and
        $content -notmatch '(?im)^\s*ClassGuid\s*=\s*\{4d36e979-e325-11ce-bfc1-08002be10318\}') {
        throw 'Fișierul INF trebuie să aparțină clasei Windows Printer.'
    }
    $cmdOutput = & (Get-NativeWindowsTool 'pnputil.exe') /add-driver $inf.FullName | Out-String
    if ($LASTEXITCODE -ne 0) { throw "PnPUtil ($LASTEXITCODE): $cmdOutput" }
    try {
        $published = [regex]::Matches($cmdOutput, '(?i)\boem\d+\.inf\b').Value | Select-Object -Unique
        if ($environment) {
            if (@($published).Count -ne 1) { throw 'PnPUtil nu a confirmat numele INF publicat pentru pachetul transferat.' }
            $exact = @(Get-WindowsDriver -Online -ErrorAction Stop | Where-Object Driver -eq $published)
            if ($exact.Count -ne 1 -or -not $exact[0].OriginalFileName) { throw 'Calea exactă INF din Driver Store lipsește.' }
            AddStagedPrinterDriver $name $exact[0] $environment
            return
        }
        if (@($published).Count -eq 1) {
            $staged = Get-WindowsDriver -Online -Driver $published
            if (-not $staged.OriginalFileName) { throw 'Calea INF din Driver Store lipsește.' }
            Add-PrinterDriver -Name $name -InfPath $staged.OriginalFileName -ErrorAction Stop
        } else { Add-PrinterDriver -Name $name -ErrorAction Stop }
    } catch {
        throw "Pachetul «$name» este în Driver Store. Windows nu a confirmat înregistrarea. $($_.Exception.Message)"
    }
}

function InstallManufacturerDriver($package, $root, [string]$environment) {
    $archive = Join-Path $root 'manufacturer-driver.exe'
    DownloadManufacturerDriver $package $archive
    $inf = ExtractVerifiedDriverInf $package $archive $root
    RegisterInfDriver $package.Name $inf $environment
}

function PrepareSharedPrinterDriver([string]$driverName) {
    if (-not $driverName -or $driverName.Length -gt 512 -or $driverName -match '[\x00-\x1f\x7f-\x9f]') {
        throw 'Gazda nu a raportat un nume valid de driver pentru imprimanta partajată.'
    }
    $printEnvironment = LocalPrintEnvironment
    function DriverIsReady {
        [bool](Get-PrinterDriver -ErrorAction Stop | Where-Object {
            $_.Name -eq $driverName -and $_.PrinterEnvironment -eq $printEnvironment
        } | Select-Object -First 1)
    }
    if (DriverIsReady) { return @{ Lines = @("Driverul «$driverName» este deja instalat pentru $printEnvironment.") } }

    try { Add-PrinterDriver -Name $driverName -ErrorAction Stop }
    catch { $storeFailure = $_.Exception.Message }
    if (DriverIsReady) { return @{ Lines = @("Driverul «$driverName» a fost înregistrat din Driver Store.") } }

    $package = FindManufacturerDriver $driverName
    $verifiedPackage = $package -and $package.Name -eq $driverName
    $root = [IO.Directory]::CreateDirectory((TransferDirectory ([Guid]::NewGuid().ToString('N')))).FullName
    try {
        if ($verifiedPackage) {
            InstallManufacturerDriver $package $root $printEnvironment
            $sourceLabel = "pachetul verificat $($package.PackageLabel)"
        } else {
            $updateDriver = InstallUpdateDriver $driverName $root $null $false @() -exactNameOnly $true
            if (-not $updateDriver) {
                throw "Pentru driverul exact «$driverName» pe $printEnvironment nu există un pachet verificat în catalog și Windows Update nu a oferit o potrivire exactă. $storeFailure"
            }
            $sourceLabel = 'Windows Update'
        }
        if (-not (DriverIsReady)) { throw "Windows nu a confirmat instalarea driverului «$driverName» pentru $printEnvironment." }
        @{ Lines = @("Driverul exact «$driverName» a fost instalat din $sourceLabel.") }
    } finally {
        Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function CanonSetupTreeHash([string]$folder) {
    [string[]]$lines = @(Get-ChildItem -LiteralPath $folder -File -Recurse -Force | ForEach-Object {
        $path = $_.FullName.Substring($folder.Length + 1).Replace('\', '/').ToLowerInvariant()
        "$path $((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)"
    })
    [Array]::Sort($lines, [StringComparer]::Ordinal)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($lines -join "`n"))).Replace('-', '') }
    finally { $sha.Dispose() }
}

function PrepareCanonSetup($package, $root, [string]$archiveFile) {
    $destination = [IO.Directory]::CreateDirectory((Join-Path $root 'Canon')).FullName
    $setupFolder = Join-Path $destination $package.SetupFolder
    if ($archiveFile) {
        $expanded = ExpandPackage $null $root $archiveFile
        $relativeFolder = $package.SetupFolder.Replace('/', '\')
        $candidates = @(Get-ChildItem -LiteralPath $expanded -Filter 'Setup.exe' -Recurse -File | Where-Object {
            $_.DirectoryName -eq $expanded -or $_.DirectoryName.EndsWith("\$relativeFolder", [StringComparison]::OrdinalIgnoreCase)
        })
        if ($candidates.Count -ne 1) {
            throw 'Alege ZIP-ul Canon complet cu Setup.exe pentru x64 sau selectează sursa Automat ca să descarci pachetul oficial.'
        }
        $candidateFolder = $candidates[0].DirectoryName
        if ((CanonSetupTreeHash $candidateFolder) -ne $package.SetupTreeHash) {
            throw 'Fișierele instalatorului din ZIP diferă de pachetul Canon verificat. Selectează sursa Automat pentru a descărca pachetul oficial.'
        }
        $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $setupFolder))
        [IO.Directory]::Move($candidateFolder, $setupFolder)
    } else {
        $archive = Join-Path $root 'Canon-LBP6030.exe'
        DownloadManufacturerDriver $package $archive
        if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $package.Sha256) {
            throw 'Pachetul Canon diferă de versiunea verificată.'
        }
        $null = & (Join-Path $env:SystemRoot 'System32\tar.exe') -xf $archive -C $destination $package.SetupFolder
        if ($LASTEXITCODE -ne 0) { throw 'Pachetul Canon nu a putut fi extras.' }
    }
    $setup = Join-Path $setupFolder 'Setup.exe'
    $signature = Get-AuthenticodeSignature -LiteralPath $setup
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(?i)(?:^|,\s*)CN=CANON INC\.?(?:,|$)') {
        throw 'Windows nu a confirmat semnătura Canon a instalatorului.'
    }
    $setup
}

function InstallCanonWithSetup($package, $root, [string]$archiveFile) {
    $setup = PrepareCanonSetup $package $root $archiveFile
    $process = Start-Process -FilePath $setup -WorkingDirectory (Split-Path -Parent $setup) -PassThru -Wait -ErrorAction Stop
    try {
        if ($process.ExitCode -ne 0) { throw "Instalatorul Canon s-a închis cu codul $($process.ExitCode)." }
    } finally { $process.Dispose() }
    $queues = @(Get-Printer -ErrorAction Stop | Where-Object DriverName -eq $package.Name)
    if (-not $queues.Count) { throw 'Instalatorul Canon s-a închis. Windows nu afișează încă o coadă Canon LBP6030.' }
    @{ Lines = @($queues | ForEach-Object { "Windows raportează coada $($_.Name) pe portul $($_.PortName)." }) }
}

function ReadUsbPrinters {
    foreach ($device in (Get-PnpDevice -PresentOnly -ErrorAction Stop | Where-Object {
        $_.InstanceId -match '^(USBPRINT|DOT4PRT)\\' -or ($_.InstanceId -like 'USB\*' -and $_.Class -eq 'Printer')
    })) {
        $properties = @(Get-PnpDeviceProperty -InstanceId $device.InstanceId -KeyName @(
            'DEVPKEY_Device_HardwareIds', 'DEVPKEY_Device_BusReportedDeviceDesc', 'DEVPKEY_Device_DeviceDesc'
        ) -ErrorAction SilentlyContinue)
        $ids = @(($properties | Where-Object KeyName -eq 'DEVPKEY_Device_HardwareIds').Data | Where-Object { $_ })
        $package = $ids | ForEach-Object { FindManufacturerDriver $_ } | Select-Object -First 1
        $names = @($device.FriendlyName; ($properties | Where-Object KeyName -eq 'DEVPKEY_Device_BusReportedDeviceDesc').Data
            ($properties | Where-Object KeyName -eq 'DEVPKEY_Device_DeviceDesc').Data)
        $model = if ($package) { $package.Name } else {
            $names | Where-Object { $_ -and $_ -notmatch '^(USB Printing Support|USB Printer|Unknown Device|Generic|Imprimantă USB)$' } | Select-Object -First 1
        }
        $portName = if ($device.InstanceId -match '&(USB\d+)$') { $Matches[1] }
        if (-not $portName) {
            $deviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Enum\' + $device.InstanceId + '\Device Parameters'
            $registeredPort = (Get-ItemProperty -LiteralPath $deviceKey -Name PortName -ErrorAction SilentlyContinue).PortName
            if ($registeredPort -match '^USB\d+$') { $portName = $registeredPort }
        }
        [pscustomobject]@{ InstanceId = $device.InstanceId; Model = $model; Port = $portName; HardwareIds = $ids }
    }
}

function InstallDetectedUsb($request, $root) {
    $devices = @(ReadUsbPrinters)
    if ($request.Name) { $devices = @($devices | Where-Object InstanceId -eq $request.Name) }
    if ($devices.Count -ne 1) { throw 'Conectează imprimanta prin USB și selecteaz-o din lista de dispozitive detectate.' }
    $device = $devices[0]
    if ($request.Port -and $device.Port -and $device.Port -ne $request.Port) { throw "Windows detectează imprimanta selectată pe $($device.Port)." }
    $package = $device.HardwareIds | ForEach-Object { FindManufacturerDriver $_ } | Select-Object -First 1
    if ($package.UsbHardwareId) { return InstallCanonUsb $package $root $null $device.Port $null }
    if (-not $package -and $device.Model) { $package = FindManufacturerDriver $device.Model }
    $port = $device.Port
    if ($port) {
        $existing = @(Get-Printer -ErrorAction Stop | Where-Object PortName -eq $port)
        if ($existing.Count) {
            return @{ Status = 'Installed'; Lines = @($existing | ForEach-Object {
                "Windows raportează coada $($_.Name) cu driverul $($_.DriverName) pe $port."
            }) }
        }
    }
    $driver = if ($device.Model -and (FindDriver $device.Model)) { $device.Model }
    if (-not $driver -and $device.HardwareIds.Count) {
        $driver = InstallUpdateDriver $null $root $null ([bool]$package) $device.HardwareIds
    }
    if (-not $driver -and $package -and -not $package.SetupFolder -and $port) {
        if (-not (FindDriver $package.Name)) { InstallManufacturerDriver $package $root }
        $driver = $package.Name
    }
    if (-not $driver) {
        throw 'Nu am găsit un driver compatibil pentru imprimanta USB. Alege un INF sau un ZIP oficial al producătorului.'
    }
    $current = ReadUsbPrinters | Where-Object InstanceId -eq $device.InstanceId | Select-Object -First 1
    if (-not $current.Port) { throw "Driverul $driver este disponibil. Windows încă nu raportează portul USB al imprimantei." }
    $existing = Get-Printer -ErrorAction Stop | Where-Object { $_.PortName -eq $current.Port -and $_.DriverName -eq $driver } | Select-Object -First 1
    if ($existing) {
        return @{ Status = 'Installed'; Lines = @("Windows raportează coada $($existing.Name) cu driverul $driver pe $($current.Port).") }
    }
    $name = $driver.Replace('/', '-').Replace('\', '-')
    $result = InstallQueue @{ Name = $name; Driver = $driver; Port = $current.Port } $root $null
    @{ Status = 'Installed'; Lines = $result.Lines }
}

function InstallCanonUsb($package, $root, [string]$archiveFile, [string]$requestedPort, [string]$selectedInf) {
    $family = @(ReadUsbPrinters | Where-Object {
        $_.InstanceId -match '(?i)CanonLBP6030/6040/' -or ($package -and $package.UsbHardwareId -in $_.HardwareIds)
    })
    if ($family.Count -ne 1 -or @(Get-PnpDevice -PresentOnly -ErrorAction Stop | Where-Object InstanceId -like 'WSDPRINT\CanonLBP6030/6040/*').Count) {
        return @{ Status = 'SetupRequired'; Lines = @('Windows trebuie să detecteze o singură imprimantă Canon LBP6030 din această familie, conectată prin USB.') }
    }
    $device = $family[0]
    $hardwareIds = $device.HardwareIds
    if (-not $package) {
        $package = $hardwareIds | ForEach-Object { FindManufacturerDriver $_ } | Where-Object UsbHardwareId | Select-Object -First 1
    }
    if (-not $package -or $package.UsbHardwareId -notin $hardwareIds) {
        return @{ Status = 'SetupRequired'; Lines = @('Windows nu a confirmat modelul imprimantei Canon prin USB.') }
    }
    $portName = $device.Port
    if ($requestedPort -and $portName -and $requestedPort -ne $portName) {
        return @{ Status = 'SetupRequired'; Lines = @("Windows detectează imprimanta pe $portName. În formular este selectat $requestedPort.") }
    }
    if ($archiveFile) {
        $driverInf = ResolvePackageInf $null $selectedInf $root $archiveFile
    } else {
        $archive = Join-Path $root 'Canon-LBP6030.exe'
        DownloadManufacturerDriver $package $archive
        $driverInf = ExtractVerifiedDriverInf $package $archive $root
    }
    $catalog = Join-Path $driverInf.DirectoryName $package.Catalog
    if ($driverInf.Name -ne $package.Inf -or (Get-FileHash -LiteralPath $driverInf.FullName -Algorithm SHA256).Hash -ne $package.InfSha256) {
        throw 'Alege CNLB0KA64.INF din pachetul oficial Canon UFRII LT 21.11 x64.'
    }
    if (-not (Test-Path -LiteralPath $catalog -PathType Leaf) -or (Get-FileHash -LiteralPath $catalog -Algorithm SHA256).Hash -ne $package.CatalogSha256) {
        throw 'Catalogul Canon cnlb0k.cat lipsește sau diferă. Extrage pachetul oficial și păstrează toate fișierele în folderul Driver.'
    }
    $output = & (Get-NativeWindowsTool 'pnputil.exe') /add-driver $driverInf.FullName /install 2>$null | Out-String
    $exitCode = $LASTEXITCODE
    if ($exitCode -eq 3010) {
        return @{ Status = 'NeedsRestart'; Lines = @('Windows cere repornirea calculatorului pentru a finaliza instalarea driverului Canon.') }
    }
    if ($exitCode -ne 0) {
        return @{ Status = 'SetupRequired'; Lines = @("Windows nu a instalat driverul Canon prin Plug and Play (PnPUtil $exitCode).") }
    }
    $publishedInf = @([regex]::Matches($output, '(?i)\boem\d+\.inf\b').Value | Sort-Object -Unique)
    for ($attempt = 0; $attempt -lt 10; $attempt++) {
        if (-not $portName) {
            $portName = (ReadUsbPrinters | Where-Object InstanceId -eq $device.InstanceId | Select-Object -First 1).Port
        }
        $boundInf = (Get-PnpDeviceProperty -InstanceId $device.InstanceId -KeyName 'DEVPKEY_Device_DriverInfPath' -ErrorAction SilentlyContinue).Data
        $queue = Get-Printer -ErrorAction Stop | Where-Object { $_.PortName -eq $portName -and $_.DriverName -eq $package.Name } | Select-Object -First 1
        if ($portName -and $queue -and $publishedInf.Count -eq 1 -and $boundInf -eq $publishedInf[0]) {
            return @{ Status = 'Installed'; Lines = @("Windows raportează coada $($queue.Name) cu driverul $($package.Name) pe portul $portName.") }
        }
        Start-Sleep -Milliseconds 500
    }
    @{ Status = 'SetupRequired'; Lines = @("Windows nu a confirmat asocierea driverului Canon și a cozii pe $portName după instalarea Plug and Play.") }
}

function ResolveDiscoveredUpdate([string]$model, [string[]]$hardwareIds, $root) {
    if ($model) {
        if (FindDriver $model) { return $model }
        try {
            Add-PrinterDriver -Name $model -ErrorAction Stop
            return $model
        } catch {}
    }
    InstallUpdateDriver $model $root $model $false $hardwareIds
}

function LocalPrinterHardwareIds([string]$queueName) {
    $entry = RegistryKey $queueName
    if ($entry) {
        (Get-ItemProperty -LiteralPath (Join-Path $entry.PSPath 'PnPData') -Name HardwareID -ErrorAction SilentlyContinue).HardwareID
    }
}

function WsdPortSettings([string]$portName) {
    if ($portName -match '^WSD-[0-9A-F-]{36}$') {
        Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Control\Print\Monitors\WSD Port\Ports\$portName" -ErrorAction SilentlyContinue
    }
}

function MatchingEpsonNetPort($settings) {
    $uuid = [guid]::Empty
    if (-not [guid]::TryParse([string]$settings.'Printer UUID', [ref]$uuid) -or $uuid -eq [guid]::Empty) { return }
    $mac = $uuid.ToString('N').Substring(20)
    $root = 'HKLM:\SYSTEM\CurrentControlSet\Control\Print\Monitors\EpsonNet Print Port\Ports'
    $matchingPorts = @(foreach ($key in (Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue)) {
        $data = Get-ItemProperty -LiteralPath $key.PSPath -ErrorAction SilentlyContinue
        $address = $null
        if ($data.MacAddress -eq $mac -and $data.PortNumber -in @(515, 9100) -and
            [Net.IPAddress]::TryParse([string]$data.IpAddress, [ref]$address)) {
            [pscustomobject]@{ Name = $key.PSChildName; Address = $address; Number = [int]$data.PortNumber }
        }
    })
    if ($matchingPorts.Count -eq 1 -and (Port $matchingPorts[0].Name).PortMonitor -eq 'EpsonNet Print Port') { $matchingPorts[0] }
}

function PrinterPortResponds($candidate) {
    $client = if ($candidate.Address -is [Net.IPAddress]) {
        [Net.Sockets.TcpClient]::new($candidate.Address.AddressFamily)
    } else { [Net.Sockets.TcpClient]::new() }
    try { $client.ConnectAsync($candidate.Address, $candidate.Number).Wait(2500) -and $client.Connected }
    catch { $false }
    finally { $client.Dispose() }
}

function UnchangedIdleQueue($request) {
    $current = Queue $request.Name
    if ($current.PortName -eq $request.Port -and $current.DriverName -eq $request.Driver -and
        @(Get-PrintJob -PrinterObject $current -ErrorAction Stop).Count -eq 0) { $current }
}

function SetPrinterDriverThroughSpooler($request, [string]$driver) {
    if (-not ('PrintControl.LocalSpooler' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PrintControl
{
    public static class LocalSpooler
    {
        public static void ChangeDriver(string queue, string expectedPort, string expectedDriver, string driver)
        {
            var defaults = new PrinterDefaults { Access = 0x0000000C }; // Administer and use.
            PrinterHandle printer;
            if (!OpenPrinter(queue, out printer, ref defaults))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            using (printer)
            {
                uint required;
                GetPrinter(printer, 2, IntPtr.Zero, 0, out required);
                if (required < Marshal.SizeOf(typeof(PrinterInfo)))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                var buffer = Marshal.AllocHGlobal(checked((int)required));
                var driverName = IntPtr.Zero;
                try
                {
                    if (!GetPrinter(printer, 2, buffer, required, out required))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    var info = (PrinterInfo)Marshal.PtrToStructure(buffer, typeof(PrinterInfo));
                    var server = Marshal.PtrToStringUni(info.Server);
                    if ((!string.IsNullOrEmpty(server) &&
                            !string.Equals(server, @"\\" + Environment.MachineName, StringComparison.OrdinalIgnoreCase)) ||
                        !string.Equals(Marshal.PtrToStringUni(info.Name), queue, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(Marshal.PtrToStringUni(info.Port), expectedPort, StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(Marshal.PtrToStringUni(info.Driver), expectedDriver, StringComparison.OrdinalIgnoreCase) ||
                        info.Jobs != 0)
                        throw new InvalidOperationException("Coada, portul sau lucrarile s-au schimbat. Actualizeaza inventarul.");

                    driverName = Marshal.StringToHGlobalUni(driver);
                    info.Driver = driverName;
                    // Keep queue permissions and avoid applying the previous driver's DEVMODE.
                    info.SecurityDescriptor = IntPtr.Zero;
                    info.DeviceMode = IntPtr.Zero;
                    Marshal.StructureToPtr(info, buffer, false);
                    if (!SetPrinter(printer, 2, buffer, 0))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                finally
                {
                    if (driverName != IntPtr.Zero) Marshal.FreeHGlobal(driverName);
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PrinterDefaults
        {
            internal IntPtr DataType, DeviceMode;
            internal uint Access;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PrinterInfo
        {
            internal IntPtr Server, Name, Share, Port, Driver, Comment, Location, DeviceMode;
            internal IntPtr Separator, PrintProcessor, DataType, Parameters, SecurityDescriptor;
            internal uint Attributes, Priority, DefaultPriority, StartTime, UntilTime, Status, Jobs, AveragePagesPerMinute;
        }

        private sealed class PrinterHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private PrinterHandle() : base(true) { }
            protected override bool ReleaseHandle() { return ClosePrinter(handle); }
        }

        [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool OpenPrinter(string name, out PrinterHandle printer, ref PrinterDefaults defaults);

        [DllImport("winspool.drv", EntryPoint = "GetPrinterW", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetPrinter(PrinterHandle printer, uint level, IntPtr buffer, uint size, out uint required);

        [DllImport("winspool.drv", EntryPoint = "SetPrinterW", ExactSpelling = true, SetLastError = true)]
        private static extern bool SetPrinter(PrinterHandle printer, uint level, IntPtr buffer, uint command);

        [DllImport("winspool.drv", ExactSpelling = true, SetLastError = true)]
        private static extern bool ClosePrinter(IntPtr printer);
    }
}
'@ -ErrorAction Stop
    }
    [PrintControl.LocalSpooler]::ChangeDriver($request.Name, $request.Port, $request.Driver, $driver)
}

function PrepareDiscoveredDriver($request, $root) {
    $printer = Queue $request.Name
    if ($printer.PortName -ne $request.Port -or $printer.DriverName -ne $request.Driver) {
        throw 'Coada s-a schimbat. Actualizează inventarul înainte de a continua.'
    }
    $hardwareIds = @(LocalPrinterHardwareIds $printer.Name | Where-Object { $_ })
    $identified = @($hardwareIds | ForEach-Object { FindManufacturerDriver $_ } |
        Group-Object -Property { $_.Name } | ForEach-Object { $_.Group[0] })
    $model = $printer.Name -replace '\s+\((?:Copy|Copiere)\s+\d+\)$', ''
    $package = $null
    if ($request.OriginalModel) {
        $package = FindManufacturerDriver $request.OriginalModel
        $model = $request.OriginalModel
        if ($identified.Count -gt 0 -and (-not $package -or $package.Name -notin @($identified | ForEach-Object { $_.Name }))) {
            throw 'Modelul ales diferă de modelul identificat de Windows pentru această coadă.'
        }
    } elseif ($identified.Count -eq 1) { $package = $identified[0] }
    elseif ($identified.Count -eq 0) {
        $package = FindManufacturerDriver $model
        if (-not $package) { $package = FindManufacturerDriver $printer.DriverName }
    }
    $notes = [Collections.Generic.List[string]]::new()
    $looksLikeModel = ($model -match '\d' -and $model -notmatch '^(Microsoft|Generic|IPP|WSD|Fax)\b')
    $searchWindows = -not $package -and ($hardwareIds.Count -gt 0 -or $looksLikeModel -or $request.OriginalModel)
    if ($package -and $printer.DriverName -eq $package.Name) {
        return @{ Lines = @("Imprimanta folosește deja driverul original $($package.Name).") }
    }
    if ($package -or $searchWindows) {
        if (-not $admin -and ($searchWindows -or -not (FindDriver $package.Name))) {
            throw 'Pentru instalarea driverului, pornește PrintControl cu drepturi de administrator.'
        }
        $protected = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\Printers\WPP' -ErrorAction SilentlyContinue
        if ($protected.WindowsProtectedPrintMode -eq 1) { throw 'Modul de imprimare protejată Windows folosește driverul de clasă al sistemului.' }
    }
    if ($searchWindows) {
        try {
            $exactModel = if ($looksLikeModel) { $model }
            $name = ResolveDiscoveredUpdate $exactModel $hardwareIds $root
            if ($name) {
                $package = @{ Name = $name }
                $notes.Add("Driver disponibil în Windows pentru acest model: $name.")
            }
        } catch { $notes.Add("Windows Update: $($_.Exception.GetBaseException().Message)") }
        if (-not $package) {
            $notes.Add("Windows nu a găsit automat un driver exact pentru «$model».")
            if ($request.OriginalModel) {
                $notes.Add('Poți instala pachetul oficial al producătorului din INF sau ZIP.')
                return @{ Lines = $notes.ToArray(); Partial = $true; SupportPage = (FindManufacturerSupportPage $model) }
            }
        }
    }
    if (-not $package) {
        $choices = @(try {
            Get-PrinterDriver -ErrorAction Stop | ForEach-Object {
                $candidate = FindManufacturerDriver $_.Name
                if ($candidate -and $candidate.Name -eq $_.Name) { $_.Name }
            } | Sort-Object -Unique
        } catch {})
        $notes.Add('Alege modelul imprimantei pentru a căuta driverul original.')
        return @{ Lines = $notes.ToArray(); NeedsModel = $true; ModelChoices = $choices }
    }
    if ($printer.DriverName -eq $package.Name) { return @{ Lines = @("Imprimanta folosește deja driverul $($package.Name).") } }
    if ($package.SetupFolder) {
        return @{ Lines = @('Pentru Canon LBP6030, instalatorul Canon configurează conexiunea imprimantei.'); UseCanonSetup = $true; PreparedDriver = $package.Name }
    }

    $wsd = WsdPortSettings $printer.PortName
    if ($null -ne $wsd.'Print Service Type' -and $wsd.'Print Service Type' -ne 0) {
        throw 'Această coadă este asociată unui serviciu separat, cum ar fi fax. Selectează coada de imprimare.'
    }
    $ipp = [bool]$wsd.'IPP PortId'
    if (-not (FindDriver $package.Name)) {
        try { Add-PrinterDriver -Name $package.Name -ErrorAction Stop }
        catch {
            if (-not $package.Url) { throw }
            InstallManufacturerDriver $package $root
            $notes.Add("Pachet descărcat automat: $($package.PackageLabel).")
        }
    }
    $portTypes = @()
    if ($package.Wsd) { $portTypes += 'WSD' }
    if ($package.Tcp) { $portTypes += 'TCP/IP' }
    $candidate = $null
    $suggestedPort = $null
    if ($ipp -and $package.EpsonNet -and $identified.Count -eq 1 -and $identified[0].Name -eq $package.Name) {
        $candidate = MatchingEpsonNetPort $wsd
        if ($candidate -and (PrinterPortResponds $candidate)) {
            $suggestedPort = $candidate.Name
            $portTypes += 'EpsonNet'
        }
    }
    if ($ipp -and -not $suggestedPort) {
        if ($candidate) {
            $protocol = if ($candidate.Number -eq 515) { 'LPR' } else { 'RAW' }
            $notes.Insert(0, "EpsonNet nu răspunde la $($candidate.Address) pe TCP $($candidate.Number). Verifică $protocol în Web Config → Securitate rețea → Protocol.")
        } else {
            $notes.Insert(0, 'Coada curentă folosește IPP. PrintControl nu a putut verifica un port compatibil pentru această imprimantă.')
        }
    }
    $notes.Add("Driverul original $($package.Name) este disponibil în Windows pentru o coadă separată.")
    @{ Lines = $notes.ToArray(); PreparedDriver = $package.Name; CompatiblePortTypes = $portTypes
       SuggestedPort = $suggestedPort; BlockedPort = $(if ($ipp) { $printer.PortName }) }
}

function RestoreIppDriver($request) {
    $current = UnchangedIdleQueue $request
    if (-not $current) { throw 'Coada s-a schimbat sau are lucrări în așteptare. Golește coada și actualizează inventarul.' }
    $settings = WsdPortSettings $current.PortName
    if (-not $settings.'IPP PortId') { throw 'Coada selectată nu folosește un port IPP identificabil.' }
    $name = 'Microsoft IPP Class Driver'
    if ($current.DriverName -eq $name) { return @{ Lines = @('Coada folosește deja Microsoft IPP Class Driver.') } }
    if (-not (FindDriver $name)) { Add-PrinterDriver -Name $name -ErrorAction Stop }
    try { Set-Printer -InputObject $current -DriverName $name -ErrorAction Stop } catch {}
    $updated = Queue $request.Name
    if ($updated.DriverName -eq $request.Driver -and $updated.PortName -eq $request.Port) {
        SetPrinterDriverThroughSpooler $request $name
        $updated = Queue $request.Name
    }
    if ($updated.DriverName -ne $name -or $updated.PortName -ne $request.Port) {
        throw 'Windows nu a confirmat restaurarea driverului IPP.'
    }
    @{ Lines = @('Microsoft IPP Class Driver a fost restaurat pe coada existentă. Tipărește o pagină de test.') }
}

function InstallQueue($request, $root, $archiveFile) {
    if (@(Get-Printer -ErrorAction Stop | Where-Object Name -eq $request.Name).Count) { throw 'Numele cozii există deja.' }
    $portName = $request.Port
    $createdPort = $false
    $notes = [Collections.Generic.List[string]]::new()
    if ($request.Address) {
        $portName = "IP_$($request.Address):$($request.TcpPort)"
        $existing = Port $portName
        if ($existing -and ($existing.PrinterHostAddress -ne $request.Address -or $existing.PortNumber -ne $request.TcpPort)) {
            throw 'Numele portului TCP/IP este folosit cu alte setări.'
        }
    } elseif (-not ($existing = Port $portName)) {
        throw 'Portul ales nu există pe calculatorul destinație.'
    }
    if ($request.Driver -ne 'Microsoft IPP Class Driver' -and ((WsdPortSettings $portName).'IPP PortId' -or
        $existing.PortMonitor -like '*IPP*')) {
        throw 'Portul ales folosește IPP. Alege un port compatibil separat pentru driverul producătorului.'
    }
    if ($request.Address -and -not (PrinterPortResponds @{ Address = [string]$request.Address; Number = [int]$request.TcpPort })) {
        throw "Imprimanta nu răspunde la $($request.Address):$($request.TcpPort). Verifică adresa și serviciul de imprimare."
    }
    if (-not $request.Address -and $existing.PortMonitor -eq 'Standard TCP/IP Port' -and
        $existing.PrinterHostAddress -and $existing.PortNumber -gt 0 -and
        -not (PrinterPortResponds @{ Address = [string]$existing.PrinterHostAddress; Number = [int]$existing.PortNumber })) {
        throw "Imprimanta nu răspunde pe portul configurat $portName. Verifică adresa și serviciul de imprimare."
    }
    $driverExists = [bool](FindDriver $request.Driver)
    $originalModel = $request.Driver
    $catalog = FindManufacturerDriver $originalModel
    if ($catalog.SetupFolder) {
        throw 'Pentru Canon LBP6030, folosește instalatorul oficial Canon într-o sesiune Windows interactivă. [PC-DRIVER-SUPPORT] https://asia.canon/en/support/0101058901'
    }
    $manufacturer = $null
    if (-not $driverExists -and $request.AutoDriver -and -not $request.Package -and -not $archiveFile) {
        $manufacturer = FindManufacturerDriver $request.Driver
        if ($manufacturer) {
            $request.Driver = $manufacturer.Name
            $driverExists = [bool](FindDriver $request.Driver)
        }
    }
    if (-not $driverExists) {
        if ($request.Package -or $archiveFile) { RegisterPackageDriver $request $root $archiveFile }
        elseif ($request.AutoDriver) {
            try { Add-PrinterDriver -Name $request.Driver -ErrorAction Stop }
            catch {
                $updatedDriver = InstallUpdateDriver $request.Driver $root $originalModel ([bool]$manufacturer)
                if ($updatedDriver) {
                    $request.Driver = $updatedDriver
                } elseif ($manufacturer) {
                    InstallManufacturerDriver $manufacturer $root
                    $notes.Add("Pachet descărcat automat: $($manufacturer.PackageLabel)")
                } else {
                    $support = FindManufacturerSupportPage $originalModel
                    if ($support) { throw "Nu am găsit un pachet pentru instalare automată la «$originalModel». [PC-DRIVER-SUPPORT] $support" }
                    throw "Nu am găsit automat un driver aplicabil pentru «$originalModel». Alege un INF sau ZIP oficial al producătorului."
                }
            }
        } else { throw 'Driverul nu este instalat pe destinație.' }
        $notes.Add("Driver înregistrat: $($request.Driver)")
    }
    try {
        if ($request.Address -and -not (Port $portName)) {
            Add-PrinterPort -Name $portName -PrinterHostAddress $request.Address -PortNumber $request.TcpPort -ErrorAction Stop
            $createdPort = $true
        }
        Add-Printer -Name $request.Name -DriverName $request.Driver -PortName $portName -ErrorAction Stop
    } catch {
        $reason = $_.Exception.Message
        if ($createdPort) {
            try {
                $port = Port $portName
                if ($port -and (UnusedPort $port @(Get-Printer -ErrorAction Stop))) { Remove-PrinterPort -InputObject $port -Confirm:$false -ErrorAction Stop }
            } catch { $reason += " Port rămas: $portName ($($_.Exception.Message))." }
        }
        if (-not $driverExists) { $reason += ' Driverul înregistrat rămâne disponibil.' }
        throw $reason
    }
    $notes.Add("Coadă creată: $($request.Name) · $portName")
    @{ Lines = $notes.ToArray() }
}

function Diagnostic($name) {
    $service = Get-Service Spooler
    $lines = [Collections.Generic.List[string]]::new()
    $lines.Add("Calculator: $env:COMPUTERNAME | Spooler: $($service.Status) | Tip de pornire: $($service.StartType) | Administrator: $admin")
    if ($name) {
        try {
            $item = Queue $name
            $queueData = @{ Status = $item.PrinterStatus; Driver = $item.DriverName; Port = $item.PortName }
        } catch {
            $queueData = ReadPrintQueues | Where-Object { $_.Name -eq $name } | Select-Object -First 1
            if (-not $queueData) { throw 'Coada nu a fost găsită pe destinație.' }
        }
        $lines.Add("Coadă: $name | stare Windows: $($queueData.Status)")
        $lines.Add("Driver: $($queueData.Driver) | Port: $($queueData.Port)")
        foreach ($portName in ($queueData.Port -split ',')) {
            try { $port = Port $portName.Trim() }
            catch { $lines.Add("Date port: $($_.Exception.Message)"); continue }
            if ($port.PrinterHostAddress -and $port.PortNumber -gt 0) {
                $client = [Net.Sockets.TcpClient]::new()
                try {
                    $connected = $client.ConnectAsync([string]$port.PrinterHostAddress, [int]$port.PortNumber).Wait(2500) -and $client.Connected
                    $lines.Add("TCP $($port.PrinterHostAddress):$($port.PortNumber) | conexiune: $connected")
                } catch { $lines.Add("TCP $($port.PrinterHostAddress):$($port.PortNumber) | $($_.Exception.GetBaseException().Message)") }
                finally { $client.Dispose() }
            }
        }
        try { $lines.Add("Cheie registry a cozii: $(if (RegistryKey $name) { 'prezentă' } else { 'absentă / conexiune de utilizator' })") }
        catch { $lines.Add("Registry: $($_.Exception.Message)") }
    }
    foreach ($channel in @('Admin', 'Operational')) {
        $log = "Microsoft-Windows-PrintService/$channel"
        try {
            if (-not (Get-WinEvent -ListLog $log).IsEnabled) { $lines.Add("Jurnal $channel dezactivat."); continue }
            foreach ($event in @(Get-WinEvent -FilterHashtable @{ LogName = $log; StartTime = (Get-Date).AddDays(-7) } -MaxEvents 15)) {
                $lines.Add("$($event.TimeCreated) | $channel #$($event.Id) | $($event.Message)")
            }
        } catch {
            if ($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound*') { $lines.Add("Jurnal $channel fără evenimente în ultimele 7 zile.") }
            else { $lines.Add("Jurnal ${channel}: $($_.Exception.Message)") }
        }
    }
    @{ Lines = $lines.ToArray() }
}

# DRIVER_TRANSFER_HELPERS

try {
    if ($expectedMachine -and $expectedMachine -ne $env:COMPUTERNAME) {
        throw 'Agentul Mesh a răspuns de pe alt calculator. Reconectează stația și încearcă din nou.'
    }
    if ($requestFile) { $payload = [IO.File]::ReadAllText($requestFile) }
    $request = ConvertFrom-Json -InputObject $payload
    if ($request.Op -notin @('inventory','diagnostic','jobs','preview','install','cleanup','pause','resume','test','cancelJob','restartSpooler','removePort','driverStatus','prepareDiscoveredDriver','restoreIppDriver','installCanonSetup','installCanonUsb','discoverUsbPrinters','installDetectedUsb','prepareSharedPrinterDriver','transferSharedPrinterDriver')) {
        throw 'Operație indisponibilă.'
    }
    if ($request.Op -in @('install','cleanup','restartSpooler','removePort','pause','resume','cancelJob','restoreIppDriver','installCanonSetup','installCanonUsb','installDetectedUsb','prepareSharedPrinterDriver','transferSharedPrinterDriver') -and -not $admin) {
        throw 'Operația necesită drepturi de administrator pe calculatorul destinație.'
    }
    $result = switch ($request.Op) {
        'inventory' { Inventory }
        'prepareSharedPrinterDriver' { PrepareSharedPrinterDriver $request.Driver }
        'transferSharedPrinterDriver' { DriverTransfer $request.Transfer }
        'discoverUsbPrinters' {
            @{ Devices = @(ReadUsbPrinters | ForEach-Object {
                @{ InstanceId = [string]$_.InstanceId; Model = [string]$_.Model; Port = [string]$_.Port }
            }) }
        }
        'installDetectedUsb' {
            if ($PSSenderInfo) { throw 'Instalarea USB necesită acces local.' }
            $base = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Temp\PrintControl'
            $staging = [IO.Directory]::CreateDirectory((Join-Path $base ([Guid]::NewGuid().ToString('N')))).FullName
            InstallDetectedUsb $request $staging
        }
        'restoreIppDriver' {
            if ($PSSenderInfo -or -not $request.Name -or -not $request.Port -or -not $request.Driver) { throw 'Selectează o coadă locală identificată complet.' }
            RestoreIppDriver $request
        }
        { $_ -in @('installCanonSetup', 'installCanonUsb') } {
            if ($PSSenderInfo -or -not [Environment]::UserInteractive) { throw 'Instalatorul Canon necesită o sesiune Windows interactivă.' }
            $package = $null
            if ($request.Driver -or $request.Op -eq 'installCanonSetup' -or $localZip) {
                $package = FindManufacturerDriver $request.Driver
                if (-not $package.SetupFolder) { throw 'Modelul selectat nu are un pachet Canon verificat.' }
            }
            $base = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Temp\PrintControl'
            $staging = Join-Path $base ([Guid]::NewGuid().ToString('N'))
            $null = [IO.Directory]::CreateDirectory($staging)
            if ($request.Op -eq 'installCanonUsb') { InstallCanonUsb $package $staging $localZip $request.Port $request.Inf }
            else { InstallCanonWithSetup $package $staging $localZip }
        }
        'driverStatus' { @{ Installed = [bool](FindDriver $request.Driver) } }
        'prepareDiscoveredDriver' {
            if ($PSSenderInfo -or -not $request.Name -or -not $request.Port -or -not $request.Driver) { throw 'Operația necesită o coadă locală identificată complet.' }
            $base = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Temp\PrintControl'
            $staging = Join-Path $base ([Guid]::NewGuid().ToString('N'))
            $null = [IO.Directory]::CreateDirectory($staging)
            PrepareDiscoveredDriver $request $staging
        }
        'diagnostic' { Diagnostic $request.Name }
        'jobs' {
            try {
                $printer = Queue $request.Name
                $jobs = @(Get-PrintJob -PrinterObject $printer -ErrorAction Stop | ForEach-Object {
                    @{ Id = $_.Id; Document = $_.DocumentName; User = $_.UserName; Status = $_.JobStatus.ToString(); Pages = $_.TotalPages }
                })
            } catch {
                Add-Type -AssemblyName System.Printing
                $server = [System.Printing.LocalPrintServer]::new()
                $item = $null
                try {
                    $item = $server.GetPrintQueue($request.Name)
                    $jobs = @($item.GetPrintJobInfoCollection() | ForEach-Object {
                        @{ Id = $_.JobIdentifier; Document = $_.Name; User = $_.Submitter; Status = $_.JobStatus.ToString(); Pages = $_.NumberOfPages }
                    })
                } finally {
                    if ($item) { $item.Dispose() }
                    $server.Dispose()
                }
            }
            @{ JobsList = $jobs }
        }
        'preview' {
            $plan = Plan $request
            @{ Plan = $plan; Token = (PlanToken $plan) }
        }
        'cleanup' { Cleanup $request }
        'restartSpooler' {
            $service = Get-Service Spooler
            if ($service.StartType -eq 'Disabled') { throw (PrintServiceInventoryWarning $service) }
            if ($service.Status -eq 'Stopped') { Start-Service -InputObject $service }
            elseif ($service.Status -in @('Running', 'Paused')) { Restart-Service -InputObject $service }
            else { throw (PrintServiceInventoryWarning $service) }
            if ((Get-Service Spooler).Status -ne 'Running') { throw 'Print Spooler nu a rămas pornit. Verifică jurnalul din Diagnostic.' }
            @{ Lines = @('Serviciul Print Spooler este pornit.') }
        }
        'removePort' {
            $item = Port $request.Name
            if (-not $item -or -not (UnusedPort $item @(Get-Printer -ErrorAction Stop))) { throw 'Port inexistent, utilizat sau rezervat.' }
            Remove-PrinterPort -InputObject $item -Confirm:$false -ErrorAction Stop
            @{ Lines = @("Port eliminat: $($request.Name)") }
        }
        'cancelJob' {
            $printer = Queue $request.Name
            $job = Get-PrintJob -PrinterObject $printer -ID $request.JobId
            if ($job.DocumentName -cne $request.Document -or $job.UserName -cne $request.JobUser) { throw 'Lucrarea s-a schimbat.' }
            Remove-PrintJob -InputObject $job -Confirm:$false -ErrorAction Stop
            @{ Lines = @("Lucrare anulată: $($request.JobId)") }
        }
        'pause' { QueueAction $request.Name 'Pause'; @{ Lines = @("Coadă pusă pe pauză: $($request.Name)") } }
        'resume' { QueueAction $request.Name 'Resume'; @{ Lines = @("Coadă reluată: $($request.Name)") } }
        'test' { QueueAction $request.Name 'PrintTestPage'; @{ Lines = @("Pagina de test a fost trimisă la $($request.Name).") } }
        'install' {
            if (-not $request.Name -or $request.Name -match '[\\/]' -or -not $request.Driver) { throw 'Indică un nume de coadă și un driver valide.' }
            if ($request.Address -and ($request.Address -notmatch '^[a-zA-Z0-9][a-zA-Z0-9.:-]{0,252}$' -or
                $request.TcpPort -lt 1 -or $request.TcpPort -gt 65535)) { throw 'Adresa sau numărul de port este invalid.' }
            $base = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Temp\PrintControl'
            $staging = Join-Path $base ([Guid]::NewGuid().ToString('N'))
            $null = [IO.Directory]::CreateDirectory($staging)
            InstallQueue $request $staging $localZip
        }
    }
    @{ ok = $true; data = $result } | ConvertTo-Json -Depth 16 -Compress
} catch {
    @{ ok = $false; error = $_.Exception.Message } | ConvertTo-Json -Compress
} finally {
    if ($staging) { Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue }
}
