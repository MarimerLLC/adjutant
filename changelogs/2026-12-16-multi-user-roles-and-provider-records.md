# Console Roles and Provider Records

**Date:** 2026-12-16
**Version:** Unreleased
**Issue:** [#124](https://github.com/MarimerLLC/adjutant/issues/124)

---

## Upgrade notes

### Breaking: legacy shared accounts are for administrators only

An account without an `Owner` is in the legacy shared scope. Before this change, every MCP
credential could reach it. Now only these callers can:

- the stdio server;
- a credential without a user: a key without an owner, `ADJUTANT_MCP_KEY` without
  `ADJUTANT_MCP_KEY_OWNER`, and an anonymous caller when `Adjutant:Mcp:RequireApiKey` is `false`;
- a key or OAuth approval of an enabled instance administrator.

A member's key or OAuth approval no longer reaches legacy accounts. For the member, such an account
looks unknown. Before you add members, give each private account an owner with **Assign owner** on
**All accounts**, or set `Owner` in `appsettings.json`. While legacy accounts exist, **My accounts**
shows instance administrators a banner that lists them.

### Roles: one-time upgrade

At the first start, every address on `AdminAuth:AllowedEmails`, and every recorded user that the
list admits, becomes an instance administrator. Nothing changes for current users. Addresses that
you add later are members.

### Provider records: one-time migration

At the first start, the HTTP server moves existing Microsoft 365, Outlook.com and Google accounts
to provider records:

- It groups the accounts by organization, type, tenant ID and client ID (and Google client secret),
  and creates one record for each group, named "... (from existing accounts)".
- It writes a backup first: `appsettings.json.bak-<yyyyMMddHHmmss>`, next to the file.
- It sets `Adjutant:ProviderRecordsMigrated` to `true`, so it runs only once.
- The accounts keep their inline settings, so an older build still works with them.
- When the file is read-only (for example a Kubernetes ConfigMap), it logs one warning, changes
  nothing and tries again at the next start. The accounts keep working.

### Downgrade

- `admin-users.json` stays readable by older builds. An older build ignores roles and the disable
  flag, so every allow-listed address is a full administrator again there, and it rewrites the file
  without them. The roles and disable flags are also kept in `admin-users.roles.json`, which older
  builds leave alone. When you upgrade again, the server restores them from that file instead of
  running the role upgrade a second time.
- An older build drops `AdminDisabled` from an account that it saves (for example when you edit the
  account there). Disable such an account again after the upgrade.
- Accounts that were created with a provider record store no inline provider settings (for example
  no client ID or server host). They do not work on an older build. Migrated accounts do.
- An older build ignores `AdminDisabled` and provider records.
- An older build drops the bound `authority` of each user when it rewrites `admin-users.json`.
  After the upgrade, the next sign-in of each user binds it again.
- A user that an older build removed is not restored from `admin-users.roles.json`. If you add the
  address again, it is a member.

### Removed users keep their binding

- Removing a user from the allow-list now keeps their record in `admin-users.json`, with the bound
  provider, authority and subject. The user becomes a member. If the address is added again, it is
  a member and must sign in with the same provider account as before.
- The console has no action that resets a binding. When an address passes to a new person (for
  example a reused mailbox), stop the server, remove the record of that address from
  `admin-users.json` on the host, and start the server again.
- When you move a sign-in provider to a different authority (for example from the Entra `common`
  endpoint to one tenant), every user that the old authority bound is refused. Remove the
  `authority` value of their records in `admin-users.json` on the host, and restart.

## What changed

- **Console roles.** `admin-users.json` now holds a `Role` (`Member` or `InstanceAdmin`) and an
  `Enabled` flag for each user. `OrganizationAdmin` is reserved: the console cannot give it, and the
  server treats it as a member. Roles give control-plane rights only. An instance administrator
  still controls sign-in and provider records, so members must trust them with their accounts (see
  [Console roles](../docs/security.md#console-roles)).
- **Who becomes an instance administrator.** The addresses on the list at the upgrade, the person
  who claims a fresh server, and any session signed in with the admin token. While the server has
  no instance administrator at all (no enabled one on the allow-list, whether or not they can sign
  in now), the first allow-listed user without a user record who signs in becomes one. An
  administrator who has only used the admin token, or whose sign-in provider was removed, stops
  this: they get back in with the token.
- **Token login.** In automatic mode (`AdminAuth:AllowTokenLogin` is `null`), token login turns off
  only while a reachable instance administrator exists: enabled, on the allow-list, and signed in
  before through a provider that is configured now. A member's sign-in does not turn it off.
- **Members** see and manage only their own accounts, keys and connected apps. They must choose an
  enabled provider record, cannot enter provider settings, and can use a JSON account only with the
  OneDrive source (no local `filePath`).
- **Instance administrators** also manage users, provider records and settings. They see other
  users' accounts as metadata, and can disable, enable, sign out and delete them. They never edit
  another user's account, never start or finish its sign-in, and never see its tokens or device
  codes.
- **Navigation.** The menu has **My accounts**, **Add account** and **MCP access**, and an
  **Administration** group (instance administrators only): **Users**, **Providers**, **All
  accounts** and **Settings**. The console subtitle is "Console". The server refuses the
  administration pages to members.
- **Users page.** The allow-list moved here from **Settings**. Add an address or a domain, set the
  role, disable or enable a user, or remove an entry. Disable stops the user's sign-in, session,
  keys, OAuth tokens and attachment links, and makes their accounts inactive; enable restores
  everything. Remove also revokes the keys and connected-app approvals of every user who can no
  longer sign in. Their accounts stay.
- **Last-admin guard.** The **Users** page and **Settings** refuse a change that would leave no
  instance administrator who can sign in while token login is set to off. These changes run one at
  a time, and each waits until the server has reloaded the setting it wrote, so two changes on
  different pages cannot each pass the check and together lock everyone out.
- **MCP Access page.** Instance administrators see every user's keys (with an **Owner** column) and
  apps. They can revoke any key, disconnect an app for all users, or disconnect it only for
  themselves.
- **Two kinds of disable.** `Enabled` belongs to the owner. The new `AdminDisabled` belongs to
  instance administrators; the owner cannot clear it. New endpoints:
  `POST /admin/accounts/{id}/admin-disable` and `POST /admin/accounts/{id}/admin-enable`.
- **One "active" rule.** An account is active when it is enabled, not admin-disabled, its provider
  record is usable, and its owner is enabled. The registry, the MCP tools and the console use the
  same rule.
- **`list_accounts`** has a new `status` field: `active`, `disabled`, `disabledByAdministrator`,
  `providerUnavailable` or `ownerDisabled`. Each inactive reason has its own error text. An account
  of another user still gives the same "not found" error as an unknown account.
- **Provider records.** New `Adjutant:Providers` section and `AccountInfo.ProviderId`. The record's
  settings win. The account adds only its own keys. An account may set a host only when it matches
  the record's `AllowedHosts` (exact, `*.example.com` or `*`) or a host that the record sets. A DAV
  account may choose a preset only when the record sets none and the preset's hosts pass the same
  rule. A disabled or missing record makes its accounts inactive. The Google client secret is
  encrypted and write-only.
- **Network guard stays the floor.** `AllowedHosts` never opens a private address. A private host
  must also be on `Adjutant:Network:AllowedPrivateHosts`.
- **ICS redirects.** The server follows an ICS feed's redirects itself and checks every hop against
  the account's provider record, so a feed cannot redirect to a host that the record does not allow.
  A redirect from `https` to `http` is refused, and at most 5 redirects are followed.
- **Scopes.** The `scopes` of a Microsoft 365 or Outlook.com provider record (or account) are used
  for the console's device-code sign-in and for every token request, so a record limited to, for
  example, `Mail.Read` no longer asks for the default write permissions.
- **Admin REST API.** `GET /admin/providers` lists the records without secrets, and returns `403`
  to non-administrators. `POST` and `PUT /admin/accounts` accept `ProviderId`. On `PUT`, `null`
  keeps the link and an empty string removes it. `GET /admin/accounts` returns metadata only for
  other users' accounts.
- **Google consent** for an account must finish in the same browser and console session that
  started it.
- **Audit log.** Console administration writes `Audit:` log lines that name users by a hashed audit
  ID (`user-` and 12 hex digits), never by email address. The **Users** page shows each user's ID.
- **Sign-in impersonation is blocked.** Two ways for an instance administrator to sign in as a
  member are closed. Removal keeps the user's subject binding, so a remove and add again does not
  let a new identity bind to the address. The first sign-in also binds the authority of the
  provider, and a sign-in through a different authority is refused ("That email address is bound
  to an account at a different identity provider"). The provider-record route stays: an
  administrator can point an IMAP, Exchange or DAV record at a server that they control. Members
  must still trust instance administrators (see [Console roles](../docs/security.md#console-roles)).
- **Roles restore after a downgrade.** A roles entry for a user that the older build removed is no
  longer added back with its old role. Before, a removed administrator came back as an
  administrator when the address was added again.
- **Device-code scopes.** When a Microsoft 365 or Outlook.com record (or account) sets `scopes`, the
  device-code sign-in asks for exactly those scopes and `offline_access`. It no longer adds
  `Files.Read` for JSON calendar accounts that borrow the credential; the server logs a warning
  instead. Add `Files.Read` to the scopes if those accounts need it.
- **CLI reauth scopes.** `reauth` of a Microsoft 365 or Outlook.com account uses the same rule: the
  configured `scopes` (plus `offline_access`) are the limit, and it adds `Files.Read` only when no
  scopes are set.
- **Google records keep `scopes`.** Saving a Google provider record in the console keeps a `scopes`
  value that was added by hand in the file.
- **Dependencies.** `Microsoft.Bcl.Cryptography` is pinned to 10.0.16, for GHSA-jhxf-6qff-p2jg.
- **CLI.** The CLI merges provider records as the server does. `list-accounts` has a **Provider
  Record** column. `test-account` and `reauth` stop when the record cannot be used. When an
  `add-*-account` command replaces an account and the record would change or refuse the new values,
  the CLI drops the link and prints a warning.

## Notes for administrators

- Before you invite members, create provider records for the account types they need (an ICS
  record with `AllowedHosts: ["*"]` lets members add any public feed), and give legacy accounts an
  owner.
- **Assign owner** works only for an account that uses an enabled provider record and does not read
  a local JSON file. Link the account to a record on its edit page first. An owned account never
  gets a new owner; use a new account ID.
- Accounts and keys that you create in an admin-token session have no owner.
- Deleting `admin-users.json` (for example because it is damaged) unbinds every subject, but keeps
  the roles and disable flags: they are restored from `admin-users.roles.json`. Keep both files in
  your backups.
- See [Console roles](../docs/security.md#console-roles) and
  [Provider records](../docs/configuration.md#provider-records).
