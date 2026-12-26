using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Adjutant.HttpServer.BlazorAdmin;
using Adjutant.Tests.Helpers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.BlazorAdmin;

/// <summary>
/// Saving a sign-in provider on the Settings page (#158): a changed authority, or a changed
/// Microsoft client ID, refuses every user that the provider bound, so it must not take away the last way into the console, and the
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
    public async Task AChangedMicrosoftClientId_ThatLocksEveryoneOut_IsRefused()
    {
        SignIn(AdminEmail, UserRole.InstanceAdmin, Common, "id");

        var result = await SaveAsync(Common, clientId: "new-id", confirmed: Common);

        Assert.AreEqual(ConsoleSignInProviders.LockOutMessage, result.Error);
        Assert.AreEqual(0, _settings.Saves);
        Assert.AreEqual(AdminSignInResult.SubjectMismatch,
            _users.RecordSignIn(AdminEmail, "microsoft", "subject-for-new-id", Common, "new-id"),
            "Microsoft gives the same user another subject for another client ID");
    }

    [TestMethod]
    [DataRow("id")]
    [DataRow(null)]
    public async Task InAutomaticMode_AChangedMicrosoftClientId_BringsTheTokenBack(string? recordedClientId)
    {
        // Null: a record from before the client ID was kept.
        Configure(allowTokenLogin: null);
        SignIn(AdminEmail, UserRole.InstanceAdmin, Common, recordedClientId);

        var warned = await SaveAsync(Common, clientId: "new-id");
        Assert.AreEqual(1, warned.UsersToRefuse);
        Assert.AreEqual("subject", warned.ValuesToClear);
        Assert.IsFalse((await SaveAsync(Common, clientId: "other-id", confirmed: Common, confirmedClientId: "new-id")).Saved,
            "a confirmation for another client ID does not count");

        Assert.IsTrue((await SaveAsync(Common, clientId: "new-id", confirmed: Common)).Saved);
        Assert.IsTrue(_config.CurrentValue.IsTokenLoginAllowed(_users));

        // Moving back lets the administrator in again.
        Assert.IsTrue((await SaveAsync(Common, clientId: "id")).Saved);
        Assert.IsFalse(_config.CurrentValue.IsTokenLoginAllowed(_users));
    }

    [TestMethod]
    public async Task AChangeOfBothValues_NamesBothValuesToClear()
    {
        Configure(allowTokenLogin: true);
        SignIn(AdminEmail, UserRole.InstanceAdmin, Common, "id");

        Assert.AreEqual("authority and subject", (await SaveAsync(Tenant, clientId: "new-id")).ValuesToClear);
    }

    [TestMethod]
    public async Task AChangedGoogleClientId_KeepsTheSubjects_AndIsSaved()
    {
        _users.RecordSignIn(AdminEmail, "google", "g", "https://accounts.google.com", "id");
        _users.SetRole(AdminEmail, UserRole.InstanceAdmin);

        var result = await _providers.SaveAsync(Admin, "google", "https://accounts.google.com", "new-id", null);

        Assert.IsTrue(result.Saved);
        Assert.IsFalse(_config.CurrentValue.LocksOut(_users.List()));
    }

    [TestMethod]
    public void AClearedSubject_AdoptsTheNewClientId()
    {
        SignIn(AdminEmail, UserRole.InstanceAdmin, Common, "old-id");
        Assert.IsTrue(_config.CurrentValue.LocksOut(_users.List()));

        _users.TryUpdate(AdminEmail, u => u with { Subject = null }, (_, _) => true);

        Assert.IsFalse(_config.CurrentValue.LocksOut(_users.List()));
        Assert.AreEqual(AdminSignInResult.Recognized, _users.RecordSignIn(AdminEmail, "microsoft", "new-sub", Common, "id"));
        Assert.AreEqual("id", _users.Find(AdminEmail)!.ClientId);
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

    private void SignIn(string email, UserRole role, string? authority, string? clientId = null)
    {
        _users.RecordSignIn(email, "microsoft", "sub-" + email, authority, clientId);
        _users.SetRole(email, role);
    }

    /// <param name="confirmed">The confirmed authority, or null for no confirmation.</param>
    /// <param name="confirmedClientId">The confirmed client ID; <paramref name="clientId"/> when null.</param>
    private Task<ProviderSaveResult> SaveAsync(
        string authority, string? confirmed = null, string clientId = "id", string? confirmedClientId = null) =>
        _providers.SaveAsync(Admin, "microsoft", authority, clientId, null,
            confirmed is null ? null : new ProviderBinding(confirmed, confirmedClientId ?? clientId));

    private static AdminAuthProviderConfiguration Provider(string authority, string clientId = "id") =>
        new() { Authority = authority, ClientId = clientId, ClientSecret = "secret" };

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
            next.Providers[scheme] = Provider(authority.Trim(), clientId.Trim());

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