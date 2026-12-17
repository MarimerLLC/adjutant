using Adjutant.Core.Security;
using Adjutant.HttpServer.Identity;

namespace Adjutant.HttpServer.BlazorAdmin;

/// <summary>
/// Revokes everything a user signed in with: their MCP API keys and their connected-app
/// approvals. Used when an administrator removes the user.
/// </summary>
public interface IUserCredentialRevoker
{
    Task<(int Keys, int Apps)> RevokeAllAsync(string email, CancellationToken cancellationToken = default);
}

internal sealed class UserCredentialRevoker(IMcpKeyStore keys, ConnectedApps apps) : IUserCredentialRevoker
{
    public async Task<(int Keys, int Apps)> RevokeAllAsync(string email, CancellationToken cancellationToken = default)
    {
        var normalized = AdminEmailAllowList.Normalize(email)
            ?? throw new ArgumentException("An email address is required.", nameof(email));
        var revokedKeys = keys.RevokeAllOwnedBy(normalized);
        // The OAuth subject of a console user is the normalized address (AuthorizationEndpoint).
        var revokedApps = await apps.DisconnectAllForSubjectAsync(normalized, cancellationToken);
        return (revokedKeys, revokedApps);
    }
}
