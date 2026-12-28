param([string]$payload, [string]$requestFile, [string]$localZip, [string]$expectedMachine)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$WarningPreference = 'SilentlyContinue'

# PRINTCONTROL_SESSION_HELPERS
# PRINTCONTROL_SESSION_ACTIVATION
# PRINTCONTROL_CONNECTION_DIAGNOSTIC

function AssertPrinterAdmin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Această operație necesită drepturi de administrator pe calculatorul selectat.'
    }
}

function AssertShareName([string]$name) {
    if (-not $name -or $name.Length -gt 80 -or $name -ne $name.Trim() -or $name -in @('.', '..') -or
        $name -match '[\x00-\x1f\x7f-\x9f\\/:*?"<>|,;=+\[\]]') {
        throw 'Numele de partajare al imprimantei nu este valid.'
    }
}

function AssertPrinterHost([string]$address) {
    if ($address.Length -gt 253 -or
        $address -notmatch '\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*\z') {
        throw 'Introdu numele DNS sau adresa IPv4 a calculatorului gazdă.'
    }
}

function PrinterShareList([string]$address) {
    $parameters = @{}
    if ($address) {
        AssertPrinterHost $address
        $parameters.ComputerName = $address
    }
    try {
        $shares = @(Get-Printer @parameters -ErrorAction Stop | Where-Object { $_.Shared -and $_.ShareName -is [string] -and $_.ShareName } |
            Sort-Object ShareName | ForEach-Object { @{ Name = "$($_.Name)"; ShareName = "$($_.ShareName)"; DriverName = "$($_.DriverName)" } })
    } catch {
        try { $shares = @(ReadSpoolerShares $address) }
        catch {
            if ($address) { throw "Calculatorul selectat nu a putut citi lista de imprimante din $address. Verifică accesul la gazdă și permisiunile de imprimare. $($_.Exception.Message)" }
            throw
        }
    }
    @{ Printers = $shares }
}

function ReadSpoolerShares([string]$address) {
    Add-Type -AssemblyName System.Printing
    $server = if ($address) { [System.Printing.PrintServer]::new("\\$address") }
        else { [System.Printing.LocalPrintServer]::new() }
    $items = $null
    try {
        $types = [System.Printing.EnumeratedPrintQueueTypes[]]@('Local', 'Shared')
        $items = $server.GetPrintQueues($types)
        foreach ($item in ($items | Sort-Object ShareName)) {
            try {
                if ($item.IsShared -and $item.ShareName) {
                    $driver = $null
                    try { $driver = $item.QueueDriver.Name } catch {}
                    @{ Name = "$($item.Name)"; ShareName = "$($item.ShareName)"; DriverName = "$driver" }
                }
            } finally { $item.Dispose() }
        }
    } finally {
        if ($items) { $items.Dispose() }
        $server.Dispose()
    }
}

function ShareLocalQueue([string]$queueName, [string]$shareName) {
    if (-not $queueName -or $queueName.Length -gt 512 -or $queueName -match '[\x00-\x1f\x7f-\x9f]') {
        throw 'Numele imprimantei nu este valid.'
    }
    if (-not $shareName) {
        $existing = (PrinterShareList).Printers | Where-Object Name -eq $queueName
        if (-not $existing) { throw 'Imprimanta nu mai este partajată. Actualizează lista și redeschide acțiunea de partajare.' }
        return @{ Machine = $env:COMPUTERNAME; ShareName = $existing.ShareName; Message = 'Imprimanta este deja partajată.' }
    }
    $queues = @(Get-Printer -ErrorAction Stop)
    $queue = $queues | Where-Object Name -eq $queueName
    if (@($queue).Count -ne 1 -or -not $queue) { throw 'Imprimanta selectată nu mai există pe gazdă.' }
    if ($queue.Shared -and $queue.ShareName) {
        return @{ Machine = $env:COMPUTERNAME; ShareName = "$($queue.ShareName)"; Message = 'Imprimanta este deja partajată.' }
    }
    if ($queue.Type -eq 'Connection') { throw 'Selectează coada originală pe calculatorul gazdă.' }
    AssertShareName $shareName
    AssertPrinterAdmin
    if ($queues | Where-Object { $_.Name -ne $queueName -and $_.Shared -and $_.ShareName -eq $shareName }) {
        throw 'O altă imprimantă folosește acest nume de partajare.'
    }
    Set-Printer -InputObject $queue -Shared $true -ShareName $shareName -ErrorAction Stop
    $updated = Get-Printer -ErrorAction Stop | Where-Object Name -eq $queueName
    if (-not $updated.Shared -or $updated.ShareName -ne $shareName) { throw 'Windows nu a confirmat partajarea imprimantei.' }
    @{ Machine = $env:COMPUTERNAME; ShareName = "$($updated.ShareName)"; Message = 'Imprimanta este partajată.' }
}

