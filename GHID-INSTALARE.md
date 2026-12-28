# Instalarea și compilarea PrintControl

## Aplicația portabilă

Descarcă [PrintControl.exe din GitHub Releases](https://github.com/stavila0170/PrintControl/releases/latest/download/PrintControl.exe) și pornește-l pe Windows x64. Dacă ai arhiva operatorului, extrage-o și pornește `Operator\PrintControl.exe`. Executabilul include runtime-ul .NET Desktop 8 și poate fi pornit offline. Amprenta SHA-256 a executabilului apare în notele versiunii de pe GitHub.

## Adăugarea unei imprimante

1. În **Instalare**, alege calculatorul pe care vrei să instalezi imprimanta.
2. Pentru USB, conectează imprimanta și folosește **Detectează USB**. Verifică modelul și portul raportate de Windows înainte de instalare.
3. Pentru rețea, folosește **Găsește imprimante în rețea** sau alege **TCP/IP · Detectează automat sau configurează manual**. Introdu doar IP-ul ori numele DNS și lasă portul TCP gol pentru detectarea de pe calculatorul destinatar. PrintControl verifică porturile RAW deja configurate și TCP 9100. Dacă lași și modelul gol, poate instala o imprimantă IPP compatibilă sau reutiliza un driver RAW compatibil identificat. Pentru RAW cu un model necunoscut, alege driverul. Pentru un port RAW particular pe care Windows încă nu îl are configurat, poți introduce numărul manual.
4. Lasă sursa pe **Automat** pentru un driver instalat, Windows Update sau un pachet verificat pentru model. Dacă potrivirea lipsește, selectează un pachet INF sau ZIP de la producător și alege modelul afișat.
5. Revino la **Imprimante**, selectează coada nouă și trimite o pagină de test. Pe **Acest PC**, comanda este transmisă prin funcția nativă de imprimare Windows. Poți verifica lucrarea în coadă.

Pentru imprimante partajate, alege **Imprimantă partajată de un calculator**, apoi indică gazda. Dacă gazda publică o singură coadă, PrintControl o selectează automat. Calculatorul destinatar trebuie să poată accesa partajarea prin rețea.

## Compilare pe Windows

Instalează [.NET SDK 8 x64](https://dotnet.microsoft.com/en-us/download/dotnet/8.0) sau un SDK mai nou care poate compila `net8.0-windows`. Din directorul repository-ului, rulează în PowerShell:

```powershell
dotnet build .\Desktop\Desktop.csproj -c Release
.\Publica-Operator.ps1 -OutputFolder .\out -SkipDesktopShortcut
```

Scriptul creează executabilul portabil și arhiva operatorului în `out`. Fără `-SkipDesktopShortcut`, scriptul actualizează scurtătura PrintControl de pe desktop.
