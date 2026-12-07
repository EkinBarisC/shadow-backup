namespace ShadowBackup;

/// <summary>
/// The stable codes of the errors the engine reports (<see cref="RepositoryException.Code"/>), so a client can show a run's
/// error in its user's language, with <see cref="RepositoryException.Args"/> filled in. A code never changes meaning; the
/// service sends the same codes (ServiceMessageCodes in ShadowBackup.Contracts lists every one).
/// </summary>
public static class ErrorCodes
{
    /// <summary>A backup source does not exist. Args: the source.</summary>
    public const string SourceMissing = "SourceMissing";
}
