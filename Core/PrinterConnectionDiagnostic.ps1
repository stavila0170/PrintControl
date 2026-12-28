function TestPrinterTcpPort([Net.IPAddress[]]$addresses, [int]$port) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $detail = 'expirare'
    foreach ($address in $addresses) {
        $remaining = 2500 - [int]$timer.ElapsedMilliseconds
        if ($remaining -le 0) { break }
        $client = [Net.Sockets.TcpClient]::new($address.AddressFamily)
        try {
            $connection = $client.ConnectAsync($address, $port)
            if ($connection.Wait($remaining)) { return "accesibil pe $address" }
            $detail = 'expirare'
        } catch { $detail = $_.Exception.GetBaseException().Message }
        finally { $client.Dispose() }
    }
    "fără conexiune ($detail)"
}

function NewPrinterAccessProbe([string]$connectionName, [switch]$PrintServer) {
    $encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($connectionName))
    # SERVER_ACCESS_ENUMERATE for the server, PRINTER_ACCESS_USE for the queue.
    $access = if ($PrintServer) { '2' } else { '8' }
    @'
$ErrorActionPreference = 'Stop'
try {
    $name = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__PRINTCONTROL_CONNECTION__'))
    if (-not ('PrintControl.QueueAccessProbe' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
namespace PrintControl
{
    public static class QueueAccessProbe
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PrinterOptions { public uint Size; public uint Flags; }

        [StructLayout(LayoutKind.Sequential)]
        private struct PrinterDefaults { public IntPtr DataType; public IntPtr DeviceMode; public uint DesiredAccess; }

        [DllImport("winspool.drv", EntryPoint = "OpenPrinter2W", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenPrinter(string name, out IntPtr handle, ref PrinterDefaults defaults, ref PrinterOptions options);

        [DllImport("winspool.drv")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ClosePrinter(IntPtr handle);

        public static int Check(string name, uint access)
        {
            var options = new PrinterOptions { Size = (uint)Marshal.SizeOf(typeof(PrinterOptions)), Flags = 1 };
            var defaults = new PrinterDefaults { DesiredAccess = access };
            IntPtr handle;
            if (!OpenPrinter(name, out handle, ref defaults, ref options))
            {
                int error = Marshal.GetLastWin32Error();
                return error != 0 ? error : 31;
            }
            ClosePrinter(handle);
            return 0;
        }
    }
}
"@
    }
    exit ([PrintControl.QueueAccessProbe]::Check($name, __PRINTCONTROL_ACCESS__))
} catch { exit 65536 }
'@.Replace('__PRINTCONTROL_CONNECTION__', $encoded).Replace('__PRINTCONTROL_ACCESS__', $access)
}

function AddPrinterProbeReport($lines, [string]$label, $access) {
    if (-not $access.LookupAvailable) { $lines.Add("${label}: Windows nu a putut citi sesiunile active.") }
    elseif (-not $access.ActiveCount) { $lines.Add("${label}: niciun utilizator conectat pentru test.") }
    elseif ($access.SuccessCount -gt 0) {
        $lines.Add("${label}: confirmat în $($access.SuccessCount) din $($access.ActiveCount) sesiuni active.")
    }
    if ($access.ExitCode -eq 65536) { $lines.Add("${label}: sesiunea utilizatorului nu a putut porni testul Windows.") }
    elseif ($null -ne $access.ExitCode) {
        $code = PrinterActivationCode $access.ExitCode
        $detail = switch ($code) {
            5 { 'Windows a refuzat accesul contului conectat' }
            1801 { 'Windows nu recunoaște numele de imprimare' }
            1722 { 'Windows nu a putut contacta serviciul RPC de imprimare' }
            3019 { 'destinatarului îi lipsește driverul cerut de partajare' }
            default { [ComponentModel.Win32Exception]::new([int]($code -band 65535L)).Message }
        }
        $lines.Add("${label}: $detail (cod Windows $code).")
    }
    if ($access.Failure) { $lines.Add("${label}: $($access.Failure)") }
}

function GetDiagnosticPrinterDrivers {
    $job = $null
    try {
        $job = Get-PrinterDriver -PrinterEnvironment (LocalPrintEnvironment) -AsJob -ErrorAction Stop
        $result = Wait-Job -Job $job -Timeout 5
        if ($result.State -ne 'Completed') { return $null }
        return ,@(Receive-Job -Job $job -ErrorAction Stop | ForEach-Object { [string]$_.Name } | Where-Object { $_ } | Sort-Object -Unique)
    } catch { return $null }
    finally {
        if ($job) { Remove-Job -Job $job -Force -ErrorAction SilentlyContinue }
    }
}

function DiagnoseSharedPrinterConnection([string]$connectionName) {
    if ($connectionName.Length -gt 512 -or $connectionName -notmatch '\A\\\\([^\\]+)\\([^\\/\x00-\x1f\x7f-\x9f]+)\z' -or
        $Matches[2] -in @('.', '..')) { throw 'Adresa imprimantei partajate nu este validă.' }
    $printerHost = $Matches[1]
    AssertPrinterHost $printerHost
    AssertPrinterAdmin
    if (-not (HasMachinePrinterConnection $connectionName)) {
        throw 'Imprimanta nu mai este înregistrată pe acest calculator. Actualizează lista de imprimante.'
    }

    $lines = [Collections.Generic.List[string]]::new()
    $spooler = Get-Service -Name Spooler -ErrorAction SilentlyContinue
    $spoolerState = switch ([string]$spooler.Status) {
        'Running' { 'pornit' }
        'Stopped' { 'oprit' }
        default { 'starea nu a putut fi confirmată' }
    }
    $lines.Add("Spooler pe ${env:COMPUTERNAME}: $spoolerState.")
    $addresses = @()
    $dns = 'fără adrese'
    try {
        $lookup = [Net.Dns]::GetHostAddressesAsync($printerHost)
        if ($lookup.Wait(3000)) {
            $addresses = @($lookup.Result)
            if ($addresses.Count) { $dns = $addresses.IPAddressToString -join ', ' }
        } else { $dns = 'expirare după 3 secunde' }
    } catch { $dns = $_.Exception.GetBaseException().Message }
    $lines.Add("Rezolvarea numelui ${printerHost}: $dns.")
    if ($addresses.Count) {
        $smb = TestPrinterTcpPort $addresses 445
        $rpc = TestPrinterTcpPort $addresses 135
        $lines.Add("SMB TCP 445: $smb.")
        $lines.Add("RPC Endpoint Mapper TCP 135: $rpc.")
    } else {
        $lines.Add('SMB 445 și RPC 135: gazda nu are o adresă rezolvată pentru test.')
    }

    $accounts = Get-PrintControlActiveUsers -IncludeDomain
    if ($accounts.Count) {
        $serverProbe = NewPrinterAccessProbe "\\$printerHost" -PrintServer
        $server = InvokePrinterSessionCommand $accounts $serverProbe ([TimeSpan]::FromSeconds(12)) 'Windows nu a răspuns la deschiderea serverului de imprimare în 12 secunde.'
        AddPrinterProbeReport $lines 'Acces la serverul de imprimare' $server
    }
    $queueProbe = NewPrinterAccessProbe $connectionName
    $queue = InvokePrinterSessionCommand $accounts $queueProbe ([TimeSpan]::FromSeconds(12)) 'Windows nu a răspuns la deschiderea cozii în 12 secunde.'
    AddPrinterProbeReport $lines 'Acces la coadă' $queue
    @{
        Machine = $env:COMPUTERNAME; Connection = $connectionName; Lines = $lines.ToArray()
        InstalledDrivers = (GetDiagnosticPrinterDrivers)
    }
}
