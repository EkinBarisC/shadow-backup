# 0005. Mandatory encryption and key management

- Status: Accepted
- Date: 2026-12-02

## Context

Backups often live on removable disks, NAS devices and cloud storage that the user does not fully control. An optional plaintext mode would double both the code paths and the threat model. The background service also runs unattended, so it needs access to the key without a password prompt.

## Decision

- **Always on:** encryption cannot be turned off. There is no unencrypted repository.
- **Master key:** each repository has a random master key. All objects are encrypted with **AES-256-GCM** (BCL `AesGcm`).
- **Password:**
  - The master key is wrapped by a key derived from the user's password with **Argon2id** (NSec / libsodium).
  - The salt and the Argon2 parameters (m, t, p) are stored in the repository key file.
  - Changing the password re-wraps the key only; the data is never re-encrypted.
- **Recovery key:**
  - A recovery key is generated when the repository is created. It is shown once, in a printable BitLocker-style format.
  - The setup wizard does not continue until the user confirms they saved it.
  - The recovery key can also unwrap the master key.
- **Unattended runs:** the service stores the master key protected with **DPAPI (LocalMachine scope)** under `%ProgramData%\ShadowBackup`. The folder's ACL allows only SYSTEM and Administrators.

## Consequences

- Losing the PC does not lose the backups: the password or the recovery key opens the repository on another machine.
- Losing both the password and the recovery key loses the data. This is by design, and the UI must say so clearly.
- NSec brings a native libsodium dependency, which ships win-x64 and win-arm64 binaries.
