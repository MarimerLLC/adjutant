# Security Considerations

## Overview

Adjutant handles sensitive data including emails, calendar events, and authentication tokens. Security is built into the design from the ground up.

## Transport Security (HTTP server)

The HTTP server exposes three surfaces with independent protection:

| Surface | Protection |
|---|---|
| `/` (MCP protocol), `/attachments/*` | MCP API key — `Authorization: Bearer <key>` or `X-Api-Key: <key>` — or an MCP OAuth access token issued by this server |
| `/attachments/links/{token}` | None beyond the token: a single-use, 5-minute link made by an authenticated call to `create_attachment_upload_link` or `create_attachment_download_link`, acting as that caller |
| `/connect/*`, `/.well-known/oauth-*` | MCP OAuth authorization server; only offered while an admin sign-in provider is configured |
| `/admin/*` (REST API) | Admin token — `ADJUTANT_ADMIN_TOKEN`, or the one generated at first start; tailnet only (see below). The token acts as the instance administrator (see [Console roles](#console-roles)) |
| `/admin/ui/*` (Blazor console) | Session cookie, issued after OIDC sign-in or admin-token login (admin-token login from the tailnet only) |
| `/health`, `/health/ready` | Anonymous (Kubernetes probes) |

### Requests from the public internet (Tailscale Funnel)

Requests that arrive through a Tailscale Funnel endpoint carry a `Tailscale-Funnel-Request`
header, added by Tailscale's proxy. On those requests the admin token is never accepted:

- the console login page hides the token field, and refuses a token login posted anyway;
- a console session that was established with the token counts as signed out, so its cookie
  cannot be replayed from the internet;
- the REST API under `/admin/*` returns `401`, even with the correct token.

Provider sign-in, MCP API keys and MCP OAuth work the same over Funnel as inside the tailnet. The
header only ever removes access, so a tailnet client that sets it itself only locks itself out.
See [Public access](PUBLIC-ACCESS.md) for exposing the server.

### Admin token

- **Never absent.** With no `ADJUTANT_ADMIN_TOKEN` / `Adjutant:AdminToken`, the server generates
  a token at first start and prints it once to standard output, so a fresh install's admin API
  and console login are never open. A missing token matches nothing; there is no
  "unprotected" mode.
- **Hashed at rest, and kept out of log files.** Only the generated token's SHA-256 is written, to
  `admin-token.json`. The banner's secret line goes to standard output only, never to
  `{data}/logs` or an OTLP exporter; the first-start MCP API key is handled the same way. Delete
  the file and restart to get a new token.
- **Configured wins.** A configured token replaces the generated one. The next start deletes
  `admin-token.json`, so the generated token can't come back if the configured one is removed.
- **Sessions follow the token.** A console session opened with the token carries a fingerprint of
  that token, checked on every request. Replacing the token ends those sessions.
- **Fixed-time comparison** of SHA-256 digests, shared by the REST API and the login page, so
  neither the token's characters nor its length show in response times.

See [Configuration](configuration.md#the-admin-token).

### MCP API Keys

- **Hashed at rest.** Only a SHA-256 of each key is written to `mcp-keys.json`. The secret is
  displayed once at creation and cannot be recovered, so a leaked key file grants nothing.
- **Fixed-time comparison.** Validation uses `CryptographicOperations.FixedTimeEquals` against
  every active key with no early exit, so response latency reveals neither how close a guess
  was nor which key matched.
- **Individually revocable.** Each key carries a label and id. Revoking one leaves the others
  working, and revoked keys are retained for audit rather than deleted. Create and revoke keys
  from **MCP Access** in the admin console; revocation takes effect immediately.
- **Optional expiry.** A new key can be given a lifetime (30, 90, 180 or 365 days; the console
  defaults to 90) or none. From its `expiresUtc` on, an expired key is refused like a revoked
  one, and a warning naming it is logged at most every five minutes. Keys created before
  expiry existed, the first-start key and the `ADJUTANT_MCP_KEY` environment key never expire.
- **Enforced by default.** `Adjutant:Mcp:RequireApiKey` defaults to `true`. If no key exists
  at startup, one is generated and logged rather than leaving the endpoint open.
- **Refuses plaintext transport.** With enforcement on, a non-loopback `http://`
  `ExternalBaseUrl` stops the server from starting, since the key would cross the wire in clear
  text.

Choose which accounts a new key can reach when you create it in **MCP Access**.
See [MCP account scoping](#mcp-account-scoping) below.

See [Configuration](configuration.md#mcp-endpoint-api-keys-http-server) for setup.

### MCP OAuth

The server is its own OAuth authorization server for MCP clients (OpenIddict), following the MCP
authorization spec. Google and Entra don't let MCP clients register themselves, so the server does
the registration and federates only the *sign-in* to the admin console's providers.

- **Discovery.** A `401` from the MCP endpoint carries
  `WWW-Authenticate: Bearer resource_metadata=".../.well-known/oauth-protected-resource"` (RFC 9728),
  which names this server as both the resource and the authorization server.
- **Approval is the owner's.** `/connect/authorize` requires an admin console session that still
  passes the console's own checks (allow-list, bound provider subject). A break-glass admin-token
  session can't approve a client outside Development, since there is no verified identity behind it.
- **Consent on every authorization.** The consent page asks which accounts to grant, names the client, says whether its name is
  verified (client ID metadata document) or self-asserted (dynamic registration), shows the host it
  redirects to, and warns about loopback redirects, which any program on the machine can claim. It
  refuses to be framed. Without it, anyone could register a client with their own redirect URI and
  send the owner a link that hands them a code.
- **Public clients, PKCE (S256) required.** Redirect URIs must be HTTPS, or HTTP on a loopback host.
  Client ID metadata documents are fetched without following redirects and only from public IP
  addresses (checked on the resolved address at connect time), so a crafted `client_id` can't probe
  the server's own network.
- **Audience-bound tokens** (RFC 8707). Tokens are issued only for this server's MCP endpoint and
  only accepted there. Access tokens last 1 hour; refresh tokens 14 days and rotate on use.
- **Revalidated on every request.** An OAuth token's owner must still be on the allow-list, not
  disabled by an administrator, with the same bound provider subject, and OAuth must still be
  offered; otherwise the request gets `401`. The token's own entry and the approval it came from
  must also still be valid in `identity.db`.
- **Disconnect.** **MCP Access** lists the apps approved by the signed-in user. **Disconnect**
  revokes that user's grants and tokens for the app. It can connect again through the consent page.
- **Disconnect for all users.** An instance administrator (by role, or a session signed in with
  the admin token) sees the apps of every user on **MCP Access**. **Disconnect for all users**
  revokes every approval and token issued to the app, for example when a client is compromised.
  Each user must connect the app and approve it again. **Disconnect for me** revokes only the
  administrator's own approval. The audit log records a disconnect for all users.
- **Keys at rest.** Token signing and encryption keys are generated on first start and stored in
  `oauth-keys/`, encrypted with the DataProtection keyring, unless supplied through configuration.
  Clients, approvals and refresh tokens are in `identity.db`; token values are stored hashed by
  OpenIddict.

### MCP account scoping

For a new API key or OAuth approval, choose **All accounts available to you, including
accounts added later** or **Selected accounts**. The server checks ownership and credential scope
on each MCP request. A selected-account grant stays limited to those account IDs after a token
refresh. An account owned by someone else returns the same error as an unknown account. For an
accessible account outside the selected scope, the server returns an authorization error.
[Per-account permissions](#per-account-permissions) govern which operations are allowed.

Accounts and keys that a user creates in the console after signing in with Google or Microsoft
belong to that sign-in email. Removing the owner from the allow-list, or disabling the owner on
the **Users** page, cuts off their owned keys and connected apps. A OneDrive calendar can use
another account's Microsoft credentials only when both accounts have the same owner and
organization, and the lending account is active.

**Legacy shared scope.** An account without an `Owner` is in the legacy shared scope. Only these
callers can reach it:

- the stdio server;
- an MCP credential without a user: a key without an owner (including a key created in an
  admin-token session), `ADJUTANT_MCP_KEY` without `ADJUTANT_MCP_KEY_OWNER`, and an anonymous
  caller when `Adjutant:Mcp:RequireApiKey` is `false`;
- a key or OAuth approval of an enabled instance administrator.

A member's key or OAuth approval cannot reach a legacy account. For a member, the account looks
like an unknown account. The server reads the role when it builds the caller context of each
request, so a demotion or a disable removes the access at once. An instance administrator gives a
legacy account to a user with **Assign owner** (see [Console roles](#console-roles)). The default
organization is `default`.

An account with an owner is out of reach for a key without one. So that a client does not need a
new key, an instance administrator can take such a key with **Assign to me** on **MCP Access**. The
key keeps its secret, expiry and account scope. An administrator can take a key only for
themselves, never give it to another user: whoever has the secret would then reach that user's
accounts. A key that has an owner never gets another one. An admin-token session has no address, so
it cannot take a key. For the environment key, set `ADJUTANT_MCP_KEY_OWNER`.

Before you add more people, give each private account an owner. Use **Assign owner** on **All
accounts**, or set `Owner` in `Adjutant:Accounts` in `appsettings.json` to the person's
allow-listed sign-in email. Assign a OneDrive calendar and its lender to the same owner. When
replacing an account with one for a different owner, use a new account ID and authenticate it
again. Provider credential caches use the account ID. Removing an owned account deletes its stored
tokens, including the macOS Keychain entry for Microsoft accounts. When an account is removed, or
its owner or provider settings change, the server closes its IMAP connection, drops its cached
feeds, files and in-memory Microsoft tokens, and cancels its pending sign-in.

### Account states

An MCP tool uses an account only when the account is active. The registry, the MCP tools and the
console use the same rule. An account is active when all of these are true:

- `Enabled` is true. The owner sets it on the account form.
- `AdminDisabled` is not true. Only an instance administrator sets or clears it, on **All
  accounts** or with `POST /admin/accounts/{id}/admin-disable` and `/admin-enable`. An edit by
  the owner keeps it, so the owner cannot undo it.
- The account's [provider record](#provider-records), if it names one, exists, is enabled and fits
  the account.
- The account's owner has confirmed the settings that the record has now (see
  [Owner confirmation](#owner-confirmation)). An account without an owner needs no confirmation.
- The account's owner is not disabled on the **Users** page.

`list_accounts(includeDisabled=true)` gives each account a `status`: `active`, `disabled` (by its
owner), `disabledByAdministrator`, `providerUnavailable`, `providerChanged` or `ownerDisabled`. A
tool call that names an inactive account fails with an error for that reason, so the caller can tell the user who can
fix it. An account that belongs to another user still gives the same "not found" error as an
unknown account.

Files in the attachment cache belong to the caller who uploaded or fetched them. A fetched file
also requires current access to its source account. Owned attachments have a 50 MiB limit per user
and share the 100 MiB server limit. Setting `Adjutant:Mcp:RequireApiKey` to `false` permits anonymous
access to the legacy shared scope and to attachments staged without an owner.

### Admin Console Sign-In

The console accepts OIDC sign-in from Google or Microsoft, restricted to an allow-list of
verified email addresses.

- **Identity only.** Sign-in requests `openid email profile` and nothing else. Provider tokens
  are not stored (`SaveTokens = false`), so the console session cannot be used to reach the
  provider's APIs, and no refresh token is ever issued.
- **Verified addresses only.** An explicit `email_verified: false` is disqualifying. An absent
  claim is not — Entra generally omits it, and refusing on absence would exclude it entirely.
- **Subject binding.** The provider's subject is pinned on first sign-in and required to match
  afterwards. The allow-list is by email, and an email address can be reassigned to a different
  person; without binding, that reassignment would inherit console access. Microsoft gives a user a
  different subject for each client ID, so a changed client ID of the Microsoft provider refuses
  every user that it bound. To let them in again, change it back, or remove the `subject` value of
  their records in `admin-users.json` on the host and restart. Google's subjects do not depend on
  the client ID.
- **Authority binding.** The first sign-in also pins the OIDC authority of the provider (its
  `Authority` setting). A subject is unique only at one authority, so a later sign-in through a
  different authority is refused, also when it presents the bound subject. Before the
  comparison, the server trims the value, removes a trailing slash, and lower-cases the scheme and
  the host; the path (for example an Entra tenant) must match. Records from before this check are
  bound once, at the first start of version 3.2.0 or later, to the authority that their provider
  has at that start. A record whose provider is not configured at that start stays unbound: it takes
  the authority of its next sign-in, and the server logs a warning with the number of such records.
  If you move a provider to a different authority (for example from the Entra `common` endpoint to
  one tenant), every user that it bound is refused.
  To let them in again, remove the `authority` value of their records in `admin-users.json` on
  the host and restart. **Settings** shows how many users a changed authority or Microsoft client ID
  refuses, and asks for a confirmation. It does not save a change that could leave no way into the
  console; turn admin token login to **Always on** first.
- **Removal keeps the binding.** Removing a user from the allow-list keeps their record, with the
  provider, the authority and the subject. If the address is added again, it must sign in with
  the same provider account. So an instance administrator cannot remove a member, add the address
  again and bind their own identity to it, and cannot take over an address by pointing the
  provider at an issuer that they control. The console has no action that resets a binding. When
  an address passes to a new person, remove the record of that address from `admin-users.json` on
  the host and restart.
- **No cookie for an unauthorized identity.** The allow-list check runs inside the OIDC
  `OnTicketReceived` event, before any cookie is issued, so a refused sign-in leaves no session
  behind.
- **Claim-gated first run.** While the allow-list is empty, the first sign-in must also present
  a one-time code from the startup log. This is what stops a publicly reachable server from
  being claimed by whoever finds it first. The code alone grants nothing; it is only accepted
  alongside a provider-verified identity.
- **Break-glass token login.** The admin token can log in to the console while the server has no
  reachable instance administrator, and is hidden automatically while it has one. A reachable
  instance administrator is enabled, on the allow-list, and has signed in before through a
  provider that is configured now and still has the authority (and, for Microsoft, the client ID)
  that they are bound to. A member's sign-in does not turn token login off. A provider
  that is configured but has never worked does not turn it off either, so a mistake in the
  provider settings can't lock the operator out. It is compared in fixed time. Override with
  `AdminAuth:AllowTokenLogin`, or from **Settings** in the console. It is never accepted over
  Tailscale Funnel, only from inside the tailnet.
- **Disabled users are refused.** A user that an instance administrator disabled cannot sign in.
  The refusal comes before the subject is bound or the visit is recorded.
- **Client secrets encrypted at rest.** A secret entered through the console is protected with
  DataProtection before being written to `appsettings.json`, using the keyring in the data
  directory. Secrets set by hand or through environment variables remain plaintext and keep
  working, so both forms are accepted.

### Console Roles

Each address on the allow-list is a console user. `admin-users.json` keeps the role and the state
of each user. There are two roles:

- **Member.** Manages only their own accounts, MCP keys and connected apps.
- **Instance administrator.** Also manages users, provider records and settings, and sees every
  account as metadata.

The file format also has `OrganizationAdmin`, for later multi-organization support. The console
cannot give it, and the server treats it as a member. A session signed in with the admin token is
always the instance administrator. The token has no email address, so accounts and keys that it
creates have no owner: they are in the [legacy shared scope](#mcp-account-scoping).

Roles give control-plane rights only. The console offers no role a way to read another user's
mail, tokens, sign-in or MCP tools. This keeps honest administrators away from other users' data;
it does not protect members from a dishonest one. An instance administrator configures the
sign-in providers, the users and the provider records, which decide which server a member's
password goes to. The console blocks the direct ways to use that against a member:

- To sign in as the member (remove and add the address again, or change the provider authority; see
  [Authority binding](#admin-console-sign-in)).
- To point the record of an existing account at another server or app registration. The account
  stops until its owner confirms the change (see [Owner confirmation](#owner-confirmation)).

Members must still look at what they confirm: the server name on the account form and on the review
page is the server that gets their password. And they must trust everyone with access to the host.
That person can read and change the data directory, and the console cannot protect against that.

**A user record without a bound authority is not protected.** Its next sign-in binds it, so until then
an instance administrator who points the sign-in provider at an issuer that they control, and who
knows the user's subject, can sign in as that user and then confirm a provider change as the owner.
A record has no authority in these cases only:

- The user's sign-in provider was not configured at the first start of version 3.2.0 or later (see
  [Authority binding](#admin-console-sign-in)). To find these records, look for users with a
  `provider` and no `authority` in `admin-users.json` on the host.
- Someone with access to the host removed the `authority` value, or the whole record, to let the user
  bind again. Ask the user to sign in soon after that.

The one-time binding trusts the provider settings of that start. If you do not trust an earlier
change, check the sign-in providers before you upgrade.

Every console page and every `/admin/*` endpoint asks one component (`ConsoleAccess`) about the
actor. It reads the role and the enabled state from the user store on each call, so a change applies
at once.

**Who becomes an instance administrator:**

- **Upgrade.** The first start of a version with roles runs a one-time upgrade. Every address on
  the allow-list at that moment, and every recorded user that the list admits (also through a
  whole-domain entry), becomes an instance administrator. So nothing changes for current users.
  The store then records that the upgrade ran. Addresses that you add later are members.
- **Claim.** The person who claims a fresh server with the claim code is an instance administrator.
- **No administrator left.** While the server has no instance administrator at all, the first
  allow-listed user who signs in and has no user record yet becomes one. An example is an upgrade
  with only a whole-domain entry on the list. Any enabled instance administrator on the allow-list
  stops this, also one who has never signed in with a provider or whose provider was removed:
  that administrator gets back in with the admin token, and a stranger from the domain must not
  take the role first. An address that an administrator added on the **Users** page has a record,
  so it keeps the role that it was given.
- **Downgrade.** The roles and disable flags are also kept in `admin-users.roles.json`. A build
  from before roles rewrites `admin-users.json` without them; the next start of a version with
  roles restores them from that file instead of running the upgrade again (which would make every
  listed member an instance administrator).

**What a member can do:**

- See, add, edit, sign in, sign out and delete their own accounts.
- Use only enabled [provider records](#provider-records). A member cannot enter provider settings
  on the account form. If no record exists for a type, the form tells the member to ask an
  instance administrator.
- Use a JSON account only with the OneDrive source. A local file path (`filePath`, and the local
  source) is for instance administrators only, also when an account is updated.
- Create and revoke their own MCP keys, and approve and disconnect their own apps.

**What an instance administrator can do with another user's account:**

- See its metadata: ID, owner, provider type, provider record, enabled state and sign-in state.
- Disable it for its owner, and enable it again.
- Sign it out (delete its stored tokens).
- Delete it.

An instance administrator never edits another user's account, never starts or finishes its
sign-in, and never sees its tokens or device codes. The REST API returns `403` for those actions,
and the console shows the account as not found.

**Legacy accounts.** An instance administrator has full access to accounts without an owner.
**Assign owner** on **All accounts** gives such an account to an enabled user on the allow-list.
The account must use an enabled provider record, and must not read a local JSON file, because the
new owner can then edit it. The record counts as confirmed by the new owner as it is at that moment,
because an administrator controlled the account until then. The page lists the MCP keys without an
owner that lose the account. An account that has an owner never gets a
new one; use a new account ID instead. While legacy accounts exist, **My accounts** shows an instance administrator a banner
that lists them.

**Navigation.** The console subtitle is "Console". The menu has **My accounts**, **Add account**
and **MCP access**. An instance administrator also sees an **Administration** group: **Users**,
**Providers**, **All accounts** and **Settings**. The server refuses those four pages to a member,
also on navigation inside an open session.

**MCP Access page.** A member sees only their own keys and apps. An instance administrator sees the
keys of every user, with an **Owner** column, and can revoke any key (**Revoke as
administrator**), or take a key without an owner (**Assign to me**). An administrator never sees a
key itself. The administrator also sees the apps
of every user (see [MCP OAuth](#mcp-oauth)).

**Users page.** The allow-list moved from **Settings** to **Users**. An instance administrator
adds an address, or `@example.com` for a whole domain, and sets roles. A new address is a member.
A role can be set before the user signs in for the first time. Each row shows the user's audit ID.

- **Disable** stops the user at once. The user cannot sign in, the console session ends on the
  next request, and an open console page ends within about a minute. The user's MCP API keys,
  OAuth tokens and attachment links stop working, and the user's accounts become inactive
  (`ownerDisabled`). Nothing is revoked, so **Enable** restores all of it.
- **Remove** takes the entry off the allow-list. Every user who can no longer sign in after that
  becomes a member and loses their MCP API keys (revoked) and their connected-app approvals and
  tokens (revoked). Their user record stays, with its subject binding, and the **Users** page
  does not show it. If the address is added again, it is a member, and it must sign in with the
  same provider account as before. Their accounts stay. An instance administrator can delete them
  on **All accounts**.

**Last-admin guard.** The **Users** page and **Settings** refuse a change that would leave no way
into the console. A change is refused when `AdminAuth:AllowTokenLogin` is `false`, an instance
administrator can sign in now, and none could sign in after the change. The guard covers a role
change, a disable, a removal, the removal of a sign-in provider, and turning token login off. In
automatic mode (`null`), the token comes back when no reachable instance administrator is left,
so that is not a lock-out.

**Audit log.** Console administration writes log lines that start with `Audit:`. Each line names
the actor and the target by audit ID, never by email address. A user's audit ID is `user-` and
the first 12 hex digits of the SHA-256 of the normalized address. The admin token is
`admin-token`. Account IDs and provider record IDs appear as they are. The log records these
events: a user added, a role changed, a user disabled or enabled, a user removed (with the number
of keys and approvals revoked), an account disabled or enabled by an administrator, another
user's account signed out or deleted, an owner assigned, a provider record changed (with the names of
the changed settings, never their values, and the number of accounts that wait for their owners), a
provider record confirmed by an account's owner (with its fingerprint), a console setting changed, another user's key revoked, and an app disconnected for all users.

**Google sign-in for an account.** The Google consent for an account must finish in the same
browser and console session that started it. The callback refuses a consent that another session
started, and checks again that the session may still sign in to the account. Without this check,
someone could send the consent link to another person, and that person's Google sign-in would land
on the sender's account.

### Provider Records

A provider record holds the settings that many accounts share: the app registration of Microsoft
365, Outlook.com or Google, or the server of an IMAP, Exchange, DAV or ICS service. An account
names a record with `ProviderId` and keeps only its own values. Only an instance administrator
manages records, on the **Providers** page. See
[Configuration](configuration.md#provider-records) for the schema and the merge rules.

- **Members cannot enter provider settings.** A member must choose an enabled record, so a member
  cannot bring an own app registration or an own server outside the record's rules.
- **The client secret is write-only.** A Google record's client secret is encrypted with
  DataProtection (`ENC:` prefix). The console never shows it again, and an empty field keeps it.
  `GET /admin/providers` returns only `hasClientSecret`, and refuses non-administrators with `403`.
- **Hosts.** On an IMAP, Exchange, DAV or ICS record, an account may set a host only when the
  host matches the record's `AllowedHosts` or a host that the record sets itself. The
  [network guard](#outbound-connections-ssrf) still applies below this list: `AllowedHosts` never
  opens a private address. A private host must also be on `Adjutant:Network:AllowedPrivateHosts`.
- **A disabled or missing record stops its accounts.** Every account that names such a record is
  inactive. The registry loads it without provider settings, so it holds no secret.

#### Owner confirmation

An administrator can change a record that other users' accounts already use, for example its IMAP
host. Without a check, the server would send each user's stored password to the new host at the next
connection. So the server stores, with each owned account, the record settings that its owner
confirmed, and stops the account when the record no longer has them.

- **What needs a confirmation.** A change to any setting that a record can supply (see the
  [table by type](configuration.md#provider-records)): a host, port, URL, DAV preset, client ID,
  tenant ID or scope. The display name, the enabled state, the client secret and `AllowedHosts` need
  none: they cannot send the credentials of an account to another place.
- **When the owner confirms.** Choosing a record on the account form confirms the settings that the
  form shows. After a later change, **My accounts** shows **Review change**, which lists the old and
  the new values. It shows a host name in its ASCII form, so look-alike letters stand out. The server refuses a confirmation when the record changed again after the page
  loaded. Saving another edit of the account does not confirm anything.
- **Until then** the account has the status `providerChanged`. The registry loads it without provider
  settings, closes its open connections and drops its in-memory tokens. No tool can use it, and nobody
  can start a sign-in for it. If the administrator changes the record back, the account works again
  with no confirmation.
- **Who confirms.** Only the owner. The console shows an administrator that another user's account
  waits, but gives them no way to confirm it. An administrator who saves a record confirms it for
  their own accounts at the same time, except for an account that already waited: that one still
  needs a review. The admin token owns no accounts, so it confirms nothing.
- **Upgrade.** The first start of a version with this check confirms the records as they are at that
  moment, once. See [Configuration](configuration.md#provider-records).

### Session Handling

- **Cookie hardening tracks the transport.** When `Adjutant:ExternalBaseUrl` declares an
  HTTPS origin, the session cookie is named `__Host-Adjutant.AdminAuth` and marked `Secure`.
  The `__Host-` prefix is browser-enforced: the cookie must have been set by that exact origin,
  over HTTPS, with no `Domain` attribute — so a sibling host on a shared suffix such as
  `ts.net` cannot overwrite it. Over plain HTTP the cookie keeps its original name and follows
  the request, so local development still works.
- **Always `HttpOnly`, `SameSite=Lax`.** Lax rather than Strict because the identity provider
  redirects back as a top-level navigation, which Strict would strip the cookie from.
- **Sliding 8-hour expiry.** An administrator working in the console is not signed out
  mid-task; an abandoned session closes.
- **Sessions are checked on every request.** Removing someone from the allow-list, disabling
  them, or turning off token login ends their session on the next request, rather than waiting
  out the cookie. Subject-binding changes end it too. An open console circuit is rechecked every
  minute. A changed role does not end the session: the next request gets the new role, and an
  open circuit closes so that its next connection gets the new role.

Changing `ExternalBaseUrl` from HTTP to HTTPS changes the cookie name, which signs everyone out
once. That is expected.

### Rate Limiting

Sign-in, the MCP endpoint, the MCP OAuth endpoints and refused credentials are rate limited; everything
else is unlimited.

| Surface | Limit | Partitioned by |
|---|---|---|
| `/admin/ui/login`, `/admin/ui/claim`, `/admin/auth/*` | 10/minute | client address |
| `/`, `/sse`, `/message`, `/attachments/*` | 240/minute | API key or OAuth token (hashed), or address when absent |
| `/connect/register` | 10/hour | client address |
| other `/connect/*`, `/.well-known/*` | 60/minute | client address |
| Wrong admin tokens on the REST API (`/admin/*` without the console) | 10/minute | client address |
| Wrong API keys and OAuth tokens on `/`, `/sse`, `/message`, `/attachments/*` | 30/minute | client address |

Rejections return `429` with `Retry-After`. The limits run before authentication. The last two count
only refused credentials, so clients with a valid one don't use them up, and the same wrong credential
counts once a minute, so a client that keeps retrying a revoked key doesn't lock out the others. Once
an address is over such a limit, the server refuses every credential from it, also a valid one, without
checking it until the minute ends. Requests that are already in progress at that moment still finish.

The client address is the address of the connection. Behind a reverse proxy, it is the entry that the
proxy appended to `X-Forwarded-For`, but only when the proxy is on the same host or in
`Adjutant:Network:TrustedProxies` (see [Configuration](configuration.md#reverse-proxies)). From anyone
else the server ignores the header, because a client could otherwise choose the address that the limits
count by. A proxy that is not on the list makes all its clients share one address, and so one limit.
An IPv6 client counts by its /64 network, except on Tailscale, where devices share one.

See [Configuration](configuration.md#admin-console-sign-in-http-server) for setup.

## Authentication & Authorization

### OAuth 2.0 Flow

- **Standard OAuth 2.0**: All providers use industry-standard OAuth 2.0
- **Authorization Code Flow**: Desktop app flow with PKCE (Proof Key for Code Exchange)
- **Consent Required**: Users explicitly grant permissions during initial setup
- **Scope Limitation**: Request only necessary permissions per account

### Token Management

#### Access Tokens
- Short-lived (typically 1 hour)
- Never logged or exposed in telemetry
- Used only for authenticated API calls
- Automatically refreshed before expiration

#### Refresh Tokens
- Long-lived (until explicitly revoked)
- Stored securely per-account
- Used to obtain new access tokens
- Independent per account (one compromise doesn't affect others)

### Token Storage Security

#### Microsoft Accounts (M365 + Outlook.com)

**Encrypted Token Cache**:
- **Windows**: DPAPI (Data Protection API) encryption
- **macOS**: Keychain Services encryption
- **Linux**: LibSecret / GNOME Keyring encryption
- **File Location**: `%LOCALAPPDATA%/Adjutant/msal_cache_{accountId}.bin`
- **Permissions**: Restricted to current user only (0600)

**Implementation via MsalCacheHelper**:
```csharp
var storageProperties = new StorageCreationPropertiesBuilder(
    cacheFileName, 
    cacheDirectory)
    .Build();
    
var cacheHelper = await MsalCacheHelper.CreateAsync(storageProperties);
cacheHelper.RegisterCache(app.UserTokenCache);
```

**Security Features**:
- ✅ Automatic OS-level encryption
- ✅ Per-user file permissions
- ✅ Per-account isolation
- ✅ Protected from other processes

#### Google Accounts

**FileDataStore with File Permissions**:
- **Storage**: JSON files in `~/.credentials/adjutant/{accountId}/`
- **Current State**: ⚠️ Plaintext JSON (access/refresh tokens)
- **Permissions**: Restricted to current user (0600)
- **Isolation**: Separate directory per account

**Security Limitations**:
- ⚠️ Tokens stored in plaintext JSON
- ⚠️ Anyone with file system access (as your user) can read tokens
- ⚠️ No OS-level encryption by default

**Future Enhancement**:
```csharp
// Encrypt tokens before writing to FileDataStore
public class EncryptedFileDataStore : IDataStore
{
    private readonly IDataStore _innerStore;
    private readonly IDataProtector _protector;
    
    public async Task StoreAsync<T>(string key, T value)
    {
        var json = JsonSerializer.Serialize(value);
        var encrypted = _protector.Protect(json);
        await _innerStore.StoreAsync(key, encrypted);
    }
}
```

## Per-Account Permissions

Beyond OAuth scopes, each configured account carries a `Permissions` block that gates which MCP
tools may touch it. This is enforced in the server, independently of what the provider token
would allow, so an over-scoped OAuth grant can still be narrowed at the account level.

```json
"Permissions": {
  "emailRead": true,
  "emailDraft": true,
  "emailSend": false,
  "calendarRead": false,
  "calendarWrite": false,
  "contactsRead": false,
  "contactsWrite": false
}
```

Properties worth knowing for a threat model:

- **Grants are per account**, not per provider type. Two accounts on the same provider are scoped
  independently.
- **Drafting is separate from sending.** `emailDraft` lets an assistant create, change and delete
  drafts in the mailbox; a draft reaches no one until a person sends it. Only `send_email` and
  `send_draft` put mail on the wire, and both need `emailSend`. The block above is the
  review-first setup: the assistant drafts, the person sends. `update_draft`, `delete_draft` and
  `send_draft` refuse anything that isn't a draft, so they can't be used on other mail. Agent-made
  drafts carry a marker (category, label or IMAP keyword) and never a header, and logs record
  recipient counts only.
- **Enforcement is central.** Every tool resolves its account through `ToolGuard`, which consults
  `AccountCapabilities.IsAllowed` before any provider call is made. A denied operation never
  reaches the provider.
- **Grants are intersected with provider capability.** `IsAllowed` returns false when the provider
  has no such capability (calendar on IMAP, email on DAV) or is read-only for it (writes on an ICS feed), no
  matter what the config says. `list_accounts` advertises this effective result, so an assistant
  is never told about access it doesn't have.
- **Defaults are permissive.** An omitted block grants everything, preserving behaviour for configs
  written before the feature existed. Least-privilege setups must set the flags explicitly.
- **This is not a substitute for narrow OAuth scopes.** Permissions stop this server from making
  the call; the underlying token may still be broadly scoped. For defence in depth, narrow the app
  registration's scopes as well — see [M365 setup](M365-SETUP.md) and [Google setup](GOOGLE-SETUP.md).

Full flag reference: [Account Permissions](configuration.md#account-permissions).

## Multi-Tenant Isolation

### Per-Account Token Caches

**Critical Design Principle**: Every account has its own token storage.

**Why This Matters**:
- Prevents cross-tenant token leakage
- Ensures M365 Tenant A cannot access Tenant B resources
- Isolates personal accounts from work accounts
- Limits blast radius if one account compromised

### Authentication Instance Isolation

**Microsoft Accounts**:
- Each account has separate `IPublicClientApplication` instance
- Different tenant IDs prevent cross-tenant authentication
- Separate cache registration per instance

**Google Accounts**:
- Each account has separate `UserCredential` instance
- Different FileDataStore directories per account
- No shared authentication state

## Outbound Connections (SSRF)

Account settings and email headers contain URLs and host names that the server connects to. An
admin-console user, or a sender whose unsubscribe link an agent follows, could point one at the
server's own network (server-side request forgery). To stop this, the server connects only to
public addresses:

- **Where.** CalDAV/CardDAV, ICS, Exchange (EWS), IMAP, SMTP and one-click unsubscribe requests.
  Each redirect hop gets the same check.
- **How.** The guard resolves the host, removes loopback, private, link-local, carrier-grade NAT,
  multicast, documentation and other reserved addresses, and connects only to what is left. IPv6
  transition ranges that can reach IPv4 private ranges (NAT64, 6to4, Teredo, IPv4-compatible) are
  blocked too. The check runs on the resolved address at connect time, so DNS rebinding can't get
  around it.
- **No proxy.** The guarded HTTP clients ignore proxy settings. Through a proxy, the guard would
  check the proxy's address, not the target's.
- **Allowlist.** To use a server on your own network, add its host name, IP address or CIDR
  network to `Adjutant:Network:AllowedPrivateHosts`
  (see [Configuration](configuration.md#private-network-hosts)). Any user who can set an
  account's host can reach the hosts on the list, so keep it short. A member can set a host only
  through a [provider record's](#provider-records) `AllowedHosts`. That list does not open private
  addresses: the network guard stays the floor below it.
- **Unsubscribe links.** The email's sender picks the URL, so these requests are always
  public-only. The allowlist does not apply to them.
- **Error messages.** A blocked connection reports the host name, not the addresses it resolved
  to, so a user can't map internal names to addresses. The server log records the addresses.
- **OAuth client metadata.** The fetch of a `client_id` metadata document is always public-only.
  The allowlist does not apply to it.
- **Not covered.** The CLI probe commands (`add-*-account`, `test-account`) run as the local
  operator and connect directly.

## Configuration Security

### Sensitive Data Storage

**DO NOT store in appsettings.json**:
- ❌ API keys
- ❌ Client secrets (Google)
- ❌ Access tokens
- ❌ Refresh tokens

**Use environment variables instead**:
```bash
# Secure approaches:
export ADJUTANT_Router__ApiKey="sk-..."
export ADJUTANT_Accounts__0__Configuration__ClientSecret="GOCSPX-..."

# Or use a secrets management service:
# - Azure Key Vault
# - AWS Secrets Manager
# - HashiCorp Vault
```

### Password Encryption At Rest (IMAP, DAV and Exchange Accounts)

The IMAP/SMTP, CalDAV/CardDAV (`dav`) and on-premises Exchange (`exchange`) providers store their `password` field encrypted via ASP.NET DataProtection. Values written by the admin UI or any future CLI command land in `appsettings.json` as a string starting with the `ENC:` prefix followed by the protected blob.

**Key persistence**:
- Keys are persisted to `<data-dir>/keys/` (e.g. `/app/data/keys/` in k8s, `%LOCALAPPDATA%\Adjutant\keys\` locally).
- The same data directory holds `appsettings.json`, so backup/restore of the data volume covers both — but lose the keystore and you lose the ability to decrypt previously-stored passwords.
- All hosts (`HttpServer`, `StdioServer`, anything else calling `AddAdjutantCore`) share the same keystore and can encrypt or decrypt values written by another host.

**Threat model**:
- ✅ Protects against config-volume-only leaks (someone reads `appsettings.json` but not the keystore).
- ✅ Reduces the chance an accidental log dump, screenshot, or chat paste contains a usable password.
- ✅ Stops naive `grep` for the password value.
- ❌ Does **not** protect against full-data-directory compromise — the keystore is right next to the encrypted data. This is intentional: a separate KMS or HSM would be a different feature.

**In the admin console**: the account form never sends a stored password to the browser. An empty
password field keeps the stored one. When an edit of the account changes the server that it connects
to, the form asks for the password again. A change to the account's provider record does not ask for
it: there, [owner confirmation](#owner-confirmation) decides, and an account without an owner needs none.

**Compatibility**:
- A stored value without the `ENC:` prefix is treated as plaintext and returned as-is. This means manually-edited entries continue to work, and a future migration that re-saves them through the UI will encrypt them.

### File Permissions

**appsettings.json**:
- Contains account metadata (IDs, domains, priorities)
- IMAP, DAV and Exchange passwords stored encrypted (with `ENC:` prefix) — see above
- Other secrets and tokens are not stored here
- Can be committed to source control (with secrets externalized)

**Recommended permissions**:
```bash
# Linux/macOS
chmod 644 appsettings.json  # Read by owner, readable by others (no secrets)

# Token caches
chmod 600 msal_cache_*.bin  # Read/write by owner only
chmod 700 ~/.credentials/adjutant/  # Directory access by owner only
```

## API Key Protection

### Router Backend API Keys

**Never log API keys**:
```csharp
// BAD
_logger.LogInformation($"Using API key: {apiKey}");

// GOOD
_logger.LogInformation("Router backend initialized");
```

**Redact in telemetry**:
```csharp
activity?.SetTag("router.backend", "openai");
// DON'T: activity?.SetTag("router.api_key", apiKey);
```

### Client Secrets (Google)

**Store in environment variables**:
```bash
export ADJUTANT_Google_ClientSecret="GOCSPX-..."
```

**Reference in configuration**:
```json
{
  "accounts": [{
    "provider": "google",
    "configuration": {
      "clientSecret": "${ADJUTANT_Google_ClientSecret}"
    }
  }]
}
```

## Telemetry Data Privacy

### Redaction Strategy

**Enabled by default** in [telemetry configuration](telemetry.md):

```json
{
  "telemetry": {
    "redaction": {
      "enabled": true,
      "redactEmailContent": true,
      "redactTokens": true,
      "redactPii": true
    }
  }
}
```

### What Gets Redacted

**Always Redacted**:
- Access tokens
- Refresh tokens
- Client secrets
- API keys

**Redacted when `redactEmailContent: true`**:
- Email subject lines
- Email body content
- Email sender/recipient names (keeps domains)

**Redacted when `redactPii: true`**:
- Full email addresses (keeps domain: `***@example.com`)
- Display names
- Phone numbers
- Physical addresses

**Never Redacted** (safe metadata):
- Account IDs
- Provider types
- Domains (e.g., "example.com")
- Message counts
- Timestamps
- Status codes
- Performance metrics

### Example Redaction

```csharp
// Before redaction
"email.subject": "Q4 Budget Proposal from John Smith"
"email.from": "john.smith@example.com"
"email.body": "Here are the Q4 budget numbers..."

// After redaction
"email.subject": "[REDACTED]"
"email.from": "***@example.com"
"email.body": "[REDACTED]"
```

## Rate Limiting & DoS Protection

### Per-Account Rate Limiting

**Implementation** (per provider service):
```csharp
private readonly Dictionary<string, SemaphoreSlim> _rateLimiters;

public async Task<T> ExecuteWithRateLimitAsync<T>(
    string accountId, 
    Func<Task<T>> operation)
{
    var limiter = _rateLimiters[accountId];
    await limiter.WaitAsync();
    try
    {
        return await operation();
    }
    finally
    {
        limiter.Release();
    }
}
```

### Provider-Specific Limits

**Microsoft Graph**:
- ~2,000 requests per minute per user
- Implement exponential backoff on 429 responses
- Use $batch for multiple operations

**Google APIs**:
- Gmail: 250 quota units per second per user
- Calendar: 1,000,000 queries per day
- Implement exponential backoff on quota errors

### Backoff Strategy

```csharp
public async Task<T> ExecuteWithRetryAsync<T>(Func<Task<T>> operation)
{
    var retries = 0;
    while (retries < 3)
    {
        try
        {
            return await operation();
        }
        catch (RateLimitException)
        {
            var delay = Math.Pow(2, retries) * 1000; // Exponential backoff
            await Task.Delay(TimeSpan.FromMilliseconds(delay));
            retries++;
        }
    }
    throw new Exception("Max retries exceeded");
}
```

## Input Validation

### Account ID Validation

```csharp
public void ValidateAccountId(string accountId)
{
    if (string.IsNullOrWhiteSpace(accountId))
        throw new ArgumentException("Account ID cannot be empty");
        
    if (!_accountRegistry.ContainsKey(accountId))
        throw new InvalidOperationException($"Account '{accountId}' not found");
        
    // Prevent path traversal
    if (accountId.Contains("..") || accountId.Contains("/") || accountId.Contains("\\"))
        throw new ArgumentException("Invalid account ID format");
}
```

### Email Address Validation

```csharp
public void ValidateEmailAddress(string email)
{
    if (!MailAddress.TryCreate(email, out _))
        throw new ArgumentException($"Invalid email address: {email}");
}
```

### Query Parameter Sanitization

```csharp
public void ValidateSearchQuery(string query)
{
    // Prevent injection attacks
    var dangerous = new[] { "<script>", "javascript:", "onerror=" };
    if (dangerous.Any(d => query.Contains(d, StringComparison.OrdinalIgnoreCase)))
        throw new ArgumentException("Invalid search query");
}
```

## Access Control

### Account Isolation

**Enforced at every layer**:
1. MCP tool receives accountId parameter
2. Router validates account exists and is enabled
3. Provider service validates account exists
4. Auth instance lookup by accountId
5. API call made with account-specific token

**No cross-account access possible**:
```csharp
// This is enforced:
var emails = await _m365Provider.GetEmailsAsync("work-account", ...);
// Cannot accidentally use personal-account's token for work-account's data
```

### Principle of Least Privilege

**Request minimal scopes**:
- ✅ Mail.Read (not Mail.ReadWrite if only reading)
- ✅ Calendars.ReadWrite (only if writing calendar events)
- ✅ Contacts.ReadWrite (only if managing contacts)
- ❌ Don't request User.Read.All if not needed

**Per-account scopes**:
```json
{
  "accounts": [{
    "id": "readonly-account",
    "scopes": ["Mail.Read", "Calendars.Read", "Contacts.Read"]  // No write permissions
  }]
}
```

## Incident Response

### Token Revocation

**If account compromised**:

1. **Revoke via provider admin console**:
   - Microsoft: Azure AD → Users → Revoke sessions
   - Google: Account settings → Security → Third-party access → Remove

2. **Delete local token cache**:
   ```bash
   # Microsoft
   rm "%LOCALAPPDATA%/Adjutant/msal_cache_<account-id>.bin"
   
   # Google
   rm -rf ~/.credentials/adjutant/<account-id>/
   ```

3. **Re-authenticate**:
   ```bash
   adjutant-setup refresh-account <account-id>
   ```

### Audit Logging

**Enable comprehensive telemetry** for security auditing:
```json
{
  "telemetry": {
    "enabled": true,
    "azureMonitor": {
      "enabled": true,
      "connectionString": "..."
    }
  }
}
```

**Query for suspicious activity**:
- Unusual access patterns
- Failed authentication attempts
- Rate limit violations
- Cross-account access attempts (should be impossible)

## Compliance

### GDPR Considerations

**User Rights**:
- **Right to access**: Users can export their data via provider tools
- **Right to erasure**: Remove account with `adjutant-setup remove-account`
- **Data minimization**: Only request necessary scopes

**Data Processing**:
- ✅ No data stored server-side (tokens local only)
- ✅ No data sent to third parties (except router LLM if configured)
- ✅ Telemetry redaction prevents PII leakage

### Router Privacy Considerations

**Local models (Ollama)**:
- ✅ Data never leaves your machine
- ✅ No cloud provider sees your queries

**Cloud APIs (OpenAI, Anthropic)**:
- ⚠️ Account metadata sent to LLM provider
- ⚠️ Not email content (only account names, domains)
- 💡 Consider data residency requirements
- 💡 Review provider's data processing agreement

## Security Checklist

Before deploying Adjutant:

- [ ] All API keys stored in environment variables
- [ ] Token cache files have correct permissions (0600)
- [ ] Telemetry redaction enabled in production
- [ ] Minimal scopes requested per account
- [ ] Rate limiting configured
- [ ] Input validation on all user inputs
- [ ] OpenTelemetry configured for audit logging
- [ ] Incident response plan documented
- [ ] Users trained on security best practices
- [ ] Regular security reviews scheduled
