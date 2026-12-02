namespace ShadowBackup.Cli.Tests;

/// <summary>Runs the CLI in-process with captured output, a fake environment and a scripted password prompt.</summary>
internal sealed class CliRunner
{
    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal);
    private readonly Queue<string> _typedPasswords = new();
    private bool _interactive;

    public CliRunner WithEnvironment(string name, string value)
    {
        _environment[name] = value;
        return this;
    }

    public CliRunner WithPassword(string password) => WithEnvironment(CliEnvironment.PasswordVariable, password);

    /// <summary>Simulates a user typing these passwords at echo-free prompts, in order.</summary>
    public CliRunner WithTypedPasswords(params string[] passwords)
    {
        _interactive = true;
        foreach (var password in passwords)
        {
            _typedPasswords.Enqueue(password);
        }

        return this;
    }

    public List<string> Prompts { get; } = [];

    public async Task<CliResult> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var host = new CliHost(
            output,
            error,
            name => _environment.GetValueOrDefault(name),
            new ScriptedPrompt(this));

        var exitCode = await CliApp.RunAsync(args, host, TestContext.Current.CancellationToken);
        return new CliResult((ExitCode)exitCode, output.ToString(), error.ToString());
    }

    private sealed class ScriptedPrompt(CliRunner runner) : IPasswordPrompt
    {
        public string? ReadPassword(string prompt)
        {
            if (!runner._interactive)
            {
                return null;
            }

            runner.Prompts.Add(prompt);
            return runner._typedPasswords.Dequeue();
        }
    }
}

internal sealed record CliResult(ExitCode ExitCode, string Output, string Error);
