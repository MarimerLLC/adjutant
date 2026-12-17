using Adjutant.Auth;
using Adjutant.Core.Configuration;
using Adjutant.Core.Security;
using Microsoft.Extensions.Options;

namespace Adjutant.HttpServer.BlazorAdmin;

/// <summary>One row of the Users page.</summary>
/// <param name="Email">The address, or the allow-list entry for a whole domain (<c>@example.com</c>).</param>
/// <param name="IsDomain">True for a whole-domain entry. Its users are listed as rows of their own once they sign in.</param>
/// <param name="IsListed">True when the address itself is an allow-list entry (it can be removed from the list).</param>
/// <param name="Record">The user record, or null for an address that has no record yet.</param>
public sealed record ConsoleUserRow(string Email, bool IsDomain, bool IsListed, AdminUser? Record)
{
    public UserRole Role => Record?.EffectiveRole ?? UserRole.Member;
    public bool Enabled => Record?.Enabled ?? true;
    public string AuditId => IsDomain ? "" : UserAuditId.For(Email);
}

/// <summary>
/// User management for the Users page: the allow-list, roles and the disable flag. Every
/// method checks that the actor is an instance administrator, and refuses a change that would
/// lock everyone out of the console. Each change is written to the audit log.
/// </summary>
public sealed class ConsoleUsers(
    IAdminUserStore users,
    IAdminAuthConfigurationService allowList,
    IOptionsMonitor<AdminAuthConfiguration> adminAuth,
    IUserCredentialRevoker revoker,
    ConsoleAudit audit,
    ConsoleChangeGate gate)
{
    private const string NotAllowed = "Only an instance administrator can manage users.";

    /// <summary>
    /// The allow-list entries, and the users that a whole-domain entry let in. Users who are on
    /// no entry any more are not shown: they cannot sign in.
    /// </summary>
    public async Task<IReadOnlyList<ConsoleUserRow>> ListAsync(CancellationToken ct = default)
    {
        var entries = (await allowList.GetAllowedEmailsAsync(ct))
            .Select(AdminEmailAllowList.Normalize).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var records = users.List();

        var rows = new List<ConsoleUserRow>();
        foreach (var entry in entries)
        {
            rows.Add(entry.StartsWith('@')
                ? new ConsoleUserRow(entry, IsDomain: true, IsListed: true, Record: null)
                : new ConsoleUserRow(entry, IsDomain: false, IsListed: true, records.FirstOrDefault(r => r.Email == entry)));
        }

        foreach (var record in records)
        {
            if (!entries.Contains(record.Email) && AdminEmailAllowList.IsAllowed(record.Email, entries))
                rows.Add(new ConsoleUserRow(record.Email, IsDomain: false, IsListed: false, record));
        }

        return rows.OrderBy(r => r.IsDomain ? 1 : 0).ThenBy(r => r.Email, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Adds an address (or <c>@domain</c>) to the allow-list. A new address is a member; its
    /// record is written now, so it can never be taken for an address from before roles.
    /// An address that was removed before keeps its record: it comes back as a member, and it
    /// must sign in with the same provider account as before. The console has no action that
    /// resets this binding. When an address passes to a new person, the operator removes the
    /// record from <c>admin-users.json</c> on the host.
    /// Returns an error to show, or null.
    /// </summary>
    public async Task<string?> AddAsync(ConsoleActor? actor, string entry, CancellationToken ct = default)
    {
        if (!ConsoleAccess.IsInstanceAdmin(actor))
            return NotAllowed;
        var normalized = AdminEmailAllowList.Normalize(entry);
        if (normalized is null || !IsValidEntry(normalized))
            return "Enter an email address, or @example.com for a whole domain.";

        if (!await allowList.AddAllowedEmailAsync(normalized, ct))
            return $"{normalized} is already on the list.";

        if (!normalized.StartsWith('@') && users.Find(normalized) is null)
            users.SetRole(normalized, UserRole.Member);
        audit.UserAdded(actor!, normalized, users.GetRole(normalized));
        return null;
    }

    /// <summary>Sets the role of an address. <see cref="UserRole.OrganizationAdmin"/> cannot be given yet.</summary>
    public async Task<string?> SetRoleAsync(ConsoleActor? actor, string email, UserRole role, CancellationToken ct = default)
    {
        if (!ConsoleAccess.IsInstanceAdmin(actor))
            return NotAllowed;
        if (role is not (UserRole.Member or UserRole.InstanceAdmin))
            return "That role cannot be given yet.";
        var normalized = AdminEmailAllowList.Normalize(email);
        if (normalized is null || normalized.StartsWith('@'))
            return "Choose a user.";
        if (users.GetRole(normalized) == role)
            return null;

        // The gate keeps settings changes (token login, providers) out while the guard is checked;
        // the store checks the guard and writes the change in one step.
        var refused = await gate.RunAsync(() => Task.FromResult(
            !users.TryUpdate(normalized, u => u with { Role = role }, (before, after) => !LocksOut(before, after, null))), ct);
        if (refused)
            return LockOutMessage;

        audit.RoleChanged(actor!, normalized, role);
        return null;
    }

    /// <summary>
    /// Enables or disables an address. A disabled user cannot sign in, and their API keys and
    /// OAuth tokens stop working at once; nothing is revoked, so enabling them again restores it.
    /// </summary>
    public async Task<string?> SetEnabledAsync(ConsoleActor? actor, string email, bool enabled, CancellationToken ct = default)
    {
        if (!ConsoleAccess.IsInstanceAdmin(actor))
            return NotAllowed;
        var normalized = AdminEmailAllowList.Normalize(email);
        if (normalized is null || normalized.StartsWith('@'))
            return "Choose a user.";
        if (users.IsEnabled(normalized) == enabled)
            return null;

        var refused = await gate.RunAsync(() => Task.FromResult(
            !users.TryUpdate(normalized, u => u with { Enabled = enabled }, (before, after) => !LocksOut(before, after, null))), ct);
        if (refused)
            return LockOutMessage;

        audit.UserEnabledChanged(actor!, normalized, enabled);
        return null;
    }

    /// <summary>
    /// Removes an entry from the allow-list. Every user who can no longer sign in afterwards
    /// becomes a member and loses their API keys and their connected-app approvals. Their
    /// record stays, with its provider, authority and subject. Without it, an administrator
    /// could remove a member, add the address again and bind their own identity to it at the
    /// next sign-in. Their accounts stay; an administrator can delete them.
    /// </summary>
    public async Task<string?> RemoveAsync(ConsoleActor? actor, string entry, CancellationToken ct = default)
    {
        if (!ConsoleAccess.IsInstanceAdmin(actor))
            return NotAllowed;
        var normalized = AdminEmailAllowList.Normalize(entry);
        if (normalized is null)
            return "Choose an entry.";

        return await gate.RunAsync(() => RemoveCoreAsync(actor!, normalized, ct), ct);
    }

    private async Task<string?> RemoveCoreAsync(ConsoleActor actor, string normalized, CancellationToken ct)
    {
        var current = (await allowList.GetAllowedEmailsAsync(ct))
            .Select(AdminEmailAllowList.Normalize).OfType<string>().ToList();
        if (!current.Contains(normalized))
            return $"{normalized} is not on the list.";

        var remaining = current.Where(e => e != normalized).ToList();
        var now = users.List();
        if (LocksOut(now, now, remaining))
            return LockOutMessage;

        await allowList.RemoveAllowedEmailAsync(normalized, ct);
        // The guard of the next change must see the shorter list (ConsoleChangeGate).
        await gate.WaitForReloadAsync(config =>
            !config.AllowedEmails.Any(e => AdminEmailAllowList.Normalize(e) == normalized), ct);

        var keys = 0;
        var apps = 0;
        foreach (var user in users.List().Where(u => !AdminEmailAllowList.IsAllowed(u.Email, remaining)).ToList())
        {
            var (revokedKeys, revokedApps) = await revoker.RevokeAllAsync(user.Email, ct);
            keys += revokedKeys;
            apps += revokedApps;
            // Not guarded: the removal above was. The user cannot sign in any more, so the
            // demotion cannot lock anyone out, and it must always happen: a kept record with
            // the old role would make the address an administrator again when it is added back.
            users.SetRole(user.Email, UserRole.Member);
        }

        audit.UserRemoved(actor, normalized, keys, apps);
        return null;
    }

    internal const string LockOutMessage =
        "This would leave no enabled instance administrator who can sign in, and admin token login is off. " +
        "Make another user an instance administrator first.";

    /// <summary>
    /// True when the change would take away the last way into the console: token login is set
    /// to off, an instance administrator can sign in now, and none can after the change. A
    /// server that already has none (for example one run with the token only) can still be
    /// managed. In automatic mode the token comes back when no administrator is left, so that is
    /// not a lock-out.
    /// </summary>
    /// <param name="usersBefore">The users now.</param>
    /// <param name="usersAfter">The users as they will be after the change.</param>
    /// <param name="allowedEntriesAfter">The allow-list after the change; the current one when null.</param>
    internal bool LocksOut(
        IReadOnlyList<AdminUser> usersBefore, IReadOnlyList<AdminUser> usersAfter, IReadOnlyCollection<string>? allowedEntriesAfter)
    {
        var config = adminAuth.CurrentValue;
        return !config.LocksOut(usersBefore) && config.LocksOut(usersAfter, allowedEntriesAfter);
    }

    private static bool IsValidEntry(string entry)
    {
        var at = entry.LastIndexOf('@');
        return at >= 0 && at < entry.Length - 1 && !entry.Contains(' ') &&
               (at == 0 || entry.IndexOf('@') == at);
    }
}
