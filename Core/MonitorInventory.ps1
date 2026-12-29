& {
    $ErrorActionPreference = 'Stop'
    $prefix = '__MARKER__'
    try {
        $dir = 'C:\Program Files\Print Control\Transport\StatusMonitor'
        if (![IO.Directory]::Exists($dir)) { $prefix + 'Off::'; return }
        $data = Join-Path $dir 'Data'
        foreach ($path in @($dir, $data)) {
            if ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) { throw 'Invalid directory' }
        }
        $state = 'Off'
        if ([IO.File]::Exists((Join-Path $dir 'enabled'))) {
            $state = 'Waiting'
            $watch = Join-Path $data 'watching'
            if ([IO.File]::Exists($watch)) {
                try { [IO.File]::OpenRead($watch).Dispose() }
                catch { if (($_.Exception.GetBaseException().HResult -band 65535) -eq 32) { $state = 'Running' } }
            }
        }
        if ($state -ne 'Off' -and ![IO.File]::Exists((Join-Path $dir 'jobs-v4'))) {
            if ([IO.File]::Exists((Join-Path $dir 'jobs-v3'))) { $state += 'V3' }
            elseif ([IO.File]::Exists((Join-Path $dir 'jobs-v2'))) { $state += 'V2' }
            else { $state = 'Legacy' }
        } elseif ($state -eq 'Running') {
            $state = 'RunningNoLog'
            try { [IO.File]::OpenRead((Join-Path $data 'print-log')).Dispose() }
            catch { if (($_.Exception.GetBaseException().HResult -band 65535) -eq 32) { $state = 'Running' } }
        }
        $file = [IO.FileInfo]::new((Join-Path $data 'history.json'))
        if (!$file.Exists) { $prefix + $state + '::'; return }
        if ($file.Length -gt 81920 -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid history' }
        $revision = [string]$file.LastWriteTimeUtc.Ticks
        $payload = ''
        if ($revision -ne '__REVISION__') {
            $stream = [IO.File]::Open($file.FullName, 'Open', 'Read', ([IO.FileShare]::Read -bor [IO.FileShare]::Delete))
            try {
                if ($stream.Length -gt 81920) { throw 'Invalid history' }
                $reader = [IO.BinaryReader]::new($stream)
                $payload = [Convert]::ToBase64String($reader.ReadBytes([int]$stream.Length))
            } finally { $stream.Dispose() }
        }
        $prefix + $state + ':' + $revision + ':' + $payload
    } catch { $prefix + 'Unavailable::' }
}
