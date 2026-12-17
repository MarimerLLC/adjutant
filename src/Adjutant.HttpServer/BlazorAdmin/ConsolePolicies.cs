using Microsoft.AspNetCore.Authorization;

namespace Adjutant.HttpServer.BlazorAdmin;

/// <summary>
/// Authorization policies of the console. The pages for users, providers, all accounts and
/// settings carry <see cref="InstanceAdmin"/>, so the server refuses them to a member both on
/// the HTTP request and on navigation inside an open circuit.
/// </summary>
public static class ConsolePolicies
{
    public const string InstanceAdmin = "ConsoleInstanceAdmin";

    /// <summary>The page that a refused request goes to.</summary>
    public const string DeniedPath = "/admin/ui/denied";

    public static AuthorizationBuilder AddConsolePolicies(this AuthorizationBuilder builder)
    {
        builder.Services.AddSingleton<IAuthorizationHandler, InstanceAdminHandler>();
        return builder.AddPolicy(InstanceAdmin, policy => policy
            .RequireAuthenticatedUser()
            .AddRequirements(new InstanceAdminRequirement()));
    }
}

public sealed class InstanceAdminRequirement : IAuthorizationRequirement;

/// <summary>Reads the role through <see cref="ConsoleAccess"/>, so it is the live role, not the one in the cookie.</summary>
public sealed class InstanceAdminHandler(ConsoleAccess access) : AuthorizationHandler<InstanceAdminRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, InstanceAdminRequirement requirement)
    {
        if (ConsoleAccess.IsInstanceAdmin(access.Resolve(context.User)))
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
