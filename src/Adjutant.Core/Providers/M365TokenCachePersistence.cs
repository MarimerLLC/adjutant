using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;

namespace Adjutant.Core.Providers;

/// <summary>
/// Keeps one MSAL client's token cache in the account's token store, like
/// <see cref="MsalCacheHelper"/>, but can be forgotten safely while a call is running.
/// </summary>
/// <remarks>
/// <see cref="MsalCacheHelper.UnregisterCache"/> is not safe here. MSAL reads the BeforeAccess and
/// AfterAccess callbacks separately, and the helper takes the store lock in BeforeAccess and
/// releases it in AfterAccess. When an unregister falls between the two (also when BeforeAccess
/// is still waiting for the lock), AfterAccess is never called and the lock is never released:
/// the token delete that follows then waits for the lock and fails. Here the callbacks stay
/// registered, every BeforeAccess that took the lock is matched by an AfterAccess that releases
/// it, and a forgotten cache neither reads nor writes the store.
/// </remarks>
internal sealed class M365TokenCachePersistence
{
    private readonly string _accountId;
    private readonly Storage _storage;
    private readonly ILogger _logger;
    private CrossPlatLock? _heldLock;
    private volatile bool _forgotten;

    public M365TokenCachePersistence(string accountId, ILogger logger)
    {
        _accountId = accountId;
        _logger = logger;
        _storage = Storage.Create(M365TokenCacheStorage.CreateProperties(accountId));
    }

    public void Register(ITokenCache tokenCache)
    {
        tokenCache.SetBeforeAccess(BeforeAccess);
        tokenCache.SetAfterAccess(AfterAccess);
    }

    /// <summary>
    /// Stops this cache from reading or writing the store. It takes the store lock, so a cache
    /// access in progress finishes (and writes) first, and no write starts after this returns.
    /// </summary>
    public void Forget()
    {
        using var _ = M365TokenCacheStorage.Lock(_accountId);
        _forgotten = true;
    }

    private void BeforeAccess(TokenCacheNotificationArgs args)
    {
        if (_forgotten)
            return;

        var storeLock = M365TokenCacheStorage.Lock(_accountId);
        // Forget may have run while this call waited for the lock.
        if (_forgotten)
        {
            storeLock.Dispose();
            return;
        }

        _heldLock = storeLock;
        byte[] data;
        try
        {
            data = _storage.ReadData();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the Microsoft token store for account {AccountId}", _accountId);
            return;
        }

        try
        {
            args.TokenCache.DeserializeMsalV3(data, shouldClearExistingCache: true);
        }
        catch
        {
            // MSAL does not call AfterAccess when BeforeAccess throws.
            ReleaseLock();
            throw;
        }
    }

    private void AfterAccess(TokenCacheNotificationArgs args)
    {
        // Only an access whose BeforeAccess took the lock writes, and it holds the lock until the
        // write is done, so Forget cannot set the flag in between.
        if (_heldLock is null)
            return;

        try
        {
            if (args.HasStateChanged && !_forgotten)
                _storage.WriteData(args.TokenCache.SerializeMsalV3());
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write the Microsoft token store for account {AccountId}", _accountId);
        }
        finally
        {
            ReleaseLock();
        }
    }

    private void ReleaseLock() => Interlocked.Exchange(ref _heldLock, null)?.Dispose();
}
