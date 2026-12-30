param([string]$payload,[string]$requestFile,[string]$localZip,[string]$expectedMachine)
$ErrorActionPreference='Stop'
$ProgressPreference='SilentlyContinue'
$WarningPreference='SilentlyContinue'

function Get-HubPorts([string]$id) {
    if (!('PrintControlHub' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class PrintControlHub {
    [DllImport("cfgmgr32.dll", CharSet=CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_ListW(ref Guid guid, string id, [Out] char[] list, int size, int flags);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, int share, IntPtr sa, int mode, int flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool DeviceIoControl(SafeFileHandle h,int code,byte[] input,int len,[Out] byte[] output,int capacity,out int used,IntPtr asyncPtr);
    static SafeFileHandle OpenHub(string id) {
        var hub = new Guid("f18a0e88-c30c-11d0-8815-00a0c906bed8");
        var names = new char[4096];
        if(CM_Get_Device_Interface_ListW(ref hub,id,names,names.Length,0)!=0 || names[0]==0)
            throw new InvalidOperationException("Hub unavailable");
        return CreateFile(new string(names).Split('\0')[0],0x40000000,3,IntPtr.Zero,3,0,IntPtr.Zero);
    }
    public static int[] Ports(string id) {
        using(var h=OpenHub(id)) {
            var b = new byte[4096];
            int n;
            if(h.IsInvalid || !DeviceIoControl(h,0x220408,new byte[4096],4096,b,b.Length,out n,IntPtr.Zero) || n<7 || b[6]==0) return null;
            var ports = new int[b[6]];
            for(int i=0;i<ports.Length;i++) {
                var request = new byte[4096];
                request[0]=(byte)(i+1);
                ports[i]=DeviceIoControl(h,0x220448,request,request.Length,b,b.Length,out n,IntPtr.Zero) && n>=35
                    ? BitConverter.ToInt32(b,31) : -1;
            }
            return ports;
        }
    }
    public static void Cycle(string hub, int port, string driverKey) {
        if(port<1 || port>255 || String.IsNullOrWhiteSpace(driverKey)) throw new ArgumentException();
        using(var h=OpenHub(hub)) {
            int n;
            var input=new byte[4096];
            input[0]=(byte)port;
            var output=new byte[4096];
            // IOCTL_USB_GET_NODE_CONNECTION_DRIVERKEY_NAME on the very same hub handle.
            if(h.IsInvalid || !DeviceIoControl(h,0x220420,input,input.Length,output,output.Length,out n,IntPtr.Zero) ||
               n<10 || n>output.Length || BitConverter.ToInt32(output,4)>n ||
               !String.Equals(System.Text.Encoding.Unicode.GetString(output,8,n-8).TrimEnd('\0'),driverKey,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("USB port identity could not be verified");
            // IOCTL_USB_HUB_CYCLE_PORT, USB_CYCLE_PORT_PARAMS.
            var args=new byte[8];
            args[0]=(byte)port;
            var reply=new byte[8];
            if(!DeviceIoControl(h,0x220444,args,8,reply,8,out n,IntPtr.Zero))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if(n>=8 && BitConverter.ToUInt32(reply,4)!=0)
                throw new InvalidOperationException("USB status 0x"+BitConverter.ToUInt32(reply,4).ToString("X8"));
        }
    }
}
'@
    }
    [PrintControlHub]::Ports($id)
}

function Read-Devices($current = $null) {
    $all = @(Get-PnpDevice -ErrorAction Stop | Where-Object { $_.InstanceId -like 'USB\*' })
    $online = @{}
    if ($null -eq $current) { $current=@(Get-PnpDevice -PresentOnly -ErrorAction Stop) }
    $current | ForEach-Object { $online[$_.InstanceId]=[string]$_.FriendlyName }
    $props=@{}
    if ($all.Count) {
        Get-PnpDeviceProperty -InstanceId $all.InstanceId -KeyName DEVPKEY_Device_Parent,DEVPKEY_Device_Address,DEVPKEY_Device_BusReportedDeviceDesc,DEVPKEY_Device_Service,DEVPKEY_Device_LocationInfo -ErrorAction SilentlyContinue | ForEach-Object {
            if (!$props[$_.InstanceId]) { $props[$_.InstanceId]=@{} }
            $props[$_.InstanceId][$_.KeyName]=$_.Data
        }
    }
    $hubs=@{}
    $ports=@{}
    $missing=0
    foreach($d in ($all | Sort-Object InstanceId)) {
        $id=$d.InstanceId
        if ($online.ContainsKey($id) -and ($id -like 'USB\ROOT_HUB*' -or $props[$id].DEVPKEY_Device_Service -match '^usbhub' -or $d.Service -match '^usbhub')) {
            $hubs[$id]='Hub '+($hubs.Count+1)
            try { $ports[$id]=@(Get-HubPorts $id) } catch { $ports[$id]=@() }
            if (!$ports[$id].Count) { $missing++ }
        }
    }
    $occupied=@{}
    $rows=@(foreach($d in $all) {
        $id=$d.InstanceId
        $p=$props[$id]
        $present=$online.ContainsKey($id)
        $location=[string]$p.DEVPKEY_Device_LocationInfo
        $parent=[string]$p.DEVPKEY_Device_Parent
        $number=$p.DEVPKEY_Device_Address
        if ($hubs[$parent] -and $number -ge 1 -and $number -le 255) {
            $location=$hubs[$parent]+' / '+$number
            if ($present) { $occupied[$location]=$true }
        }
        $name=[string]$p.DEVPKEY_Device_BusReportedDeviceDesc
        if (!$name) { $name=[string]$d.FriendlyName }
        if (!$name) { $name=[string]$d.Name }
        if (!$name) { $name=$id.Split('\')[1] }
        if ($hubs[$id]) { $name=$hubs[$id]+' · '+$name }
        $code=[int]$d.ConfigManagerErrorCode
        $state=if (!$present) {'Disconnected'} elseif ($code -eq 22) {'Disabled'} elseif ($code) {'Error'} else {'Connected'}
        $service=[string]$p.DEVPKEY_Device_Service
        if (!$service) { $service=[string]$d.Service }
        $reader=($d.Class -eq 'SmartCardReader' -and $service -match '^(WUDFRd|usbccid|SCardUSB)$')
        $safe=($id -match '^USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}[A-Z0-9_&.\\\-]+$' -and !$hubs[$id] -and ($reader -or (
            $d.Class -notin @('HIDClass','Keyboard','Mouse','Net','System','DiskDrive','SCSIAdapter','Volume','SecurityDevices','SmartCardReader') -and
            $service -match '^(usbprint|usbscan|usbvideo|usbaudio2?|usbser|WpdMtp)$')))
        $cycle=0
        if ($safe -and $state -in 'Connected','Error' -and $id -notmatch '&MI_' -and
            $hubs[$parent] -and $number -ge 1 -and $number -le $ports[$parent].Count -and
            $ports[$parent][$number-1] -eq 1) { $cycle=[int]$number }
        $controller=if($present -and $parent -and $parent -notlike 'USB\*'){[string]$online[$parent]}else{''}
        @{Id=$id;Name=$name;Port=$location;Kind=[string]$d.Class;Service=$service;State=$state;Code=$code;Allowed=$safe
          Parent=$parent;Controller=$controller;Maker=[string]$d.Manufacturer;Description=[string]$d.FriendlyName;Cycle=$cycle}
    })
    foreach($id in $ports.Keys) {
        $i=0
        foreach($status in $ports[$id]) {
            $i++
            $port=$hubs[$id]+' / '+$i
            if ($occupied[$port]) {continue}
            $state=if($status -eq 0){'Free'}elseif($status -eq 1){'Connected'}else{'Unknown'}
            $rows+=@{Id='';Name='USB';Port=$port;Kind='';Service='';State=$state;Code=0;Allowed=$false;Parent=$id}
        }
    }
    @{Rows=$rows;Missing=$missing;Machine=$env:COMPUTERNAME;Admin=$admin}
}

try {
    if ($requestFile) { $payload=[IO.File]::ReadAllText($requestFile) }
    $r=$payload|ConvertFrom-Json
    if ($expectedMachine -and $expectedMachine -ne $env:COMPUTERNAME) {throw 'Wrong computer'}
    $admin=([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    $current=$null
    if ($r.Op -eq 'usbList') {
        $current=@(Get-PnpDevice -PresentOnly -ErrorAction Stop)
        $keys=@($current | Where-Object { $_.InstanceId -like 'USB\*' } | ForEach-Object {
            "$($_.InstanceId)|$($_.ConfigManagerErrorCode)|$($_.Service)|$($_.Class)|$($_.FriendlyName)"
        } | Sort-Object)
        $hash=[Security.Cryptography.SHA256]::Create()
        try {
            $bytes=[Text.Encoding]::UTF8.GetBytes("$env:COMPUTERNAME|$admin|" + ($keys -join "`n"))
            $stamp=[BitConverter]::ToString($hash.ComputeHash($bytes)).Replace('-','')
        } finally { $hash.Dispose() }
        if ($r.PlanToken -eq $stamp) {
            @{ok=$true;data=@{Machine=$env:COMPUTERNAME;Stamp=$stamp;Unchanged=$true}} | ConvertTo-Json -Compress
            return
        }
    }
    $data=Read-Devices $current
    if ($r.Op -eq 'usbList') { $data.Stamp=$stamp }
    if ($r.Op -eq 'usbCycle') {
        if (!$admin -or $r.Address -ne $env:COMPUTERNAME) {throw 'Administrator access required on selected computer'}
        $matchesUsb=@($data.Rows | Where-Object {$_.Id -eq $r.Name -and $_.Allowed -and $_.Cycle -gt 0})
        if ($matchesUsb.Count -ne 1) {throw 'USB port identity could not be verified'}
        $device=$matchesUsb[0]
        if ($device.Parent -ne $r.PlanToken -or $device.Cycle -ne $r.TcpPort -or
            $device.Port -ne $r.Port -or $device.Service -ne $r.Driver) {throw 'USB port identity could not be verified'}
        $key=(Get-PnpDeviceProperty -InstanceId $device.Id -KeyName DEVPKEY_Device_Driver).Data
        [PrintControlHub]::Cycle($device.Parent,$device.Cycle,$key)
        $confirmed=$false
        for($attempt=0;$attempt -lt 4;$attempt++){
            Start-Sleep -Milliseconds 1200
            $data=Read-Devices
            if($data.Rows|Where-Object {$_.Id -eq $device.Id -and $_.Parent -eq $device.Parent -and
                $_.Cycle -eq $device.Cycle -and $_.State -eq 'Connected'}) {$confirmed=$true;break}
        }
        $data.CycleConfirmed=$confirmed
    } elseif ($r.Op -ne 'usbList') {
        if (!$admin -or $r.Address -ne $env:COMPUTERNAME) {throw 'Administrator access required on selected computer'}
        $row=@($data.Rows|Where-Object {$_.Id -eq $r.Name -and $_.Allowed})
        if ($row.Count -ne 1) {throw 'Device changed or protected'}
        if ($row[0].Port -ne $r.Port) {throw 'USB port identity could not be verified'}
        if ($row[0].Service -ne $r.Driver) {throw 'USB driver changed'}
        $row=$row[0]
        $op=switch ($r.Op) {
            'usbEnable' {if($row.State -ne 'Disabled'){throw 'Device is not disabled'};'/enable-device'}
            'usbDisable' {if($row.State -notin 'Connected','Error'){throw 'Device unavailable'};'/disable-device'}
            'usbRestart' {if($row.State -notin 'Connected','Error'){throw 'Device unavailable'};'/restart-device'}
            default {throw 'Invalid USB operation'}
        }
        $system=if([Environment]::Is64BitOperatingSystem -and ![Environment]::Is64BitProcess){'Sysnative'}else{'System32'}
        $tool=Join-Path $env:windir "$system\pnputil.exe"
        $null=& $tool $op $row.Id
        if($LASTEXITCODE -ne 0){throw "PnPUtil ($LASTEXITCODE)"}
        Start-Sleep -Milliseconds 700
        $data=Read-Devices
        $expected=if($r.Op -eq 'usbDisable'){'Disabled'}else{'Connected'}
        if(!($data.Rows|Where-Object {$_.Id -eq $row.Id -and $_.State -eq $expected})){throw 'Windows did not confirm the new USB state'}
    }
    @{ok=$true;data=$data}|ConvertTo-Json -Depth 5 -Compress
} catch { @{ok=$false;error=$_.Exception.Message}|ConvertTo-Json -Compress }
