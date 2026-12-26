using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Adjutant.Core.Models;

namespace Adjutant.Core.Providers;

/// <summary>One setting that differs between the confirmed and the current provider record. Null means not set.</summary>
public sealed record ProviderSettingChange(string Key, string? Confirmed, string? Current);

/// <summary>
/// Identifies the settings of a provider record that decide where an account's data and
/// credentials go. An owned account stores the fingerprint that its owner confirmed. When an
/// administrator changes the record, the fingerprints differ and the account stops until the
/// owner confirms the change (see <see cref="EffectiveProviderConfig.Resolve"/>).
///
/// The display name, the enabled state, the client secret and the allowed hosts are not part of
/// it: none of them can send an account's credentials to another place.
/// </summary>
public static class ProviderFingerprint
{
    // Settings whose values are case-insensitive: IDs (GUIDs or domain names), bare host names
    // and the DAV preset name. Every other value (URLs with paths, scopes) is compared exactly.
    private static readonly HashSet<string> CaseInsensitiveSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "tenantId", "clientId", "imapHost", "smtpHost", "preset"
    };

    /// <summary>
    /// The fingerprint of the record. The "v1:" prefix names the canonical form: a change to that
    /// form needs a new prefix, and makes every owner confirm again.
    /// </summary>
    public static string Compute(ProviderDefinition provider)
    {
        var settings = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in EffectiveProviderConfig.RecordSettings(provider))
            settings[key.ToLowerInvariant()] = CanonicalValue(key, value);

        var json = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = provider.Id.Trim().ToLowerInvariant(),
            type = ProviderTypes.Normalize(provider.Type),
            organizationId = provider.OrganizationId,
            settings
        });
        return "v1:" + Base64Url.EncodeToString(SHA256.HashData(json));
    }

    /// <summary>The confirmation that the server stores when the owner accepts the record as it is now.</summary>
    public static ConfirmedProvider Confirm(ProviderDefinition provider, DateTimeOffset now) => new()
    {
        Fingerprint = Compute(provider),
        Settings = EffectiveProviderConfig.RecordSettings(provider),
        ConfirmedUtc = now
    };

    /// <summary>
    /// False when the account's owner has not confirmed the record as it is now. An account
    /// without an owner needs no confirmation: an instance administrator controls it anyway.
    /// </summary>
    public static bool IsConfirmed(AccountInfo account, ProviderDefinition provider) =>
        account.Owner is null ||
        string.Equals(account.ConfirmedProvider?.Fingerprint, Compute(provider), StringComparison.Ordinal);

    /// <summary>The settings that differ, compared as the fingerprint compares them.</summary>
    public static IReadOnlyList<ProviderSettingChange> Changes(
        IReadOnlyDictionary<string, string>? confirmed, IReadOnlyDictionary<string, string> current)
    {
        var before = new Dictionary<string, string>(confirmed ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        var after = new Dictionary<string, string>(current, StringComparer.OrdinalIgnoreCase);
        return before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(key => new ProviderSettingChange(key, before.GetValueOrDefault(key), after.GetValueOrDefault(key)))
            .Where(change => change.Confirmed is null || change.Current is null ||
                             !SameValue(change.Key, change.Confirmed, change.Current))
            .ToList();
    }

    /// <summary>True when the two values of a setting mean the same.</summary>
    public static bool SameValue(string key, string left, string right) =>
        string.Equals(CanonicalValue(key, left), CanonicalValue(key, right), StringComparison.Ordinal);

    private static string CanonicalValue(string key, string value) =>
        CaseInsensitiveSettings.Contains(key) ? value.Trim().ToLowerInvariant() : value.Trim();
}
