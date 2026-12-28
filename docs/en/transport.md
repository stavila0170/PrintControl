# Transport kit for a managed PC

[English guide index](README.md) · [Română](../../README-TRANSPORT.md)

The kit contains the Terminal and Transport components, their launchers, and a private .NET runtime. If you have a kit archive, extract it first and run `Instaleaza-Kit.cmd` from an elevated terminal. The default installation directory is `C:\Program Files\Print Control\Transport`.

## Build the kit

From the repository directory on Windows, publish both components with the same .NET SDK.

```powershell
$kit = Join-Path (Get-Location) 'out\PC-administrat'
dotnet publish .\Transport\Transport.csproj -c Release -r win-x64 --self-contained false -o $kit
dotnet publish .\Terminal\Terminal.csproj -c Release -r win-x64 --self-contained false -o $kit
Copy-Item .\Instaleaza-Kit.cmd, .\PrintControl-Terminal.cmd, .\Transport-LAN.cmd -Destination $kit
```

Install the x64 .NET Runtime 8 and ASP.NET Core Runtime 8 into the kit's private `Runtime` directory using Microsoft's `dotnet-install.ps1` and `-InstallDir`. Run `Runtime\dotnet.exe --list-runtimes` to verify that both `Microsoft.NETCore.App 8.0.x` and `Microsoft.AspNetCore.App 8.0.x` appear. Copy the entire kit to the managed PC. [Microsoft dotnet-install documentation](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-install-script)

## Connect through a relay

Run `Transport-LAN.cmd` to see the configuration, relay, and agent commands. Use `configurare` to create a local configuration for an agent ID. Store the agent key, operator key, and TLS fingerprint separately. Bind the relay only to an address approved for remote administration, and verify the fingerprint when connecting. For [MeshCentral Router](https://docs.meshcentral.com/meshrouter/), bind the relay to loopback and configure an authorized port mapping in the router.
