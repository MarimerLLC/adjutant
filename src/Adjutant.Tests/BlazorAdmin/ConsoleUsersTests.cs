using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Adjutant.HttpServer.BlazorAdmin;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.BlazorAdmin;

/// <summary>
/// User management on the Users page: only an instance administrator may change users, the
/// last administrator who can sign in cannot be removed while token login is off, and removing
/// a user revokes their credentials.
/// </summary>
[TestClass]
public class ConsoleUsersTests
{
    private const string AdminEmail = "admin@example.com";
    private const string MemberEmail = "member@example.com";

    private static readonly ConsoleActor Admin = new(AdminEmail, UserRole.InstanceAdmin, false);
    private static readonly ConsoleActor Member = new(MemberEmail, UserRole.Member, false);

    private string _directory = "";
    private AdminUserStore _users = null!;
    private TestOptionsMonitor<AdminAuthConfiguration> _config = null!;
    private FakeAllowList _allowList = null!;
    private FakeRevoker _revoker = null!;
    private ConsoleUsers _consoleUsers = null!;

    [TestInitialize]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), "adjutant-consoleusers", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _users = new AdminUserStore(NullLogger<AdminUserStore>.Instance, Path.Combine(_directory, "admin-users.json"));
        _users.MigrateRoles([]);
        _config = new TestOptionsMonitor<AdminAuthConfiguration>(Config([AdminEmail, MemberEmail], false));
        _allowList = new FakeAllowList(_config);
        _revoker = new FakeRevoker();
        _consoleUsers = new ConsoleUsers(_users, _allowList, _config, _revoker,
            new ConsoleAudit(NullLogger<ConsoleAudit>.Instance), new ConsoleChangeGate(_config, NullLogger<ConsoleChangeGate>.Instance));

        _users.RecordSignIn(AdminEmail, "google", "admin-sub");
        _users.SetRole(AdminEmail, UserRole.InstanceAdmin);
        _users.RecordSignIn(MemberEmail, "google", "member-sub");
    }

    /// <summary>A configuration with a working Google provider, so a Google sign-in counts.</summary>
    private static AdminAuthConfiguration Config(List<string> entries, bool? allowTokenLogin)
    {
        var config = new AdminAuthConfiguration { AllowedEmails = entries, AllowTokenLogin = allowTokenLogin };
        config.Providers["google"] = new AdminAuthProviderConfiguration
        {
            Authority = "https://accounts.google.com",
            ClientId = "id",
            ClientSecret = "secret"
        };
        return config;
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [TestMethod]
    public async Task AMember_CannotManageUsers()
    {
        Assert.IsNotNull(await _consoleUsers.AddAsync(Member, "new@example.com"));
        Assert.IsNotNull(await _consoleUsers.SetRoleAsync(Member, MemberEmail, UserRole.InstanceAdmin));
        Assert.IsNotNull(await _consoleUsers.SetEnabledAsync(Member, AdminEmail, false));
        Assert.IsNotNull(await _consoleUsers.RemoveAsync(Member, AdminEmail));
        Assert.IsNotNull(await _consoleUsers.AddAsync(null, "new@example.com"));

        Assert.AreEqual(UserRole.Member, _users.GetRole(MemberEmail));
        Assert.IsTrue(_users.IsEnabled(AdminEmail));
    }

    [TestMethod]
    public async Task ANewUser_IsAMember_AndCanGetARoleBeforeTheFirstSignIn()
    {
        Assert.IsNull(await _consoleUsers.AddAsync(Admin, "New@Example.com"));
        Assert.AreEqual(UserRole.Member, _users.GetRole("new@example.com"));
        CollectionAssert.Contains(_config.CurrentValue.AllowedEmails, "new@example.com");

        Assert.IsNull(await _consoleUsers.SetRoleAsync(Admin, "new@example.com", UserRole.InstanceAdmin));
        Assert.AreEqual(UserRole.InstanceAdmin, _users.GetRole("new@example.com"));
    }

    [TestMethod]
    public async Task TheReservedRole_CannotBeGiven()
    {
        Assert.IsNotNull(await _consoleUsers.SetRoleAsync(Admin, MemberEmail, UserRole.OrganizationAdmin));
        Assert.AreEqual(UserRole.Member, _users.GetRole(MemberEmail));
    }

    [TestMethod]
    public async Task TheLastInstanceAdmin_CannotBeDemotedDisabledOrRemoved_WhenTokenLoginIsOff()
    {
        Assert.AreEqual(ConsoleUsers.LockOutMessage, await _consoleUsers.SetRoleAsync(Admin, AdminEmail, UserRole.Member));
        Assert.AreEqual(ConsoleUsers.LockOutMessage, await _consoleUsers.SetEnabledAsync(Admin, AdminEmail, false));
        Assert.AreEqual(ConsoleUsers.LockOutMessage, await _consoleUsers.RemoveAsync(Admin, AdminEmail));

        Assert.IsTrue(_users.IsInstanceAdmin(AdminEmail));
        CollectionAssert.Contains(_config.CurrentValue.AllowedEmails, AdminEmail);
    }

    [TestMethod]
    public async Task AnAdminWhoNeverSignedIn_DoesNotCountAsAWayBackIn()
    {
        _users.SetRole("pending@example.com", UserRole.InstanceAdmin);
        _config.Set(Config([AdminEmail, MemberEmail, "pending@example.com"], false));

        Assert.AreEqual(ConsoleUsers.LockOutMessage, await _consoleUsers.SetRoleAsync(Admin, AdminEmail, UserRole.Member));
    }

    [TestMethod]
    public async Task WithASecondAdmin_TheFirstCanBeDemoted()
    {
        _users.SetRole(MemberEmail, UserRole.InstanceAdmin);

        Assert.IsNull(await _consoleUsers.SetRoleAsync(Admin, AdminEmail, UserRole.Member));
        Assert.AreEqual(UserRole.Member, _users.GetRole(AdminEmail));
    }

    [TestMethod]
    public async Task WithTokenLoginOn_TheLastAdminCanBeDemoted()
    {
        _config.Set(Config([AdminEmail, MemberEmail], true));

        Assert.IsNull(await _consoleUsers.SetRoleAsync(Admin, AdminEmail, UserRole.Member));
    }

    [TestMethod]
    public async Task DisablingAUser_KeepsTheirCredentials()
    {
        Assert.IsNull(await _consoleUsers.SetEnabledAsync(Admin, MemberEmail, false));

        Assert.IsFalse(_users.IsEnabled(MemberEmail));
        Assert.AreEqual(0, _revoker.Revoked.Count, "a disable is undone by an enable, so nothing is revoked");
    }

    [TestMethod]
    public async Task RemovingAUser_RevokesTheirKeysAndApps_AndKeepsTheirBinding()
    {
        _users.RecordSignIn(MemberEmail, "google", "member-sub", "https://accounts.google.com");

        Assert.IsNull(await _consoleUsers.RemoveAsync(Admin, MemberEmail));

        CollectionAssert.AreEqual(new[] { MemberEmail }, _revoker.Revoked);
        CollectionAssert.DoesNotContain(_config.CurrentValue.AllowedEmails, MemberEmail);
        var record = _users.Find(MemberEmail);
        Assert.IsNotNull(record, "the record stays, so the subject binding stays");
        Assert.AreEqual("google", record.Provider);
        Assert.AreEqual("member-sub", record.Subject);
        Assert.AreEqual("https://accounts.google.com", record.Authority);
    }

    [TestMethod]
    public async Task ARemovedUserWhoIsAddedAgain_MustSignInAsTheSamePerson()
    {
        // An administrator must not be able to remove a member, add the address again and bind
        // their own identity to it at the next sign-in.
        Assert.IsNull(await _consoleUsers.RemoveAsync(Admin, MemberEmail));
        Assert.IsNull(await _consoleUsers.AddAsync(Admin, MemberEmail));

        Assert.AreEqual(AdminSignInResult.SubjectMismatch, _users.RecordSignIn(MemberEmail, "google", "attacker-sub"));
        Assert.AreEqual(AdminSignInResult.Recognized, _users.RecordSignIn(MemberEmail, "google", "member-sub"));
    }

    [TestMethod]
    public async Task ARemovedAdministrator_IsAMemberWhenAddedAgain()
    {
        _users.SetRole(MemberEmail, UserRole.InstanceAdmin);

        Assert.IsNull(await _consoleUsers.RemoveAsync(Admin, MemberEmail));
        Assert.AreEqual(UserRole.Member, _users.GetRole(MemberEmail), "removal demotes the user");

        Assert.IsNull(await _consoleUsers.AddAsync(Admin, MemberEmail));
        Assert.AreEqual(UserRole.Member, _users.GetRole(MemberEmail));
    }

    [TestMethod]
    public async Task TheDemotionOnRemoval_DoesNotDependOnAGuardedUpdate()
    {
        // The removal is guarded. The demotion after it must always happen: a kept record with the
        // old role would make the address an administrator again when it is added back.
        _users.SetRole(MemberEmail, UserRole.InstanceAdmin);
        var consoleUsers = new ConsoleUsers(new RefusesGuardedUpdates(_users), _allowList, _config, _revoker,
            new ConsoleAudit(NullLogger<ConsoleAudit>.Instance), new ConsoleChangeGate(_config, NullLogger<ConsoleChangeGate>.Instance));

        Assert.IsNull(await consoleUsers.RemoveAsync(Admin, MemberEmail));

        Assert.AreEqual(UserRole.Member, _users.GetRole(MemberEmail));
    }

    [TestMethod]
    public async Task ARemovedUser_IsNotListed_AndIsNotAListedAdministrator()
    {
        _users.SetRole(MemberEmail, UserRole.InstanceAdmin);
        Assert.IsNull(await _consoleUsers.RemoveAsync(Admin, MemberEmail));

        var rows = await _consoleUsers.ListAsync();

        Assert.IsFalse(rows.Any(r => r.Email == MemberEmail), "the kept record of a removed user is not shown");
        Assert.IsFalse(_config.CurrentValue.HasListedInstanceAdmin(_users.List().Where(u => u.Email == MemberEmail)),
            "the kept record does not stop the automatic promotion");
    }

    [TestMethod]
    public async Task RemovingADomainEntry_OffboardsEveryUserItLetIn()
    {
        _config.Set(Config([AdminEmail, "@team.example"], false));
        _users.RecordSignIn("a@team.example", "google", "a");
        _users.RecordSignIn("b@team.example", "google", "b");

        Assert.IsNull(await _consoleUsers.RemoveAsync(Admin, "@team.example"));

        CollectionAssert.AreEquivalent(new[] { "a@team.example", "b@team.example", MemberEmail }, _revoker.Revoked);
        Assert.IsNotNull(_users.Find(AdminEmail));
    }

    [TestMethod]
    public async Task List_ShowsEntriesAndTheUsersADomainLetIn()
    {
        _config.Set(Config([AdminEmail, "@team.example"], null));
        _users.RecordSignIn("a@team.example", "google", "a");

        var rows = await _consoleUsers.ListAsync();

        CollectionAssert.AreEqual(new[] { "a@team.example", AdminEmail, "@team.example" }, rows.Select(r => r.Email).ToArray());
        Assert.IsFalse(rows[0].IsListed);
        Assert.IsTrue(rows[2].IsDomain);
        Assert.AreEqual(UserRole.InstanceAdmin, rows[1].Role);
        Assert.IsFalse(rows.Any(r => r.Email == MemberEmail), "a user on no entry cannot sign in, so is not listed");
    }

    [TestMethod]
    public void FileKeyStore_RevokeAllOwnedBy_RevokesOnlyThatOwnersKeys()
    {
        var store = new FileMcpKeyStore(NullLogger<FileMcpKeyStore>.Instance, Path.Combine(_directory, "keys.json"));
        var (own, _) = store.Create("mine", null, [], MemberEmail);
        var (other, _) = store.Create("other", null, [], AdminEmail);
        var (legacy, _) = store.Create("legacy", null, []);

        Assert.AreEqual(1, store.RevokeAllOwnedBy("MEMBER@example.com"));

        var keys = store.List().ToDictionary(k => k.Id);
        Assert.IsFalse(keys[own.Id].IsActive);
        Assert.IsTrue(keys[other.Id].IsActive);
        Assert.IsTrue(keys[legacy.Id].IsActive);
    }

    [TestMethod]
    public void FileKeyStore_RevokeAsAdministrator_RevokesAnyKey_AndRevokeKeepsItsOwnerCheck()
    {
        var store = new FileMcpKeyStore(NullLogger<FileMcpKeyStore>.Instance, Path.Combine(_directory, "keys.json"));
        var (key, _) = store.Create("mine", null, [], MemberEmail);

        Assert.IsFalse(store.Revoke(key.Id, AdminEmail), "a plain revoke is for the owner only");
        Assert.IsTrue(store.RevokeAsAdministrator(key.Id));
        Assert.IsFalse(store.List().Single().IsActive);
    }

    private sealed class FakeAllowList(TestOptionsMonitor<AdminAuthConfiguration> config) : IAdminAuthConfigurationService
    {
        private void Set(List<string> entries) => config.Set(Config(entries, config.CurrentValue.AllowTokenLogin));

        public Task<bool> AddAllowedEmailAsync(string email, CancellationToken ct = default)
        {
            var entries = config.CurrentValue.AllowedEmails.ToList();
            if (entries.Contains(email))
                return Task.FromResult(false);
            Set([.. entries, email]);
            return Task.FromResult(true);
        }

        public Task<bool> RemoveAllowedEmailAsync(string email, CancellationToken ct = default)
        {
            var entries = config.CurrentValue.AllowedEmails.ToList();
            var removed = entries.Remove(email);
            Set(entries);
            return Task.FromResult(removed);
        }

        public Task<IReadOnlyList<string>> GetAllowedEmailsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(config.CurrentValue.AllowedEmails.ToList());

        public Task SetProviderAsync(string scheme, string authority, string clientId, string? clientSecret,
            string? displayName = null, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> RemoveProviderAsync(string scheme, CancellationToken ct = default) => throw new NotSupportedException();

        public Task SetAllowTokenLoginAsync(bool? allow, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The real store, except that every guarded change is refused.</summary>
    private sealed class RefusesGuardedUpdates(IAdminUserStore inner) : IAdminUserStore
    {
        public IReadOnlyList<AdminUser> List() => inner.List();
        public bool HasRecordedSignIn(IEnumerable<string> providers) => inner.HasRecordedSignIn(providers);
        public AdminUser? Find(string? email) => inner.Find(email);
        public AdminSignInResult RecordSignIn(string email, string provider, string? subject, string? authority = null, string? clientId = null) =>
            inner.RecordSignIn(email, provider, subject, authority, clientId);
        public bool Remove(string email) => inner.Remove(email);
        public void SetRole(string email, UserRole role) => inner.SetRole(email, role);
        public void SetEnabled(string email, bool enabled) => inner.SetEnabled(email, enabled);
        public bool TryUpdate(string email, Func<AdminUser, AdminUser> change,
            Func<IReadOnlyList<AdminUser>, IReadOnlyList<AdminUser>, bool> accept) => false;
    }

    private sealed class FakeRevoker : IUserCredentialRevoker
    {
        public List<string> Revoked { get; } = [];

        public Task<(int Keys, int Apps)> RevokeAllAsync(string email, CancellationToken ct = default)
        {
            Revoked.Add(email);
            return Task.FromResult((1, 1));
        }
    }
}
