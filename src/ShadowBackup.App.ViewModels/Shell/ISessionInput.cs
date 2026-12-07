namespace ShadowBackup.App.Shell;

/// <summary>The keyboard and mouse input of the Windows session the app runs in: what its idle reports say (ADR 0020).</summary>
public interface ISessionInput
{
    /// <summary>The Windows session the app runs in.</summary>
    uint SessionId { get; }

    /// <summary>How long the session has had no keyboard or mouse input.</summary>
    TimeSpan IdleTime { get; }
}
