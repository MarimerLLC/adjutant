using Adjutant.Core.Configuration;
using Adjutant.Core.Models;
using Adjutant.Core.Providers;
using Adjutant.Core.Security;
using Adjutant.Core.Services;
using Adjutant.Tests.Helpers;
using MailKit.Net.Imap;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Adjutant.Tests.Providers;

/// <summary>
/// The IMAP provider keeps one logged-in connection per account ID. A connection must serve only
/// the account it was opened for: never a new owner of the same ID, never changed settings, and
/// never again after the account was removed.
/// </summary>
[TestClass]
public class ImapConnectionReuseTests
{
    private static AccountInfo Account(string owner = "alice@example.com", string username = "alice") =>
        TestData.CreateAccount(id: "shared-id", provider: "imap", owner: owner, providerConfig: new()
        {
            ["imapHost"] = "imap.example.com",
            ["username"] = username,
            ["password"] = "secret"
        });

    private static (ImapProviderService Provider, SwitchableRegistry Registry, List<FakeImapClient> Opened) CreateProvider()
    {
        var registry = new SwitchableRegistry(Account());
        var provider = new ImapProviderService(registry,
            new PasswordProtector(new EphemeralDataProtectionProvider()),
            new TestOptionsMonitor<AdjutantConfiguration>(new AdjutantConfiguration()), NullLogger<ImapProviderService>.Instance);
        var opened = new List<FakeImapClient>();
        provider.OpenImap = (_, _) =>
        {
            var client = new FakeImapClient();
            opened.Add(client);
            return Task.FromResult<ImapClient>(client);
        };
        return (provider, registry, opened);
    }

    private static async Task<ImapClient> UseConnectionAsync(ImapProviderService provider)
    {
        var cfg = await provider.ResolveConfigAsync("shared-id");
        return await provider.WithImapAsync(cfg, Task.FromResult, CancellationToken.None);
    }

    [TestMethod]
    public async Task TheSameAccountReusesItsConnection()
    {
        var (provider, _, opened) = CreateProvider();

        var first = await UseConnectionAsync(provider);
        var second = await UseConnectionAsync(provider);

        Assert.AreSame(first, second);
        Assert.AreEqual(1, opened.Count);
    }

    [TestMethod]
    [DataRow("bob@example.com", "alice", DisplayName = "Another owner, same settings")]
    [DataRow("alice@example.com", "alice2", DisplayName = "Same owner, other settings")]
    public async Task AnAccountThatReusesTheIdNeverGetsTheOldConnection(string owner, string username)
    {
        var (provider, registry, opened) = CreateProvider();
        var old = await UseConnectionAsync(provider);

        registry.Account = Account(owner, username);
        var current = await UseConnectionAsync(provider);

        Assert.AreNotSame(old, current);
        Assert.AreEqual(2, opened.Count);
        Assert.IsTrue(opened[0].LoggedOut, "The old connection is logged out.");
    }

    [TestMethod]
    public async Task ARetiredConnectionIsClosedAndNotReused()
    {
        var (provider, _, opened) = CreateProvider();
        var old = await UseConnectionAsync(provider);

        provider.Invalidate("SHARED-ID");
        var current = await UseConnectionAsync(provider);

        Assert.AreNotSame(old, current);
        Assert.IsTrue(opened[0].LoggedOut, "Retiring the account logs its connection out.");
    }

    [TestMethod]
    public async Task AConnectionRetiredDuringACallIsClosedWhenTheCallEnds()
    {
        var (provider, _, opened) = CreateProvider();
        var cfg = await provider.ResolveConfigAsync("shared-id");

        await provider.WithImapAsync(cfg, client =>
        {
            provider.Invalidate("shared-id");
            Assert.IsFalse(((FakeImapClient)client).LoggedOut, "The running call keeps its connection.");
            return Task.FromResult(true);
        }, CancellationToken.None);

        Assert.IsTrue(opened[0].LoggedOut, "The connection is closed after the call.");
        var next = await UseConnectionAsync(provider);
        Assert.AreNotSame(opened[0], next);
    }

    /// <summary>An IMAP client that acts as if it is connected and logged in, without a server.</summary>
    private sealed class FakeImapClient : ImapClient
    {
        private bool _connected = true;

        public bool LoggedOut { get; private set; }

        public override bool IsConnected => _connected;

        public override bool IsAuthenticated => _connected;

        public override Task NoOpAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public override Task DisconnectAsync(bool quit, CancellationToken cancellationToken = default)
        {
            _connected = false;
            LoggedOut = true;
            return Task.CompletedTask;
        }
    }

    /// <summary>A registry with one account that a test can replace between calls.</summary>
    private sealed class SwitchableRegistry(AccountInfo account) : IAccountRegistry
    {
        public AccountInfo Account { get; set; } = account;

        public Task<IEnumerable<AccountInfo>> GetAllAccountsAsync() => Task.FromResult<IEnumerable<AccountInfo>>([Account]);

        public Task<AccountInfo?> GetAccountAsync(string accountId) =>
            Task.FromResult(string.Equals(accountId, Account.Id, StringComparison.OrdinalIgnoreCase) ? Account : null);

        public IEnumerable<AccountInfo> GetEnabledAccounts() => [Account];

        public IEnumerable<AccountInfo> GetAccountsByProvider(string provider) => [Account];

        public IEnumerable<AccountInfo> GetAccountsByDomain(string domain) => [];
    }
}
