# Alegerea unui driver din Google Drive

În partea **Instalare**, PrintControl poate citi modelele disponibile într-un pachet INF sau ZIP.

- Pentru un ZIP accesibil prin link, alege **Link Google Drive**, introdu linkul fișierului și apasă **Citește modelele**.
- Dacă folosești Google Drive pentru desktop, alege **Fișier ZIP sau INF din PC / Drive sincronizat** și selectează pachetul din Explorer.
- Pentru autorizare din aplicație, folosește datele unui client OAuth de tip **Desktop app** din propriul proiect Google Cloud, cu Google Drive API activ. Când aplicația OAuth este în testare, contul trebuie să figureze în lista utilizatorilor de test. Selectează pachetul autorizat prin dialogul Drive.

Dacă Drive refuză descărcarea, verifică permisiunea pentru fișier și contul Google folosit la autorizare. Păstrează local fișierul de configurare OAuth. [Configurare OAuth pentru aplicații desktop](https://developers.google.com/identity/protocols/oauth2/native-app)
