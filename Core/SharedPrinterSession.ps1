function Invoke-WithPrinterSessionLibrary([scriptblock]$operation) {
    $directory = if ($env:ProgramW6432) { $env:ProgramW6432 } else { [Environment]::GetFolderPath('ProgramFiles') }
    $scratch = New-Item -Path (Join-Path $directory ('PrintControl-PrinterSession-' + [Guid]::NewGuid().ToString('N'))) -ItemType Directory
    $library = Join-Path $scratch.FullName 'PrintControl.PrinterSession.dll'
    try {
        # Compile under the agent and load the library read-only in the interactive Windows session.
        Add-Type -OutputAssembly $library -ReferencedAssemblies System.dll, System.Drawing.dll -TypeDefinition @'
# PRINTCONTROL_PRINTER_NATIVE
'@
        & $operation $library
    } finally {
        if (Test-Path -LiteralPath $library) { Remove-Item -LiteralPath $library -Force }
        [IO.Directory]::Delete($scratch.FullName)
    }
}

function New-PrinterSessionCommand($arguments, [string]$operation) {
    $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($arguments | ConvertTo-Json -Compress)))
    @'
$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ($identity.IsSystem -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) { exit 65001 }
$printer = ConvertFrom-Json ([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__PRINTCONTROL_SESSION__')))
try {
    Add-Type -Path $printer.Library
    __PRINTCONTROL_OPERATION__
} catch {
    $failure = $_.Exception.GetBaseException()
    if ($failure -is [ComponentModel.Win32Exception] -and $failure.NativeErrorCode) { exit $failure.NativeErrorCode }
    exit 65003
}
'@.Replace('__PRINTCONTROL_SESSION__', $encoded).Replace('__PRINTCONTROL_OPERATION__', $operation)
}

function EnableExactSharedPrinterForUsers([string]$connectionName, [string]$queueName, $package) {
    $accounts = Get-PrintControlActiveUsers -IncludeDomain
    if (-not $accounts.Count) {
        return @{ LookupAvailable = $null -ne $accounts; ActiveCount = 0; ActivatedCount = 0 }
    }
    if (-not (Test-PrintControlDriverPackage $package)) {
        throw 'Driverul de pe destinatar diferă de pachetul confirmat pe gazdă. Reîncearcă pregătirea driverului.'
    }
    Invoke-WithPrinterSessionLibrary {
        param($library)
        $arguments = @{ Connection = $connectionName; Queue = $queueName; Driver = $package.Driver; Library = $library }
        $verify = New-PrinterSessionCommand $arguments 'exit ([PrintControl.PrinterSession]::Verify($printer.Connection, $printer.Queue))'
        $initial = InvokePrinterSessionCommand $accounts $verify ([TimeSpan]::FromSeconds(12)) 'Windows nu a confirmat lista de imprimante din sesiunea utilizatorului.'
        if ($initial.SuccessCount -eq $accounts.Count) {
            $initial.ActivatedCount = $initial.SuccessCount
            return $initial
        }
        $pending = @($accounts | Where-Object { $_ -notin $initial.SuccessfulAccounts })
        $install = New-PrinterSessionCommand $arguments 'exit ([PrintControl.PrinterSession]::Connect($printer.Connection, $printer.Driver))'
        $outcome = InvokePrinterSessionCommand $pending $install ([TimeSpan]::FromSeconds(40)) 'Windows nu a terminat conectarea în 40 de secunde.'
        $confirmed = InvokePrinterSessionCommand $pending $verify ([TimeSpan]::FromSeconds(12)) 'Windows nu a confirmat lista de imprimante din sesiunea utilizatorului după conectare.'
        $outcome.ActiveCount = $accounts.Count
        $outcome.ActivatedCount = $initial.SuccessCount + $confirmed.SuccessCount
        if ($confirmed.SuccessCount -eq $pending.Count) { $outcome.Failure = $null; return $outcome }
        if ($null -ne $outcome.ExitCode) {
            $outcome.ErrorCode = PrinterActivationCode $outcome.ExitCode
            if (-not $outcome.Failure) {
                $outcome.Failure = switch ($outcome.ErrorCode) {
                    65001 { 'Windows nu a pornit comanda în sesiunea interactivă a utilizatorului.' }
                    65003 { 'Windows nu a putut încărca proba de activare în sesiunea utilizatorului.' }
                    3019 { 'Windows a respins conectarea cu pachetul exact instalat (3019).' }
                    default { PrinterActivationError $outcome.ExitCode }
                }
            }
        }
        if (-not $outcome.Failure) {
            if ($outcome.SuccessCount -gt $confirmed.SuccessCount) {
                $outcome.Failure = 'Windows a acceptat conectarea. Coada nu este încă vizibilă în lista utilizatorului.'
            } elseif ($confirmed.Failure) {
                $outcome.Failure = $confirmed.Failure
            } else {
                $outcome.Failure = 'Windows nu a confirmat coada în lista utilizatorului.'
            }
        }
        $outcome
    }
}

function New-PrinterSessionReport([string]$folder, [string]$account) {
    $report = Join-Path $folder ([Guid]::NewGuid().ToString('N') + '.json')
    [IO.File]::WriteAllText($report, '')
    try {
        $acl = Get-Acl -LiteralPath $report
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($account, 'Write', 'Allow'))
        Set-Acl -LiteralPath $report -AclObject $acl
        $report
    } catch {
        Remove-Item -LiteralPath $report -Force -ErrorAction SilentlyContinue
        throw
    }
}

