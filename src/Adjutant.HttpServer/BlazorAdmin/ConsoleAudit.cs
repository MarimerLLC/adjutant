using Adjutant.Auth;
using Adjutant.Core.Security;

namespace Adjutant.HttpServer.BlazorAdmin;

/// <summary>
/// Audit log lines for console administration. Each line names the acting identity and the
/// target by audit ID (<see cref="UserAuditId"/>) or by account or provider ID, never by email
/// address: addresses are personal data and stay out of the logs.
/// </summary>
public sealed class ConsoleAudit(ILogger<ConsoleAudit> logger)
{
    public void UserAdded(ConsoleActor actor, string entry, UserRole role) =>
        logger.LogInformation("Audit: {Actor} added {Target} to the allow-list as {Role}",
            actor.AuditId, Target(entry), role);

    public void RoleChanged(ConsoleActor actor, string email, UserRole role) =>
        logger.LogInformation("Audit: {Actor} set the role of {Target} to {Role}", actor.AuditId, Target(email), role);

    public void UserEnabledChanged(ConsoleActor actor, string email, bool enabled) =>
        logger.LogInformation("Audit: {Actor} {Change} {Target}",
            actor.AuditId, enabled ? "enabled" : "disabled", Target(email));

    public void UserRemoved(ConsoleActor actor, string entry, int keysRevoked, int appsDisconnected) =>
        logger.LogInformation(
            "Audit: {Actor} removed {Target} from the allow-list; revoked {Keys} key(s) and {Apps} connected-app approval(s)",
            actor.AuditId, Target(entry), keysRevoked, appsDisconnected);

    public void AccountAdminDisabled(ConsoleActor actor, string accountId, bool disabled) =>
        logger.LogInformation("Audit: {Actor} {Change} account {AccountId}",
            actor.AuditId, disabled ? "admin-disabled" : "cleared the admin disable of", accountId);

    public void AccountLoggedOut(ConsoleActor actor, string accountId) =>
        logger.LogInformation("Audit: {Actor} cleared the cached credentials of account {AccountId}", actor.AuditId, accountId);

    public void AccountDeleted(ConsoleActor actor, string accountId) =>
        logger.LogInformation("Audit: {Actor} deleted account {AccountId}", actor.AuditId, accountId);

    public void OwnerAssigned(ConsoleActor actor, string accountId, string owner) =>
        logger.LogInformation("Audit: {Actor} assigned account {AccountId} to {Target}", actor.AuditId, accountId, Target(owner));

    public void ProviderChanged(ConsoleActor actor, string providerId, string change) =>
        logger.LogInformation("Audit: {Actor} {Change} provider record {ProviderId}", actor.AuditId, change, providerId);

    /// <summary>Names the changed settings, never their values.</summary>
    public void ProviderUpdated(ConsoleActor actor, string providerId, ProviderUpdateResult result) =>
        logger.LogInformation(
            "Audit: {Actor} updated provider record {ProviderId}; changed settings: {Settings}; {Accounts} account(s) wait for their owners to confirm",
            actor.AuditId, providerId,
            result.ChangedSettings.Count > 0 ? string.Join(", ", result.ChangedSettings) : "none", result.AccountsToConfirm);

    public void ProviderConfirmed(ConsoleActor actor, string accountId, string providerId, string fingerprint) =>
        logger.LogInformation("Audit: {Actor} confirmed provider record {ProviderId} for account {AccountId} ({Fingerprint})",
            actor.AuditId, providerId, accountId, fingerprint);

    public void SettingChanged(ConsoleActor actor, string setting, string change) =>
        logger.LogInformation("Audit: {Actor} {Change} console setting {Setting}", actor.AuditId, change, setting);

    public void KeyClaimed(ConsoleActor actor, string keyId) =>
        logger.LogInformation("Audit: {Actor} took ownership of MCP API key {KeyId}, which had no owner", actor.AuditId, keyId);

    public void KeyRevokedForUser(ConsoleActor actor, string keyId) =>
        logger.LogInformation("Audit: {Actor} revoked MCP API key {KeyId} of another user", actor.AuditId, keyId);

    public void AppDisconnectedForAll(ConsoleActor actor, string applicationId) =>
        logger.LogInformation("Audit: {Actor} disconnected MCP client {ApplicationId} for all users", actor.AuditId, applicationId);

    // A whole-domain entry is not personal data; an address is shown as its audit ID.
    private static string Target(string entry) =>
        entry.StartsWith('@') ? "domain " + entry : UserAuditId.For(entry);
}
