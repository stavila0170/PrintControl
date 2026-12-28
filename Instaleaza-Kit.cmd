@echo off
setlocal DisableDelayedExpansion
set "kitDestination=C:\Program Files\Print Control\Transport"
if not "%~1"=="" set "kitDestination=%~f1"

if not exist "%~dp0Runtime\dotnet.exe" goto incomplete
if not exist "%~dp0Runtime\host\fxr\" goto incomplete
if not exist "%~dp0PrintControl.Terminal.dll" goto incomplete
if not exist "%~dp0PrintControl.Transport.dll" goto incomplete

for %%I in ("%~dp0.") do if /I "%%~fI"=="%kitDestination%" goto ready

echo Se copiaza runtime-ul si kitul PrintControl in "%kitDestination%".
"%SystemRoot%\System32\robocopy.exe" "%~dp0Runtime" "%kitDestination%\Runtime" /E /XJ /R:1 /W:1 /NP /NFL /NDL /NJH /NJS
if errorlevel 8 goto failed
"%SystemRoot%\System32\robocopy.exe" "%~dp0." "%kitDestination%" Core.dll PrintControl.Terminal.dll PrintControl.Terminal.deps.json PrintControl.Terminal.runtimeconfig.json PrintControl.Transport.dll PrintControl.Transport.deps.json PrintControl.Transport.runtimeconfig.json PrintControl-Terminal.cmd Transport-LAN.cmd /R:1 /W:1 /NP /NFL /NDL /NJH /NJS
if errorlevel 8 goto failed

:ready
echo Kit disponibil in "%kitDestination%".
exit /b 0

:incomplete
echo Extrage complet arhiva inainte sa rulezi Instaleaza-Kit.cmd. 1>&2
exit /b 2

:failed
echo Copierea a esuat. Ruleaza comanda ca administrator si inchide procesele PrintControl din destinatie. 1>&2
exit /b 3
