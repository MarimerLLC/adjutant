using System.Collections.Concurrent;
using System.Security.Cryptography;
using Adjutant.Core.Security;

namespace Adjutant.HttpServer.Endpoints;

/// <summary>What an attachment link lets its holder do.</summary>
public enum AttachmentLinkKind
{
    /// <summary>POST one file into the attachment store.</summary>
    Upload,

    /// <summary>GET the bytes of one stored attachment.</summary>
    Download
}

/// <summary>
/// Short-lived, single-use links to the attachment endpoints, for agents that can run an HTTP
/// client such as curl but do not hold the MCP credential themselves (it lives in their MCP
/// client). The link is created by an authenticated tool call and carries that caller's identity
/// and account scope, so redeeming it is the same as calling the endpoint with the credential.
///
/// The token is 32 random bytes, kept only in this process's memory, and removed on first use or
/// after <see cref="Lifetime"/>. A link is a bearer secret for that one request: whoever holds the
/// URL can use it once, within its lifetime.
/// </summary>
public sealed class AttachmentLinkStore(TimeProvider? timeProvider = null)
{
    /// <summary>How long a link stays usable after it is created.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>Most links open at once, server-wide, so a caller cannot grow memory without bound.</summary>
    public const int MaxOpenLinks = 1000;

    /// <summary>
    /// Most links open at once for one credential, so one caller cannot use up
    /// <see cref="MaxOpenLinks"/> and lock every other user out of links.
    /// </summary>
    public const int MaxOpenLinksPerCredential = 50;

    private readonly ConcurrentDictionary<string, AttachmentLink> _links = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>Creates a link, or returns null when too many links are open.</summary>
    public AttachmentLink? Create(AttachmentLinkKind kind, McpCallerContext caller, string? attachmentId = null)
    {
        ArgumentNullException.ThrowIfNull(caller);
        if (kind == AttachmentLinkKind.Download)
            ArgumentException.ThrowIfNullOrEmpty(attachmentId);

        RemoveExpired();
        if (_links.Count >= MaxOpenLinks
            || _links.Values.Count(l => SameCredential(l.Caller, caller)) >= MaxOpenLinksPerCredential)
            return null;

        var link = new AttachmentLink(NewToken(), kind, caller, attachmentId, _time.GetUtcNow().Add(Lifetime));
        _links[link.Token] = link;
        return link;
    }

    /// <summary>
    /// Takes the link out of the store and returns it when it exists, is of the given kind and has
    /// not expired; otherwise returns null. A link of another kind is left in place, so a wrong
    /// method does not use it up.
    /// </summary>
    public AttachmentLink? Redeem(string? token, AttachmentLinkKind kind)
    {
        if (string.IsNullOrEmpty(token) || !_links.TryGetValue(token, out var link) || link.Kind != kind)
            return null;
        if (!_links.TryRemove(new KeyValuePair<string, AttachmentLink>(token, link)))
            return null; // Another request redeemed it first.
        return link.ExpiresAt > _time.GetUtcNow() ? link : null;
    }

    private void RemoveExpired()
    {
        var now = _time.GetUtcNow();
        foreach (var (token, link) in _links)
        {
            if (link.ExpiresAt <= now)
                _links.TryRemove(new KeyValuePair<string, AttachmentLink>(token, link));
        }
    }

    private static bool SameCredential(McpCallerContext a, McpCallerContext b) =>
        string.Equals(a.CredentialId, b.CredentialId, StringComparison.Ordinal);

    // 32 random bytes -> 43-char base64url token.
    private static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}

public sealed record AttachmentLink(
    string Token,
    AttachmentLinkKind Kind,
    McpCallerContext Caller,
    string? AttachmentId,
    DateTimeOffset ExpiresAt);
