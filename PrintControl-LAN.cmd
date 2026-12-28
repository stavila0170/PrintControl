@echo off
setlocal
set "DOTNET_ROOT=%~dp0Runtime"
set "DOTNET_ROOT_X64=%~dp0Runtime"
start "" "%~dp0PrintControl.exe" %*