function HasMachinePrinterConnection([string]$connectionName) {
    $connectionName -in (Get-PrintControlRegisteredConnections)
}

function PrinterActivationCode([long]$exitCode) {
    $reported = $exitCode -band 4294967295L
    if (($reported -band 4294901760L) -eq 2147942400L) { return $reported -band 65535L }
    $reported
}

function PrinterActivationError([long]$exitCode) {
    $reported = $exitCode -band 4294967295L
    $code = PrinterActivationCode $exitCode
    switch ($code) {
        5 { return 'Acces refuzat de Windows (5). Verifică permisiunea de imprimare și dacă driverul trebuie instalat de un administrator.' }
        10 { return 'Windows a respins mediul de imprimare (cod Win32 10, 0x0000000A). Verifică driverul cozii partajate și compatibilitatea lui cu PC-ul destinatar.' }
        { $_ -in 53, 64, 67, 1722 } { return "Gazda sau serviciul de imprimare nu poate fi accesat din sesiunea utilizatorului (Windows $code)." }
        1801 { return 'Windows nu găsește imprimanta după numele de partajare (1801).' }
        3019 { return 'Windows nu găsește local driverul cerut de partajare și nu l-a putut prelua de pe gazdă (3019, 0x80070BCB). Driverul trebuie instalat pe calculatorul destinatar.' }
    }
    if ($code -gt 1 -and $code -le 65535) {
        return "Windows $($code): $([ComponentModel.Win32Exception]::new([int]$code).Message)"
    }
    "Comanda Add-Printer s-a încheiat cu codul $('0x{0:X8}' -f $reported)."
}

function EnablePrinterForActiveUsers([string]$connectionName, [bool]$restartSpooler = $false) {
    $accounts = Get-PrintControlActiveUsers -IncludeDomain
    if (-not $accounts.Count) {
        return @{ LookupAvailable = $null -ne $accounts; ActiveCount = 0; ActivatedCount = 0 }
    }
    if ($restartSpooler) {
        $service = Restart-Service -Name Spooler -PassThru -ErrorAction Stop
        $service.WaitForStatus('Running', [TimeSpan]::FromSeconds(10))
    }

    $connection = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($connectionName))
    $command = @'
