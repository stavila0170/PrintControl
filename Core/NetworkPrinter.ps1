param([string]$payload, [string]$requestFile, [string]$localZip, [string]$expectedMachine)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'

function Test-RawPort([string]$address, [int]$number) {
    $ip = $null
    $client = if ([Net.IPAddress]::TryParse($address, [ref]$ip)) {
        [Net.Sockets.TcpClient]::new($ip.AddressFamily)
    } else { [Net.Sockets.TcpClient]::new() }
    try {
        $connection = if ($ip) { $client.ConnectAsync($ip, $number) } else { $client.ConnectAsync($address, $number) }
        $connection.Wait(1500) -and $client.Connected
    } catch { $false }
    finally { $client.Dispose() }
}

function Write-IppAttribute($stream, [byte]$tag, [string]$name, [string]$value) {
    $key = [Text.Encoding]::UTF8.GetBytes($name)
    $data = [Text.Encoding]::UTF8.GetBytes($value)
    $stream.WriteByte($tag)
    $stream.WriteByte([byte]($key.Length -shr 8))
    $stream.WriteByte([byte]($key.Length -band 255))
    $stream.Write($key, 0, $key.Length)
    $stream.WriteByte([byte]($data.Length -shr 8))
    $stream.WriteByte([byte]($data.Length -band 255))
    $stream.Write($data, 0, $data.Length)
}

function IppPrinterModel([byte[]]$bytes, [int]$length) {
    $offset = 8
    while ($offset -lt $length) {
        $tag = $bytes[$offset++]
        if ($tag -eq 3) { break }
        if ($tag -lt 16) { continue }
        if ($offset + 2 -gt $length) { break }
        $nameLength = ([int]$bytes[$offset] -shl 8) + $bytes[$offset + 1]
        $offset += 2
        if ($offset + $nameLength + 2 -gt $length) { break }
        $name = [Text.Encoding]::UTF8.GetString($bytes, $offset, $nameLength)
        $offset += $nameLength
        $valueLength = ([int]$bytes[$offset] -shl 8) + $bytes[$offset + 1]
        $offset += 2
        if ($offset + $valueLength -gt $length) { break }
        if ($name -eq 'printer-make-and-model' -and $tag -in @(0x41, 0x42) -and $valueLength -le 255) {
            return [Text.Encoding]::UTF8.GetString($bytes, $offset, $valueLength).Trim()
        }
        $offset += $valueLength
    }
}

function Read-IppPrinter([string]$address, [string]$path) {
    $ipp = [UriBuilder]::new('ipp', $address, 631, $path).Uri
    $url = [UriBuilder]::new('http', $address, 631, $path).Uri
    $packet = [IO.MemoryStream]::new()
    try {
        # IPP 1.1, Get-Printer-Attributes, request ID 1, operation attributes.
        $header = [byte[]]@(1, 1, 0, 11, 0, 0, 0, 1, 1)
        $packet.Write($header, 0, $header.Length)
        Write-IppAttribute $packet 0x47 'attributes-charset' 'utf-8'
        Write-IppAttribute $packet 0x48 'attributes-natural-language' 'en'
        Write-IppAttribute $packet 0x45 'printer-uri' $ipp.AbsoluteUri
        Write-IppAttribute $packet 0x44 'requested-attributes' 'printer-make-and-model'
        $packet.WriteByte(3)
        $data = $packet.ToArray()
    } finally { $packet.Dispose() }

    $http = [Net.WebRequest]::Create($url)
    $http.Method = 'POST'
    $http.ContentType = 'application/ipp'
    $http.ContentLength = $data.Length
    $http.AllowAutoRedirect = $false
    $http.Proxy = $null
    $http.Timeout = 2200
    $http.ReadWriteTimeout = 1800
    $response = $null
    try {
        $body = $http.GetRequestStream()
        try { $body.Write($data, 0, $data.Length) } finally { $body.Dispose() }
        $response = $http.GetResponse()
        if ($response.ContentType -notmatch '^application/ipp(?:\s*;|$)') { return }
        $bytes = [byte[]]::new(8192)
        $count = 0
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $inputStream = $response.GetResponseStream()
        try {
            while ($count -lt $bytes.Length -and $timer.ElapsedMilliseconds -lt 1800) {
                $read = $inputStream.Read($bytes, $count, $bytes.Length - $count)
                if (-not $read) { break }
                $count += $read
            }
        } finally { $inputStream.Dispose() }
        if ($count -ge 9 -and $bytes[0] -in @(1, 2) -and $bytes[2] -eq 0 -and
            $bytes[4] -eq 0 -and $bytes[5] -eq 0 -and $bytes[6] -eq 0 -and $bytes[7] -eq 1) {
            @{ Path = $path; Model = [string](IppPrinterModel $bytes $count) }
        }
    } catch {
        $failure = $_.Exception.GetBaseException()
        if ($failure -is [Net.WebException] -and $failure.Response) { $failure.Response.Dispose() }
    } finally {
        if ($response) { $response.Dispose() }
        $http.Abort()
    }
}

