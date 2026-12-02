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
