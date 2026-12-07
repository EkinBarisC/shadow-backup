namespace ShadowBackup.Contracts;

/// <summary>The names a client and the service agree on.</summary>
public static class ServiceEndpoint
{
    /// <summary>The named pipe the installed service listens on. Tests and side-by-side instances use other names.</summary>
    public const string DefaultPipeName = "ShadowBackup";

    /// <summary>The Windows service name (<c>sc.exe query ShadowBackup</c>).</summary>
    public const string ServiceName = "ShadowBackup";

    /// <summary>The local group whose members may connect to the service's pipe.</summary>
    public const string UsersGroupName = "Shadow Backup Users";
}

/// <summary>
/// The version of the gRPC protocol in <c>Protos/</c>. Bump it on any change a peer cannot ignore; M3 bumps it once for
/// all its additions (version 2), M4 for its own (version 3).
/// </summary>
public static class ServiceProtocol
{
    public const uint Version = 3;
}
