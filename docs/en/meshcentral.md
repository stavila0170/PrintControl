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

## Continuous monitoring with the kit

In **Printers**, select a connected Mesh computer and a printer, then click the clock beside Diagnostics. Choose **Enable monitoring** and check the computer name before confirming. Enable once per computer for all local queues visible to the monitor. For a shared printer, enable it on the print host. Connections in a user profile may be invisible to the monitor.

This requires administrative Mesh access and kit 1.8.7 in `C:\Program Files\Print Control\Transport`. PrintControl adds the module in `StatusMonitor` and uses the existing runtime. The visible `PrintControl-PrinterStatus` scheduled task runs at low priority as Local Service at Windows startup. **Stop monitoring** stops and unregisters the task, retaining the files and history.

The module waits for Spooler notifications without polling Mesh. It stores the queue name, status, observation time and the print job details described below in `StatusMonitor\Data\history.json`. It retains the most recent changes up to 200 per queue, 800 per computer and 80 KiB total. Reporting depends on the driver. Brief changes and events before activation or while Windows or the Spooler is down may be missed.

At launch, PrintControl imports history with the inventory of previously read online computers using saved credentials. Offline computers sync on the next successful inventory read. Within a session the journal is sent again only after a change. The operator keeps up to 200 states per printer and merges repeated imports.

### USB refresh in 1.8.74

Open USB devices to monitor the selected computer in either view. Windows notifications trigger local updates. Mesh checks run five seconds after the previous response while the window is visible and not minimized. Checks appear in Mesh events. The last check time appears above the search box.

From 1.8.75, selection and action buttons follow the device ID even when switching views. For a token, select the device under its hub. If a check fails, the last inventory remains visible with actions disabled until verified. Only reads are retried.

### Restart Port in 1.8.73

Under USB devices, select the device beneath its hub. A single search match is selected automatically. Choose **Restart Port** to request a USB port cycle on the selected PC, including through Mesh. Administrator access is required on that computer. PrintControl checks the hub, port and device driver key and looks for the device after reconnection. A hub can refuse the [Windows request](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/usbioctl/ni-usbioctl-ioctl_usb_hub_cycle_port). Electrical power loss is not guaranteed.

Supported USB smart card readers include WUDFRd readers. Finish signing and check session lock policies before disconnecting a reader. Hubs and unverified ports cannot be cycled. Disabled controls are gray. A device must be disabled before it can be enabled.

### USB tree in 1.8.72

Select a connected computer, open **USB devices** and select a device in the tree to view its details. Right-click for available actions or to copy the details. Clear **Tree view** for the table. Mesh uses Run Commands on the selected agent and requires administrative rights for changes. The USB tool does not require an update to the print monitor. Device restart does not perform a USB port power cycle.

### USB devices in 1.8.71

Select a local PC or an active Mesh or WinRM connection, then open **USB devices**. Refresh after attaching or removing a device. Search by port, name, service, VID or PID. Windows may report multiple interfaces per device. Hub numbers refer to the current inventory. Free logical ports can include internal connections. A hub that cannot be read may have additional ports.

Administrators can disable, enable or restart supported printer, scanner, camera, audio, serial and portable device interfaces after confirmation. This changes Windows device state. It does not switch electrical power. Hubs, input, network and mass storage devices are view only. Check for active work before changing a device. PnPUtil device actions require Windows 10 version 2004 or later.

### Automatic monitor updates in 1.8.70

Under **Connections**, select **Automatically update active Mesh monitors** and confirm once. While PrintControl is open, it checks online computers from complete lists across all saved portals with saved credentials. It checks one computer at a time, picks up offline computers when they return and retries failed checks after 15 minutes. Hover over the counters to see which computers need attention. Clearing the checkbox stops subsequent checks. An update already sent can finish.

Only active monitors v1–v3 in the standard kit folder are upgraded to v4. Existing history stays in place. The update enables PrintService/Operational and may record sensitive document titles. Computers without a monitor and stopped or disabled monitors are skipped.

### Print jobs in 1.8.69

If monitoring was enabled in an earlier version, choose **Printer status history → Update monitor** once per computer. The existing 1.8.7 kit and history stay in place. On a new computer, choose **Enable monitoring**. On the operator PC, PrintControl listens for local Windows notifications while open.

**Printing** appears when Windows signals printing. Queued jobs alone do not trigger it. On Mesh computers, recording happens locally. The display updates at the next inventory read. While the **Printers** page is visible, PrintControl checks the selected remote computer every 2 seconds. It skips a check if the previous one is still running. Switching pages or minimizing the window pauses these checks. **This PC** keeps its 3-second interval and **All computers** keeps its 10-second interval. Connecting through Mesh, selecting a Mesh computer or refreshing it manually allows up to 15 seconds for the inventory to arrive.

PrintControl monitors new Windows PrintService/Operational events (307) alongside the print queue. This covers jobs from Word, browsers and other applications even if the queue notification was missed. Matching reports update one job. If Windows reports only completion, the time shown is the completion time and the duration is unavailable. Titles and page counts depend on Windows. No document contents or browser history are read. If neither source reports the job, PrintControl cannot reconstruct it.

Opening local history enables the log if permitted. On Mesh computers, updating or enabling the monitor enables the log after confirmation. Windows keeps the log enabled after monitoring stops. Check that both Spooler and PrintService (307) appear in history before testing. The monitor records new events only.

Each time you request a test page from PrintControl, the operator PC saves a **Test page · PrintControl** entry. **Test requested** changes to **Test sent** if the command was accepted or **Test unconfirmed** if it failed. The result is visible for 5 seconds when the queue is ready. Windows job details appear separately when available. An accepted command does not confirm physical output. No kit reinstall is required.

**Printing completed** appears in green for 5 seconds in the **Status** column and printer details when Windows confirms a job and the queue returns to **Ready**. This includes jobs that start and finish between refreshes. A new print job or an error takes priority. Windows confirmation does not guarantee physical output.

Mesh computers require active job monitoring from 1.8.64 or later. The message appears once PrintControl receives confirmation. Importing history on the first read or after a gap of more than 30 seconds does not trigger messages. An existing kit and active job monitor do not need to be reinstalled.

A job's time is its observed start. Duration runs until reported completion or departure from the queue. **≤** marks jobs already underway when observed, with no duration shown. **Pages printed** uses the Windows counter. **—** means data is unavailable. **Sent to printer** and **Completion unconfirmed** do not confirm physical output. The journal includes the job ID.

The **Document / web page** column after **Pages printed** shows the job title supplied by the application or browser. Hover over a cell to read a long title. Some apps send a generic name. Older jobs and jobs without a title show **—**. PrintControl does not read document contents or browser history.

Titles may contain sensitive information. The updated monitor saves them for all queues on that computer and imports them into PrintControl history through Mesh. Enable this feature only where you have permission to record titles.
