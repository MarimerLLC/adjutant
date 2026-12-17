using System.Reflection;
using Adjutant.Auth;
using Adjutant.Core.Services;
using Adjutant.HttpServer.Admin;
using Adjutant.HttpServer.BlazorAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Adjutant.Tests.BlazorAdmin;

/// <summary>
/// Every console decision goes through <see cref="ConsoleAccess"/>. These tests fail when a new
/// <c>/admin</c> endpoint or console page skips it, so the rule cannot be lost by accident.
/// </summary>
[TestClass]
public class ConsoleAccessCoverageTests
{
    // Endpoints that start or end a console session. They act on no account and on nothing an
    // administrator manages.
    private static readonly HashSet<string> SessionEndpoints =
    [
        "/admin/auth/login/{scheme}",
        "/admin/auth/logout"
    ];

    // Pages that only an instance administrator may open.
    private static readonly HashSet<string> AdministrationPages =
    [
        "/admin/ui/users",
        "/admin/ui/providers",
        "/admin/ui/providers/add",
        "/admin/ui/providers/{ProviderId}/edit",
        "/admin/ui/all-accounts",
        "/admin/ui/settings"
    ];

    // Pages that show nothing but a message.
    private static readonly HashSet<string> MessagePages = ["/admin/ui/denied"];

    [TestMethod]
    public void EveryAdminEndpoint_TakesConsoleAccess()
    {
        var endpoints = AdminEndpointsAndHandlers();
        Assert.IsTrue(endpoints.Count >= 15, "the enumeration must find the admin endpoints");

        foreach (var (pattern, verbs, handler) in endpoints)
        {
            if (SessionEndpoints.Contains(pattern))
                continue;

            Assert.IsTrue(handler.GetParameters().Any(p => p.ParameterType == typeof(ConsoleAccess)),
                $"{verbs} {pattern} must take ConsoleAccess and ask it before it acts.");
        }
    }

    [TestMethod]
    public void EveryAccountEndpoint_IsCovered()
    {
        var accountEndpoints = AdminEndpointsAndHandlers().Where(e => e.Pattern.Contains("{accountId}")).ToList();

        Assert.IsTrue(accountEndpoints.Count >= 10);
        Assert.IsTrue(accountEndpoints.All(e => e.Handler.GetParameters().Any(p => p.ParameterType == typeof(ConsoleAccess))));
    }

    [TestMethod]
    public void EveryConsolePage_IsProtected()
    {
        var pages = typeof(ConsoleAccess).Assembly.GetTypes()
            .Where(type => typeof(IComponent).IsAssignableFrom(type))
            .SelectMany(type => type.GetCustomAttributes<RouteAttribute>().Select(route => (Type: type, route.Template)))
            .Where(page => page.Template.StartsWith("/admin/ui", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.IsTrue(pages.Count >= 12, "the enumeration must find the console pages");

        foreach (var (type, template) in pages)
        {
            if (type.IsDefined(typeof(AllowAnonymousAttribute)))
            {
                Assert.IsTrue(template is "/admin/ui/login" or "/admin/ui/claim", $"{template} must not be anonymous.");
                continue;
            }

            var authorize = type.GetCustomAttribute<AuthorizeAttribute>();
            Assert.IsNotNull(authorize, $"{template} must require a signed-in user.");

            if (AdministrationPages.Contains(template))
            {
                Assert.AreEqual(ConsolePolicies.InstanceAdmin, authorize.Policy,
                    $"{template} is for instance administrators only.");
                Assert.IsTrue(InjectsConsoleAccess(type),
                    $"{template} must check the live role again for each change.");
                continue;
            }

            if (MessagePages.Contains(template))
                continue;

            Assert.IsTrue(InjectsConsoleAccess(type),
                $"{template} must ask ConsoleAccess about the accounts it shows or changes.");
        }

        foreach (var page in AdministrationPages)
            Assert.IsTrue(pages.Any(p => p.Template == page), $"{page} no longer exists; update this test.");
    }

    private static bool InjectsConsoleAccess(Type page) =>
        page.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Any(p => p.PropertyType == typeof(ConsoleAccess) && p.IsDefined(typeof(InjectAttribute)));

    private static List<(string Pattern, string Verbs, MethodInfo Handler)> AdminEndpointsAndHandlers()
    {
        var builder = WebApplication.CreateSlimBuilder();
        // The handlers are never called. The registrations only tell the endpoint factory that
        // these parameters come from the services, as in the real server.
        foreach (var service in new[]
                 {
                     typeof(ConsoleAccess), typeof(ConsoleAudit), typeof(IAccountRegistry),
                     typeof(IAccountConfigurationService), typeof(IProviderConfigurationService),
                     typeof(DeviceCodeAuthManager), typeof(GoogleOAuthManager)
                 })
            builder.Services.AddSingleton(service, _ => throw new InvalidOperationException("not used"));

        var app = builder.Build();
        app.MapAdminEndpoints();
        app.MapAdminAuthEndpoints();

        return ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/admin", StringComparison.OrdinalIgnoreCase) == true)
            .Select(endpoint => (
                endpoint.RoutePattern.RawText!,
                string.Join(",", endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []),
                endpoint.Metadata.GetMetadata<MethodInfo>() ?? throw new AssertFailedException($"{endpoint.DisplayName} has no handler method")))
            .ToList();
    }
}
