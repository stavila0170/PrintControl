# PrintControl

[Read in English](docs/en/README.md)

PrintControl este o aplicație portabilă pentru administrarea imprimantelor în Windows. Interfața este disponibilă în română și engleză și permite gestionarea imprimantelor locale și a stațiilor la care ai acces administrativ.

[**Descarcă PrintControl.exe pentru Windows x64**](https://github.com/stavila0170/PrintControl/releases/latest/download/PrintControl.exe) · [Versiuni anterioare](https://github.com/stavila0170/PrintControl/releases) · [Instalare și compilare](GHID-INSTALARE.md)

## Ce poți face

- Vezi imprimantele, porturile, utilizatorii activi și lucrările din coada de imprimare.
- Instalezi imprimante USB, de rețea și imprimante partajate. Poți alege un driver instalat, un fișier INF, o arhivă ZIP sau căutarea automată când modelul are un pachet compatibil disponibil.
- Trimiți o pagină de test, întrerupi și reiei o coadă, diagnostichezi conectarea sau repornești serviciul Print Spooler.
- Pregătești eliminarea unei imprimante și verifici ce elemente Windows pot fi curățate. Acțiunile disponibile depind de tipul cozii, conexiune și permisiuni.
- Administrezi stații printr-un portal MeshCentral compatibil, printr-un terminal existent sau prin [transportul LAN](README-TRANSPORT.md).

## Pornire rapidă

1. Descarcă și deschide `PrintControl.exe` pe Windows x64. Executabilul include .NET Desktop Runtime 8. Poți folosi și [descărcarea din Google Drive](https://is.gd/printcontrol_x64).
2. Alege **Acest PC** pentru imprimantele calculatorului curent. **Conexiuni → Explorează cu date demonstrative** deschide inventarul demonstrativ.
3. Pentru instalare, curățare și repornirea serviciului, folosește **Conexiuni → Pornește ca administrator** dacă Windows cere elevare.

În lista **Limba aplicației** din bara laterală, selectează **Română** sau **English**, marcate cu steaguri. Mesajul și butoanele apar în limba aleasă. Alege **Repornește acum** sau **Mai târziu**. Dacă amâni, limba se aplică la următoarea pornire.

## Documentație

| Subiect | Ghid |
| --- | --- |
| Cerințe, instalare USB și compilare | [Instalare](GHID-INSTALARE.md) |
| Inventar și imprimante partajate pe stații administrate | [MeshCentral](GHID-PORTAL.md) |
| Pachete INF sau ZIP dintr-un cont propriu | [Drivere din Google Drive](GHID-DRIVE-PRIVAT.md) |
| Meniu pentru sesiuni de terminal | [Terminal](GHID-TERMINAL.md) |
| Agent, releu și structură a kitului | [Transport](README-TRANSPORT.md) |

Sursele sunt organizate în `Desktop` pentru aplicația WPF, `Core` pentru operațiile Windows și protocol, `Terminal` pentru meniul din consolă și `Transport` pentru agent și releu.

## Raportează o problemă

Deschide un [Issue](../../issues/new) cu versiunea PrintControl, versiunea Windows, modelul imprimantei, metoda de conectare și pașii de reproducere. Elimină din capturi și jurnale parolele, tokenurile, datele utilizatorilor și linkurile private.

## Licențiere

Sursele sunt publice pentru consultare. Licența proiectului rămâne de stabilit.
