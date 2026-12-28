using Adjutant.Core.Models;

namespace Adjutant.Core.Services;

/// <summary>
/// Server-side temporary store for binary attachments uploaded out-of-band by
/// agents. Lets the <c>send_email</c> tool reference bytes by short ID instead
/// of inlining a base64 payload in JSON tool arguments.
/// </summary>
public interface IAttachmentStore
{
    /// <summary>
    /// Stores <paramref name="bytes"/> under a freshly generated ID.
    /// Attachments fetched from an account retain its ID for later access checks.
    /// Returns <c>null</c> if an attachment or cache byte limit would be exceeded.
    /// </summary>
    StoredAttachment? Put(string name, string? contentType, byte[] bytes, string? sourceAccountId = null);

    /// <summary>
    /// Stores <paramref name="bytes"/> like <see cref="Put"/>, and tells why it was refused:
    /// the file is over the per-attachment cap, the caller's own quota is full, or the server-wide
    /// cache is full. <paramref name="stored"/> is set only when the result is <see cref="AttachmentPutResult.Stored"/>.
    /// </summary>
    AttachmentPutResult TryPut(string name, string? contentType, byte[] bytes, out StoredAttachment? stored, string? sourceAccountId = null);

    /// <summary>
    /// Atomically removes and returns the entry. Returns <c>null</c> if the
    /// ID is unknown, expired, or outside the caller's access. Use this for single-use consumption
    /// paths (e.g. send_email).
    /// </summary>
    StoredAttachment? TryConsume(string attachmentId);

    /// <summary>
    /// Returns the entry without removing it. Returns <c>null</c> if the ID
    /// is unknown, expired, or outside the caller's access. The entry remains in the store until consumed,
    /// explicitly deleted, or TTL'd out. Use this for the HTTP GET path
    /// where the caller may want to read first and consume later.
    /// </summary>
    StoredAttachment? TryRead(string attachmentId);

    /// <summary>
    /// Removes the entry if present. Returns true if removed, false if it
    /// was absent or outside the caller's access. No-throw.
    /// </summary>
    bool TryDelete(string attachmentId);

    /// <summary>
    /// Removes any entries past their absolute expiry. Safe to call from a
    /// background sweeper; <see cref="TryConsume"/> and <see cref="TryRead"/>
    /// also reject expired entries lazily.
    /// </summary>
    void EvictExpired();
}

/// <summary>The outcome of <see cref="IAttachmentStore.TryPut"/>.</summary>
public enum AttachmentPutResult
{
    Stored,

    /// <summary>The file is over <see cref="AttachmentStoreOptions.MaxBytesPerAttachment"/>.</summary>
    TooLarge,

    /// <summary>The caller's attachments would exceed <see cref="AttachmentStoreOptions.MaxBytesPerOwner"/>.</summary>
    OwnerQuotaFull,

    /// <summary>All attachments together would exceed <see cref="AttachmentStoreOptions.MaxTotalBytes"/>.</summary>
    CacheFull
}

public sealed class StoredAttachment
{
    public required string Id { get; init; }
    public string? Owner { get; init; }
    public string OrganizationId { get; init; } = AccountInfo.DefaultOrganizationId;
    public required string Name { get; init; }
    public string? ContentType { get; init; }
    public string? SourceAccountId { get; init; }
    public required byte[] Bytes { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>
/// Limits of the attachment store. The store is in memory, so they bound the memory that clients
/// can make the server hold. Read once at startup. The environment-variable form is
/// ADJUTANT_Adjutant__Attachments__MaxBytesPerAttachment.
/// </summary>
public sealed class AttachmentStoreOptions
{
    /// <summary>The configuration section that both servers bind to this class.</summary>
    public const string SectionName = "Adjutant:Attachments";

    public int MaxBytesPerAttachment { get; set; } = 10 * 1024 * 1024;
    public long MaxTotalBytes { get; set; } = 100L * 1024 * 1024;
    public long MaxBytesPerOwner { get; set; } = 50L * 1024 * 1024;
    public TimeSpan Ttl { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Whether a file of the largest allowed size fits in its owner's share and in the store.</summary>
    internal bool IsValid() =>
        MaxBytesPerAttachment > 0
        && MaxBytesPerOwner >= MaxBytesPerAttachment
        && MaxTotalBytes >= MaxBytesPerAttachment
        && Ttl > TimeSpan.Zero;
}
