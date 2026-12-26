using Adjutant.Core.Configuration;
using Adjutant.Core.Security;

namespace Adjutant.Tests.Configuration;

/// <summary>
/// How the tri-state <see cref="AdminAuthConfiguration.AllowTokenLogin"/> resolves. The admin token
/// is the only way into the console while no provider works, so the automatic setting must keep it
/// until a provider sign-in has actually succeeded (#125).
/// </summary>
[TestClass]
public class AdminAuthConfigurationTests
{
    private static AdminAuthConfiguration Config(bool? allowTokenLogin, bool withProvider)
    {
        var config = new AdminAuthConfiguration { AllowTokenLogin = allowTokenLogin };
        if (withProvider)
        {
            config.Providers["microsoft"] = new AdminAuthProviderConfiguration
            {
                Authority = "https://login.microsoftonline.com/common/v2.0",
                ClientId = "id",
                ClientSecret = "secret"
            };
        }

        return config;
    }

    [TestMethod]
    public void Automatic_AllowsTheTokenOnAFreshServer()
    {
        Assert.IsTrue(Config(null, withProvider: false).IsTokenLoginAllowed(oidcSignInRecorded: false));
    }

    [TestMethod]
    public void Automatic_KeepsTheTokenWhileAConfiguredProviderHasNotWorkedYet()
    {
        // The lock-out in #125: a provider saved with the secret ID instead of its value.
        Assert.IsTrue(Config(null, withProvider: true).IsTokenLoginAllowed(oidcSignInRecorded: false));
    }

    [TestMethod]
    public void Automatic_RemovesTheTokenAfterTheFirstSuccessfulProviderSignIn()
    {
        Assert.IsFalse(Config(null, withProvider: true).IsTokenLoginAllowed(oidcSignInRecorded: true));
    }

    [TestMethod]
    public void Automatic_ComesBackWhenEveryProviderIsRemoved()
    {
        // With no provider left there is no other way in, whatever worked before.
        Assert.IsTrue(Config(null, withProvider: false).IsTokenLoginAllowed(oidcSignInRecorded: true));
    }

    [TestMethod]
    public void Automatic_IgnoresSignInsThroughAProviderNoLongerConfigured()
    {
        // Google worked once, then was replaced by a Microsoft provider that has not worked yet.
        var users = new FakeUsers(Admin("admin@example.com", "google"));
        Assert.IsTrue(Listed(Config(null, withProvider: true)).IsTokenLoginAllowed(users));

        users.Users.Add(Admin("admin@example.com", "microsoft"));
        Assert.IsFalse(Listed(Config(null, withProvider: true)).IsTokenLoginAllowed(users));
    }

    [TestMethod]
    public void Automatic_KeepsTheTokenAfterAMemberSignsIn()
    {
        // A member cannot manage the server, so the token is still the only way to do it.
        var users = new FakeUsers(Admin("member@example.com", "microsoft") with { Role = UserRole.Member });
        Assert.IsTrue(Listed(Config(null, withProvider: true)).IsTokenLoginAllowed(users));
    }

    [TestMethod]
    public void Automatic_KeepsTheTokenWhenTheOnlyAdminIsDisabledOrNoLongerListed()
    {
        var disabled = new FakeUsers(Admin("admin@example.com", "microsoft") with { Enabled = false });
        Assert.IsTrue(Listed(Config(null, withProvider: true)).IsTokenLoginAllowed(disabled));

        var unlisted = new FakeUsers(Admin("admin@example.com", "microsoft"));
        Assert.IsTrue(Config(null, withProvider: true).IsTokenLoginAllowed(unlisted),
            "an administrator who is no longer on the allow-list cannot sign in");
    }

    [TestMethod]
    public void Automatic_RemovesTheTokenOnceAnInstanceAdminCanSignIn()
    {
        var users = new FakeUsers(Admin("admin@example.com", "microsoft"));
        Assert.IsFalse(Listed(Config(null, withProvider: true)).IsTokenLoginAllowed(users));
    }

    [TestMethod]
    public void LocksOut_RefusesTurningTheTokenOffWithNoReachableAdmin()
    {
        var config = Listed(Config(null, withProvider: true));
        var member = new[] { Admin("admin@example.com", "microsoft") with { Role = UserRole.Member } };
        var admin = new[] { Admin("admin@example.com", "microsoft") };

        Assert.IsTrue(config.LocksOut(member, allowTokenLoginAfter: false));
        Assert.IsFalse(config.LocksOut(admin, allowTokenLoginAfter: false));
        Assert.IsFalse(config.LocksOut(member, allowTokenLoginAfter: null), "automatic mode brings the token back");
        Assert.IsTrue(config.LocksOut(admin, allowTokenLoginAfter: false, providerSchemesAfter: []),
            "removing the last provider of the last administrator leaves no way in");
    }

    [TestMethod]
    public void Automatic_ComesBackWhenTheProviderMovesToAnotherAuthority()
    {
        // The administrator is bound to the old authority, so the sign-in would be refused.
        var users = new FakeUsers(Admin("admin@example.com", "microsoft") with { Authority = "https://old.example/v2.0" });
        Assert.IsTrue(Listed(Config(null, withProvider: true)).IsTokenLoginAllowed(users));

        users.Users.Add(Admin("admin@example.com", "microsoft") with { Authority = "https://Login.MicrosoftOnline.com/common/v2.0/" });
        Assert.IsFalse(Listed(Config(null, withProvider: true)).IsTokenLoginAllowed(users));
    }

    [TestMethod]
    public void LocksOut_DoesNotCountAnAdminWhoIsBoundToAnotherAuthority()
    {
        var bound = new[] { Admin("admin@example.com", "microsoft") with { Authority = "https://old.example/v2.0" } };
        Assert.IsTrue(Listed(Config(null, withProvider: true)).LocksOut(bound, allowTokenLoginAfter: false));
    }

    private static AdminUser Admin(string email, string provider) => new()
    {
        Email = email,
        Provider = provider,
        Subject = "sub",
        Role = UserRole.InstanceAdmin
    };

    private static AdminAuthConfiguration Listed(AdminAuthConfiguration config)
    {
        config.AllowedEmails.Add("admin@example.com");
        config.AllowedEmails.Add("member@example.com");
        return config;
    }

    /// <summary>Returns the given users. A later entry for the same address replaces the earlier one.</summary>
    private sealed class FakeUsers(params AdminUser[] users) : IAdminUserStore
    {
        public List<AdminUser> Users { get; } = [.. users];

        public bool HasRecordedSignIn(IEnumerable<string> configured) => throw new NotSupportedException();

        public IReadOnlyList<AdminUser> List() =>
            Users.GroupBy(u => u.Email).Select(g => g.Last()).ToList();
        public AdminUser? Find(string? email) => null;
        public AdminSignInResult RecordSignIn(string email, string provider, string? subject, string? authority = null, string? clientId = null) =>
            throw new NotSupportedException();
        public bool Remove(string email) => throw new NotSupportedException();
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public void AnExplicitValueOverridesTheAutomaticRule(bool withProvider, bool oidcSignInRecorded)
    {
        Assert.IsTrue(Config(true, withProvider).IsTokenLoginAllowed(oidcSignInRecorded));
        Assert.IsFalse(Config(false, withProvider).IsTokenLoginAllowed(oidcSignInRecorded));
    }
}
