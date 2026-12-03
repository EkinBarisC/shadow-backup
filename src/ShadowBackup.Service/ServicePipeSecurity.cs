using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

using ShadowBackup.Contracts;

namespace ShadowBackup.Service;

/// <summary>
/// The ACL of the service's pipe (ADR 0007). Only the service account may create pipe instances, so no client can
/// stand up a server that impersonates the service. Members of "Shadow Backup Users" and Administrators may connect.
/// The ACL only decides who can connect; each call is authorized in the service (ADR 0008).
/// </summary>
internal static class ServicePipeSecurity
{
    /// <summary>The ACL for this process's account as the service account, with the local "Shadow Backup Users" group when it exists.</summary>
    public static PipeSecurity Create()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = Create(identity.User!, FindUsersGroup());

        // Clients check the pipe's owner before sending anything (ServiceChannel), and only the service account can make
        // itself the owner. Explicit, because an elevated administrator's objects default to the Administrators group.
        security.SetOwner(identity.User!);
        return security;
    }

    /// <summary>The ACL for an explicit service account and users group (<see langword="null"/> when the group does not exist).</summary>
    public static PipeSecurity Create(SecurityIdentifier serviceAccount, SecurityIdentifier? usersGroup)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(serviceAccount, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        if (usersGroup is not null)
        {
            security.AddAccessRule(new PipeAccessRule(usersGroup, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        }

        return security;
    }

    /// <summary>The SID of the local "Shadow Backup Users" group, or <see langword="null"/> when it has not been created.</summary>
    public static SecurityIdentifier? FindUsersGroup()
    {
        try
        {
            return (SecurityIdentifier)new NTAccount(ServiceEndpoint.UsersGroupName).Translate(typeof(SecurityIdentifier));
        }
        catch (IdentityNotMappedException)
        {
            return null;
        }
    }
}
