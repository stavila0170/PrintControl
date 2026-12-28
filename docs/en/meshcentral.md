# Connect through MeshCentral

[English guide index](README.md) · [Română](../../GHID-PORTAL.md)

Use a portal you already have access to. Your account needs permission to view the device and run commands. The server and agent must return command output to PrintControl.

1. Install the [transport kit](transport.md) on the managed computer. The default path there is `C:\Program Files\Print Control\Transport`.
2. In PrintControl, open **Connections → Connect through portal**. Enter the HTTPS portal or device URL and the account or token credentials. Enter a two-factor code if the portal asks for one.
3. Refresh the Mesh device list and choose the computer. If you entered a device URL, check the displayed name.
4. Read the inventory. If you installed the kit in a different folder, enter that path in the connection dialog.

With **Remember username and password for this portal** checked, a successful device list refresh saves the credentials in Windows Credential Manager on the operator PC. The hint below the password field confirms that the saved password is available. Leave the field blank to reuse it. If sign-in uses a two-factor code, PrintControl remembers the username. You can remove the saved credentials from the same dialog.

## Install the kit with browser SSO

If the portal uses your organization's browser sign-in, open **Install kit through Mesh** for the target computer and choose **Copy and open Terminal**. Sign in on your organization's official page and run the copied command in the selected computer's PowerShell terminal. You need Terminal access and permission to install on that computer.

For `PC-AUTH-CREDENTIALS`, **Update Mesh sign-in details** takes you back to the connection form and keeps the archive link. For direct installation, use credentials MeshCentral accepts for apps or the username and password of a portal-issued login token when available. [MeshCentral documentation](https://docs.meshcentral.com/meshctrl/)

During direct installation, the dialog shows the current stage, the elapsed time, and the Mesh reply deadline. When the portal forwards the agent's messages, it also shows how much the destination computer downloaded and the time since the last reported increase. The percentage is available when Drive reports the archive size. If it times out, check the kit status on the selected computer before retrying.

## Connect a shared queue

Select the host and share the printer from its details pane. On the destination computer, open **Install**, choose the shared-printer option, and enter the host. If the connection appears as registered, try activating it for the signed-in user. The access check can help identify the step that fails. MeshCentral provides the management connection. Windows still needs direct network access to the printer share.

## If inventory is unavailable

Check that the device is online and that your account can use **Run Commands** on it. Confirm the kit path on the managed PC, then reconnect or refresh from PrintControl.
