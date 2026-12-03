using BenchmarkDotNet.Running;

using ShadowBackup.Benchmarks;

// dotnet run -c Release --project benchmarks/ShadowBackup.Benchmarks -- --filter *
// Results are reported in pull requests (and later the README); CI does not assert on them.
// "index-prototype" instead prints the index cache prototype's figures (IndexPrototype).
if (args is ["index-prototype", .. var rest])
{
    await IndexPrototype.RunAsync(rest);
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(PrimitiveBenchmarks).Assembly).Run(args);
