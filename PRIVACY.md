# Privacy

Shadow Backup has no telemetry. It does not collect usage data, crash reports or analytics, and it has no account,
no server of its own and no advertising. What you back up stays between your PC and the destinations you choose.

## What leaves your PC

- **Your backups, to the destinations you set up.** A repository on an external disk, a NAS or an SMB share receives
  your files' data, always encrypted (AES-256-GCM; see [ADR 0005](docs/adr/0005-encryption-and-key-management.md)).
  Nothing else is sent to them.
- **The update check, to GitHub.** This is the only request Shadow Backup makes on its own. Details below.

Nothing else. The [diagnostics bundle](CONTEXT.md) is a zip saved where you choose; it is never uploaded, and you see
its file list before saving it. Logs stay on the PC.

## The update check

The Shadow Backup service asks this repository's GitHub Releases whether a newer version exists: a few minutes after
it starts and then once a day ([ADR 0017](docs/adr/0017-distribution-licensing-updates.md)).

- **What it requests:** `https://api.github.com/repos/EkinBarisC/shadow-backup/releases/latest`, and then the
  release's `SHA256SUMS` file from GitHub's download servers to confirm the release has an installer for your PC.
- **What it sends:** only `User-Agent: ShadowBackup/<version>` and an `Accept` header. No identifiers, no host name,
  no user or account names, no cookies, no credentials, and nothing about your plans, files or repositories.
- **Who sees it:** GitHub receives the request like any other web request, so it sees your public IP address and the
  version in the user agent. GitHub's own [privacy statement](https://docs.github.com/site-policy/privacy-policies/github-general-privacy-statement)
  applies to that.
- **HTTPS only**, through the PC's WinHTTP proxy settings (`netsh winhttp`).

**Update now** (in the app, when you choose it) downloads that release's MSI from GitHub the same way, checks it
against `SHA256SUMS`, and runs it with your consent (Windows asks for elevation). Opening the release notes opens your
browser at the release's GitHub page.

### Turning it off

When the update check is off, the service makes no requests at all. An administrator can turn it off for the whole PC:

- in the app: **Settings → Updates**, switch off the update check;
- from an elevated prompt: `shadow-backup service update-check off`;
- at install time, for PCs that must never make outbound requests: install with the MSI property `UPDATECHECK=0`,
  e.g. `msiexec /i ShadowBackup-1.0.0-x64.msi UPDATECHECK=0`. The service turns the check off as it first starts,
  before it could check. The property applies to a first install only; an upgrade keeps whatever the PC had.

## Changes

Changes to this statement are made in this file, so its history is the history of the policy.
