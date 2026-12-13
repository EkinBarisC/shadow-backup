using Grpc.Core;

using ShadowBackup.App.Shell;
using ShadowBackup.App.ViewModels;
using ShadowBackup.Contracts;
using ShadowBackup.Service.Tests;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>
/// A data verify started outside the app (as the scheduler would) and held by the service after its first pack, with
/// the app attached part-way on a clock the test moves. The repository has small packs, so its data spans several.
/// </summary>
internal sealed class HeldVerify : IAsyncDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly ServiceTestHost _service;
    private readonly GatedStorage _gate;
    private readonly AsyncServerStreamingCall<RunEvent> _call;

    private HeldVerify(ServiceTestHost service, GatedStorage gate, AsyncServerStreamingCall<RunEvent> call, TestApp app, FakeClock clock, RepositoryItem item)
    {
        _service = service;
        _gate = gate;
        _call = call;
        App = app;
        Clock = clock;
        Item = item;
    }

    public TestApp App { get; }

    /// <summary>The Repositories screen's clock.</summary>
    public FakeClock Clock { get; }

    /// <summary>The card of the repository being verified.</summary>
    public RepositoryItem Item { get; }

    /// <summary>
    /// The app in <paramref name="language"/>, attached to a verify of "laptop" held after its first pack. With
    /// <paramref name="stray"/>, the repository holds a file that is not a pack, a problem the verify finds before any pack.
    /// With <paramref name="subset"/> below 1 it reads the data of a sample of the packs, not all of them.
    /// </summary>
    public static async Task<HeldVerify> StartAsync(TempDirectory temp, string language = AppLanguage.English, bool stray = false, double subset = 1)
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = new GatedStorage(packsThrough: 1);
        var service = await ServiceTestHost.StartAsync(gate.Hook);
        try
        {
            var repository = temp.Combine("repo");
            await service.RegisterRepositoryAsync(repository, "laptop", Password, smallPacks: true);
            var source = Directory.CreateDirectory(temp.Combine("Documents")).FullName;
            var bytes = new byte[200_000];
            new Random(18).NextBytes(bytes);
            File.WriteAllBytes(Path.Combine(source, "big.bin"), bytes);
            Assert.Equal(ExitCode.Success, (await service.Cli().RunAsync("backup", source, "--repo", "laptop")).ExitCode);
            if (stray)
            {
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(repository, "data", "00")).FullName, "stray.tmp"), "stray");
            }

            var call = service.RunsClient().Verify(new StartVerifyRequest { Repository = "laptop", ReadData = true, ReadDataSubset = subset }, cancellationToken: ct);
            await gate.Reached.WaitAsync(ct);
            var clock = new FakeClock(DateTimeOffset.UtcNow, ZonedClock.Istanbul.LocalTimeZone);
            var app = await TestApp.StartAsync(service, clock: clock, language: language);
            await app.UntilAsync(() => app.Repositories.Repositories.Any(r => r.Name == "laptop" && r.IsVerifyProgressKnown), "the card shows the verify's progress");
            var item = await app.OnUi(() => app.Repositories.Repositories.Single(r => r.Name == "laptop"));
            return new HeldVerify(service, gate, call, app, clock, item);
        }
        catch
        {
            gate.Release();
            await service.DisposeAsync();
            throw;
        }
    }

    /// <summary>Lets one more pack through; the verify then waits at the next.</summary>
    public void Step() => _gate.Step();

    public async ValueTask DisposeAsync()
    {
        _gate.Release();
        try
        {
            await foreach (var _ in _call.ResponseStream.ReadAllAsync(TestContext.Current.CancellationToken))
            {
            }
        }
        finally
        {
            _call.Dispose();
            await App.DisposeAsync();
            await _service.DisposeAsync();
        }
    }
}
