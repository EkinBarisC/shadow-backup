namespace ShadowBackup.Cli;

/// <summary>An expected CLI-level failure with a user-facing message and the exit code it maps to.</summary>
internal sealed class CliException : Exception
{
    public CliException()
    {
    }

    public CliException(string message)
        : base(message)
    {
    }

    public CliException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public CliException(ExitCode exitCode, string message)
        : base(message)
    {
        ExitCode = exitCode;
    }

    public ExitCode ExitCode { get; } = ExitCode.Failure;

    public static CliException Usage(string message) => new(ExitCode.UsageError, message);
}
