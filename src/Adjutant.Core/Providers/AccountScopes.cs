using Adjutant.Core.Models;

namespace Adjutant.Core.Providers;

/// <summary>
/// The OAuth scopes of a Microsoft account (Microsoft 365 or Outlook.com), as its effective
/// <see cref="AccountInfo.ProviderConfig"/> sets them in <c>scopes</c> (a comma-separated list,
/// from the account or from its provider record). Sign-in and token acquisition both read them
/// here, so a record that limits the scopes limits what the user consents to and what the
/// server asks for.
/// </summary>
public static class AccountScopes
{
    public const string Key = "scopes";

    /// <summary>The configured scopes, or null when the account sets none (use the provider's defaults).</summary>
    public static string[]? FromConfig(AccountInfo account)
    {
        if (!account.ProviderConfig.TryGetValue(Key, out var value) || string.IsNullOrWhiteSpace(value))
            return null;

        var scopes = value
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return scopes.Length > 0 ? scopes : null;
    }

    /// <summary>The configured scopes, or <paramref name="defaults"/> when the account sets none.</summary>
    public static string[] Resolve(AccountInfo account, string[] defaults) => FromConfig(account) ?? defaults;

    /// <summary>
    /// The scopes that an interactive or device-code sign-in of a Microsoft account asks for.
    /// When the account (or its provider record) sets scopes, they are the limit: only
    /// <c>offline_access</c> is added, for refresh tokens. When it sets none, the base scopes are
    /// used (<see cref="Constants.OutlookComScopes.Default"/> is the common subset of Microsoft 365
    /// and Outlook.com), with <c>Files.Read</c> when JSON calendar accounts borrow the credential.
    /// The server and the CLI both use this rule.
    /// </summary>
    /// <param name="hasBorrowers">True when JSON calendar accounts borrow the credential of the account.</param>
    public static string[] ForMicrosoftSignIn(AccountInfo account, bool hasBorrowers)
    {
        var configured = FromConfig(account);
        var scopes = new List<string>(configured ?? Constants.OutlookComScopes.Default);
        if (!scopes.Contains("offline_access", StringComparer.OrdinalIgnoreCase))
            scopes.Add("offline_access");

        if (configured is null && hasBorrowers && !scopes.Contains("Files.Read", StringComparer.OrdinalIgnoreCase))
            scopes.Add("Files.Read");

        return scopes.ToArray();
    }

    /// <summary>True when <paramref name="scopes"/> lets the account read OneDrive files for a borrower.</summary>
    public static bool IncludesFilesRead(IEnumerable<string> scopes) =>
        scopes.Contains("Files.Read", StringComparer.OrdinalIgnoreCase);
}
