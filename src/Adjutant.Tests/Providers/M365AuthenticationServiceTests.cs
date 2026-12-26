using System.Text;
using Adjutant.Core.Configuration;
using Adjutant.Core.Providers;
using Adjutant.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Identity.Client.Extensions.Msal;

namespace Adjutant.Tests.Providers;

/// <summary>
/// After an account's credentials are cleared, a call that still holds the old MSAL client must
/// not use or write the account's token store any more.
/// </summary>
[TestClass]
[DoNotParallelize]
public class M365AuthenticationServiceTests
{
    private const string AccountId = "forget-me";
    private const string ClientId = "11111111-1111-1111-1111-111111111111";

    // A token cache with one signed-in account, in MSAL's own format.
    private const string CacheWithAnAccount = $$"""
        {
          "Account": {
            "uid.utid-login.microsoftonline.com-utid": {
              "home_account_id": "uid.utid", "environment": "login.microsoftonline.com", "realm": "utid",
              "local_account_id": "uid", "username": "someone@example.com", "authority_type": "MSSTS"
            }
          },
          "RefreshToken": {
            "uid.utid-login.microsoftonline.com-refreshtoken-{{ClientId}}--": {
              "home_account_id": "uid.utid", "environment": "login.microsoftonline.com",
              "credential_type": "RefreshToken", "client_id": "{{ClientId}}", "secret": "refresh-secret"
            }
          },
          "IdToken": {}, "AccessToken": {}, "AppMetadata": {}
        }
        """;

    private string _tempDir = "";
    private string? _originalEnv;

    [TestInitialize]
    public void Setup()
    {
        _originalEnv = Environment.GetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable);
        _tempDir = Path.Combine(Path.GetTempPath(), "adjutant-msal-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, _tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable(ConfigurationPaths.ConfigEnvVariable, _originalEnv);
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    [TestMethod]
    public async Task AForgottenClientNoLongerUsesTheTokenStore()
    {
        var service = new M365AuthenticationService(NullLogger<M365AuthenticationService>.Instance);
        var storage = Storage.Create(M365TokenCacheStorage.CreateProperties(AccountId));
        storage.WriteData(Encoding.UTF8.GetBytes(CacheWithAnAccount));

        var oldClient = await service.GetOrCreateAppAsync("utid", ClientId, AccountId);
        Assert.AreEqual(1, (await oldClient.GetAccountsAsync()).Count(), "The client reads the store while registered.");

        service.ForgetAccount(AccountId);
        storage.Clear(ignoreExceptions: true);
        storage.WriteData(Encoding.UTF8.GetBytes(CacheWithAnAccount.Replace("someone@", "other@")));

        // The old client keeps what it had in memory but no longer syncs with the store.
        var accounts = (await oldClient.GetAccountsAsync()).ToList();
        Assert.IsTrue(accounts.All(a => a.Username != "other@example.com"));

        var newClient = await service.GetOrCreateAppAsync("utid", ClientId, AccountId);
        Assert.AreNotSame(oldClient, newClient);
        Assert.AreEqual("other@example.com", (await newClient.GetAccountsAsync()).Single().Username);
    }

    [TestMethod]
    public async Task ATenantIdThatWouldChangeTheAuthorityUrl_IsRefused()
    {
        var service = new M365AuthenticationService(NullLogger<M365AuthenticationService>.Instance);

        await Assert.ThrowsExactlyAsync<ProviderOperationException>(
            () => service.GetOrCreateAppAsync("common/../evil", ClientId, AccountId));
    }

    [TestMethod]
    public async Task ClearWaitsForAnInFlightCacheWrite()
    {
        var storage = Storage.Create(M365TokenCacheStorage.CreateProperties(AccountId));
        Task clear;

        // MSAL holds this lock from BeforeAccess to the write in AfterAccess.
        using (M365TokenCacheStorage.Lock(AccountId))
        {
            clear = Task.Run(() => M365TokenCacheStorage.Clear(AccountId));
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.IsFalse(clear.IsCompleted, "Clear must wait while a cache write holds the lock.");

            storage.WriteData(Encoding.UTF8.GetBytes(CacheWithAnAccount));
        }

        await clear.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsFalse(M365TokenCacheStorage.HasData(AccountId), "The late write must not survive the clear.");
    }

    [TestMethod]
    public async Task ForgetAccountWaitsForAnInFlightCacheWrite()
    {
        var service = new M365AuthenticationService(NullLogger<M365AuthenticationService>.Instance);
        await service.GetOrCreateAppAsync("utid", ClientId, AccountId);
        Task forget;

        // Unregistering mid-write would drop the AfterAccess callback that releases MSAL's lock.
        using (M365TokenCacheStorage.Lock(AccountId))
        {
            forget = Task.Run(() => service.ForgetAccount(AccountId));
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.IsFalse(forget.IsCompleted, "ForgetAccount must wait while a cache write holds the lock.");
        }

        await forget.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsTrue(forget.IsCompletedSuccessfully);
    }

    [TestMethod]
    public async Task ACacheAccessWaitingForTheLockDuringForgetStillReleasesIt()
    {
        var service = new M365AuthenticationService(NullLogger<M365AuthenticationService>.Instance);
        var storage = Storage.Create(M365TokenCacheStorage.CreateProperties(AccountId));
        storage.WriteData(Encoding.UTF8.GetBytes(CacheWithAnAccount));
        var oldClient = await service.GetOrCreateAppAsync("utid", ClientId, AccountId);
        Task read, forget;

        // A cache access is waiting for the lock in BeforeAccess when ForgetAccount runs. Whichever
        // of the two gets the lock first, the access must release it when it ends, or the clear
        // after ForgetAccount waits for a lock that nobody releases.
        using (M365TokenCacheStorage.Lock(AccountId))
        {
            read = Task.Run(() => oldClient.GetAccountsAsync());
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            forget = Task.Run(() => service.ForgetAccount(AccountId));
            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }

        await Task.WhenAll(read, forget).WaitAsync(TimeSpan.FromSeconds(30));
        var clear = Task.Run(() => M365TokenCacheStorage.Clear(AccountId));
        await clear.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsFalse(M365TokenCacheStorage.HasData(AccountId));
    }
}
