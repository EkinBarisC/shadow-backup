using System.Security.Principal;

using ShadowBackup.App.Shell;

using ShadowBackup.Format;
using ShadowBackup.Service.Tests;
using ShadowBackup.Storage;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>
/// A restore the app started and the service holds part-way, on a clock the test moves: 100 KB (a.bin) is written,
/// marked.txt waits at the gate (its alternate data stream), and 1 MB (z.bin) is still to go. The Restore screen runs on
/// <see cref="Clock"/>, which moves only when the test advances it.
/// </summary>
internal sealed class HeldRestore : IAsyncDisposable
{
    private const string Password = "correct horse battery staple";

    private readonly ServiceTestHost _service;
    private readonly GatedFileSystem _gate;
    private readonly Task _restoring;

    private HeldRestore(ServiceTestHost service, GatedFileSystem gate, TestApp app, FakeClock clock, Task restoring)
    {
        _service = service;
        _gate = gate;
        App = app;
        Clock = clock;
        _restoring = restoring;
    }

    public TestApp App { get; }

    /// <summary>The Restore screen's clock.</summary>
    public FakeClock Clock { get; }

    /// <summary>The app in <paramref name="language"/>, restoring into a folder under <paramref name="temp"/>, held at marked.txt.</summary>
    public static async Task<HeldRestore> StartAsync(TempDirectory temp, string language = AppLanguage.English)
    {
        var ct = TestContext.Current.CancellationToken;
        var gate = GatedFileSystem.ForFileNamed("marked.txt");
        var service = await ServiceTestHost.StartAsync(ServiceTestHost.ReadLiveThrough(gate));
        try
        {
            var repository = temp.Combine("repo");
            await service.RegisterRepositoryAsync(repository, "laptop", Password);
            var source = Directory.CreateDirectory(temp.Combine("Documents")).FullName;
            File.WriteAllBytes(Path.Combine(source, "a.bin"), RandomBytes(100 * 1024));
            File.WriteAllText(Path.Combine(source, "marked.txt"), "downloaded");
            File.WriteAllText(Path.Combine(source, "marked.txt") + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            File.WriteAllBytes(Path.Combine(source, "z.bin"), RandomBytes(1024 * 1024));

            // Written directly: a backup through the service would wait at the gate too.
            using (var planted = await Repository.OpenAsync(new LocalFileSystemBackend(repository), Credential.FromPassword(Password), ct))
            {
                planted.FileSystem = Windows.WindowsFileSystemMetadata.Instance;
                var result = await planted.BackupAsync(
                    new BackupRequest([source]) { OwnerSid = WindowsIdentity.GetCurrent().User!.Value, ForceReread = true }, ct);
                Assert.NotNull(result.SnapshotId);
            }

            var clock = new FakeClock(DateTimeOffset.UtcNow, ZonedClock.Istanbul.LocalTimeZone);
            var app = await TestApp.StartAsync(service, language: language, restoreClock: clock);
            var restore = app.Restore;
            await app.UntilAsync(() => restore.Tree.Rows.Count == 1 && !restore.Tree.IsLoading, "the snapshot is shown");
            await app.OnUi(() =>
            {
                restore.Tree.ToggleCheckedCommand.Execute(restore.Tree.Rows[0]);
                restore.RestoreToOriginalLocation = false;
                restore.TargetFolder = temp.Combine("restored");
            });
            var restoring = app.OnUi(() => restore.RestoreCommand.ExecuteAsync(null));
            await gate.Reached.WaitAsync(ct);
            await app.UntilAsync(
                () => restore.CurrentFile.EndsWith("marked.txt", StringComparison.Ordinal),
                "the restore shows it is at marked.txt");
            return new HeldRestore(service, gate, app, clock, restoring);
        }
        catch
        {
            gate.Release();
            await service.DisposeAsync();
            throw;
        }
    }

    /// <summary>Lets the restore through the gate and waits until it ends.</summary>
    public async Task FinishAsync()
    {
        _gate.Release();
        await _restoring;
    }

    public async ValueTask DisposeAsync()
    {
        _gate.Release();
        await App.DisposeAsync();
        await _service.DisposeAsync();
    }

    private static byte[] RandomBytes(int length)
    {
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }
}
