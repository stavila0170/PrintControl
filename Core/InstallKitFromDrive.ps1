& {
    param([uri]$Source, [string]$ProgressId)
    $ErrorActionPreference = 'Stop'
    $approvedArchives = @{
        '4931EB1647A717E88CA458A9292912726AD3C50677B364F4980EE464A64F744A' = 47051235
        '7DB375F376737140F544D95E1CC9DF9125C001E707439A9B05B1C19AB824FE64' = 47044338
        'BE840761D1B18576A2103675E8A6E24AEF351BED10466F22D4D9AA402C57409F' = 45465403
    }
    $downloadLimit = ($approvedArchives.Values | Measure-Object -Maximum).Maximum
    $admin = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $admin.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Instalarea cere drepturi de administrator pe statia selectata.'
    }

    $root = [IO.DirectoryInfo]::new('C:\Program Files')
    $stage = Join-Path $root.FullName ('PrintControl-kit-' + [guid]::NewGuid().ToString('N'))
    $zipPath = Join-Path $stage 'kit.zip'
    foreach ($folder in @($root.FullName, (Join-Path $root.FullName 'Print Control'), (Join-Path $root.FullName 'Print Control\Transport'))) {
        if ((Test-Path -LiteralPath $folder) -and ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Calea implicita a kitului contine o redirectionare de sistem. Verifica folderul de instalare.'
        }
    }
    if (-not $root.Exists) { throw 'Folderul C:\Program Files lipseste.' }
    $mutex = [Threading.Mutex]::new($false, 'Global\PrintControl-Kit-Install')
    $locked = $false
    try {
        try { $locked = $mutex.WaitOne(0) }
        catch [Threading.AbandonedMutexException] { $locked = $true }
        if (-not $locked) { throw 'O instalare a kitului PrintControl este deja in curs pe aceasta statie.' }
        $null = New-Item -ItemType Directory -Path $stage
        Add-Type -AssemblyName System.Net.Http
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $handler = [Net.Http.HttpClientHandler]::new()
        $handler.AllowAutoRedirect = $false
        $handler.UseCookies = $false
        $client = [Net.Http.HttpClient]::new($handler)
        $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromMinutes(5))
        try {
            for ($hop = 0; $hop -lt 5; $hop++) {
                if ($Source.Scheme -ne 'https' -or -not $Source.IsDefaultPort -or $Source.UserInfo -or
                    $Source.Host -notin @('drive.google.com', 'drive.usercontent.google.com')) {
                    throw 'Drive cere autentificare sau a returnat o redirectionare neacceptata.'
                }
                $response = $client.GetAsync($Source, [Net.Http.HttpCompletionOption]::ResponseHeadersRead, $deadline.Token).GetAwaiter().GetResult()
                try {
                    if ([int]$response.StatusCode -in @(301, 302, 303, 307, 308) -and $response.Headers.Location) {
                        $Source = [uri]::new($Source, $response.Headers.Location)
                        continue
                    }
                    if (-not $response.IsSuccessStatusCode -or $response.Content.Headers.ContentType.MediaType -eq 'text/html') {
                        throw 'Drive nu a furnizat ZIP-ul. Verifica permisiunea de descarcare a linkului.'
                    }
                    if ($null -ne $response.Content.Headers.ContentLength -and $response.Content.Headers.ContentLength -notin $approvedArchives.Values) {
                        throw 'Dimensiunea fisierului din Drive nu corespunde niciunui kit PrintControl verificat.'
                    }
                    $expectedLength = [long]$response.Content.Headers.ContentLength
                    $downloadStream = $response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
                    $archiveStream = [IO.File]::Open($zipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
                    try {
                        if ($ProgressId) {
                            $progressClock = [Diagnostics.Stopwatch]::StartNew()
                            Write-Output ('PRINTCONTROL-KIT-TRANSFER:{0}:D:0:{1}' -f $ProgressId, $expectedLength)
                        }
                        $buffer = [byte[]]::new(65536)
                        while (($read = $downloadStream.ReadAsync($buffer, 0, $buffer.Length, $deadline.Token).GetAwaiter().GetResult()) -gt 0) {
                            if ($archiveStream.Length + $read -gt $downloadLimit) { throw 'Descarcarea depaseste dimensiunea kitului.' }
                            $archiveStream.Write($buffer, 0, $read)
                            if ($ProgressId -and $progressClock.ElapsedMilliseconds -ge 1000) {
                                Write-Output ('PRINTCONTROL-KIT-TRANSFER:{0}:D:{1}:{2}' -f $ProgressId, $archiveStream.Length, $expectedLength)
                                $progressClock.Restart()
                            }
                        }
                    }
                    finally {
                        $archiveStream.Dispose()
                        $downloadStream.Dispose()
                    }
                    break
                }
                finally { $response.Dispose() }
            }
        }
        finally {
            $deadline.Dispose()
            $client.Dispose()
        }

        if (-not (Test-Path -LiteralPath $zipPath -PathType Leaf)) {
            throw 'Arhiva nu corespunde kitului PrintControl verificat. Instalarea a fost oprita.'
        }
        $archiveLength = (Get-Item -LiteralPath $zipPath).Length
        if ($archiveLength -notin $approvedArchives.Values) {
            throw 'Arhiva nu corespunde kitului PrintControl verificat. Instalarea a fost oprita.'
        }
        if ($ProgressId) { Write-Output ('PRINTCONTROL-KIT-TRANSFER:{0}:V:{1}:{1}' -f $ProgressId, $archiveLength) }
        $hashAlgorithm = [Security.Cryptography.SHA256]::Create()
        $zipStream = [IO.File]::OpenRead($zipPath)
        try { $actualHash = [BitConverter]::ToString($hashAlgorithm.ComputeHash($zipStream)).Replace('-', '') }
        finally {
            $zipStream.Dispose()
            $hashAlgorithm.Dispose()
        }
        if ($approvedArchives[$actualHash] -ne $archiveLength) {
            throw 'Arhiva nu corespunde kitului PrintControl verificat. Instalarea a fost oprita.'
        }
        $extracted = Join-Path $stage 'extras'
        [IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $extracted)
        & (Join-Path $extracted 'PC-administrat\Instaleaza-Kit.cmd')
        if ($LASTEXITCODE -ne 0) { throw "Instalarea kitului s-a oprit cu codul $LASTEXITCODE." }
        Write-Output 'PrintControl - kit instalat.'
    }
    finally {
        try {
            if ($locked) {
                $resolved = Get-Item -LiteralPath $stage -Force -ErrorAction SilentlyContinue
                if ($resolved -and $resolved.Parent.FullName -eq $root.FullName -and $resolved.Name -match '^PrintControl-kit-[a-f0-9]{32}$' -and
                    -not ($resolved.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                    Remove-Item -LiteralPath $resolved.FullName -Recurse -Force
                }
            }
        }
        finally {
            if ($locked) { $mutex.ReleaseMutex() }
            $mutex.Dispose()
        }
    }
} __DRIVE_DOWNLOAD_URL____MESH_PROGRESS_ARGUMENT__
