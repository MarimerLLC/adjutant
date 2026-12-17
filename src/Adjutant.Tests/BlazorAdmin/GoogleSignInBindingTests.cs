using Adjutant.Core.Security;
using Adjutant.HttpServer.Admin;
using Adjutant.HttpServer.BlazorAdmin;

namespace Adjutant.Tests.BlazorAdmin;

/// <summary>
/// The Google consent callback finishes only in the console session that started the sign-in.
/// A link with a valid state that another user opens must not put that user's Google tokens
/// into the account.
/// </summary>
[TestClass]
public class GoogleSignInBindingTests
{
    private static readonly PendingGoogleSignIn StartedByOwner = new("acct", "owner@example.com", StartedByToken: false);
    private static readonly PendingGoogleSignIn StartedByToken = new("acct", null, StartedByToken: true);

    [TestMethod]
    public void TheSameUser_CanFinish()
    {
        Assert.IsTrue(AdminEndpoints.IsSameConsoleSession(
            new ConsoleActor("Owner@Example.com", UserRole.Member, false), StartedByOwner));
    }

    [TestMethod]
    public void AnotherUser_OrNoSession_CannotFinish()
    {
        Assert.IsFalse(AdminEndpoints.IsSameConsoleSession(
            new ConsoleActor("victim@example.com", UserRole.InstanceAdmin, false), StartedByOwner));
        Assert.IsFalse(AdminEndpoints.IsSameConsoleSession(null, StartedByOwner));
        Assert.IsFalse(AdminEndpoints.IsSameConsoleSession(ConsoleActor.TokenAdmin, StartedByOwner),
            "a token session is not the user who started the sign-in");
    }

    [TestMethod]
    public void AFlowThatTheTokenStarted_FinishesOnlyInATokenSession()
    {
        Assert.IsTrue(AdminEndpoints.IsSameConsoleSession(ConsoleActor.TokenAdmin, StartedByToken));
        Assert.IsFalse(AdminEndpoints.IsSameConsoleSession(
            new ConsoleActor("admin@example.com", UserRole.InstanceAdmin, false), StartedByToken));
    }
}
