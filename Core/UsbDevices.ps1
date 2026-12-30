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
    [DllImport("kernel32.dll")]
    static extern bool DeviceIoControl(SafeFileHandle h,int code,byte[] input,int len,[Out] byte[] output,int capacity,out int used,IntPtr asyncPtr);
    public static int[] Ports(string id) {
        var hub = new Guid("f18a0e88-c30c-11d0-8815-00a0c906bed8");
        var names = new char[4096];
        if(CM_Get_Device_Interface_ListW(ref hub,id,names,names.Length,0)!=0 || names[0]==0) return null;
        using(var h=CreateFile(new string(names).Split('\0')[0],0x40000000,3,IntPtr.Zero,3,0,IntPtr.Zero)) {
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
}
'@
    }
    [PrintControlHub]::Ports($id)
}

function Read-Devices {
    $all = @(Get-PnpDevice -ErrorAction Stop | Where-Object { $_.InstanceId -like 'USB\*' })
    $online = @{}
    Get-PnpDevice -PresentOnly | ForEach-Object { $online[$_.InstanceId]=[string]$_.FriendlyName }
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
    foreach($d in $all) {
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
        $safe=($id -match '^USB\\VID_[0-9A-F]{4}&PID_[0-9A-F]{4}[A-Z0-9_&.\\\-]+$' -and !$hubs[$id] -and
            $d.Class -notin @('HIDClass','Keyboard','Mouse','Net','System','DiskDrive','SCSIAdapter','Volume','SecurityDevices','SmartCardReader') -and
            $service -match '^(usbprint|usbscan|usbvideo|usbaudio2?|usbser|WpdMtp)$')
        $controller=if($present -and $parent -and $parent -notlike 'USB\*'){[string]$online[$parent]}else{''}
        @{Id=$id;Name=$name;Port=$location;Kind=[string]$d.Class;Service=$service;State=$state;Code=$code;Allowed=$safe
          Parent=$parent;Controller=$controller;Maker=[string]$d.Manufacturer;Description=[string]$d.FriendlyName}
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
    $data=Read-Devices
    if ($r.Op -ne 'usbList') {
        if (!$admin -or $r.Address -ne $env:COMPUTERNAME) {throw 'Administrator access required on selected computer'}
        $row=@($data.Rows|Where-Object {$_.Id -eq $r.Name -and $_.Allowed})
        if ($row.Count -ne 1 -or $row[0].Port -ne $r.Port -or $row[0].Service -ne $r.Driver) {throw 'Device changed or protected'}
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
