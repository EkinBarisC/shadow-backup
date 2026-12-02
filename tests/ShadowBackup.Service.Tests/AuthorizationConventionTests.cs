using System.Reflection;

using Grpc.Core;

using ShadowBackup.Service.Authorization;

namespace ShadowBackup.Service.Tests;

/// <summary>ADR 0008: every RPC handler declares what its caller must be. A handler without a declaration is a build failure here.</summary>
public sealed class AuthorizationConventionTests
{
    [Fact]
    public void Every_RPC_handler_declares_an_authorization_requirement()
    {
        var handlers = RpcHandlers().ToList();

        Assert.NotEmpty(handlers);
        var undeclared = handlers.Where(handler => handler.GetCustomAttribute<AuthorizeCallerAttribute>() is null)
            .Select(handler => $"{handler.DeclaringType!.Name}.{handler.Name}");
        Assert.Empty(undeclared);
    }

    [Fact]
    public void The_handshake_is_open_to_any_member()
    {
        var getInfo = RpcHandlers().Single(handler => handler.Name == nameof(Contracts.ServiceInfo.ServiceInfoBase.GetInfo));

        Assert.Equal(CallerRequirement.AnyMember, getInfo.GetCustomAttribute<AuthorizeCallerAttribute>()!.Requirement);
    }

    [Theory]
    [InlineData(nameof(Contracts.Repositories.RepositoriesBase.Remove))]
    [InlineData(nameof(Contracts.Repositories.RepositoriesBase.ChangePassword))]
    public void Administrative_repository_calls_require_an_administrator(string method)
    {
        var handler = RpcHandlers().Single(h => h.DeclaringType!.BaseType == typeof(Contracts.Repositories.RepositoriesBase) && h.Name == method);

        Assert.Equal(CallerRequirement.Administrator, handler.GetCustomAttribute<AuthorizeCallerAttribute>()!.Requirement);
    }

    /// <summary>
    /// Every method the service's gRPC implementations override from a generated service base (the generated bases
    /// carry <see cref="BindServiceMethodAttribute"/>).
    /// </summary>
    private static IEnumerable<MethodInfo> RpcHandlers() =>
        typeof(ServiceApplication).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && type.BaseType?.GetCustomAttribute<BindServiceMethodAttribute>() is not null)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(method => method.GetBaseDefinition().DeclaringType != method.DeclaringType);
}