function Get-SharedPrinterSessionConnections($request) {
    AssertPrinterAdmin
    if ($request.Address) {
        AssertPrinterConnection $request.Address
        if (-not (HasMachinePrinterConnection $request.Address)) { return @{ Connections = @(); Complete = $true } }
    }
    $accounts = Get-PrintControlActiveUsers -IncludeDomain
    if (-not $accounts.Count) { return @{ Connections = @(); Complete = $null -ne $accounts } }
    Invoke-WithPrinterSessionLibrary {
        param($library)
        if ($request.Address) {
            $arguments = @{ Connection = $request.Address; Queue = [string]$request.Name; Library = $library }
            $command = New-PrinterSessionCommand $arguments 'exit ([PrintControl.PrinterSession]::Verify($printer.Connection, $printer.Queue))'
            $outcome = InvokePrinterSessionCommand $accounts $command ([TimeSpan]::FromSeconds(12)) 'Windows nu a confirmat conexiunea partajată.'
            $complete = $outcome.SuccessCount -eq $accounts.Count -or
                ($accounts.Count -eq 1 -and $outcome.ExitCode -eq 65002 -and -not $outcome.Failure)
            return @{ Connections = @(if ($outcome.SuccessCount) { [string]$request.Address }); Complete = $complete }
        }
        $commands = @{}
        $reports = @{}
        try {
            foreach ($account in $accounts) {
                $path = New-PrinterSessionReport (Split-Path -Parent $library) $account
                $reports[$account] = $path
                $commands[$account] = New-PrinterSessionCommand @{ Library = $library; Report = $path } @'
$connections = @([PrintControl.PrinterSession]::ReadConnections())
[IO.File]::WriteAllText($printer.Report, (ConvertTo-Json -InputObject $connections -Compress))
exit 0
'@
            }
            $outcome = InvokePrinterSessionCommand $accounts $commands ([TimeSpan]::FromSeconds(12)) 'Windows nu a confirmat lista de imprimante partajate.'
            $complete = $outcome.SuccessCount -eq $accounts.Count
            $connections = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($account in $outcome.SuccessfulAccounts) {
                try {
                    $report = Get-Item -LiteralPath $reports[$account] -ErrorAction Stop
                    if ($report.Length -lt 2 -or $report.Length -gt 262144) { $complete = $false; continue }
                    $reported = ConvertFrom-Json ([IO.File]::ReadAllText($report.FullName))
                    foreach ($connection in $reported) {
                        if ($connection -is [string] -and $connection.Length -le 512) {
                            $null = $connections.Add($connection)
                        }
                    }
                } catch { $complete = $false }
            }
            @{ Connections = @($connections); Complete = $complete }
        } finally {
            foreach ($path in $reports.Values) { Remove-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue }
        }
    }
}

