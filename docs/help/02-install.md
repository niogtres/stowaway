# Install

1. Run `Stowaway-<version>-x64.msi` and follow the steps. If Windows says **Windows protected your PC**, see [Unsigned installer](#unsigned-installer) below.
2. Setup asks whether to **Periodically check for updates** (see [Updates](#updates)); it's ticked on a first install, and an update shows what you chose before.
3. The installer adds the **Stowaway** service (it starts automatically with Windows), a Start-menu shortcut, and a tray icon. The tray icon starts when you click **Finish**, and for every user when they sign in.
4. Open **Stowaway** from the Start menu. The first visit may take a few seconds while it looks at what Docker is running.

Everything Stowaway stores (settings, history, logs, certificates and the keys to your backups) lives in `C:\ProgramData\Stowaway`. Only administrators and the service can open that folder.

## Updates

Stowaway asks GitHub for the latest release when it starts and once a day. When there's a newer one, it shows **Stowaway *x.y.z* is available** with what's new, the sidebar shows **Update available** under the version, and the tray icon pops up a notice.

![The update notice: what's new in the release, Install now, and Don't suggest future updates](images/update.png)

- **Install now** (on this computer only) downloads the installer, checks it against the release's checksum, and installs it. Stowaway restarts, which takes a minute or two: backups and restores pause meanwhile, settings and history stay. The page reconnects by itself.
- **Later** puts it off until the next release. **About → Updates** always shows whether one is waiting, and has **Check for updates**.
- **Don't suggest future updates** stops the daily check; Stowaway then never contacts GitHub on its own. Turn it back on under **About → Updates** (**Suggest new versions**). Setup's **Periodically check for updates** is the same setting.

The check sends nothing about this computer: just a request for the latest release. You can also update by running a newer `.msi` yourself; it installs over the old version and keeps everything.

## Unsigned installer

Stowaway's installer isn't code-signed yet, so Windows SmartScreen may stop it with **Windows protected your PC**. Choose **More info**, check that the app is `Stowaway-<version>-x64.msi`, then choose **Run anyway**.

To make sure the file is the one that was released, compare its checksum with the `.sha256` file next to it on the [Releases](https://github.com/niogtres/stowaway/releases) page. In PowerShell:

```powershell
(Get-FileHash .\Stowaway-<version>-x64.msi -Algorithm SHA256).Hash
Get-Content .\Stowaway-<version>-x64.msi.sha256
```

The first value must match the start of the `.sha256` line (letter case doesn't matter). If they don't, delete the file and download it again.

**See also:** [The tray icon](11-tray.md), [Signing in](03-signing-in.md), [Destinations](04-destinations.md), [Backup plans](05-plans.md)
