using System.Security.Cryptography;
using System.Text;

namespace Adjutant.Core.Security;

/// <summary>
/// A stable ID for a console user that audit logs can carry in place of the email address,
/// which is personal data and stays out of the logs. The Users page shows the ID beside each
/// address, so an administrator can match a log line to a person.
/// </summary>
public static class UserAuditId
{
    /// <summary>The audit ID of a session signed in with the admin token.</summary>
    public const string AdminToken = "admin-token";

    /// <summary>"user-" and the first 12 hex digits of the SHA-256 of the normalized address.</summary>
    public static string For(string? email)
    {
        var normalized = AdminEmailAllowList.Normalize(email);
        if (normalized is null)
            return "user-unknown";

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return "user-" + Convert.ToHexStringLower(hash)[..12];
    }
}
