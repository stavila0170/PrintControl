# Install or build PrintControl

[English guide index](README.md) · [Română](../../GHID-INSTALARE.md)

## Run the portable app

Download [PrintControl.exe](https://github.com/stavila0170/PrintControl/releases/latest/download/PrintControl.exe) and open it on Windows x64. If you have the operator ZIP, extract it and open `Operator\PrintControl.exe`. The executable includes .NET Desktop Runtime 8 and can start offline. GitHub release notes list the SHA-256 checksum.

## Add a printer

1. Open **Install** and select the destination computer.
2. For USB, connect the printer and use **Detect USB**. Check the model and port that Windows reports before installing.
3. For a network printer, use **Find network printers** or choose **TCP/IP · Detect automatically or configure manually**. Enter the IP address or DNS name and leave the TCP port blank to detect it from the destination computer. PrintControl checks existing RAW ports and TCP 9100. If you also leave the model blank, PrintControl can install a compatible IPP printer or reuse an identified RAW driver. Choose a driver for a RAW printer whose model cannot be identified. Enter the port number to use a custom RAW port that Windows has not already configured.
4. Use the automatic driver source to check installed drivers, Windows Update, and supported manufacturer packages. If no match is available, choose a manufacturer INF or ZIP and select the model from the package.
5. Return to **Printers**, select the new queue, and print a test page. On **This PC**, PrintControl uses the native Windows print command. You can check the job in the queue.

For a shared printer, enter the hostname of the computer that shares the queue. PrintControl selects the queue automatically if the host shares only one. Windows on the destination computer needs network access to that share.

## Build from source

Install the [x64 .NET 8 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) or a newer SDK with support for `net8.0-windows`. From the repository directory, run the following in PowerShell.

```powershell
dotnet build .\Desktop\Desktop.csproj -c Release
.\Publica-Operator.ps1 -OutputFolder .\out -SkipDesktopShortcut
```

The publish script puts the portable executable and operator ZIP in `out`. Omit `-SkipDesktopShortcut` to update the PrintControl desktop shortcut.
