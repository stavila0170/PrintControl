# PrintControl

[Română](../../README.md)

PrintControl is a portable Windows utility for managing printers on your own PC and on workstations you are authorized to administer. The desktop app is available in English and Romanian.

[**Download PrintControl.exe for Windows x64**](https://github.com/stavila0170/PrintControl/releases/latest/download/PrintControl.exe) · [All releases](https://github.com/stavila0170/PrintControl/releases) · [Install or build](installation.md)

## Features

- View printers, ports, signed-in users, and print jobs.
- Install USB, network, and shared printers. Use an existing driver, supply an INF or ZIP package, or let PrintControl look for a compatible package.
- Print a test page, pause or resume a queue, run diagnostics, and restart the Print Spooler.
- Review the Windows items associated with a printer before removing it.
- Manage workstations through [MeshCentral](meshcentral.md), an existing [terminal session](terminal.md), or the [LAN transport](transport.md).

## Quick start

1. Download and open `PrintControl.exe` on Windows x64. The executable includes .NET Desktop Runtime 8.
2. Choose the local computer to view its printers. The demo in **Connections** lets you explore with sample data.
3. Run as administrator if Windows requires elevation for an installation, removal, or service restart.

Choose **Română** or **English** from the **App language** list in the sidebar. Each option has a flag. The prompt and buttons appear in the selected language. Choose **Restart now** or **Later**. If you choose Later, the new language applies the next time you open PrintControl. Other Windows dialogs and event logs use the languages provided by Windows and the managed computer.

## Guides

| Topic | Guide |
| --- | --- |
| Requirements, printer installation, and building from source | [Installation](installation.md) |
| Managing printers through the portal | [MeshCentral](meshcentral.md) |
| Driver packages from Google Drive | [Google Drive](google-drive.md) |
| The terminal menu and manual command exchange | [Terminal](terminal.md) |
| The managed-PC kit, agent, and relay | [Transport](transport.md) |

The source tree contains `Desktop` for the WPF app, `Core` for Windows printing operations and the protocol, `Terminal` for the console menu, and `Transport` for the agent and relay.

## Report a problem

[Open an issue](https://github.com/stavila0170/PrintControl/issues/new) with the PrintControl and Windows versions, printer model, connection method, and steps to reproduce the problem. Remove passwords, tokens, personal data, and private links from screenshots and logs before attaching them.

## Licensing

The source code is publicly visible. A project license has yet to be selected.
