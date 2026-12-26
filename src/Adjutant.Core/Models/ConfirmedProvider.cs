namespace Adjutant.Core.Models;

/// <summary>
/// The provider record settings that the account's owner last confirmed (see
/// <c>ProviderFingerprint</c>). The server writes it when the owner links the account to a record
/// or confirms a change. It holds no secret.
/// </summary>
public sealed class ConfirmedProvider
{
    /// <summary>The fingerprint of the confirmed settings. The account is active only while the record still has it.</summary>
    public string Fingerprint { get; init; } = "";

    /// <summary>The confirmed settings themselves, so the review page can show what changed.</summary>
    public Dictionary<string, string> Settings { get; init; } = [];

    public DateTimeOffset? ConfirmedUtc { get; init; }
}
