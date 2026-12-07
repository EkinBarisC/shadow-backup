using ShadowBackup.App.Shell;

namespace ShadowBackup.App.Tests.Harness;

/// <summary>The drives shell edge: the drives a test says are connected.</summary>
internal sealed class ScriptedVolumes : IVolumes
{
    private volatile IReadOnlyList<Volume> _connected = [];

    /// <summary>The drives connected now.</summary>
    public IReadOnlyList<Volume> Volumes
    {
        get => _connected;
        set => _connected = value;
    }

    public IReadOnlyList<Volume> Connected() => _connected;
}

/// <summary>The known-folders shell edge: the folders a test says are the user's Documents, Pictures...</summary>
internal sealed class ScriptedKnownFolders : IKnownFolders
{
    private volatile IReadOnlyList<KnownFolder> _folders = [];

    public IReadOnlyList<KnownFolder> Folders
    {
        get => _folders;
        set => _folders = value;
    }

    public IReadOnlyList<KnownFolder> Suggested() => _folders;
}
