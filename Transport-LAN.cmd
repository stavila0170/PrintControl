@echo off
setlocal
if not exist "%~dp0Runtime\dotnet.exe" goto incomplete
if not exist "%~dp0Runtime\host\fxr\" goto incomplete
if not exist "%~dp0PrintControl.Transport.runtimeconfig.json" goto incomplete
"%~dp0Runtime\dotnet.exe" exec "%~dp0PrintControl.Transport.dll" %*
exit /b %errorlevel%

:incomplete
echo Kitul PrintControl Transport este incomplet. 1>&2
echo Extrage toata arhiva in acelasi folder, inclusiv directorul Runtime. 1>&2
echo Folder verificat: "%~dp0" 1>&2
exit /b 2
