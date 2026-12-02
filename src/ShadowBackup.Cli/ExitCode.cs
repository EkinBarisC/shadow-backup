namespace ShadowBackup.Cli;

/// <summary>Process exit codes. Scripts depend on these values; never renumber them.</summary>
internal enum ExitCode
{
    /// <summary>The command did everything it was asked to.</summary>
    Success = 0,

    /// <summary>The command failed; nothing it promised was done (for a backup: no snapshot is visible).</summary>
    Failure = 1,

    /// <summary>The command line was invalid: unknown option, missing repository location or password source.</summary>
    UsageError = 2,

    /// <summary>The run completed but recorded warnings (for example unreadable files during a backup).</summary>
    CompletedWithWarnings = 3,

    /// <summary>The run was cancelled (Ctrl+C) before it completed.</summary>
    Cancelled = 130,
}
