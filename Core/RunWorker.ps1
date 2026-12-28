$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$session = $null
$remoteTemp = $null
try {
    $call = [Console]::In.ReadToEnd() | ConvertFrom-Json
    $worker = [ScriptBlock]::Create($call.Script)
    if (-not $call.HostName) {
        & $worker $call.Payload -localZip $call.LocalZip
        return
    }
    $options = @{
        ComputerName = $call.HostName
        Port = $call.Port
        SessionOption = New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 180000
    }
    if ($call.Kerberos) {
        $options.Authentication = 'Kerberos'
    } else {
        $options.UseSSL = $true
        $options.Authentication = 'Negotiate'
    }
    if ($call.User) {
        $secret = ConvertTo-SecureString $call.Password -AsPlainText -Force
        $options.Credential = [pscredential]::new($call.User, $secret)
    }
    $session = New-PSSession @options
    if ($call.Payload.Length -lt 100000) {
        Invoke-Command -Session $session -ScriptBlock $worker -ArgumentList $call.Payload
        return
    }
    $remoteTemp = Invoke-Command -Session $session -ScriptBlock {
        [IO.Path]::GetTempFileName()
    }
    $localTemp = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($localTemp, $call.Payload)
        Copy-Item -LiteralPath $localTemp -Destination $remoteTemp -ToSession $session
        Invoke-Command -Session $session -ScriptBlock $worker -ArgumentList '', $remoteTemp
    } finally {
        Remove-Item -LiteralPath $localTemp -Force -ErrorAction SilentlyContinue
    }
} catch {
    @{ ok = $false; error = $_.Exception.Message } | ConvertTo-Json -Compress
} finally {
    if ($remoteTemp -and $session) {
        Invoke-Command -Session $session -ScriptBlock {
            param($file)
            Remove-Item -LiteralPath $file -Force -ErrorAction SilentlyContinue
        } -ArgumentList $remoteTemp -ErrorAction SilentlyContinue
    }
    if ($session) { Remove-PSSession $session }
}
