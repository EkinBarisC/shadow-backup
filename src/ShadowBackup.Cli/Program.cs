using ShadowBackup.Cli;

return await CliApp.RunAsync(args, CliHost.FromConsole(), CancellationToken.None).ConfigureAwait(false);
