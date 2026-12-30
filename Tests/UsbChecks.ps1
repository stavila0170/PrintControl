# Exercise the action branch with a simulated inventory and no system executable.
$ErrorActionPreference='Stop'
$source=[IO.File]::ReadAllText((Join-Path $PSScriptRoot '..\Core\UsbDevices.ps1'))
$begin=$source.IndexOf('    $data=Read-Devices')
$end=$source.IndexOf('    @{ok=$true;data=$data}')
$logic=$source.Substring($begin,$end-$begin)
$logic=$logic.Replace('[PrintControlHub]::Cycle($device.Parent,$device.Cycle,$key)','Test-Cycle $device.Parent $device.Cycle $key').Replace('Start-Sleep -Milliseconds 1200','')
if ($logic.Contains('[PrintControlHub]') -or !$logic.Contains('Test-Cycle ')) {throw 'Port mock missing'}
function Get-PnpDeviceProperty { @{Data='TestKey'} }
function Test-Cycle($hub,$number,$key) {
    if ($hub -ne 'TestHub' -or $number -ne 2 -or $key -ne 'TestKey') { throw 'Bad association' }
    $script:cycles++
}
$logic=$logic.Replace('$null=& $tool $op $row.Id','Test-DeviceOperation $op $row.Id; $LASTEXITCODE=0').Replace('Start-Sleep -Milliseconds 700','')
if ($logic.Contains('& $tool') -or !$logic.Contains('Test-DeviceOperation')) {throw 'Mock not installed'}
$action=[scriptblock]::Create($logic)
function Read-Devices { @{Rows=@($device)} }
function Test-DeviceOperation($operation,$id) {
    if ($id -ne $device.Id -or $operation -ne $expectedAction) {throw 'Operation mismatch'}
    $device.State=if ($operation -eq '/disable-device') {'Disabled'}else{'Connected'}
    $device.Calls++
}
$admin=$true
$device=@{Id='USB\VID_1234&PID_5678\ABC';Allowed=$true;Service='usbprint';Port='Hub 1 / 2';State='Connected';Calls=0}
$r=@{Address=$env:COMPUTERNAME;Name=$device.Id;Driver=$device.Service;Port=$device.Port}
foreach($verb in 'Disable','Enable','Restart') {
    $r.Op='usb'+$verb
    $expectedAction='/'+$verb+'-device'
    & $action
}
if($device.Calls -ne 3 -or $device.State -ne 'Connected'){throw 'Action count'}
foreach ($case in 'protected','absent','wrongPort','wrongPC','noAccess') {
    $device.Allowed=$case -ne 'protected'
    $device.State=if($case -eq 'absent'){'Disconnected'}else{'Connected'}
    $r.Port=if($case -eq 'wrongPort'){'Other'}else{$device.Port}
    $r.Address=if($case -eq 'wrongPC'){'Other'}else{$env:COMPUTERNAME}
    $admin=$case -ne 'noAccess'
    $blocked=$false
    try { & $action } catch { $blocked=$true }
    if (!$blocked -or $device.Calls -ne 3) {throw "Failed guard $case"}
}
$script:cycles=0
$admin=$true
$device.Cycle=2
$device.Parent='TestHub'
$r.Op='usbCycle'
$r.PlanToken=$device.Parent
$r.TcpPort=2
& $action
if ($script:cycles -ne 1) {throw 'Expected one cycle'}
foreach ($case in 'wrongHub','wrongIndex','missingPort','protected','noAdmin') {
    $admin=$case -ne 'noAdmin'
    $device.Allowed=$case -ne 'protected'
    $device.Cycle=if($case -eq 'missingPort'){0}else{2}
    $r.PlanToken=if($case -eq 'wrongHub'){'bad'}else{'TestHub'}
    $r.TcpPort=if($case -eq 'wrongIndex'){1}else{2}
    $blocked=$false
    try { & $action } catch { $blocked=$true }
    if (!$blocked -or $script:cycles -ne 1) {throw "Port guard failed $case"}
}
'USB action and guard checks passed'
