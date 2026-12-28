param([Parameter(Mandatory = $true)][string]$Executable)

$ErrorActionPreference = 'Stop'
$app = Get-Item -LiteralPath $Executable
if ($app.PSIsContainer -or $app.Name -ne 'PrintControl.exe' -or $app.VersionInfo.ProductName -ne 'PrintControl') {
    throw 'Indica executabilul PrintControl publicat.'
}

$desktop = [Environment]::GetFolderPath('DesktopDirectory')
if (-not (Test-Path -LiteralPath $desktop -PathType Container)) {
    throw 'Folderul Desktop al utilizatorului Windows nu este disponibil.'
}
$shortcutPath = Join-Path $desktop 'PrintControl.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $app.FullName
$shortcut.WorkingDirectory = $app.DirectoryName
$shortcut.IconLocation = "$($app.FullName),0"
$shortcut.Description = "PrintControl $($app.VersionInfo.ProductVersion)"
$shortcut.Save()

$saved = $shell.CreateShortcut($shortcutPath)
if ($saved.TargetPath -ne $app.FullName -or $saved.WorkingDirectory -ne $app.DirectoryName) {
    throw 'Windows nu a confirmat actualizarea scurtaturii PrintControl.'
}
Write-Output "$shortcutPath -> $($saved.TargetPath)"
