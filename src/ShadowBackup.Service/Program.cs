using ShadowBackup.Service;

// Runs as the ShadowBackup Windows service when started by the service control manager, else as a console app.
await ServiceApplication.Create(args).RunAsync().ConfigureAwait(false);
