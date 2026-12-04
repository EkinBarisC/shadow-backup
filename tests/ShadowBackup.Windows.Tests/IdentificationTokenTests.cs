using System.Security.Principal;

using ShadowBackup.FileSystem;

namespace ShadowBackup.Windows.Tests;

/// <summary>
/// <see cref="IdentificationToken"/>: S4U tokens for an account without its password, and what
/// <see cref="ReadAccess"/> decides with them. S4U needs no privilege for an identification token, so the
/// current-account cases run non-elevated; other accounts need an elevated process to create them.
/// </summary>
public sealed class IdentificationTokenTests : IDisposable
{
    private static readonly SecurityIdentifier Network = new(WellKnownSidType.NetworkSid, null);
    private static readonly SecurityIdentifier Interactive = new(WellKnownSidType.InteractiveSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private readonly TempDirectory _temp = new();

    private static SecurityIdentifier CurrentSid => WindowsIdentity.GetCurrent().User!;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void An_S4U_token_of_the_current_account_identifies_it_without_its_password_as_a_network_logon()
    {
        using var token = IdentificationToken.OfAccount(CurrentSid);

        Assert.Equal(CurrentSid, token.User);
        Assert.Equal(TokenImpersonationLevel.Identification, token.ImpersonationLevel);
        Assert.Contains(Network, token.Groups!);
        Assert.DoesNotContain(Interactive, token.Groups!);
    }

    [Fact]
    public void Read_access_with_an_S4U_token_follows_the_entrys_ACL_for_that_account()
    {
        var readable = _temp.Combine("Documents");
        var denied = _temp.Combine("Private");
        Directory.CreateDirectory(readable);
        Directory.CreateDirectory(denied);
        using var deny = Acl.Deny(denied, CurrentSid);
        using var token = IdentificationToken.OfAccount(CurrentSid);

        Assert.True(ReadAccess.IsGranted(token.AccessToken, readable));
        Assert.False(ReadAccess.IsGranted(token.AccessToken, denied));
    }

    [Fact]
    public void The_gate_refuses_with_a_reason_what_the_token_may_not_read_and_lets_the_rest_through()
    {
        var file = _temp.Combine("a.txt");
        File.WriteAllText(file, "alpha");
        var denied = _temp.Combine("Private");
        Directory.CreateDirectory(denied);

        // Denied to NETWORK: this process (an interactive logon) still reads it, the S4U token may not.
        using var deny = Acl.Deny(denied, Network);
        using var token = IdentificationToken.OfAccount(CurrentSid);
        var gate = ReadAccess.Gate(WindowsFileSystemMetadata.Instance, token);

        Assert.Empty(Directory.GetFileSystemEntries(denied));
        Assert.Null(gate(new SourceEntry(file, file, IsFolder: false)));
        var refusal = gate(new SourceEntry(@"C:\recorded\Private", denied, IsFolder: true));
        Assert.Equal($"Skipped: {token.Name} may not read this folder, and a backup holds only what the account it runs for can read.", refusal?.Message);
        Assert.Equal(WarningCodes.FolderNotReadable, refusal?.Code);
        Assert.Equal([token.Name], refusal!.Args);
    }

    [Fact]
    public void The_gate_lets_an_entry_without_a_security_descriptor_through_and_throws_when_the_descriptor_cannot_be_read()
    {
        using var token = IdentificationToken.OfAccount(CurrentSid);
        var file = _temp.Combine("a.txt");
        File.WriteAllText(file, "alpha");

        var noSecurity = ReadAccess.Gate(new NoDescriptors(), token);
        var gone = ReadAccess.Gate(WindowsFileSystemMetadata.Instance, token);

        Assert.Null(noSecurity(new SourceEntry(file, file, IsFolder: false)));
        Assert.ThrowsAny<IOException>(() => gone(new SourceEntry(file, _temp.Combine("missing.txt"), IsFolder: false)));
    }

    [Fact]
    public void A_copy_of_the_process_token_is_an_identification_token_read_access_can_use()
    {
        using var process = WindowsIdentity.GetCurrent();
        using var copy = IdentificationToken.Copy(process.AccessToken);
        var folder = _temp.Combine("Documents");
        Directory.CreateDirectory(folder);

        Assert.Equal(CurrentSid, copy.User);
        Assert.Equal(TokenImpersonationLevel.Identification, copy.ImpersonationLevel);
        Assert.True(ReadAccess.IsGranted(copy.AccessToken, folder));
    }

    [Fact]
    public void An_account_that_does_not_exist_is_refused_naming_it()
    {
        var unknown = new SecurityIdentifier("S-1-5-21-1111111111-2222222222-3333333333-1001");

        var refused = Assert.Throws<UnauthorizedAccessException>(() => IdentificationToken.OfAccount(unknown));

        Assert.Contains(unknown.Value, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_local_standard_account_that_never_logged_on_gets_a_token_without_Administrators()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        using var account = LocalTestAccount.Create();
        var adminsOnly = _temp.Combine("AdminsOnly");
        Directory.CreateDirectory(adminsOnly);
        using var protect = Acl.OnlyAdministrators(adminsOnly);
        var shared = _temp.Combine("Shared");
        Directory.CreateDirectory(shared);
        using var share = Acl.Allow(shared, new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null));

        using var token = IdentificationToken.OfAccount(account.Sid);

        Assert.Equal(account.Sid, token.User);
        Assert.False(new WindowsPrincipal(token).IsInRole(Administrators));
        Assert.True(ReadAccess.IsGranted(token.AccessToken, shared));
        Assert.False(ReadAccess.IsGranted(token.AccessToken, adminsOnly));
    }

    [Fact]
    public void An_administrator_accounts_S4U_token_has_Administrators_enabled()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);

        using var token = IdentificationToken.OfAccount(CurrentSid);

        Assert.True(new WindowsPrincipal(token).IsInRole(Administrators));
    }

    [Fact]
    public void A_disabled_account_is_refused_saying_so()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        using var account = LocalTestAccount.Create();
        account.Disable();

        var refused = Assert.Throws<UnauthorizedAccessException>(() => IdentificationToken.OfAccount(account.Sid));

        Assert.Contains(account.Name, refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("disabled", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>A file system without security (FAT): no descriptor for anything.</summary>
    private sealed class NoDescriptors : IFileSystemMetadata
    {
        public FileMetadata Read(string path) => WindowsFileSystemMetadata.Instance.Read(path);

        public EntryKind Classify(string path, FileAttributes fromListing) => WindowsFileSystemMetadata.Instance.Classify(path, fromListing);

        public byte[]? ReadSecurityDescriptor(string path) => null;

        public void WriteSecurityDescriptor(string path, byte[] securityDescriptor) => throw new IOException("No security on this file system.");

        public void CreateJunction(string path, string target) => WindowsFileSystemMetadata.Instance.CreateJunction(path, target);

        public Stream OpenRead(string path) => WindowsFileSystemMetadata.Instance.OpenRead(path);

        public IReadOnlyList<string> ListStreams(string path) => [];

        public Stream OpenStream(string path, string name) => throw new IOException("No streams.");

        public Stream CreateStream(string path, string name) => throw new IOException("No streams.");
    }
}
