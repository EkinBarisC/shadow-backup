using System.Diagnostics;
using System.Net;

using ShadowBackup.Storage;
using ShadowBackup.Windows;

namespace ShadowBackup.Tests;

/// <summary>
/// What the SMB backend adds to the storage contract (spec #26, SMB backend): connecting with a credential, distinct
/// errors for an unreachable share and refused credentials, and a lost connection failing the run cleanly.
/// </summary>
public sealed class SmbStorageBackendTests
{
    /// <summary>Set these three to a share and an account that may use it to run the credential test.</summary>
    public const string ShareVariable = "SHADOW_BACKUP_TEST_SMB_SHARE";
    public const string UserVariable = "SHADOW_BACKUP_TEST_SMB_USER";
    public const string PasswordVariable = "SHADOW_BACKUP_TEST_SMB_PASSWORD";

    private static readonly RetryPolicy Quick = new(MaxAttempts: 3, InitialDelay: TimeSpan.FromMilliseconds(10), MaxDelay: TimeSpan.FromMilliseconds(20));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(@"\\nas\backups\pc", true)]
    [InlineData(@"\\nas\backups", true)]
    [InlineData("//nas/backups/pc", true)]
    [InlineData(@"D:\backups", false)]
    [InlineData(@"backups\pc", false)]
    [InlineData(@"\\?\D:\backups", false)]
    [InlineData(@"\\.\pipe\x", false)]
    [InlineData(@"\backups", false)]
    public void Unc_paths_are_recognised_and_local_and_device_paths_are_not(string path, bool isUnc) =>
        Assert.Equal(isUnc, SmbStorageBackend.IsUncPath(path));

    [Theory]
    [InlineData(@"\\nas")]
    [InlineData(@"\\nas\")]
    [InlineData(@"D:\backups")]
    public void A_path_that_names_no_share_is_refused(string path) =>
        Assert.Throws<ArgumentException>(() => SmbStorageBackend.Connect(path));

    [Fact]
    public void A_share_that_does_not_exist_is_reported_as_unreachable_with_a_clear_message()
    {
        var error = Assert.Throws<StorageUnreachableException>(() => SmbStorageBackend.Connect(@"\\localhost\sb-no-such-share-7f3a\repo"));

        Assert.Contains(@"\\localhost\sb-no-such-share-7f3a", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cannot be reached", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_server_that_does_not_exist_is_reported_as_unreachable()
    {
        var error = Assert.Throws<StorageUnreachableException>(() => SmbStorageBackend.Connect(@"\\sb-no-such-host.invalid\backups\pc"));

        Assert.Contains(@"\\sb-no-such-host.invalid\backups", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Credentials_the_share_refuses_are_reported_as_rejected_not_as_unreachable()
    {
        using var temp = new TempDirectory();
        var unc = LoopbackShare.UncPathOf(temp.Combine("repo"));
        Assert.SkipWhen(unc is null, LoopbackShare.SkipReason);

        var error = Assert.Throws<StorageCredentialsRejectedException>(
            () => SmbStorageBackend.Connect(unc!, new NetworkCredential("sb-no-such-user-7f3a", "not the password")));

        Assert.Contains("sb-no-such-user-7f3a", error.Message, StringComparison.Ordinal);
        Assert.Contains("refused", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_credential_connects_the_share_for_the_run_and_disposing_disconnects_it()
    {
        var share = Environment.GetEnvironmentVariable(ShareVariable);
        var user = Environment.GetEnvironmentVariable(UserVariable);
        var password = Environment.GetEnvironmentVariable(PasswordVariable);
        Assert.SkipWhen(
            string.IsNullOrEmpty(share) || string.IsNullOrEmpty(user) || password is null,
            $"Set {ShareVariable}, {UserVariable} and {PasswordVariable} to run against a share that needs credentials.");
        var folder = $@"{share!.TrimEnd('\\')}\sb-test-{Guid.NewGuid():N}";

        using (var backend = SmbStorageBackend.Connect(folder, new NetworkCredential(user, password)))
        {
            Assert.Contains(backend.ShareName, NetUse(), StringComparison.OrdinalIgnoreCase);
            await backend.PutIfAbsentAsync("config", new byte[] { 1 }, Ct);
            Assert.Equal(["config"], await backend.ListAsync("", Ct).ToListAsync(Ct));
            await backend.DeleteAsync("config", Ct);
            Directory.Delete(folder, recursive: true);
        }

        Assert.DoesNotContain(ShareOf(folder), NetUse(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_share_that_goes_away_mid_run_fails_the_run_cleanly_and_the_next_run_reuses_what_was_written()
    {
        Assert.SkipUnless(LoopbackShare.IsElevated, "Creating and removing a share needs elevation.");
        using var temp = new TempDirectory();
        var name = $"sb-gone-{Guid.NewGuid():N}"[..20];
        var folder = temp.Combine("share");
        Directory.CreateDirectory(folder);
        Assert.SkipUnless(LoopbackShare.TryCreateShare(name, folder), "'net share' could not create a loopback share.");
        try
        {
            using var backend = SmbStorageBackend.Connect($@"\\localhost\{name}\repo", retryPolicy: Quick);
            await backend.PutIfAbsentAsync("data/ab/abc", "written"u8.ToArray(), Ct);

            LoopbackShare.DeleteShare(name);

            var error = await Assert.ThrowsAsync<StorageUnreachableException>(() => backend.PutIfAbsentAsync("data/cd/cde", "lost"u8.ToArray(), Ct));
            Assert.Contains($@"\\localhost\{name}", error.Message, StringComparison.OrdinalIgnoreCase);
            await Assert.ThrowsAsync<StorageUnreachableException>(() => backend.ListAsync("data/", Ct).ToListAsync(Ct).AsTask());
        }
        finally
        {
            LoopbackShare.DeleteShare(name);
        }

        Assert.True(LoopbackShare.TryCreateShare(name, folder));
        try
        {
            using var again = SmbStorageBackend.Connect($@"\\localhost\{name}\repo");
            Assert.False(await again.PutIfAbsentAsync("data/ab/abc", "written"u8.ToArray(), Ct));
            Assert.Equal(["data/ab/abc"], await again.ListAsync("data/", Ct).ToListAsync(Ct));
        }
        finally
        {
            LoopbackShare.DeleteShare(name);
        }
    }

    private static string ShareOf(string unc) => string.Join('\\', unc.Split('\\').Take(4));

    private static string NetUse()
    {
        var start = new ProcessStartInfo("net.exe", "use") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return output;
    }
}
