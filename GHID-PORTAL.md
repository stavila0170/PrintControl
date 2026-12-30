# Conectarea prin MeshCentral

Folosește un portal la care ai deja acces. Contul trebuie să poată vedea stația și să ruleze comenzi, iar serverul și agentul trebuie să poată returna rezultatele către PrintControl.

1. Instalează [kitul de transport](README-TRANSPORT.md) pe stația administrată. Calea implicită pentru kit este `C:\Program Files\Print Control\Transport` pe acea stație.
2. În PrintControl, deschide **Conexiuni → Conectează prin portal**. Introdu adresa HTTPS a portalului ori linkul fișei calculatorului, apoi datele contului sau ale tokenului. Completează codul în doi pași dacă portalul îl cere.
3. Apasă **Actualizează lista Mesh** și alege calculatorul. Dacă l-ai indicat prin linkul fișei, verifică numele stației.
4. Apasă **Citește inventarul**. Dacă kitul se află în alt folder, corectează calea din dialog.

Cu **Reține utilizatorul și parola pentru acest portal** bifat, o actualizare reușită a listei salvează datele în Managerul de acreditări Windows de pe calculatorul operatorului. Mesajul de sub câmp confirmă parola disponibilă. Lasă câmpul gol pentru a o folosi la reconectare. Dacă autentificarea folosește un cod în doi pași, PrintControl reține utilizatorul. Poți elimina acreditarea din același dialog.

## Instalarea kitului cu autentificare SSO

Dacă portalul folosește autentificarea organizației în browser, deschide **Instalează kitul prin Mesh** pentru stația aleasă și apasă **Copiază și deschide Terminalul**. Autentifică-te în pagina oficială a organizației și rulează comanda copiată în Terminalul PowerShell al stației. Este necesar acces la Terminal și dreptul de instalare pe stație.

