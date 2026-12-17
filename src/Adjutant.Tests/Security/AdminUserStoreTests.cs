using Adjutant.Core.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.Security;

[TestClass]
public class AdminUserStoreTests
{
    private string _directory = "";
    private string _file = "";

    [TestInitialize]
    public void CreateTempDirectory()
    {
        _directory = Path.Combine(Path.GetTempPath(), "adjutant-adminusers-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _file = Path.Combine(_directory, "admin-users.json");
    }

    [TestCleanup]
    public void RemoveTempDirectory()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private AdminUserStore CreateStore() => new(NullLogger<AdminUserStore>.Instance, _file);

    [TestMethod]
    public void RecordSignIn_ReportsTheFirstSignIn()
    {
        var store = CreateStore();

        Assert.AreEqual(
            AdminSignInResult.FirstSignIn,
            store.RecordSignIn("someone@example.com", "google", "sub-1"));
    }

    [TestMethod]
    public void RecordSignIn_RecognizesTheSameSubjectAgain()
    {
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "google", "sub-1");

        Assert.AreEqual(
            AdminSignInResult.Recognized,
            store.RecordSignIn("someone@example.com", "google", "sub-1"));
    }

    [TestMethod]
    public void RecordSignIn_RefusesADifferentSubjectForTheSameAddress()
    {
        // The allow-list is by email, and an address can be reassigned to a different person.
        // Binding the subject on first sign-in is what stops that becoming console access.
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "google", "sub-1");

