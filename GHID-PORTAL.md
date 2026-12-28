# Conectarea prin MeshCentral

Folosește un portal la care ai deja acces. Contul trebuie să poată vedea stația și să ruleze comenzi, iar serverul și agentul trebuie să poată returna rezultatele către PrintControl.

1. Instalează [kitul de transport](README-TRANSPORT.md) pe stația administrată. Calea implicită pentru kit este `C:\Program Files\Print Control\Transport` pe acea stație.
2. În PrintControl, deschide **Conexiuni → Conectează prin portal**. Introdu adresa HTTPS a portalului ori linkul fișei calculatorului, apoi datele contului sau ale tokenului. Completează codul în doi pași dacă portalul îl cere.
3. Apasă **Actualizează lista Mesh** și alege calculatorul. Dacă l-ai indicat prin linkul fișei, verifică numele stației.
4. Apasă **Citește inventarul**. Dacă kitul se află în alt folder, corectează calea din dialog.

Opțiunea **Reține datele de acces pentru acest portal** folosește Windows Credential Manager pe calculatorul operatorului. Poți elimina acreditarea din același dialog. Pentru autentificările care cer un cod în doi pași, poate fi necesară reconectarea interactivă.

## Imprimantă partajată

1. Alege stația gazdă. Selectează imprimanta și folosește **Partajează imprimanta**.
2. Pe stația destinatară, mergi la **Instalare → Imprimantă partajată de un calculator** și indică gazda.
3. Dacă apare **Conexiune înregistrată**, încearcă **Activează pentru utilizatorul conectat**. Opțiunea **Verifică accesul la imprimantă** poate indica unde se oprește conectarea.

Accesul la un calculator prin MeshCentral permite administrarea acestuia. Imprimarea printr-o coadă partajată folosește conexiunea Windows dintre destinatar și gazdă.

## Inventar indisponibil

- Verifică dispozitivul în portal și confirmă că agentul este online.
- Verifică dacă propriul cont poate folosi **Run Commands** pe dispozitivul selectat.
- Confirmă calea kitului pe calculatorul administrat, apoi folosește **Reconectează** sau **Reîmprospătează**.
