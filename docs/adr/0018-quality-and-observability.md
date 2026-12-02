# 0018. Testing, CI quality gates and observability

- Status: Accepted
- Date: 2026-12-02

## Context

A backup tool is only worth something if its robustness can be shown, not just claimed. The legacy app had no tests and wrote errors to a console nobody could see. The rewrite needs testing, CI gates and logging that make failures visible and prove the repository survives crashes.

## Decision

**Testing**

- Unit tests with xUnit v3.
- **Property-based tests** (CsCheck) for the chunker, format and crypto. They back up random trees, restore them, and require byte-for-byte equality.
- **Crash-consistency tests:**
  - A fault-injecting `IStorageBackend` fails writes at random points and simulates power loss mid-operation.
  - After each fault, `verify` must pass and the last committed snapshot must restore intact.
  - These tests are the main proof of robustness, and the README features them.
- Integration tests against real VSS on a Windows CI runner.
- ViewModel tests for the GUI.
- A BenchmarkDotNet suite; throughput figures are published in the README.

**CI (GitHub Actions, Windows runners, x64 and ARM64)**

Every PR must pass:

- The build and all tests.
- Nullable enabled, `TreatWarningsAsErrors`, .NET analyzers, and `dotnet format --verify-no-changes`.
- A coverage report.
- The crash-consistency suite.
- CodeQL and Dependabot.

Workflow:

- `main` is branch-protected.
- Commits follow Conventional Commits, and the changelog is generated from them.
- Pushing a tag builds the MSI, creates the GitHub Release and prepares the winget manifest.

**Observability**

- `Microsoft.Extensions.Logging` writes structured logs to rolling files. Critical service events also go to the **Windows Event Log**.
- `System.Diagnostics.Metrics` counters can be watched live with `dotnet-counters`.
- **No telemetry.** Privacy is a feature of a backup product.
- A "Create diagnostics bundle" action in the GUI zips logs and environment info for support requests.

## Consequences

- Robustness claims are backed by tests that run, not by assertions.
