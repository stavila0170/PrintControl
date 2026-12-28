@echo off
setlocal
if not exist "%~dp0Runtime\dotnet.exe" goto incomplete
if not exist "%~dp0Core.dll" goto incomplete
"%~dp0Runtime\dotnet.exe" exec "%~dp0PrintControl.Terminal.dll" %*
exit /b %errorlevel%

:incomplete
echo Copiaza extensia in folderul kitului PrintControl Transport portabil. 1>&2
echo Folderul trebuie sa contina Core.dll si Runtime\dotnet.exe. 1>&2
exit /b 2
