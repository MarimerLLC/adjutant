using Adjutant.Core.Constants;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;

namespace Adjutant.Tests.Auth;

/// <summary>
/// The scopes that a Microsoft sign-in asks for, in the console's device-code sign-in and in the
/// CLI's reauth (both use <see cref="AccountScopes.ForMicrosoftSignIn"/>). Scopes that the
/// account or its provider record sets are the limit: the sign-in must not ask for more, also
/// when JSON calendar accounts borrow the credential.
/// </summary>
[TestClass]
public class MicrosoftSignInScopesTests
{
    private static AccountInfo Account(string? scopes)
    {
        var account = new AccountInfo { Id = "work", DisplayName = "Work", Provider = "microsoft365" };
        if (scopes is not null)
            account.ProviderConfig["scopes"] = scopes;
        return account;
    }

    [TestMethod]
    public void WithoutScopes_TheDefaultsAreUsed_AndFilesReadIsAddedForBorrowers()
    {
        var scopes = AccountScopes.ForMicrosoftSignIn(Account(null), hasBorrowers: true);

        CollectionAssert.IsSubsetOf(OutlookComScopes.Default, scopes);
        CollectionAssert.Contains(scopes, "offline_access");
        CollectionAssert.Contains(scopes, "Files.Read");
    }

    [TestMethod]
    public void WithoutScopes_AndWithoutBorrowers_FilesReadIsNotAdded()
    {
        var scopes = AccountScopes.ForMicrosoftSignIn(Account(null), hasBorrowers: false);

        CollectionAssert.DoesNotContain(scopes, "Files.Read");
    }

    [TestMethod]
    public void ConfiguredScopes_AreTheLimit_EvenWithBorrowers()
    {
        var scopes = AccountScopes.ForMicrosoftSignIn(Account("Mail.Read, Calendars.Read"), hasBorrowers: true);

        CollectionAssert.AreEquivalent(new[] { "Mail.Read", "Calendars.Read", "offline_access" }, scopes);
    }

    [TestMethod]
    public void ConfiguredScopes_ThatIncludeFilesRead_KeepIt()
    {
        var scopes = AccountScopes.ForMicrosoftSignIn(Account("Mail.Read,files.read"), hasBorrowers: true);

        CollectionAssert.AreEquivalent(new[] { "Mail.Read", "files.read", "offline_access" }, scopes);
        Assert.IsTrue(AccountScopes.IncludesFilesRead(scopes));
    }
}
