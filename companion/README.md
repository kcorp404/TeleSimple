# TeleSimple Companion preview for Windows x64

## Start and link

1. Quit TeleSimple from the system tray. Extract the entire ZIP to a new folder and run TeleSimple.exe. The title bar says **TeleSimple · Companion preview**.
2. Open a WhatsApp chat. Choose **⋯ → Scheduled messages & companion → Link phone**.
3. On the same phone, open WhatsApp → Linked devices → Link a device. Scan the QR on your PC. The companion registers as Chrome on Linux. Only scan a code you requested. The companion can receive and send messages as a linked device.
4. Type a text message, right-click Send and select **Schedule via companion → Choose time**. Verify the chat, local time and text before confirming. Normal Send and Enter still send immediately.
5. Wait for the scheduled confirmation. You may then quit TeleSimple or let Windows sleep. Use the chat’s **Scheduled messages & companion** menu to check status or cancel a queued message. Refresh to see changes.

The application runs without installation. It intentionally opens the installed Windows account profile in %LOCALAPPDATA%\TeleSimple. Both versions share history and settings. Do not add portable.txt or run them together. The ZIP contains no account or companion secrets. The cloud connection uses the local Google Cloud CLI sign-in and a separate per-user configuration in %LOCALAPPDATA%\TeleSimpleCompanion. Copying the ZIP to another PC does not transfer access.

## Limits and recovery

- One linked WhatsApp account per companion. Standalone text up to 4,096 characters. No attachments, replies, edits, recurring schedules or automatic link previews.
- The server stores the selected instant in UTC. The displayed time follows the PC time zone. Ambiguous or nonexistent daylight-saving times are rejected.
- If the companion reconnects within 15 minutes of the scheduled time it can send late. After that the job expires. **Sent** means WhatsApp returned a message ID, not that the recipient read it. Check your phone for **unknown** or **failed** outcomes before rescheduling. The companion does not retry a send after an ambiguous failure.
- If scheduling confirmation is lost, check the list before trying again. Cancellation works only while queued. Sent text is cleared on acknowledgement. Job records are removed approximately 24 hours after their due time.
- Cancelling a job removes it from the active queue. Unlinking the Linux device in WhatsApp stops sending but does not cancel the queue. Cancel queued jobs before unlinking or changing devices. To stop the service entirely, stop the companion VM in Compute Engine.
- If Google Cloud access expires, sign back into Google Cloud CLI with the deployment account. To restore the standard client, quit the preview and start the installed application. Existing cloud jobs still run.

## Privacy

The service is a WhatsApp endpoint. It must decrypt queued text to send it. A privileged administrator of the live VM can access the session and messages. The scheduler does not archive incoming conversations. The dedicated VM has no attached Google service account. Its firewall restricts SSH and the scheduler to Google IAP. The desktop also verifies a pinned TLS 1.3 certificate and authenticates with a random token protected by Windows DPAPI. The VM holds only its digest. A TPM-unlocked LUKS volume stores the session and queue, with additional AES-GCM encryption on queued payloads.

This experimental service depends on one VM. No recovery key or redundant sender is provided. Losing access to the TPM or changing Secure Boot policy can require relinking and recreating pending schedules. The VM and retained cloud resources can incur charges.
