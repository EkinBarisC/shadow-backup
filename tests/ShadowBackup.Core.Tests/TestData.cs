namespace ShadowBackup.Tests;

/// <summary>Deterministic test content and folder-tree comparison.</summary>
internal static class TestData
{
    public static byte[] Random(int length, int seed)
    {
        var bytes = new byte[length];
        new System.Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>Asserts that two folders hold the same relative paths, folders and file contents.</summary>
    public static void AssertSameTree(string expectedRoot, string actualRoot)
    {
        Assert.Equal(Entries(expectedRoot), Entries(actualRoot));
        foreach (var file in Walk(expectedRoot).OfType<FileInfo>().Where(info => info.LinkTarget is null).Select(info => info.FullName))
        {
            var relative = Path.GetRelativePath(expectedRoot, file);
            Assert.True(
                File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(actualRoot, relative))),
                $"Contents of '{relative}' differ.");
        }
    }

    /// <summary>
    /// Asserts that every entry below and including the roots has the same created and modified times and attributes.
    /// Links are compared as links (never followed).
    /// </summary>
    /// <remarks>
    /// Every entry is re-read from itself: enumeration returns the copy of a folder's times kept in its parent's
    /// directory index, which NTFS does not update when a child is created, so it can lag the folder's real modified time.
    /// </remarks>
    public static void AssertSameMetadata(string expectedRoot, string actualRoot)
    {
        Assert.Equal(Metadata(expectedRoot), Metadata(actualRoot));
    }

    private static List<string> Metadata(string root)
    {
        var rootInfo = new DirectoryInfo(root);
        return [.. Walk(root)
            .Prepend(rootInfo)
            .Select(info =>
            {
                info.Refresh();
                return info;
            })
            .Select(info => $"{Path.GetRelativePath(root, info.FullName)} attributes={info.Attributes} " +
                $"btime={info.CreationTimeUtc:O} mtime={info.LastWriteTimeUtc:O} link={info.LinkTarget}")
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>Skips the test when this account cannot create symlinks (needs Developer Mode or the privilege).</summary>
    public static void SkipUnlessSymlinksAreSupported(string folder)
    {
        var probe = Path.Combine(folder, "symlink-probe");
        try
        {
            File.CreateSymbolicLink(probe, "target");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"Symlinks cannot be created here: {ex.Message}");
        }
    }

    /// <summary>Creates a junction with <c>mklink /J</c>, independently of the code under test.</summary>
    public static void CreateJunction(string path, string target)
    {
        var (exitCode, output) = Cmd($"mklink /J \"{path}\" \"{target}\"");
        Assert.True(exitCode == 0, $"mklink failed: {output}");
    }

    /// <summary>Whether <c>dir</c> lists the entry as a junction (rather than a symlink or folder).</summary>
    public static bool IsJunction(string path)
    {
        var (_, output) = Cmd($"dir /AL \"{Path.GetDirectoryName(path)}\"");
        return output.Split('\n').Any(line => line.Contains("<JUNCTION>", StringComparison.Ordinal)
            && line.Contains(Path.GetFileName(path) + " [", StringComparison.Ordinal));
    }

    private static (int ExitCode, string Output) Cmd(string command)
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/d /s /c \"{command}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    /// <summary>Every entry below <paramref name="root"/>, without descending into symlinks or junctions.</summary>
    public static IEnumerable<FileSystemInfo> Walk(string root)
    {
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
        {
            yield return entry;
            if (entry is DirectoryInfo && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (var child in Walk(entry.FullName))
                {
                    yield return child;
                }
            }
        }
    }

    private static List<string> Entries(string root) =>
        [.. Walk(root)
            .Select(info => (info.LinkTarget is not null ? "link " : info is DirectoryInfo ? "dir " : "file ") + Path.GetRelativePath(root, info.FullName))
            .Order(StringComparer.Ordinal)];
}
