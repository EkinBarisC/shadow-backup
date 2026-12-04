using ShadowBackup.Contracts;

namespace ShadowBackup.Cli.Tests;

/// <summary>
/// Runs the CLI in-process with captured output, a fake environment and a scripted password prompt. By default it runs
/// in offline mode (<c>--offline</c>), as the M1 tests expect: repositories are folders opened in-process, and no
/// service is involved. <see cref="Online"/> talks to the service instead.
/// </summary>
internal sealed class CliRunner
{
    private bool _offline = true;

    /// <summary>Runs commands without <c>--offline</c>: through the service the pipe variable names.</summary>
    public CliRunner Online()
    {
        _offline = false;
        return this;
    }

    private readonly Dictionary<string, string> _environment = new(StringComparer.Ordinal);
    private readonly Queue<string> _typedPasswords = new();
    private bool _interactive;
    private InstalledServiceState _installedService = InstalledServiceState.NotInstalled;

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

    /// <summary>What the service control manager reports about the installed service. Default: not installed.</summary>
    public CliRunner WithInstalledService(InstalledServiceState state)
    {
        _installedService = state;
        return this;
    }

    private System.Security.Principal.SecurityIdentifier _serviceAccount = CurrentUser();

    /// <summary>
    /// The account the CLI requires the service to run as. Default: this test's own, as the in-process test service
    /// runs (the real CLI requires LocalSystem).
    /// </summary>
    public CliRunner WithServiceAccount(System.Security.Principal.SecurityIdentifier account)
    {
        _serviceAccount = account;
        return this;
    }

    private static System.Security.Principal.SecurityIdentifier CurrentUser()
    {
        using var current = System.Security.Principal.WindowsIdentity.GetCurrent();
        return current.User!;
    }

    private Vss.Net.VssRequester? _shadowCopies;

    /// <summary>
    /// Lets <c>backup</c> take VSS shadow copies, as the real CLI does, recording its sets under
    /// <paramref name="stateDirectory"/>. Default: no shadow copies, live reads without a warning.
    /// </summary>
    public CliRunner WithShadowCopies(string stateDirectory)
    {
        _shadowCopies = new Vss.Net.VssRequester(new Vss.Net.VssRequesterOptions { Name = "ShadowBackup.Cli.Tests", StateDirectory = stateDirectory });
        return this;
    }

    public List<string> Prompts { get; } = [];

    private System.Text.StringBuilder? _progress;

    /// <summary>Simulates an interactive terminal: live progress is captured in <see cref="ProgressText"/>.</summary>
    public CliRunner WithProgress()
    {
        _progress = new System.Text.StringBuilder();
        return this;
    }

    /// <summary>The progress written so far; safe to read while the command runs.</summary>
    public string ProgressText
    {
        get
        {
            if (_progress is null)
            {
                return string.Empty;
            }

            // TextWriter.Synchronized serializes writes on the wrapper's monitor; read under it too.
            lock (_progressWriter ?? new object())
            {
                return _progress.ToString();
            }
        }
    }

    private TextWriter? _progressWriter;

    private CancellationToken _interrupt;

    /// <summary>Simulates Ctrl+C: the command's cancellation token is cancelled with <paramref name="interrupt"/>.</summary>
    public CliRunner WithInterrupt(CancellationToken interrupt)
    {
        _interrupt = interrupt;
        return this;
    }

    public async Task<CliResult> RunAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var progress = _progress is null ? null : TextWriter.Synchronized(new StringWriter(_progress));
        _progressWriter = progress;
        var host = new CliHost(
            output,
            error,
            name => _environment.GetValueOrDefault(name),
            new ScriptedPrompt(this))
        {
            Progress = progress,
            QueryInstalledService = () => _installedService,
            ShadowCopies = _shadowCopies,
            ServiceAccount = _serviceAccount,

            // Nothing but a test pipe nobody serves ever waits this long.
            ServiceConnectTimeout = TimeSpan.FromSeconds(1),
        };

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, _interrupt);
        var exitCode = await CliApp.RunAsync(_offline ? ["--offline", .. args] : args, host, cancellation.Token);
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
