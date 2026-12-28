# Use a driver package from Google Drive

[English guide index](README.md) · [Română](../../GHID-DRIVE-PRIVAT.md)

PrintControl can list the printer models in an INF or ZIP driver package.

- For a ZIP with a Google Drive link, choose **Google Drive link**, enter the file link, and read the models.
- With Google Drive for desktop, choose a ZIP or INF file from your PC or synced drive in File Explorer.
- For app-based authorization, use a **Desktop app** OAuth client in your own Google Cloud project with the Google Drive API enabled. If the OAuth app is in testing, add your account as a test user. Authorize and select the package from PrintControl.

If Drive rejects the download, check the file permissions and the Google account used for authorization. Keep the OAuth client file on your computer. [Google OAuth for desktop apps](https://developers.google.com/identity/protocols/oauth2/native-app)