function Probe-NetworkPrinter([string]$address, [bool]$allowIpp) {
    $registered = @(Get-CimInstance -ClassName Win32_TCPIPPrinterPort -Filter 'Protocol = 1' -OperationTimeoutSec 4 -ErrorAction SilentlyContinue |
        Where-Object { $_.HostAddress -eq $address -and $_.PortNumber -ge 1 -and $_.PortNumber -le 65535 })
    $ports = @($registered | ForEach-Object { [int]$_.PortNumber } | Sort-Object -Unique | Select-Object -First 4)
    $reachable = @(foreach ($number in @($ports + @(9100) | Select-Object -Unique)) {
        if (Test-RawPort $address $number) { [int]$number }
    })
    $registeredReachable = @($reachable | Where-Object { $_ -in $ports })
    $rawNumber = if ($registeredReachable.Count -eq 1) { $registeredReachable[0] } elseif (9100 -in $reachable) { 9100 } else { $null }
    $matching = @($registered | Where-Object PortNumber -eq $rawNumber)
    $driver = $null
    if ($matching.Count -gt 0 -and $allowIpp) {
        $drivers = @(Get-Printer -ErrorAction SilentlyContinue | Where-Object { $_.PortName -in $matching.Name } |
            Select-Object -ExpandProperty DriverName -Unique | Where-Object { $_ -and $_ -notmatch '^(Microsoft |Generic |Remote Desktop |Universal Print Class)' })
        if ($drivers.Count -eq 1) { $driver = $drivers[0] }
    }
    $ipp = $null
    $command = if ($allowIpp -and -not $driver) { Get-Command Add-Printer -ErrorAction SilentlyContinue }
    if ($command -and $command.Parameters.ContainsKey('IppURL')) {
        foreach ($path in @('/ipp/print', '/ipp/printer')) {
            $ipp = Read-IppPrinter $address $path
            if ($ipp) { break }
        }
        if ($rawNumber -and $ipp.Model -and $ipp.Model -notmatch '^(Microsoft |Generic |Remote Desktop |Universal Print Class)') {
            $installed = @(Get-PrinterDriver -ErrorAction SilentlyContinue | Where-Object Name -eq $ipp.Model)
            if ($installed.Count -eq 1) { $driver = $installed[0].Name }
        }
    }
    @{ RawPort = $rawNumber; ExistingPort = $matching[0].Name; Driver = $driver; IppPath = $ipp.Path; Model = $ipp.Model
       MultipleRawPorts = ($registeredReachable.Count -gt 1 -and -not $rawNumber) }
}

try {
    if ($expectedMachine -and $expectedMachine -ne $env:COMPUTERNAME) { throw 'Comanda este destinată altui calculator.' }
    if ($localZip) { throw 'Cerere de instalare prin IP invalidă.' }
    if ($requestFile) { $payload = [IO.File]::ReadAllText($requestFile) }
    $request = ConvertFrom-Json $payload
    $address = [string]$request.Address
    $ip = $null
    if ($address.Length -gt 253 -or $address.Contains('%') -or
        (-not [Net.IPAddress]::TryParse($address, [ref]$ip) -and $address -notmatch '^[a-zA-Z0-9][a-zA-Z0-9.-]*$')) {
        throw 'Introdu adresa IP sau numele DNS al imprimantei.'
    }
    $result = switch ($request.Op) {
        'probeNetworkPrinter' { Probe-NetworkPrinter $address ([bool]$request.AutoDriver) }
        'installIppPrinter' {
            $name = [string]$request.Name
            if ($request.Port -notin @('/ipp/print', '/ipp/printer') -or -not $name.Trim() -or
                $name.Length -gt 512 -or $name -match '[\\/,\x00\r\n]') { throw 'Cerere de instalare prin IP invalidă.' }
            $admin = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
            if (-not $admin) { throw 'Această operație necesită drepturi de administrator pe calculatorul selectat.' }
            if (-not (Get-Command Add-Printer).Parameters.ContainsKey('IppURL')) { throw 'Această versiune de Windows nu acceptă adăugarea imprimantelor prin URL IPP.' }
            if (Get-Printer -ErrorAction Stop | Where-Object Name -eq $name) { throw 'Numele cozii există deja.' }
            if (-not (Read-IppPrinter $address $request.Port)) { throw 'Imprimanta nu mai răspunde prin IPP.' }
            $url = [UriBuilder]::new('http', $address, 631, [string]$request.Port).Uri.AbsoluteUri
            Add-Printer -Name $name -IppURL $url -ErrorAction Stop | Out-Null
            $printer = Get-Printer -ErrorAction Stop | Where-Object Name -eq $name | Select-Object -First 1
            if (-not $printer) { throw 'Windows nu a confirmat crearea cozii IPP.' }
            @{ Name = $printer.Name; Driver = $printer.DriverName; Port = $printer.PortName }
        }
        default { throw 'Cerere de instalare prin IP invalidă.' }
    }
    @{ ok = $true; data = $result } | ConvertTo-Json -Depth 6 -Compress
} catch {
    @{ ok = $false; error = $_.Exception.Message } | ConvertTo-Json -Compress
}
