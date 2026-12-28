param([string]$payload, [string]$expectedMachine, [string]$chunk)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# PRINTCONTROL_DRIVER_TRANSFER

try {
    if ($expectedMachine -and $expectedMachine -ne $env:COMPUTERNAME) {
        throw 'Agentul Mesh a răspuns de pe alt calculator. Reconectează stația și încearcă din nou.'
    }
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Transferul de driver necesită drepturi de administrator pe stație.'
    }
    $request = ConvertFrom-Json -InputObject $payload
    switch ($request.Step) {
        'read' { $result = ReadDriverTransferChunk $request (TransferDirectory $request.Id) }
        'write' {
            $request.Content = $chunk
            $result = WriteDriverTransferChunk $request (TransferDirectory $request.Id)
        }
        default { throw 'Etapă invalidă pentru un bloc de driver.' }
    }
    @{ Ok = $true; Data = $result } | ConvertTo-Json -Compress
} catch {
    @{ Ok = $false; Error = $_.Exception.Message } | ConvertTo-Json -Compress
}
