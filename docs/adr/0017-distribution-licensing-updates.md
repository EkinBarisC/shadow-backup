# 0017. Distribution, licensing, signing and updates

- Status: Accepted
- Date: 2026-12-02

## Context

MSIX can register services, but only with restricted capabilities (`packagedServices`, `localSystemServices`) and a certificate that the target machine trusts. The Store generally refuses those capabilities, and self-signed certificates make for a poor install experience.

Azure Artifact Signing (formerly Trusted Signing) is not available to individuals or organizations in Turkey.

## Decision

- **Installer:** an MSI built with **WiX v7** (`WixToolset.Sdk`). It:
  - Installs per-machine to Program Files.
  - Installs and controls the service with `ServiceInstall`/`ServiceControl`.
  - Creates the "Shadow Backup Users" group and adds the installing user.
  - Uses MajorUpgrade with a stable UpgradeCode.

  WiX's Open Source Maintenance Fee applies only to users who earn revenue with it. If the project is ever monetized, this choice needs revisiting; Inno Setup is the fallback.
- **Channels:** GitHub Releases is the primary channel. **winget** is secondary (machine scope, elevation required).
- **License:** **MIT**.
- **Signing:**
  - The first releases are unsigned.
  - After that, apply to **SignPath Foundation** for free open-source code signing.
  - CI is built from day one to meet SignPath's requirements: verifiable GitHub Actions builds, MFA, approval per release, and published signing and privacy policies.
- **Updates:**
  - The service checks GitHub Releases and the GUI offers the update. When the user confirms, an elevated `msiexec` major upgrade runs.
  - Silent, service-driven updates are allowed **only once releases are signed**. The service must first verify the downloaded MSI's Authenticode signature against the pinned publisher.
  - Velopack was rejected because it does not support Windows services.
- **Monetization:** none for now. The goal is real users and an open repository. MIT keeps hosted storage or a business edition possible later, as a separate decision.

## Consequences

- SmartScreen will warn on early, unsigned releases. The README explains why.
- SignPath certificates show "SignPath Foundation" as the publisher, not the author.

## Amendment (2026-12-08): as built in M4

What v1.0 ships, where it adds to or settles the decision above.

- **Self-contained publishes.** The service, the app and the CLI are each published self-contained for `win-x64` and
  `win-arm64` (not trimmed: EF Core and gRPC use reflection), each into its own folder of `Program Files\Shadow Backup`
  (`Service`, `App`, `CLI`); the app carries its Windows App SDK. Nothing has to be installed first, and the three never
  share a runtime. The duplicated runtime files are stored once in the MSI's cabinet. One MSI per architecture, built
  and tested natively on x64 and ARM64; one stable UpgradeCode for both.
- **Update now downloads into the service's state folder.** The service downloads the offered MSI into
  `%ProgramData%\ShadowBackup\Updates` (SYSTEM and Administrators full control, Users read only), verifies its SHA-256
  against the release's `SHA256SUMS`, deletes it on a mismatch and keeps only the newest verified file. The app then
  starts `msiexec /i <that file> /l*v <log in the same folder>` elevated (`ShellExecute` `runas`) with the MSI's normal
  UI. Because users cannot write that folder, nothing running as the user can swap the file between verification and
  msiexec. A cancelled UAC prompt changes nothing.
- **Sign-in: a machine `Run` value with per-user `StartupApproved`.** The MSI writes one machine-wide
  `HKLM\...\CurrentVersion\Run` value, `ShadowBackup` = `"<App>\ShadowBackup.exe" --tray`, so the tray app starts at
  every user's sign-in, and removes it on uninstall. The app's "Start at sign-in" switch, when the app runs installed,
  turns it off or on for the current user only through their own `HKCU\...\Explorer\StartupApproved\Run` value of the
  same name (as Task Manager's Startup page does), which needs no elevation and which the MSI never touches, so the
  choice survives upgrades. A development build keeps the per-user `Run` value; an installed app removes a stale
  per-user one.
- **The update-check setting and the MSI property.** `update_check_enabled` (on by default) is a service setting only
  an administrator changes (Settings → Updates, or `shadow-backup service update-check on|off`); while it is off the
  service makes no requests at all. `UPDATECHECK=0` on a first install leaves a one-off value
  (`HKLM\SOFTWARE\Shadow Backup`, `UpdateCheck = 0`) that the service applies and deletes as it first starts, before
  it could check. An upgrade, with or without the property, keeps what the PC had.
- **Kept on uninstall.** "Shadow Backup Users" and its members are kept on uninstall and upgrade (other accounts may be
  members, and a reinstall finds them as they were), as are the state folder (database, index cache, stored keys,
  logs, the Updates folder) and the repositories. A reinstall picks up where the user left off; the README says how to
  remove them by hand.
- **Releases** are built by the release workflow from a `vX.Y.Z` tag reachable from `main`, published after the
  maintainer's approval in the `release` environment, with `SHA256SUMS` and a build provenance attestation per file.
  The workflow generates and validates the winget manifest (`EkinBarisC.ShadowBackup`); submitting it to winget-pkgs is
  a manual step of the release checklist.
