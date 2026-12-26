using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Adjutant.HttpServer.BlazorAdmin;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.BlazorAdmin;

/// <summary>
/// Saving a sign-in provider on the Settings page (#158): a changed authority refuses every user
/// that the provider bound, so it must not take away the last way into the console, and the
/// administrator confirms it first.
/// </summary>
[TestClass]
public class ConsoleSignInProvidersTests
{
    private const string AdminEmail = "admin@example.com";
    private const string MemberEmail = "member@example.com";
    private const string Common = "https://login.microsoftonline.com/common/v2.0";
    private const string Tenant = "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0";

    private static readonly ConsoleActor Admin = new(AdminEmail, UserRole.InstanceAdmin, false);

    private string _directory = "";
    private AdminUserStore _users = null!;
    private TestOptionsMonitor<AdminAuthConfiguration> _config = null!;
    private FakeSettings _settings = null!;
    private ConsoleChangeGate _gate = null!;
    private ConsoleSignInProviders _providers = null!;

    [TestInitialize]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), "adjutant-signinproviders", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _users = new AdminUserStore(NullLogger<AdminUserStore>.Instance, Path.Combine(_directory, "admin-users.json"));
        _users.MigrateRoles([]);
        Configure(allowTokenLogin: false);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    [TestMethod]
    public async Task AnAuthorityChangeThatLocksEveryoneOut_IsRefused_AlsoWhenConfirmed()
    {
        SignIn(AdminEmail, UserRole.InstanceAdmin, Common);

        Assert.AreEqual(ConsoleSignInProviders.LockOutMessage, (await SaveAsync(Tenant)).Error);
        Assert.AreEqual(ConsoleSignInProviders.LockOutMessage, (await SaveAsync(Tenant, confirmed: Tenant)).Error);
        Assert.AreEqual(0, _settings.Saves);
    }

    [TestMethod]
    [DataRow(Common)]
    [DataRow(" HTTPS://Login.MicrosoftOnline.COM/common/v2.0/ ")]
    public async Task AnUnchangedOrRespelledAuthority_IsSavedWithoutAConfirmation(string authority)
    {
        SignIn(AdminEmail, UserRole.InstanceAdmin, Common);

        Assert.IsTrue((await SaveAsync(authority)).Saved);
        Assert.AreEqual(1, _settings.Saves);
    }

    [TestMethod]
    public async Task WithTokenLoginOn_TheChangeNeedsAConfirmationForThatAuthority()
    {
        Configure(allowTokenLogin: true);
        SignIn(AdminEmail, UserRole.InstanceAdmin, Common);
        SignIn(MemberEmail, UserRole.Member, Common);
        SignIn("unlisted@elsewhere.example", UserRole.Member, Common);

        var warned = await SaveAsync(Tenant);
        Assert.IsFalse(warned.Saved);
        Assert.IsNull(warned.Error);
        Assert.AreEqual(2, warned.UsersToRefuse, "a user who is not on the allow-list cannot sign in anyway");

        Assert.IsFalse((await SaveAsync(Tenant, confirmed: "https://other.example")).Saved,
            "a confirmation for another authority does not count");
        Assert.AreEqual(0, _settings.Saves);

        Assert.IsTrue((await SaveAsync(Tenant, confirmed: Tenant)).Saved);
        Assert.AreEqual(1, _settings.Saves);
    }

    [TestMethod]
    public async Task InAutomaticMode_TheChangeIsAllowed_AndTheTokenComesBack()
    {
        Configure(allowTokenLogin: null);
        SignIn(AdminEmail, UserRole.InstanceAdmin, Common);
        Assert.IsFalse(_config.CurrentValue.IsTokenLoginAllowed(_users));

        Assert.IsTrue((await SaveAsync(Tenant, confirmed: Tenant)).Saved);

        Assert.IsTrue(_config.CurrentValue.IsTokenLoginAllowed(_users));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(null)]
    public async Task AnAdminWithNoBoundAuthority_IsNotASureWayIn(bool? allowTokenLogin)
    {
        // The record is from before the authority check. It would adopt the new authority, but only
        // when that authority works, and until then it would keep the automatic token off.
        Configure(allowTokenLogin);
        SignIn(AdminEmail, UserRole.InstanceAdmin, authority: null);

        Assert.AreEqual(ConsoleSignInProviders.LockOutMessage, (await SaveAsync(Tenant)).Error);
        Assert.AreEqual(0, _settings.Saves);
    }

    [TestMethod]
    public async Task AnAdminOfAnotherProvider_IsStillAWayIn()
    {
        SignIn(AdminEmail, UserRole.InstanceAdmin, Common);
        _users.RecordSignIn(MemberEmail, "google", "g", "https://accounts.google.com");
        _users.SetRole(MemberEmail, UserRole.InstanceAdmin);

        Assert.AreEqual(1, (await SaveAsync(Tenant)).UsersToRefuse);
        Assert.IsTrue((await SaveAsync(Tenant, confirmed: Tenant)).Saved);
    }

    [TestMethod]
    public async Task MovingBackToTheBoundAuthority_IsAllowed()
    {
        SignIn(AdminEmail, UserRole.InstanceAdmin, Tenant);
        Assert.IsTrue(_config.CurrentValue.LocksOut(_users.List()), "locked out by an edit on the host");

        Assert.IsTrue((await SaveAsync(Tenant)).Saved);

        Assert.IsFalse(_config.CurrentValue.LocksOut(_users.List()));
    }

    [TestMethod]
    public async Task SettingUpAProviderThatIsNotConfigured_IsNotAnAuthorityChange()
    {
        SignIn(AdminEmail, UserRole.InstanceAdmin, Common);
        _config.CurrentValue.Providers.Remove("microsoft");

        Assert.IsTrue((await SaveAsync(Tenant)).Saved);
    }

    [TestMethod]
    public async Task TheCheck_RunsInsideTheGate()
    {
        SignIn(AdminEmail, UserRole.InstanceAdmin, Common);
        SignIn(MemberEmail, UserRole.InstanceAdmin, Tenant);
        var release = new TaskCompletionSource();
        var other = _gate.RunAsync(async () =>
        {
            await release.Task;
            // The only administrator who could sign in through the new authority is demoted.
            _users.SetRole(MemberEmail, UserRole.Member);
            return true;
        });

        var save = SaveAsync(Tenant, confirmed: Tenant);
        await Task.Delay(50);
        Assert.IsFalse(save.IsCompleted, "the save waits for the other change");

        release.SetResult();
        await other;
        Assert.AreEqual(ConsoleSignInProviders.LockOutMessage, (await save).Error, "the check sees the other change");
    }

    [TestMethod]
    public async Task TheSave_WaitsForTheReload()
    {
        SignIn(AdminEmail, UserRole.InstanceAdmin, Tenant);
        _settings.ReloadDelay = TimeSpan.FromMilliseconds(200);

        await SaveAsync(Tenant);

        Assert.AreEqual(Tenant, _config.CurrentValue.GetProvider("microsoft")!.Authority,
            "the next guarded change sees the new authority");
    }

    [TestMethod]
    public async Task AMember_CannotSaveAProvider()
    {
        var member = new ConsoleActor(MemberEmail, UserRole.Member, false);

        Assert.IsNotNull((await _providers.SaveAsync(member, "microsoft", Common, "id", null)).Error);
        Assert.AreEqual(0, _settings.Saves);
    }

    private void Configure(bool? allowTokenLogin)
    {
        var config = new AdminAuthConfiguration
        {
            AllowedEmails = [AdminEmail, MemberEmail],
            AllowTokenLogin = allowTokenLogin
        };
        config.Providers["google"] = Provider("https://accounts.google.com");
        config.Providers["microsoft"] = Provider(Common);
        _config = new TestOptionsMonitor<AdminAuthConfiguration>(config);
        _settings = new FakeSettings(_config);
        _gate = new ConsoleChangeGate(_config, NullLogger<ConsoleChangeGate>.Instance);
        _providers = new ConsoleSignInProviders(_users, _settings, _config,
            new ConsoleAudit(NullLogger<ConsoleAudit>.Instance), _gate);
    }

    private void SignIn(string email, UserRole role, string? authority)
    {
        _users.RecordSignIn(email, "microsoft", "sub-" + email, authority);
        _users.SetRole(email, role);
    }

    private Task<ProviderSaveResult> SaveAsync(string authority, string? confirmed = null) =>
        _providers.SaveAsync(Admin, "microsoft", authority, "id", null, confirmed);

    private static AdminAuthProviderConfiguration Provider(string authority) =>
        new() { Authority = authority, ClientId = "id", ClientSecret = "secret" };

    private sealed class FakeSettings(TestOptionsMonitor<AdminAuthConfiguration> config) : IAdminAuthConfigurationService
    {
        public int Saves { get; private set; }

        /// <summary>How long the settings take to reload after the write.</summary>
        public TimeSpan ReloadDelay { get; set; }

        public Task SetProviderAsync(string scheme, string authority, string clientId, string? clientSecret,
            string? displayName = null, CancellationToken ct = default)
        {
            Saves++;
            var now = config.CurrentValue;
            var next = new AdminAuthConfiguration { AllowedEmails = now.AllowedEmails, AllowTokenLogin = now.AllowTokenLogin };
            foreach (var (name, provider) in now.Providers)
                next.Providers[name] = provider;
            next.Providers[scheme] = Provider(authority.Trim());

            if (ReloadDelay == TimeSpan.Zero)
                config.Set(next);
            else
                _ = Task.Delay(ReloadDelay, ct).ContinueWith(_ => config.Set(next), TaskScheduler.Default);
            return Task.CompletedTask;
        }

        public Task<bool> AddAllowedEmailAsync(string email, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RemoveAllowedEmailAsync(string email, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> GetAllowedEmailsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<bool> RemoveProviderAsync(string scheme, CancellationToken ct = default) => throw new NotSupportedException();
        public Task SetAllowTokenLoginAsync(bool? allow, CancellationToken ct = default) => throw new NotSupportedException();
    }
}