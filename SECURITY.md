# Security policy

## Reporting a vulnerability

Please report security problems **privately**, through GitHub's private vulnerability reporting:
[Security → Report a vulnerability](https://github.com/EkinBarisC/shadow-backup/security/advisories/new).
Do not open a public issue, pull request or discussion for a vulnerability.

Include what you can of:

- the version (`shadow-backup --version`, or Settings → About in the app) and the Windows version and architecture;
- what an attacker needs (a standard account on the PC, access to the destination, a position on the network, …) and
  what they gain;
- steps to reproduce, or a proof of concept.

Shadow Backup is maintained by one person in their spare time. You can expect an acknowledgement within a week. Once
the problem is confirmed, it is fixed in a release and published as a GitHub security advisory, crediting you unless
you prefer otherwise. Please give the fix a reasonable time (normally up to 90 days) before disclosing it.

## Supported versions

Only the latest release gets security fixes. The update check tells you when a newer one is out
([PRIVACY.md](PRIVACY.md) says what it sends).

## Scope

The [threat model](docs/threat-model.md) says what Shadow Backup protects, against whom, and its known limitations.
In particular, these are by design and not vulnerabilities:

- an administrator of the PC can read everything the service holds (administrators are unrestricted);
- every member of "Shadow Backup Users" sees every registered repository's name and location;
- releases are not code-signed yet, so Windows SmartScreen warns about them.

Something that breaks a boundary the threat model claims (for example a standard user reading another user's files
through the service, a repository readable without its password or recovery key, or a tampered update being
installed) is in scope.

## Verifying a release

Every release lists the SHA-256 of each file in `SHA256SUMS` and carries a GitHub build provenance attestation for
each file. The [README](README.md#verify-the-download) shows how to check both.
