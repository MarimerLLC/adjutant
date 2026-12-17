using System.Security.Claims;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Adjutant.HttpServer.BlazorAdmin;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.BlazorAdmin;

/// <summary>
/// A demotion or a disable must take effect on sessions that are already open: the session
/// check of every request and of the circuit, and <see cref="ConsoleAccess"/>, read the live
/// role and state.
/// </summary>
[TestClass]
public class ConsoleRoleSessionTests
{
    private const string Email = "user@example.com";
    private string _directory = "";
    private AdminUserStore _users = null!;
    private AdminAuthConfiguration _config = null!;

    [TestInitialize]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), "adjutant-rolesession", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _users = new AdminUserStore(NullLogger<AdminUserStore>.Instance, Path.Combine(_directory, "admin-users.json"));
        _users.RecordSignIn(Email, "google", "sub-1");
        _config = new AdminAuthConfiguration { AllowedEmails = [Email] };
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private static ClaimsPrincipal Session(UserRole? role) =>
        AdminSignInProcessor.BuildAdminPrincipal(Email, "google", "sub-1", role);

    [TestMethod]
    public void ASessionWithTheCurrentRole_Stands()
    {
        _users.SetRole(Email, UserRole.InstanceAdmin);

        Assert.AreEqual(AdminSessionPolicy.Reason.None, AdminSessionPolicy.Evaluate(Session(UserRole.InstanceAdmin), _config, _users));
    }

    [TestMethod]
    public void ADemotion_ChangesTheRoleOfTheSession()
    {
        var session = Session(UserRole.InstanceAdmin);
        _users.SetRole(Email, UserRole.Member);

        Assert.AreEqual(AdminSessionPolicy.Reason.RoleChanged, AdminSessionPolicy.Evaluate(session, _config, _users));
        var refreshed = AdminSessionPolicy.WithRole(session, UserRole.Member);
        Assert.AreEqual(UserRole.Member, AdminSessionPolicy.GetRoleClaim(refreshed));
        Assert.AreEqual(AdminSessionPolicy.Reason.None, AdminSessionPolicy.Evaluate(refreshed, _config, _users));
    }

    [TestMethod]
    public void ADisable_EndsTheSession()
    {
        var session = Session(UserRole.Member);
        _users.SetEnabled(Email, false);

        Assert.AreEqual(AdminSessionPolicy.Reason.UserDisabled, AdminSessionPolicy.Evaluate(session, _config, _users));
    }

    [TestMethod]
    public void ConsoleAccess_ReadsTheLiveRoleAndState()
    {
        _users.SetRole(Email, UserRole.InstanceAdmin);
        var access = new ConsoleAccess(_users, new TestOptionsMonitor<AdminAuthConfiguration>(_config), null!);
        var session = Session(UserRole.InstanceAdmin);
        Assert.IsTrue(ConsoleAccess.IsInstanceAdmin(access.Resolve(session)));

        // The cookie still says InstanceAdmin, but the store does not.
        _users.SetRole(Email, UserRole.Member);
        Assert.IsFalse(ConsoleAccess.IsInstanceAdmin(access.Resolve(session)));

        _users.SetEnabled(Email, false);
        Assert.IsNull(access.Resolve(session));
    }

    [TestMethod]
    public void ConsoleAccess_RefusesAnAddressThatIsNoLongerListed()
    {
        var monitor = new TestOptionsMonitor<AdminAuthConfiguration>(_config);
        var access = new ConsoleAccess(_users, monitor, null!);
        Assert.IsNotNull(access.Resolve(Session(UserRole.Member)));

        monitor.Set(new AdminAuthConfiguration { AllowedEmails = ["other@example.com"] });

        Assert.IsNull(access.Resolve(Session(UserRole.Member)));
    }
}
