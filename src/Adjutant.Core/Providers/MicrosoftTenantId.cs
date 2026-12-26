using System.Text.RegularExpressions;

namespace Adjutant.Core.Providers;

/// <summary>
/// Checks the form of a Microsoft tenant ID before it goes into the authority URL
/// (<c>https://login.microsoftonline.com/{tenantId}</c>), so a value cannot add a path, a query
/// or another host to that URL.
/// </summary>
public static partial class MicrosoftTenantId
{
    public const string Rule =
        "The tenant ID must be a tenant GUID, a domain name such as contoso.onmicrosoft.com, or common, organizations or consumers.";

    /// <summary>
    /// True for a GUID, a domain name, or a single name such as "common". The check is about the
    /// form only: it does not know whether the tenant exists.
    /// </summary>
    public static bool IsValid(string? tenantId) =>
        tenantId?.Trim() is { Length: > 0 and <= 253 } value && DomainLike().IsMatch(value);

    // Letters, digits, hyphens and dots only. A GUID fits as well.
    [GeneratedRegex(@"\A[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)*\z")]
    private static partial Regex DomainLike();
}