$ErrorActionPreference = 'Stop'
$name = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__PRINTCONTROL_CONNECTION__'))
try {
    if (-not (Get-Printer -Name ([WildcardPattern]::Escape($name)) -ErrorAction SilentlyContinue | Where-Object Name -eq $name)) {
        Add-Printer -ConnectionName $name -ErrorAction Stop
    }
    exit 0
} catch {
    $detail = "$($_.FullyQualifiedErrorId) $($_.Exception.Message)"
    $code = [int]$_.Exception.HResult
    if ($detail -match '0x([0-9a-fA-F]{8})\b') {
        $value = [Convert]::ToUInt32($Matches[1], 16)
        if ($value) { $code = [BitConverter]::ToInt32([BitConverter]::GetBytes($value), 0) }
    } elseif ($_.Exception -is [ComponentModel.Win32Exception] -and $_.Exception.NativeErrorCode) {
        $code = $_.Exception.NativeErrorCode
    }
    if ($code -in 10, -2147024886) {
        try {
            if (-not ('PrintControl.SessionPrinter' -as [type])) {
                Add-Type -ErrorAction Stop -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
namespace PrintControl
{
    public static class SessionPrinter
    {
        [DllImport("winspool.drv", EntryPoint = "AddPrinterConnectionW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AddPrinterConnection(string name);

        public static int Connect(string name)
        {
            if (AddPrinterConnection(name)) return 0;
            int error = Marshal.GetLastWin32Error();
            return error != 0 ? error : 31;
        }
    }
}
"@
            }
            $code = [PrintControl.SessionPrinter]::Connect($name)
            exit $code
        } catch {}
    }
    if ($code) { exit $code }
    exit 1
}
'@
    $command = $command.Replace('__PRINTCONTROL_CONNECTION__', $connection)
    $outcome = InvokePrinterSessionCommand $accounts $command ([TimeSpan]::FromSeconds(60)) "Windows nu a confirmat conectarea imprimantei în 60 de secunde. Verifică accesul de pe acest PC la $connectionName."
    if ($null -ne $outcome.ExitCode) {
        $outcome.ErrorCode = PrinterActivationCode $outcome.ExitCode
        if (-not $outcome.Failure) { $outcome.Failure = PrinterActivationError $outcome.ExitCode }
    }
    $outcome.ActivatedCount = $outcome.SuccessCount
    $outcome
}

function InvokePrinterSessionCommand($accounts, $command, [TimeSpan]$limit, [string]$timeoutMessage) {
    $outcome = @{ LookupAvailable = $null -ne $accounts; ActiveCount = $accounts.Count; SuccessCount = 0; Failure = $null; ExitCode = $null
        SuccessfulAccounts = [Collections.Generic.List[string]]::new() }
    if (-not $accounts.Count) { return $outcome }
    $tasks = @{}
    $taskAccounts = @{}
    try {
        $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ($limit + [TimeSpan]::FromSeconds(5)) `
            -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
        foreach ($account in $accounts) {
            $taskName = 'PrintControl-Printer-' + [guid]::NewGuid().ToString('N')
            try {
                $body = if ($command -is [Collections.IDictionary]) { $command[$account] } else { $command }
                $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body))
                $action = New-ScheduledTaskAction -Execute (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') `
                    -Argument "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand $encoded"
                $principal = New-ScheduledTaskPrincipal -UserId $account -LogonType Interactive -RunLevel Limited
                $null = Register-ScheduledTask -TaskName $taskName -Action $action -Principal $principal -Settings $settings
                $tasks[$taskName] = $false
                $taskAccounts[$taskName] = $account
                Start-ScheduledTask -TaskName $taskName
            } catch {
                if ($tasks.ContainsKey($taskName)) { $tasks[$taskName] = $true }
                if (-not $outcome.Failure) { $outcome.Failure = "Task Scheduler nu a pornit comanda în sesiunea utilizatorului. $($_.Exception.Message)" }
            }
        }
        $deadline = [Diagnostics.Stopwatch]::StartNew()
        while ($tasks.ContainsValue($false) -and $deadline.Elapsed -lt $limit) {
            foreach ($taskName in @($tasks.Keys)) {
                if ($tasks[$taskName]) { continue }
                $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
                if (-not $task -or $task.State -ne 'Ready') { continue }
                $info = Get-ScheduledTaskInfo -TaskName $taskName -ErrorAction SilentlyContinue
                if (-not $info -or $info.LastRunTime.Year -lt 2000) { continue }
                $tasks[$taskName] = $true
                if ($info.LastTaskResult -eq 0) {
                    $outcome.SuccessCount++
                    $outcome.SuccessfulAccounts.Add($taskAccounts[$taskName])
                }
                elseif ($null -eq $outcome.ExitCode) { $outcome.ExitCode = $info.LastTaskResult }
            }
            if ($tasks.ContainsValue($false)) { Start-Sleep -Milliseconds 350 }
        }
        if ($tasks.ContainsValue($false) -and -not $outcome.Failure) {
            $outcome.Failure = $timeoutMessage
        }
    } catch {
        if (-not $outcome.Failure) { $outcome.Failure = "Task Scheduler nu a putut rula comanda. $($_.Exception.Message)" }
    } finally {
        foreach ($taskName in $tasks.Keys) {
            if (-not $tasks[$taskName]) { Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue }
            Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
        }
    }
    $outcome
}

