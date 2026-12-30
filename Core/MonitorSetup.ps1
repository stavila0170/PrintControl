$ErrorActionPreference = 'Stop'
$prefix = '__MARKER__'
$kit = 'C:\Program Files\Print Control\Transport'
$dir = Join-Path $kit 'StatusMonitor'
$data = Join-Path $dir 'Data'
$enabled = Join-Path $dir 'enabled'
$module = Join-Path $dir 'PrintControl.StatusMonitor.v4.dll'
$v3Module = Join-Path $dir 'PrintControl.StatusMonitor.v3.dll'
$previousModule = Join-Path $dir 'PrintControl.StatusMonitor.v2.dll'
$legacy = Join-Path $dir 'PrintControl.StatusMonitor.dll'
$version = Join-Path $dir 'jobs-v4'
$runtime = Join-Path $kit 'Runtime\dotnet.exe'
$config = Join-Path $kit 'PrintControl.Terminal.runtimeconfig.json'
$arguments = 'exec --runtimeconfig "' + $config + '" "' + $module + '"'
$v3Arguments = 'exec --runtimeconfig "' + $config + '" "' + $v3Module + '"'
$oldArguments = 'exec --runtimeconfig "' + $config + '" "' + $legacy + '"'
$previousArguments = 'exec --runtimeconfig "' + $config + '" "' + $previousModule + '"'
$name = 'PrintControl-PrinterStatus'
$mode = '__MODE__'
try {
    if ($env:COMPUTERNAME -ne [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__MACHINE__'))) { throw 'machine' }
    foreach ($path in @('C:\Program Files', 'C:\Program Files\Print Control', $kit, $dir, $data, $module, $enabled,
                        (Join-Path $kit 'Runtime'), $config, $runtime, $version, $legacy, $previousModule, $v3Module)) {
        $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'path' }
    }
    $task = Get-ScheduledTask -TaskName $name -TaskPath '\' -ErrorAction SilentlyContinue
    if ($mode -eq 'upgrade') {
        # Never create, re-enable or downgrade a monitor during unattended maintenance.
        if (!$task -or $task.State -ne 'Running' -or !$task.Settings.Enabled -or ![IO.File]::Exists($enabled) -or
            [IO.File]::ReadAllText($enabled) -ne '1' -or [IO.File]::Exists($version) -or
            $task.Actions.Arguments -notin @($oldArguments,$previousArguments,$v3Arguments)) {
            $prefix + 'Skipped'
            return
        }
        $mode = 'start'
    }
    $serviceSid = [Security.Principal.SecurityIdentifier]::new('S-1-5-19')
    $serviceName = $serviceSid.Translate([Security.Principal.NTAccount]).Value
    if ($task -and (@($task.Actions).Count -ne 1 -or $task.Actions.Execute -ne $runtime -or
            $task.Actions.Arguments -notin @($arguments,$oldArguments,$previousArguments,$v3Arguments) -or $task.Actions.WorkingDirectory -ne $dir -or
            $task.Principal.UserId -notin @($serviceSid.Value,$serviceName,$serviceName.Split('\')[-1]))) { throw 'conflict' }
    if ($mode -eq 'stop') {
        if ($task) {
            Stop-ScheduledTask -InputObject $task
            Unregister-ScheduledTask -TaskName $name -TaskPath '\' -Confirm:$false
        }
        if ([IO.File]::Exists($enabled)) { [IO.File]::Delete($enabled) }
        $prefix + 'Off'
        return
    }
    if ($mode -ne 'start' -or ![IO.File]::Exists($config) -or ![IO.File]::Exists($runtime) -or
        ![IO.File]::Exists((Join-Path $kit 'PrintControl-Terminal.cmd'))) { throw 'kit' }
    [void][IO.Directory]::CreateDirectory($data)
    $acl = Get-Acl -LiteralPath $data
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($sid in @('S-1-5-18','S-1-5-32-544','S-1-5-19')) {
        $rights = if ($sid -eq 'S-1-5-19') { 'Modify' } else { 'FullControl' }
        $acl.SetAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            [Security.Principal.SecurityIdentifier]::new($sid), $rights, 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    Set-Acl -LiteralPath $data -AclObject $acl
    $source = [IO.MemoryStream]::new([Convert]::FromBase64String('__MODULE__'))
    $unzip = [IO.Compression.GZipStream]::new($source, [IO.Compression.CompressionMode]::Decompress)
    $output = [IO.MemoryStream]::new()
    try { $unzip.CopyTo($output); $bytes = $output.ToArray() } finally { $unzip.Dispose(); $source.Dispose(); $output.Dispose() }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $digest = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','') } finally { $sha.Dispose() }
    if ($digest -ne '__HASH__') { throw 'checksum' }
    if (![IO.File]::Exists($module)) {
        $stream = [IO.File]::Open($module, 'CreateNew', 'Write')
        try { $stream.Write($bytes,0,$bytes.Length) } finally { $stream.Dispose() }
    }
    if ((Get-FileHash -LiteralPath $module -Algorithm SHA256).Hash -ne $digest) { throw 'conflict' }
    $action = New-ScheduledTaskAction -Execute $runtime -Argument $arguments -WorkingDirectory $dir
    if ($task -and $task.Actions.Arguments -in @($oldArguments,$previousArguments,$v3Arguments)) {
        Stop-ScheduledTask -InputObject $task
        try {
            for ($i=0; $i -lt 25; $i++) {
                if ((Get-ScheduledTask -TaskName $name -TaskPath '\').State -ne 'Running') { break }
                Start-Sleep -Milliseconds 200
            }
            if ($i -eq 25) { throw 'setup' }
            Set-ScheduledTask -TaskName $name -TaskPath '\' -Action $action | Out-Null
        } catch {
            Start-ScheduledTask -TaskName $name -TaskPath '\'
            throw
        }
    } elseif (!$task) {
        $trigger = New-ScheduledTaskTrigger -AtStartup
        $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -Priority 8 -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
        $principal = New-ScheduledTaskPrincipal -UserId $serviceName -LogonType ServiceAccount -RunLevel Limited
        Register-ScheduledTask -TaskName $name -TaskPath '\' -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Description 'PrintControl local printer status history. Disable from Printer history in PrintControl.' | Out-Null
    }
    try {
        $channel = [System.Diagnostics.Eventing.Reader.EventLogConfiguration]::new('Microsoft-Windows-PrintService/Operational')
        try {
            if (!$channel.IsEnabled) { $channel.IsEnabled = $true; $channel.SaveChanges() }
        } finally { $channel.Dispose() }
    } catch { } # Winspool can still operate under a restrictive log policy.
    [IO.File]::WriteAllText($enabled, '1')
    [IO.File]::WriteAllText($version, '4')
    Start-ScheduledTask -TaskName $name -TaskPath '\'
    $watch = Join-Path $data 'watching'
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 300
        if ([IO.File]::Exists($watch)) {
            try { [IO.File]::OpenRead($watch).Dispose() }
            catch {
                if (($_.Exception.GetBaseException().HResult -band 65535) -eq 32) {
                    try { [IO.File]::OpenRead((Join-Path $data 'print-log')).Dispose() }
                    catch { if (($_.Exception.GetBaseException().HResult -band 65535) -eq 32) { $prefix + 'Running'; return } }
                    $prefix + 'RunningNoLog'
                    return
                }
            }
        }
    }
    $prefix + 'Waiting'
} catch {
    $reason = $_.Exception.Message
    if ($reason -notin @('machine','path','conflict','kit','checksum')) { $reason = 'setup' }
    $prefix + 'Error-' + $reason
}
