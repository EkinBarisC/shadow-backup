# 0010. In-house VSS interop, developed as a standalone library

- Status: Accepted
- Date: 2026-12-02

## Context

VSS lets us read locked files from a consistent point-in-time snapshot.

AlphaVSS, the usual .NET option, is effectively unmaintained:

- Its last release was in 2023.
- It is written in C++/CLI.
- ARM64 support was declined as "not planned" in March 2026.

No other maintained managed VSS library exists.

## Decision

- **Interop layer:** write a thin COM interop layer over `vssapi.dll` using source-generated COM (`[GeneratedComInterface]`).
  - It covers the requester flow: create components, gather writer metadata, start a snapshot set, add volumes, prepare, do snapshot, query properties, delete.
  - Use CsWin32 projections if they cover `vsbackup.h`; otherwise declare the interfaces by hand.
  - AlphaVSS serves only as a reference for call order.
- **One snapshot set per run:** a single snapshot set covers all source volumes, so a backup reflects a single point in time. The legacy app took a separate snapshot per item.
- **Standalone library:** develop it as its own project in this repository, with its own tests and README, and publish it to NuGet independently. Move it to a separate repository once the API is stable.
- **Failure handling:** if VSS fails, the run continues reading live files and is marked **completed with warnings**. It never fails silently.

## Consequences

- The layer works on x64 and ARM64 and is friendly to trimming and AOT.
- It fills a real gap in the .NET ecosystem and can stand alone as an open-source library.
- It needs integration tests on a real Windows runner with administrative rights.
