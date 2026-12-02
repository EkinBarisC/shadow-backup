# 0006. Compression with zstd behind an abstraction

- Status: Accepted
- Date: 2026-12-02

## Context

zstd offers the best ratio-to-speed trade-off for backup data. The BCL only gains `ZstandardStream` in .NET 11 (STS), but we target .NET 10 LTS ([0009](0009-platform-and-solution-layout.md)).

## Decision

- Use **ZstdSharp.Port** behind an `ICompressor` abstraction. It is pure managed, actively maintained and works on ARM64.
- Compress at level 3 by default. Chunks that do not shrink are stored uncompressed, and a per-blob flag records which is which.
- Switch to the BCL implementation once .NET 12 LTS ships. The zstd frame format is standard, so existing repositories stay readable.

## Consequences

- There is no native compression dependency.
- There is one small abstraction to maintain.