function Remove-RegisteredSharedPrinter($request) {
    $connection = [string]$request.Address
    AssertPrinterConnection $connection
    AssertPrinterAdmin
    if ($request.Name -and ($request.Name.Length -gt 512 -or $request.Name -match '[\\\x00-\x1f\x7f-\x9f]')) {
        throw 'Numele cozii partajate este invalid.'
    }
    SetMachinePrinterConnection $connection $false
    $accounts = Get-PrintControlActiveUsers -IncludeDomain -IncludeDisconnected
    if ($null -eq $accounts) {
        return @{ RegistrationRemoved = $true; Complete = $false
            Message = 'Înregistrarea pe PC a fost eliminată. Windows nu a putut verifica sesiunile utilizatorilor.' }
    }
    if (-not $accounts.Count) {
        return @{ RegistrationRemoved = $true; Complete = $true
            Message = "Conexiunea $connection a fost eliminată de pe $env:COMPUTERNAME. Windows aplică eliminarea în profilurile deconectate la următoarea autentificare." }
    }
    try {
        $outcome = Invoke-WithPrinterSessionLibrary {
            param($library)
            $arguments = @{ Connection = $connection; Queue = [string]$request.Name; Library = $library }
            $command = New-PrinterSessionCommand $arguments 'exit ([PrintControl.PrinterSession]::Disconnect($printer.Connection, $printer.Queue))'
            InvokePrinterSessionCommand $accounts $command ([TimeSpan]::FromSeconds(30)) 'Windows nu a terminat eliminarea din toate sesiunile în timpul alocat.'
        }
    } catch {
        return @{ RegistrationRemoved = $true; Complete = $false
            Message = "Înregistrarea pe PC a fost eliminată. Verificarea sesiunilor a eșuat. $($_.Exception.Message)" }
    }
    $complete = $outcome.SuccessCount -eq $accounts.Count
    $message = if ($complete) {
        "Conexiunea $connection a fost eliminată de pe $env:COMPUTERNAME și din sesiunile conectate. Windows aplică eliminarea în profilurile deconectate la următoarea autentificare."
    } else {
        $detail = if ($outcome.Failure) { $outcome.Failure } elseif ($null -ne $outcome.ExitCode) {
            "Cod Windows $(PrinterActivationCode $outcome.ExitCode)."
        }
        "Înregistrarea pe PC a fost eliminată. Absența cozii a fost confirmată în $($outcome.SuccessCount) din $($accounts.Count) sesiuni. $detail".TrimEnd()
    }
    @{ RegistrationRemoved = $true; Complete = $complete; Message = $message }
}

