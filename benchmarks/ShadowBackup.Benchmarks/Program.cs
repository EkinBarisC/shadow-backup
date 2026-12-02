using BenchmarkDotNet.Running;

using ShadowBackup.Benchmarks;

// dotnet run -c Release --project benchmarks/ShadowBackup.Benchmarks -- --filter *
// Results are reported in pull requests (and later the README); CI does not assert on them.
BenchmarkSwitcher.FromAssembly(typeof(PrimitiveBenchmarks).Assembly).Run(args);
