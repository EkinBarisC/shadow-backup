# Benchmarks

Figures from the BenchmarkDotNet suite in [benchmarks/ShadowBackup.Benchmarks](../benchmarks/ShadowBackup.Benchmarks).
CI does not run or assert on them; they are refreshed by hand.

```powershell
dotnet run -c Release --project benchmarks/ShadowBackup.Benchmarks -- --filter *
```

## The machine

Run on 2026-12-08 at commit `edb018e`:

- Laptop, AMD Ryzen 7 7840HS (8 cores, 16 threads, 3.8 GHz base), 32 GB RAM, WD PC SN810 1 TB NVMe SSD
- Windows 11 (build 26300), x64
- .NET 10.0.9 (SDK 10.0.301), BenchmarkDotNet 0.15.8

Your figures will differ: these are for comparing changes, and for a sense of scale.

## End to end

`EndToEndBenchmarks`: a whole backup and a whole restore of a generated 256 MiB data set (1,538 files: one 96 MiB
incompressible file, one 64 MiB compressible text file and 1,536 files of 64 KiB, half random and half repetitive),
through the public `Repository` API. Sources and restore targets are real files on the SSD; the repository is in
memory, so storage speed does not dominate. Every backup goes to a fresh repository, so nothing deduplicates against
an earlier iteration.

| Benchmark | Mean | StdDev | Throughput |
|---|---:|---:|---:|
| Backup (default pipeline) | 309.1 ms | 13.9 ms | 828 MiB/s |
| Backup, one worker per stage | 723.2 ms | 147.0 ms | 354 MiB/s |
| Restore | 1,997.3 ms | 55.7 ms | 128 MiB/s |

## Primitives

`PrimitiveBenchmarks`: each stage of the pipeline alone over 16 MiB (random 4 KiB blocks alternating with zero
blocks), in 1 MiB pieces.

| Benchmark | Mean | StdDev | Throughput | Allocated |
|---|---:|---:|---:|---:|
| Chunk (FastCDC) | 8.225 ms | 1.168 ms | 1,945 MiB/s | 0 B |
| Hash (HMAC-SHA256 Blob IDs) | 6.841 ms | 0.016 ms | 2,339 MiB/s | 3.3 KB |
| Compress (zstd) | 18.092 ms | 0.835 ms | 884 MiB/s | 25.3 MB |
| Encrypt (AES-256-GCM) | 3.446 ms | 0.147 ms | 4,643 MiB/s | 16.8 MB |

## Index cache

`IndexCacheBenchmarks`: the service's index cache (ADR 0012) over a synthetic history of 10 snapshots of 260,000
entries each (40 × 40 folders of 100 files, plus one folder of 100,000 files), 200 files changed between snapshots.

| Benchmark | Mean | StdDev | Allocated |
|---|---:|---:|---:|
| Index the first snapshot | 3,828.4 ms | 198.5 ms | 351 MB |
| Index all 10 snapshots | 4,700.4 ms | 365.8 ms | 573 MB |
| Browse the first page of the 100,000-entry folder | 5.8 ms | 2.3 ms | 709 KB |
| Browse its last page | 3.9 ms | 0.5 ms | 419 KB |
| Browse a 100-entry folder | 2.6 ms | 0.3 ms | 67 KB |

For a million entries and hundreds of snapshots, see the prototype's figures in
[ADR 0012](adr/0012-local-state-sqlite-efcore.md).
