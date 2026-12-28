# Kitul PrintControl pentru calculatorul administrat

Kitul conține componentele Terminal și Transport, lansatoarele lor și un runtime .NET privat. Dacă ai o arhivă de kit, extrage-o integral, deschide consola cu drepturi administrative și rulează `Instaleaza-Kit.cmd`. Calea implicită de instalare este `C:\Program Files\Print Control\Transport`.

## Construirea kitului din surse

Din directorul repository-ului, publică cele două componente pentru Windows x64 cu același SDK .NET:

```powershell
$kit = Join-Path (Get-Location) 'out\PC-administrat'
dotnet publish .\Transport\Transport.csproj -c Release -r win-x64 --self-contained false -o $kit
dotnet publish .\Terminal\Terminal.csproj -c Release -r win-x64 --self-contained false -o $kit
Copy-Item .\Instaleaza-Kit.cmd, .\PrintControl-Terminal.cmd, .\Transport-LAN.cmd -Destination $kit
```

În subfolderul `Runtime` al kitului, pregătește distribuțiile x64 pentru **.NET Runtime 8** și **ASP.NET Core Runtime 8**. Ambele pot fi instalate în același director privat cu scriptul Microsoft `dotnet-install.ps1` și opțiunea `-InstallDir`. Verifică dacă `Runtime\dotnet.exe --list-runtimes` afișează `Microsoft.NETCore.App 8.0.x` și `Microsoft.AspNetCore.App 8.0.x`. Copiază apoi kitul complet pe stația administrată. [Documentația dotnet-install](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-install-script)

## Transport prin releu

`Transport-LAN.cmd` afișează comenzile pentru configurare, releu și agent. Rulează `configurare` pentru a crea un fișier local cu chei pentru un ID de agent. Păstrează separat cheia agentului, cheia operatorului și amprenta TLS. Configurează releul doar pe adresa autorizată pentru administrare și verifică amprenta la conectare. Dacă folosești [MeshCentral Router](https://docs.meshcentral.com/meshrouter/), pornește releul pe loopback și creează maparea autorizată în router.
