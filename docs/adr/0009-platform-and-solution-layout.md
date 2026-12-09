# 0009. Platform (.NET 10 LTS) and solution layout

- Status: Accepted
- Date: 2026-12-02

## Context

The stack must be current, Microsoft-first and free of deprecated components. The engine should be testable without Windows-specific machinery.

## Decision

- **.NET 10 LTS**, C# 14, nullable enabled, x64 and ARM64.
- Solution layout:

| Project | Responsibility | Target |
|---|---|---|
| `ShadowBackup.Core` | Engine: format, chunker, crypto, compression, snapshots, prune, verify, `IStorageBackend` | `net10.0` (no Windows APIs) |
| `ShadowBackup.Windows` | Windows file metadata (ACL, ADS, links, placeholders), DPAPI; USN later | `net10.0-windows` |
| `Vss.Net` (working name) | Standalone VSS interop library ([0010](0010-vss-interop-library.md)) | `net10.0-windows` |
| `ShadowBackup.Contracts` | gRPC `.proto` contracts (and the connection rules every client shares; no OS queries) | `net10.0` |
| `ShadowBackup.Client` | What the CLI and the app share beyond the contracts: the service control manager query that explains an unreachable service | `net10.0-windows` |
| `ShadowBackup.Service` | Worker Service: scheduler, triggers, state, gRPC server | `net10.0-windows` |
| `ShadowBackup.App` | WinUI GUI and tray: XAML views, the shell (window, navigation, tray, toasts, pickers) and DI wiring only | `net10.0-windows10.0.x` |
| `ShadowBackup.App.ViewModels` | Every ViewModel (CommunityToolkit.Mvvm), `ServiceSession`, and the shell-edge interfaces (notifications, tray shell, pickers, clipboard, open with default app, app settings storage, language switch; `TimeProvider`). No WinUI reference, so `ShadowBackup.App.Tests` builds the ViewModels for real against the real service without a XAML runtime | `net10.0-windows` |
| `ShadowBackup.Cli` | CLI (System.CommandLine 2.0.x) | `net10.0-windows` |
| `ShadowBackup.Installer` | WiX v7 MSI, one per architecture, from self-contained publishes of the service, the app and the CLI (built on its own, not part of the solution build) | WixToolset.Sdk |
| `ShadowBackup.Installer.CustomActions` | The MSI's managed custom action (DTF): whether the installing user is already in the group, for the finish page | `net472` |
| `ShadowBackup.Installer.Tests` | The installed MSI: installs it with `msiexec` and checks the machine (service, group, PATH, Settings → Apps), the installed CLI and service, uninstall and coexistence. Changes the machine, so it runs only in CI's elevated leg against the MSI built in the same job, or locally with `SHADOWBACKUP_INSTALLER_TESTS_MSI` set | `net10.0-windows` |
| `tests/*`, `bench/*` | Tests per project; BenchmarkDotNet | |

- Package versions are managed centrally in `Directory.Packages.props`. Shared build settings live in `Directory.Build.props`.

## Consequences

- Core is portable and fast to test. A Linux CLI is possible later at no design cost.
- Moving to .NET 12 LTS is a planned step, not a rewrite.