function Invoke-SharedPrinterSessionAction($request) {
    $connection = [string]$request.Address
    AssertPrinterConnection $connection
    AssertPrinterAdmin
    if (-not (HasMachinePrinterConnection $connection)) { throw 'Conexiunea partajată nu mai este înregistrată pe acest calculator.' }
    if ($request.Name -and ($request.Name.Length -gt 512 -or $request.Name -match '[\\\x00-\x1f\x7f-\x9f]')) {
        throw 'Numele cozii partajate este invalid.'
    }
    $accounts = Get-PrintControlActiveUsers -IncludeDomain
    if (-not $accounts.Count) { throw 'Windows nu a raportat o sesiune activă pentru imprimanta partajată.' }

    Invoke-WithPrinterSessionLibrary {
        param($library)
        $arguments = @{ Connection = $connection; Queue = [string]$request.Name; Library = $library }
        $account = $accounts[0]
        if ($accounts.Count -gt 1) {
            $verify = New-PrinterSessionCommand $arguments 'exit ([PrintControl.PrinterSession]::Verify($printer.Connection, $printer.Queue))'
            $visible = InvokePrinterSessionCommand $accounts $verify ([TimeSpan]::FromSeconds(12)) 'Windows nu a confirmat coada în sesiunile utilizatorilor.'
            if (-not $visible.SuccessCount) { throw 'Imprimanta partajată nu apare în nicio sesiune activă.' }
            $account = @($accounts | Where-Object { $_ -in $visible.SuccessfulAccounts })[0]
        }
        $report = $null
        try {
            if ($request.Op -eq 'sharedPrinterJobs') {
                $report = New-PrinterSessionReport (Split-Path -Parent $library) $account
                $arguments.Report = $report
            }
            $operation = switch ($request.Op) {
                'sharedPrinterTest' { '[PrintControl.PrinterSession]::PrintTestPage($name, $env:COMPUTERNAME)' }
                'sharedPrinterPause' { '[PrintControl.PrinterSession]::SetPaused($name, $true)' }
                'sharedPrinterResume' { '[PrintControl.PrinterSession]::SetPaused($name, $false)' }
                'sharedPrinterJobs' {
                    @'
        $jobs = @([PrintControl.PrinterSession]::ReadJobs($name))
        [IO.File]::WriteAllText($printer.Report, (@{ JobsList = $jobs } | ConvertTo-Json -Compress -Depth 4))
'@
                }
                'sharedPrinterCancelJob' {
                    $arguments.Id = $request.JobId
                    $arguments.Document = $request.Document
                    $arguments.User = $request.JobUser
                    'exit ([PrintControl.PrinterSession]::CancelJob($name, [uint32]$printer.Id, $printer.Document, $printer.User))'
                }
                default { throw 'Operația pentru coada partajată nu este disponibilă.' }
            }
            $find = '$name = [PrintControl.PrinterSession]::Find($printer.Connection, $printer.Queue)'
            $command = New-PrinterSessionCommand $arguments ($find + "`n" + $operation + "`nexit 0")
            $outcome = InvokePrinterSessionCommand @($account) $command ([TimeSpan]::FromSeconds(30)) 'Windows nu a confirmat operația în timpul alocat. Verifică starea cozii înainte de a repeta comanda.'
            if (-not $outcome.SuccessCount) {
                if ($outcome.Failure) { throw $outcome.Failure }
                $code = PrinterActivationCode $outcome.ExitCode
                if ($code -eq 65002) { throw 'Imprimanta partajată nu mai apare în sesiunea activă.' }
                if ($code -eq 65003) { throw 'Windows nu a putut executa operația în sesiunea utilizatorului.' }
                if ($code -eq 65004) { throw 'Lucrarea a dispărut sau s-a schimbat. Redeschide lista lucrărilor.' }
                if ($code -eq 5) { throw 'Contul Windows nu are permisiunea necesară pe coada partajată (5).' }
                throw ("Windows a respins operația pe imprimanta partajată (cod $code).")
            }
            switch ($request.Op) {
                'sharedPrinterJobs' {
                    $file = Get-Item -LiteralPath $report
                    if ($file.Length -lt 1 -or $file.Length -gt 262144) { throw 'Lista de lucrări primită are o dimensiune invalidă.' }
                    ConvertFrom-Json ([IO.File]::ReadAllText($report))
                }
                'sharedPrinterTest' { @{ Lines = @("Pagina de test a fost trimisă la $connection din sesiunea utilizatorului de pe $env:COMPUTERNAME.") } }
                'sharedPrinterPause' { @{ Lines = @("Coada a fost pusă pe pauză: $connection") } }
                'sharedPrinterResume' { @{ Lines = @("Imprimarea a fost reluată: $connection") } }
                'sharedPrinterCancelJob' { @{ Lines = @("Lucrarea #$($request.JobId) a fost anulată.") } }
            }
        } finally {
            if ($report) { Remove-Item -LiteralPath $report -Force }
        }
    }
}
