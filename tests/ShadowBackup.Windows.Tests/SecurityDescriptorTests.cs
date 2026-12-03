using System.Security.AccessControl;
using System.Security.Principal;

using ShadowBackup.Compression;
using ShadowBackup.Format;
using ShadowBackup.Packs;
using ShadowBackup.Snapshots;
using ShadowBackup.Storage;

namespace ShadowBackup.Windows.Tests;

/// <summary>
/// NTFS security descriptors through backup→restore with <see cref="WindowsFileSystemMetadata"/> (ADR 0014): owner,
/// group and DACL are stored for every file and folder, deduplicated, and applied on restore only when asked.
/// Descriptors are inspected through .NET's ACL API, independently of the code under test.
/// </summary>
public sealed class SecurityDescriptorTests
{
    private const AccessControlSections OwnerGroupDacl = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Restore_applies_the_stored_ACLs_of_files_and_folders_only_when_asked()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "private"));
        await File.WriteAllTextAsync(Path.Combine(source, "private", "secret.txt"), "secret", Ct);
        await File.WriteAllTextAsync(Path.Combine(source, "shared.txt"), "shared", Ct);
        SetExplicitAcl(new DirectoryInfo(Path.Combine(source, "private")), FileSystemRights.FullControl);
        SetExplicitAcl(new FileInfo(Path.Combine(source, "shared.txt")), FileSystemRights.Read);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var plain = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("plain")), Ct);
        var withAcls = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("acls")) { RestoreSecurityDescriptors = true }, Ct);

        Assert.Equal(RunOutcome.Succeeded, backup.Outcome);
        Assert.Equal(RunOutcome.Succeeded, plain.Outcome);
        Assert.Equal(RunOutcome.Succeeded, withAcls.Outcome);
        string[] entries = ["", "private", @"private\secret.txt", "shared.txt"];
        foreach (var entry in entries)
        {
            Assert.Equal(Sddl(Path.Join(source, entry)), Sddl(Path.Join(temp.Combine("acls", "Documents"), entry)));
        }

        Assert.NotEqual(Sddl(Path.Combine(source, "shared.txt")), Sddl(temp.Combine("plain", "Documents", "shared.txt")));
        Assert.NotEqual(Sddl(Path.Combine(source, "private")), Sddl(temp.Combine("plain", "Documents", "private")));
        TestData.AssertSameTree(source, temp.Combine("acls", "Documents"));
        TestData.AssertSameMetadata(source, temp.Combine("acls", "Documents"));
    }

    [Fact]
    public async Task Identical_ACLs_are_stored_once_with_owner_group_and_DACL_but_no_SACL()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        for (var i = 0; i < 10; i++)
        {
            await File.WriteAllTextAsync(Path.Combine(source, i % 2 == 0 ? "sub" : "", $"file{i}.txt"), $"file {i}", Ct);
        }

        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);

        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var nodes = await NodesAsync(repository, backup.SnapshotId!);
        Assert.All(nodes, node => Assert.NotNull(node.Node.SecurityDescriptor));
        Assert.Single(nodes.Where(node => node.Node.Type == NodeType.File).Select(node => node.Node.SecurityDescriptor).Distinct());
        Assert.Single(nodes.Where(node => node.Node.Type == NodeType.Dir).Select(node => node.Node.SecurityDescriptor).Distinct());
        var stored = new RawSecurityDescriptor(await ReadDataAsync(repository, nodes[0].Node.SecurityDescriptor!.Value), 0);
        Assert.NotNull(stored.Owner);
        Assert.NotNull(stored.Group);
        Assert.NotNull(stored.DiscretionaryAcl);
        Assert.Null(stored.SystemAcl);
    }

    [Fact]
    public async Task Changing_a_files_ACL_makes_the_next_backup_read_it_again_and_record_the_new_ACL()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("Documents");
        Directory.CreateDirectory(source);
        var file = new FileInfo(Path.Combine(source, "report.txt"));
        await File.WriteAllTextAsync(file.FullName, "quarterly report", Ct);
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        await repository.BackupAsync(new BackupRequest([source]), Ct);
        var unchanged = await repository.BackupAsync(new BackupRequest([source]), Ct);
        var modified = file.LastWriteTimeUtc;
        // NTFS timestamps come from the system clock tick (~16 ms): let it move past the file's creation first.
        await Task.Delay(TimeSpan.FromMilliseconds(50), Ct);

        SetExplicitAcl(file, FileSystemRights.ReadAndExecute);
        var changed = await repository.BackupAsync(new BackupRequest([source]), Ct);
        await repository.RestoreAsync(new RestoreRequest(changed.SnapshotId!, temp.Combine("restored")) { RestoreSecurityDescriptors = true }, Ct);

        Assert.Equal(0, unchanged.Summary.BytesRead);
        Assert.Equal(modified, new FileInfo(file.FullName).LastWriteTimeUtc);
        Assert.Equal(file.Length, changed.Summary.BytesRead);
        Assert.Equal(Sddl(file.FullName), Sddl(temp.Combine("restored", "Documents", "report.txt")));
    }

    [Fact]
    public async Task A_descriptor_whose_owner_a_standard_user_cannot_set_is_a_warning_and_the_file_is_still_restored()
    {
        Assert.SkipWhen(Elevation.IsElevated, Elevation.MustNotBe);
        using var temp = new TempDirectory();
        var source = SystemOwnedFile();
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")) { RestoreSecurityDescriptors = true }, Ct);

        Assert.Equal(RunOutcome.CompletedWithWarnings, restore.Outcome);
        var warning = Assert.Single(restore.Warnings);
        Assert.Equal(Path.GetFileName(source), warning.Path);
        Assert.Contains("security descriptor", warning.Message, StringComparison.Ordinal);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(temp.Combine("restored", Path.GetFileName(source))));
    }

    [Fact]
    public async Task An_administrator_restores_a_descriptor_with_another_owner_using_the_restore_privilege()
    {
        Assert.SkipUnless(Elevation.IsElevated, Elevation.Required);
        using var temp = new TempDirectory();
        var source = SystemOwnedFile();
        var repository = await TestRepository.InitAsync(new InMemoryStorageBackend(), "pw", Ct);
        var backup = await repository.BackupAsync(new BackupRequest([source]), Ct);

        var restore = await repository.RestoreAsync(new RestoreRequest(backup.SnapshotId!, temp.Combine("restored")) { RestoreSecurityDescriptors = true }, Ct);

        Assert.Equal(RunOutcome.Succeeded, restore.Outcome);
        var restored = temp.Combine("restored", Path.GetFileName(source));
        Assert.Equal(Sddl(source), Sddl(restored));

        // Hand the copy back so the temp folder can be deleted.
        var security = new FileInfo(restored).GetAccessControl();
        security.SetOwner(WindowsIdentity.GetCurrent().User!);
        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        new FileInfo(restored).SetAccessControl(security);
    }

    /// <summary>A small file every user can read whose owner is not the user (TrustedInstaller).</summary>
    private static string SystemOwnedFile()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "win.ini");
        Assert.SkipUnless(File.Exists(path), $"'{path}' is not present.");
        var owner = new FileInfo(path).GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        Assert.SkipWhen(owner == WindowsIdentity.GetCurrent().User, $"'{path}' is owned by this user.");
        return path;
    }

    /// <summary>Replaces an entry's DACL with a protected one: the current user gets <paramref name="rights"/>, nothing inherited.</summary>
    private static void SetExplicitAcl(FileSystemInfo entry, FileSystemRights rights)
    {
        var user = WindowsIdentity.GetCurrent().User!;
        if (entry is DirectoryInfo directory)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(security);
        }
        else
        {
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, rights, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.ChangePermissions | FileSystemRights.Delete | FileSystemRights.WriteAttributes, AccessControlType.Allow));
            ((FileInfo)entry).SetAccessControl(security);
        }
    }

    /// <summary>Owner, group and DACL in SDDL form.</summary>
    private static string Sddl(string path)
    {
        FileSystemSecurity security = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl(OwnerGroupDacl) : new FileInfo(path).GetAccessControl(OwnerGroupDacl);
        return security.GetSecurityDescriptorSddlForm(OwnerGroupDacl);
    }

    /// <summary>Every node of a snapshot, depth first, with its path inside the snapshot.</summary>
    private static async Task<List<(string Path, TreeNode Node)>> NodesAsync(Repository repository, string snapshotId)
    {
        var snapshot = await new SnapshotStore(repository.Backend, repository.Keys).ReadAsync(snapshotId, Ct);
        using var compressor = new ZstdCompressor(3);
        var reader = new BlobReader(repository.Backend, repository.Keys, compressor, await RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct));
        var nodes = new List<(string, TreeNode)>();
        var pending = new Stack<(BlobId Tree, string Prefix)>([(snapshot.Tree, "")]);
        while (pending.TryPop(out var tree))
        {
            foreach (var node in TreeCodec.Decode(tree.Tree, await reader.ReadAsync(tree.Tree, BlobType.Tree, Ct)))
            {
                nodes.Add((tree.Prefix + node.Name, node));
                if (node.Subtree is { } subtree)
                {
                    pending.Push((subtree, tree.Prefix + node.Name + "\\"));
                }
            }
        }

        return nodes;
    }

    private static async Task<byte[]> ReadDataAsync(Repository repository, BlobId id)
    {
        using var compressor = new ZstdCompressor(3);
        var reader = new BlobReader(repository.Backend, repository.Keys, compressor, await RepositoryIndex.LoadAsync(repository.Backend, repository.Keys, compressor, Ct));
        return await reader.ReadAsync(id, BlobType.Data, Ct);
    }
}
