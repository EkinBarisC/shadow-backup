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
        foreach (var file in Directory.EnumerateFiles(expectedRoot, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(expectedRoot, file);
            Assert.True(
                File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(actualRoot, relative))),
                $"Contents of '{relative}' differ.");
        }
    }

    private static List<string> Entries(string root) =>
        [.. Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Select(path => (Directory.Exists(path) ? "dir " : "file ") + Path.GetRelativePath(root, path))
            .Order(StringComparer.Ordinal)];
}
