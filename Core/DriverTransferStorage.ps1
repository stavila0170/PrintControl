function TransferDirectory([string]$id) {
    if ($id -notmatch '\A[0-9a-f]{32}\z') { throw 'Identificatorul transferului este invalid.' }
    # Both the Mesh shell and native PnPUtil need to see this exact directory.
    $programFiles = if ([Environment]::Is64BitOperatingSystem -and $env:ProgramW6432) { $env:ProgramW6432 }
        else { [Environment]::GetFolderPath('ProgramFiles') }
    $base = Join-Path $programFiles 'PrintControl Driver Transfers'
    $root = [IO.Path]::GetFullPath((Join-Path $base $id))
    if (-not $root.StartsWith([IO.Path]::GetFullPath($base) + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Folderul transferului este invalid.'
    }
    foreach ($path in @((Split-Path -Parent $base), $base, $root)) {
        if ((Test-Path -LiteralPath $path) -and ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Folderul transferului este redirecționat.'
        }
    }
    $root
}

function ReadDriverTransferChunk($request, [string]$root) {
    $offset = [long]$request.Offset
    $count = [int]$request.Count
    if ($offset -lt 0 -or $count -lt 1 -or $count -gt 512KB) { throw 'Interval invalid pentru citirea pachetului.' }
    $stream = [IO.File]::OpenRead((Join-Path $root 'driver.zip'))
    try {
        if ($offset + $count -gt $stream.Length) { throw 'Intervalul cerut depășește dimensiunea pachetului.' }
        $stream.Position = $offset
        $buffer = [byte[]]::new($count)
        $read = 0
        while ($read -lt $count) {
            $size = $stream.Read($buffer, $read, $count - $read)
            if ($size -eq 0) { throw 'Pachetul a fost întrerupt în timpul citirii.' }
            $read += $size
        }
        @{ Content = [Convert]::ToBase64String($buffer) }
    } finally { $stream.Dispose() }
}

function WriteDriverTransferChunk($request, [string]$root) {
    $manifest = Get-Content -LiteralPath (Join-Path $root 'manifest.json') -Raw | ConvertFrom-Json
    if (-not $request.Content -or $request.Content.Length -gt 699052) { throw 'Blocul transferat depășește dimensiunea admisă.' }
    $chunk = [Convert]::FromBase64String($request.Content)
    $offset = [long]$request.Offset
    if ($chunk.Length -lt 1 -or $chunk.Length -gt 512KB -or $offset -lt 0 -or $offset + $chunk.Length -gt $manifest.Length) {
        throw 'Blocul de driver nu se încadrează în dimensiunea anunțată.'
    }
    $stream = [IO.File]::Open((Join-Path $root 'driver.zip'), [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::Write)
    try {
        if ($stream.Length -ne $offset) { throw 'Blocurile de driver nu au sosit în ordine.' }
        $stream.Position = $offset
        $stream.Write($chunk, 0, $chunk.Length)
        @{ Offset = $stream.Position }
    } finally { $stream.Dispose() }
}
