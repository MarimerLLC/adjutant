using Adjutant.Core.Configuration;
using Microsoft.Identity.Client.Extensions.Msal;

namespace Adjutant.Core.Providers;

/// <summary>
/// Where MSAL keeps the Microsoft tokens of one account. The backend depends on the platform:
/// a DPAPI-protected file on Windows, a plain file on Linux (containers have no keyring), and
/// the Keychain on macOS. Sign-in, stale-credential checks and deletion all use these settings,
/// so they always look at the same place.
/// </summary>
internal static class M365TokenCacheStorage
{
    // Pre-rename name, kept so existing macOS keychain entries are found.
    private const string MacKeyChainServiceName = "CalendarMcp.MsalCache";

    /// <summary>
    /// Tests set this so that tokens go to a plain file in the (temporary) data directory. The
    /// macOS Keychain is shared by every data directory, so tests must never touch it.
    /// </summary>
    internal static bool UsePlainFileForTests { get; set; }

    public static StorageCreationProperties CreateProperties(string accountId)
    {
        var cacheFileName = Path.GetFileName(ConfigurationPaths.GetMsalCachePath(accountId));
        var cacheDirectory = ConfigurationPaths.GetDataDirectory();
        // MSAL keeps the cache file (or, with the Keychain, its lock file) in this directory.
        Directory.CreateDirectory(cacheDirectory);
        var builder = new StorageCreationPropertiesBuilder(cacheFileName, cacheDirectory);

        if (UsePlainFileForTests)
            builder.WithUnprotectedFile();
        else if (OperatingSystem.IsLinux())
            builder.WithLinuxUnprotectedFile();
        else if (OperatingSystem.IsMacOS())
            builder.WithMacKeyChain(serviceName: MacKeyChainServiceName, accountName: cacheFileName);

        return builder.Build();
    }

    /// <summary>True when the platform store holds token data for the account.</summary>
    public static bool HasData(string accountId) =>
        Storage.Create(CreateProperties(accountId)).ReadData().Length > 0;

    /// <summary>
    /// Removes the account's token data from the platform store (file or Keychain item). It takes
    /// the cross-process lock that MSAL holds while it writes the cache, so a write that is in
    /// progress finishes first and cannot put the tokens back after the delete.
    /// </summary>
    public static void Clear(string accountId)
    {
        using var _ = Lock(accountId);
        Storage.Create(CreateProperties(accountId)).Clear(ignoreExceptions: false);
    }

    /// <summary>Takes the cross-process lock that MSAL holds while it reads and writes the cache.</summary>
    internal static CrossPlatLock Lock(string accountId)
    {
        var props = CreateProperties(accountId);
        // The same lock file as MsalCacheHelper uses (its lock factory is private in 4.66.2), so the CLI and any other process that uses the helper share it.
        return new CrossPlatLock(props.CacheFilePath + ".lockfile", props.LockRetryDelay, props.LockRetryCount);
    }
}