        Assert.AreEqual(
            AdminSignInResult.SubjectMismatch,
            store.RecordSignIn("someone@example.com", "google", "sub-2"));
    }

    [TestMethod]
    public void RecordSignIn_DoesNotOverwriteABoundSubjectOnMismatch()
    {
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "google", "sub-1");
        store.RecordSignIn("someone@example.com", "google", "sub-2");

        Assert.AreEqual("sub-1", store.Find("someone@example.com")!.Subject);
    }

    [TestMethod]
    public void RecordSignIn_AdoptsASubjectWhenNoneWasBound()
    {
        // A record written before subject binding, or by a provider that omitted the claim,
        // should be adopted rather than locked out.
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "microsoft", subject: null);

        Assert.AreEqual(
            AdminSignInResult.Recognized,
            store.RecordSignIn("someone@example.com", "microsoft", "sub-1"));
        Assert.AreEqual("sub-1", store.Find("someone@example.com")!.Subject);
    }

    [TestMethod]
    public void RecordSignIn_AcceptsAMissingSubjectAgainstABoundOne()
    {
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "google", "sub-1");

        Assert.AreEqual(
            AdminSignInResult.Recognized,
            store.RecordSignIn("someone@example.com", "google", subject: null));
        Assert.AreEqual("sub-1", store.Find("someone@example.com")!.Subject);
    }

    [TestMethod]
    public void RecordSignIn_NormalizesTheAddress()
    {
        var store = CreateStore();
        store.RecordSignIn("  SomeOne@Example.COM ", "google", "sub-1");

        Assert.IsNotNull(store.Find("someone@example.com"));
        Assert.AreEqual("someone@example.com", store.List().Single().Email);
    }

    [TestMethod]
    public void RecordSignIn_KeepsFirstSeenAndAdvancesLastSeen()
    {
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "google", "sub-1");
        var first = store.Find("someone@example.com")!;

        store.RecordSignIn("someone@example.com", "google", "sub-1");
        var second = store.Find("someone@example.com")!;

        Assert.AreEqual(first.FirstSeenUtc, second.FirstSeenUtc);
        Assert.IsTrue(second.LastSeenUtc >= first.LastSeenUtc);
    }

    [TestMethod]
    public void Records_SurviveAReload()
    {
        CreateStore().RecordSignIn("someone@example.com", "google", "sub-1");

        var reloaded = CreateStore();

        Assert.AreEqual(
            AdminSignInResult.SubjectMismatch,
            reloaded.RecordSignIn("someone@example.com", "google", "sub-2"));
    }

    [TestMethod]
    public void RecordSignIn_BindsTheAuthorityAtTheFirstSignIn_AndRecognizesItAgain()
    {
        var store = CreateStore();

        Assert.AreEqual(AdminSignInResult.FirstSignIn,
            store.RecordSignIn("someone@example.com", "google", "sub-1", "https://accounts.google.com"));
        Assert.AreEqual("https://accounts.google.com", store.Find("someone@example.com")!.Authority);
        Assert.AreEqual(AdminSignInResult.Recognized,
            store.RecordSignIn("someone@example.com", "google", "sub-1", "https://accounts.google.com"));
    }

    [TestMethod]
    public void RecordSignIn_RefusesADifferentAuthority_AndKeepsTheBoundOne()
    {
        // An administrator points the provider at an issuer that they control. It can assert the
        // bound subject, so the subject check alone does not stop the sign-in.
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "google", "sub-1", "https://accounts.google.com");

        Assert.AreEqual(AdminSignInResult.AuthorityMismatch,
            store.RecordSignIn("someone@example.com", "google", "sub-1", "https://idp.attacker.example"));

        var reloaded = CreateStore();
        Assert.AreEqual("https://accounts.google.com", reloaded.Find("someone@example.com")!.Authority);
        Assert.AreEqual(AdminSignInResult.AuthorityMismatch,
            reloaded.RecordSignIn("someone@example.com", "google", "sub-1", "https://idp.attacker.example"));
    }

    [TestMethod]
    public void RecordSignIn_AdoptsAnAuthorityWhenNoneWasBound()
    {
        // A record from before the authority check has a subject but no authority.
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "google", "sub-1");
        Assert.IsNull(store.Find("someone@example.com")!.Authority);

        Assert.AreEqual(AdminSignInResult.Recognized,
            store.RecordSignIn("someone@example.com", "google", "sub-1", "https://accounts.google.com"));
        Assert.AreEqual("https://accounts.google.com", store.Find("someone@example.com")!.Authority);
        Assert.AreEqual(AdminSignInResult.AuthorityMismatch,
            store.RecordSignIn("someone@example.com", "google", "sub-1", "https://other.example"));
    }

    [TestMethod]
    public void RecordSignIn_ComparesNormalizedAuthorities()
    {
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "microsoft", "sub-1", "https://login.microsoftonline.com/tenant-a/v2.0");

        Assert.AreEqual(AdminSignInResult.Recognized,
            store.RecordSignIn("someone@example.com", "microsoft", "sub-1", " HTTPS://Login.MicrosoftOnline.com/tenant-a/v2.0/ "));
        Assert.AreEqual(AdminSignInResult.AuthorityMismatch,
            store.RecordSignIn("someone@example.com", "microsoft", "sub-1", "https://login.microsoftonline.com/tenant-b/v2.0"),
            "the path names the tenant, so it is part of the authority");
    }

    [TestMethod]
    public void NormalizeAuthority_TrimsAndLowerCasesTheSchemeAndHostOnly()
    {
        Assert.AreEqual("https://accounts.google.com", AdminUserStore.NormalizeAuthority(" https://Accounts.Google.COM/ "));
        Assert.AreEqual("https://idp.example/Realm", AdminUserStore.NormalizeAuthority("HTTPS://IDP.example:443/Realm/"));
        Assert.AreEqual("https://idp.example:8443", AdminUserStore.NormalizeAuthority("https://idp.example:8443"));
        Assert.IsNull(AdminUserStore.NormalizeAuthority("  "));
        Assert.IsNull(AdminUserStore.NormalizeAuthority(null));
    }

    [TestMethod]
    public void Remove_UnbindsTheSubject()
    {
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "google", "sub-1");

        Assert.IsTrue(store.Remove("someone@example.com"));
        Assert.IsNull(store.Find("someone@example.com"));
        Assert.AreEqual(
            AdminSignInResult.FirstSignIn,
            store.RecordSignIn("someone@example.com", "google", "sub-2"));
    }

    [TestMethod]
    public void HasRecordedSignIn_IsFalseUntilASignInIsRecorded()
    {
        var store = CreateStore();
        Assert.IsFalse(store.HasRecordedSignIn(["google"]));

        store.RecordSignIn("someone@example.com", "google", "sub-1");
        Assert.IsTrue(store.HasRecordedSignIn(["google"]));
    }

    [TestMethod]
    public void HasRecordedSignIn_CountsOnlyTheGivenProviders()
    {
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "google", "sub-1");

        Assert.IsFalse(store.HasRecordedSignIn(["microsoft"]), "a removed provider's sign-ins don't count");
        Assert.IsFalse(store.HasRecordedSignIn([]), "nothing configured, nothing proven");
        Assert.IsTrue(store.HasRecordedSignIn(["Microsoft", "GOOGLE"]), "scheme names ignore case");
    }

    [TestMethod]
    public void HasRecordedSignIn_SurvivesARestart()
    {
        // It decides whether the break-glass token login is still offered, so a restart must not
        // bring that back once a provider sign-in has worked.
        CreateStore().RecordSignIn("someone@example.com", "google", "sub-1");

        Assert.IsTrue(CreateStore().HasRecordedSignIn(["google"]));
    }

    [TestMethod]
    public void Remove_ReturnsFalseForAnUnknownAddress()
    {
        Assert.IsFalse(CreateStore().Remove("nobody@example.com"));
    }

    [TestMethod]
    public void Load_ThrowsOnACorruptFile()
    {
        // Silently starting empty would unbind every subject, quietly downgrading the check.
        File.WriteAllText(_file, "{ not json");

        Assert.ThrowsExactly<InvalidOperationException>(() => CreateStore());
    }

    [TestMethod]
    public void Find_ReturnsNullForBlankInput()
    {
        var store = CreateStore();
        store.RecordSignIn("someone@example.com", "google", "sub-1");

        Assert.IsNull(store.Find(null));
        Assert.IsNull(store.Find("   "));
    }
}
