namespace Adjutant.Core.Security;

/// <summary>
/// Tells the MCP view of the registry whether the owner of an account is still enabled. The
/// HTTP server reads the console user store. The stdio server has no users, so every owner is
/// enabled there and its behaviour does not change.
/// </summary>
public interface IAccountOwnerStatus
{
    bool IsOwnerEnabled(string owner, string organizationId);
}

internal sealed class AllOwnersEnabled : IAccountOwnerStatus
{
    public bool IsOwnerEnabled(string owner, string organizationId) => true;
}