function AssertPrinterConnection([string]$connectionName) {
    if ($connectionName.Length -gt 512 -or $connectionName -notmatch '\A\\\\([^\\]+)\\([^\\/\x00-\x1f\x7f-\x9f]+)\z' -or
        $Matches[2] -in @('.', '..')) { throw 'Adresa imprimantei partajate nu este validă.' }
    AssertPrinterHost $Matches[1]
}

function SetMachinePrinterConnection([string]$connection, [bool]$present) {
    if ($connection.Contains('"')) { throw 'Adresa imprimantei conține un caracter neacceptat.' }
    $registered = Get-PrintControlRegisteredConnections
    if ($null -eq $registered) { throw 'Windows nu a putut citi conexiunile înregistrate pe calculator.' }
    if (($connection -in $registered) -eq $present) { return }
    $operation = if ($present) { '/ga' } else { '/gd' }
    $arguments = 'printui.dll,PrintUIEntry ' + $operation + ' /q /n "' + $connection + '"'
    $process = Start-Process (Join-Path $env:SystemRoot 'System32\rundll32.exe') -ArgumentList $arguments -PassThru -WindowStyle Hidden
    try {
        if (-not $process.WaitForExit(30000)) {
            if (-not $process.HasExited) { $process.Kill() }
            throw 'Windows nu a terminat actualizarea înregistrării partajate în timpul alocat.'
        }
        $registered = Get-PrintControlRegisteredConnections
        if ($null -eq $registered -or ($connection -in $registered) -ne $present) {
            throw ("Windows nu a confirmat actualizarea înregistrării pentru $connection. Cod $($process.ExitCode).")
        }
    } finally { $process.Dispose() }
}

function ActivateRegisteredPrinter([string]$connectionName, [bool]$restartSpooler, [string]$queueName, $driverPackage) {
    AssertPrinterConnection $connectionName
    AssertPrinterAdmin
    if (-not (HasMachinePrinterConnection $connectionName)) {
        throw 'Imprimanta nu mai este înregistrată pe acest calculator. Actualizează lista de imprimante.'
    }
    if ($driverPackage -and ($restartSpooler -or -not $queueName -or $queueName.Length -gt 512 -or
        $queueName -match '[\\\x00-\x1f\x7f-\x9f]')) { throw 'Cererea de activare cu driverul exact este invalidă.' }
    $result = if ($driverPackage) { EnableExactSharedPrinterForUsers $connectionName $queueName $driverPackage }
        else { EnablePrinterForActiveUsers $connectionName $restartSpooler }
    $message = if (-not $result.LookupAvailable) {
        "Windows nu a putut citi sesiunile active pe $env:COMPUTERNAME."
    } elseif ($result.ActiveCount -eq 0) {
        "Nu există niciun utilizator conectat pe $env:COMPUTERNAME."
    } elseif ($result.ActivatedCount -eq 0) {
        if ($result.Failure) { $result.Failure } else { 'Windows nu a confirmat activarea imprimantei.' }
    } elseif ($result.ActiveCount -eq 1) {
        "Windows a activat imprimanta pentru utilizatorul conectat pe $env:COMPUTERNAME."
    } else {
        "Windows a activat imprimanta pentru $($result.ActivatedCount) din $($result.ActiveCount) utilizatori conectați pe $env:COMPUTERNAME."
    }
    if ($result.ActivatedCount -gt 0 -and $result.Failure) { $message += " $($result.Failure)" }
    @{ ActivatedCount = $result.ActivatedCount; Message = $message; ErrorCode = $result.ErrorCode }
}

