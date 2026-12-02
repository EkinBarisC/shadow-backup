namespace ShadowBackup.Service.Authorization;

/// <summary>
/// What a caller must be to call an RPC handler (ADR 0008). Every handler declares one with
/// <see cref="AuthorizeCallerAttribute"/>; a handler without one is refused for everybody.
/// </summary>
internal enum CallerRequirement
{
    /// <summary>Anyone the pipe admits: members of "Shadow Backup Users", Administrators and the service account.</summary>
    AnyMember = 1,

    /// <summary>
    /// The owner of the resource the call names, or an administrator. The resource is known only to the handler, so
    /// the handler checks it with <see cref="Caller.DemandOwnerOrAdministrator"/>.
    /// </summary>
    OwnerOfResource = 2,

    /// <summary>A caller whose token holds an enabled BUILTIN\Administrators (an elevated administrator, or SYSTEM).</summary>
    Administrator = 3,
}

/// <summary>Declares the <see cref="CallerRequirement"/> of an RPC handler method.</summary>
/// <param name="requirement">What the caller must be.</param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
internal sealed class AuthorizeCallerAttribute(CallerRequirement requirement) : Attribute
{
    public CallerRequirement Requirement { get; } = requirement;

    /// <summary>What the call does, for the refusal message ("Removing a repository").</summary>
    public string? Action { get; init; }
}