La `PC-AUTH-CREDENTIALS`, opțiunea **Actualizează datele de acces Mesh** revine la formularul stației și păstrează linkul arhivei. Pentru instalare directă folosește datele pe care MeshCentral le acceptă pentru aplicații sau perechea unui token emis de portal, dacă această opțiune este disponibilă. [Documentația MeshCentral](https://docs.meshcentral.com/meshctrl/)

În timpul instalării directe, dialogul afișează etapa curentă, timpul scurs și limita de răspuns Mesh. Când portalul retransmite mesajele agentului, dialogul arată cât s-a descărcat pe stație și timpul de la ultima creștere raportată. Procentul este disponibil când Drive comunică dimensiunea arhivei. Dacă timpul de așteptare expiră, verifică starea kitului pe stație înainte să reîncerci.

## Imprimantă partajată

1. Alege stația gazdă. Selectează imprimanta și folosește **Partajează imprimanta**.
2. Pe stația destinatară, mergi la **Instalare → Imprimantă partajată de un calculator** și indică gazda.
3. Dacă apare **Conexiune înregistrată**, încearcă **Activează pentru utilizatorul conectat**. Opțiunea **Verifică accesul la imprimantă** poate indica unde se oprește conectarea.

Accesul la un calculator prin MeshCentral permite administrarea acestuia. Imprimarea printr-o coadă partajată folosește conexiunea Windows dintre destinatar și gazdă.

## Inventar indisponibil

- Verifică dispozitivul în portal și confirmă că agentul este online.
- Verifică dacă propriul cont poate folosi **Run Commands** pe dispozitivul selectat.
- Confirmă calea kitului pe calculatorul administrat, apoi folosește **Reconectează** sau **Reîmprospătează**.

## Monitorizare continuă prin kit

În **Imprimante**, alege o stație Mesh conectată, selectează o imprimantă și apasă ceasul de lângă **Diagnostic**. Alege **Activează monitorizarea** și verifică numele stației înainte de confirmare. Activarea se face o singură dată pe stație și acoperă toate cozile locale vizibile monitorului. Pentru o imprimantă partajată, activează pe gazda care deține coada. Conexiunile din profilul unui utilizator pot fi invizibile monitorului.

Este necesar acces administrativ prin Mesh și kitul standard 1.8.7 în `C:\Program Files\Print Control\Transport`. PrintControl adaugă modulul în `StatusMonitor` folosind runtime-ul existent. Sarcina vizibilă `PrintControl-PrinterStatus` rulează cu prioritate redusă sub Local Service și pornește la pornirea Windows. **Oprește monitorizarea** oprește și elimină sarcina. Modulul și istoricul rămân pe disc.

Modulul așteaptă notificări de la Spooler fără interogări periodice prin Mesh. În `StatusMonitor\Data\history.json` salvează numele cozii, starea, ora și datele de imprimare descrise mai jos. Limitele sunt 200 de stări pe coadă, 800 pe stație și 80 KiB în total. Se păstrează cele mai recente. Raportarea depinde de driver. Schimbările foarte scurte, cele dinaintea activării și cele din perioadele când PC-ul sau Spoolerul este oprit pot lipsi.

La deschidere, PrintControl importă istoricul odată cu inventarul stațiilor online deja citite, dacă există date de acces salvate. Pentru o stație offline, importul se face la următoarea citire reușită. În aceeași sesiune, jurnalul este retrimis numai dacă s-a schimbat. Operatorul păstrează până la 200 de stări per imprimantă, fără dublarea tranzițiilor la reimport.

### Actualizare USB în 1.8.74

Deschide Dispozitive USB. Lista și arborele urmăresc schimbările pe stația selectată. Local, notificările Windows declanșează recitirea. Prin Mesh se trimite o verificare la 5 secunde după răspunsul anterior, doar cât fereastra este vizibilă și nu este minimizată. Verificările apar în jurnalul Mesh. Ora ultimei verificări apare deasupra căutării.

Din 1.8.75, selecția și butoanele se sincronizează după ID inclusiv la schimbarea vizualizării. Pentru un token selectează dispozitivul de sub hub. La o eroare lista rămâne vizibilă, iar comenzile sunt suspendate dacă inventarul nu mai poate fi verificat. Se repetă doar citirea.

### Repornirea portului USB în 1.8.73

În Dispozitive USB, selectează dispozitivul de sub hub. Un rezultat unic se selectează automat. Alege **Repornește portul** pentru a cere deconectarea și reconectarea prin hub pe PC-ul selectat, inclusiv prin Mesh. Sunt necesare drepturi de administrator pe acel PC. PrintControl verifică hubul, portul și cheia driverului, apoi caută dispozitivul după reconectare. Hubul poate refuza [cererea Windows](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/usbioctl/ni-usbioctl-ioctl_usb_hub_cycle_port). Întreruperea alimentării electrice nu este garantată.

Sunt acceptate și cititoarele USB de carduri inteligente cu WUDFRd. Termină semnarea și verifică politica de blocare a sesiunii înainte de deconectarea unui cititor. Huburile și porturile neconfirmate sunt protejate. Comenzile inactive sunt gri. Pornește se activează pentru un dispozitiv dezactivat.

### Arbore USB în 1.8.72

Selectează stația conectată, deschide **Dispozitive USB** și alege un dispozitiv din arbore pentru detalii. Clic dreapta afișează acțiunile disponibile și permite copierea detaliilor. Debifează **Vizualizare în arbore** pentru tabel. Prin Mesh se folosește Run Commands pe agentul selectat. Modificările necesită drepturi de administrator pe stație. Instrumentul USB nu necesită actualizarea monitorului de imprimare. Repornirea dispozitivului nu întrerupe alimentarea portului.

### Dispozitive USB în 1.8.71

Alege acest PC sau o conexiune activă Mesh ori WinRM, apoi deschide **Dispozitive USB**. Apasă **Reîmprospătează** după conectare sau deconectare. Poți căuta după port, nume, serviciu, VID sau PID. Windows poate afișa mai multe interfețe pentru același dispozitiv. Numerele huburilor sunt valabile pentru inventarul curent. Porturile logice libere pot include conexiuni interne. Huburile necitite pot avea porturi suplimentare.

Cu drepturi de administrator poți dezactiva, reactiva sau reporni interfețe compatibile de imprimantă, scaner, cameră, audio, port serial sau dispozitiv portabil. Acțiunea necesită confirmare și schimbă starea dispozitivului în Windows, fără a comuta alimentarea electrică. Huburile, perifericele de intrare, adaptoarele de rețea și unitățile de stocare sunt doar pentru vizualizare. Verifică lucrările în curs înainte de intervenție. Comenzile PnPUtil necesită Windows 10 versiunea 2004 sau o versiune ulterioară.

### Actualizarea automată a monitoarelor în 1.8.70

În **Conexiuni**, bifează **Actualizează automat monitoarele active din Mesh** și confirmă o dată. Cât timp PrintControl este deschis, verifică pe rând calculatoarele online din listele complete ale tuturor portalurilor cu date de acces salvate. Stațiile offline sunt verificate când reapar online. Verificările eșuate se reiau după 15 minute. Ține cursorul peste contoare pentru a vedea stațiile care necesită atenție. Debifarea oprește verificările următoare. O actualizare deja trimisă se poate încheia.

Se actualizează la v4 doar monitoarele active v1–v3 din folderul standard al kitului. Se păstrează istoricul. Actualizarea activează PrintService/Operational și poate înregistra titluri de documente sensibile. Stațiile fără monitor și monitoarele oprite sau dezactivate sunt omise.

### Lucrări de imprimare în 1.8.69

Dacă ai activat monitorizarea într-o versiune anterioară, alege **Istoric → Actualizează monitorul** o dată pe stație. Kitul 1.8.7 și istoricul existent rămân pe loc. Pe o stație nouă, folosește **Activează monitorizarea**. Pe calculatorul operatorului, aplicația ascultă notificările Windows cât timp este deschisă.

**Se imprimă** apare la semnalul de imprimare. O lucrare care doar așteaptă în coadă nu este suficientă. Pe stațiile Mesh monitorul înregistrează local, iar afișarea se actualizează la următoarea citire. Cât timp pagina **Imprimante** este vizibilă, PrintControl verifică stația remote selectată la fiecare 2 secunde. Dacă încă așteaptă răspunsul, sare peste următoarea verificare. La minimizare sau la schimbarea paginii, verificările periodice se opresc. **Acest PC** păstrează intervalul de 3 secunde, iar **Toate calculatoarele** pe cel de 10 secunde. La conectare, la selectarea stației și la reîmprospătarea manuală prin Mesh, limita de așteptare este de 15 secunde.

PrintControl urmărește evenimentele noi 307 din PrintService/Operational împreună cu notificările cozii. Astfel poate înregistra lucrări din Word, browser sau alte aplicații chiar și când a ratat notificarea din coadă. Rapoartele pentru aceeași lucrare se reunesc. Dacă Windows transmite doar finalizarea, vezi ora finalizării și „—” la durată. Titlul și numărul de pagini depind de Windows. PrintControl nu citește conținutul documentelor sau istoricul browserului. Dacă ambele surse lipsesc, lucrarea nu poate fi reconstituită.

La deschiderea istoricului local, aplicația activează jurnalul dacă are permisiuni. Pe stațiile Mesh, activarea sau actualizarea monitorului pornește jurnalul după confirmare. Windows păstrează jurnalul activ și după oprirea monitorului. Înainte de probă, verifică dacă istoricul indică atât Spooler, cât și PrintService (307). Monitorul preia doar evenimente noi.

Când apeși **Printează pagină de test** în PrintControl, istoricul de pe PC-ul operatorului adaugă o singură înregistrare **Pagină de test · PrintControl** pentru fiecare apăsare. **Test solicitat** devine **Test trimis** dacă operația a fost acceptată sau **Test neconfirmat** dacă a apărut o eroare. Pe o coadă disponibilă, rezultatul se vede timp de 5 secunde. Dacă Windows raportează lucrarea, o vezi separat cu datele disponibile. O comandă acceptată nu confirmă imprimarea fizică. Nu este necesară reinstalarea kitului.

**Imprimare finalizată** apare cu verde timp de 5 secunde în coloana **Stare** și în detaliile imprimantei când Windows confirmă lucrarea și coada revine la **Gata**. Mesajul poate apărea și pentru o lucrare începută și terminată între două citiri. O nouă imprimare sau o eroare are prioritate. Confirmarea provine din Windows și nu garantează ieșirea fizică a hârtiei.

Pe stațiile Mesh este necesar monitorul de lucrări activ din 1.8.64 sau o versiune ulterioară. Mesajul apare după primirea confirmării pe calculatorul operatorului. Istoricul importat la prima citire sau după o pauză de peste 30 de secunde nu declanșează mesaje. Kitul și monitorul de lucrări deja activ nu necesită reinstalare.

În **Istoric**, ora lucrării indică începutul observat. Durata acoperă intervalul până la terminarea raportată sau ieșirea din coadă. **≤** marchează lucrările observate după începere, pentru care durata lipsește. **Pagini imprimate** provine din contorul Windows. **—** indică informații indisponibile. **Trimisă imprimantei** și **Final neconfirmat** nu confirmă imprimarea fizică. Jurnalul include ID-ul lucrării.

După **Pagini imprimate**, coloana **Document / pagină web** arată titlul pe care aplicația sau browserul îl trimite la imprimare. Ține cursorul pe celulă pentru a citi un titlu lung. Unele aplicații trimit un nume generic. Dacă titlul lipsește sau lucrarea este dintr-o versiune mai veche, apare **—**. PrintControl nu citește conținutul documentelor sau istoricul browserului.

Titlurile pot conține informații sensibile. Monitorul actualizat le salvează pentru toate cozile stației și le transmite prin Mesh în istoricul operatorului. Activează această funcție doar pe stațiile unde ai permisiunea să înregistrezi titlurile.