function ConnectPrinterShare([string]$address, [string]$shareName, [bool]$allUsers, [string]$queueName, $driverPackage) {
    AssertPrinterHost $address
    AssertShareName $shareName
    $connectionName = "\\$address\$shareName"
    $activated = 0
    if ($allUsers) {
        AssertPrinterAdmin
        SetMachinePrinterConnection $connectionName $true
        if ($driverPackage) {
            $activation = ActivateRegisteredPrinter $connectionName $false $queueName $driverPackage
            return @{ Machine = $env:COMPUTERNAME; ShareName = $shareName; Message = $activation.Message
                ActivatedCount = $activation.ActivatedCount }
        }
        $activation = EnablePrinterForActiveUsers $connectionName
        $activated = $activation.ActivatedCount
        $message = if ($activated -eq 1) {
            "Imprimanta $connectionName este disponibilă pe $env:COMPUTERNAME pentru utilizatorul conectat."
        } elseif ($activated -gt 1) {
            "Imprimanta $connectionName este disponibilă pe $env:COMPUTERNAME pentru $activated conturi Windows conectate."
        } else {
            "Conexiunea $connectionName este înregistrată pe $env:COMPUTERNAME. Windows o aplică la următoarea autentificare."
        }
        if ($activation.Failure) { $message += " $($activation.Failure)" }
    } else {
        if (-not (Get-Printer -ErrorAction Stop | Where-Object Name -eq $connectionName)) {
            Add-Printer -ConnectionName $connectionName -ErrorAction Stop
        }
        $message = "Imprimanta $connectionName este conectată pentru contul Windows curent de pe $env:COMPUTERNAME."
    }
    @{ Machine = $env:COMPUTERNAME; ShareName = $shareName; Message = $message; ActivatedCount = $activated }
}

try {
    if ($expectedMachine -and $expectedMachine -ne $env:COMPUTERNAME) {
        throw 'Agentul Mesh a răspuns de pe alt calculator. Reconectează stația și încearcă din nou.'
    }
    if ($requestFile) { $payload = Get-Content -LiteralPath $requestFile -Raw }
    $request = ConvertFrom-Json -InputObject $payload
    $result = switch ($request.Op) {
        'listSharedPrinters' { PrinterShareList $request.Address }
        { $_ -in 'resolveSharedPrinterDriver', 'resolveSharedPrinterDriverPackage' } {
            if ($request.ShareName.Length -gt 505 -or $request.ShareName -notmatch '\A[^\\/\x00-\x1f\x7f-\x9f]+\z' -or
                $request.ShareName -in @('.', '..')) { throw 'Numele de partajare al imprimantei nu este valid.' }
            $queue = Get-PrintControlSharedQueue $request.ShareName
            $queue.Spooler = [string](Get-Service -Name Spooler -ErrorAction SilentlyContinue).Status
            if ($request.Op -eq 'resolveSharedPrinterDriverPackage') {
                $queue.DriverPackage = Get-PrintControlInstalledDriverPackage $queue.DriverName
                if (-not $queue.DriverPackage) { throw 'Gazda nu a identificat pachetul driverului cozii partajate.' }
            }
            $queue
        }
        'checkSharedPrinterDriverPackage' { @{ Matches = Test-PrintControlDriverPackage $request.DriverPackage } }
        'sharePrinter' { ShareLocalQueue $request.Name $request.ShareName }
        'connectSharedPrinter' { ConnectPrinterShare $request.Address $request.ShareName ([bool]$request.All) $request.Name $request.DriverPackage }
        'activateRegisteredPrinter' { ActivateRegisteredPrinter $request.Address ([bool]$request.RestartSpooler) $request.Name $request.DriverPackage }
        'diagnoseSharedPrinterConnection' { DiagnoseSharedPrinterConnection $request.Address }
        'sharedPrinterSessionConnections' { Get-SharedPrinterSessionConnections $request }
        'removeSharedPrinterConnection' { Remove-RegisteredSharedPrinter $request }
        { $_ -in 'sharedPrinterTest', 'sharedPrinterJobs', 'sharedPrinterPause', 'sharedPrinterResume', 'sharedPrinterCancelJob' } {
            Invoke-SharedPrinterSessionAction $request
        }
        default { throw 'Operație de imprimare partajată necunoscută.' }
    }
    @{ Ok = $true; Data = $result } | ConvertTo-Json -Compress -Depth 6
} catch {
    @{ Ok = $false; Error = $_.Exception.Message } | ConvertTo-Json -Compress
}
