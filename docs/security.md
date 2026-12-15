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
| `/admin/*` (REST API) | Admin token — `ADJUTANT_ADMIN_TOKEN`, or the one generated at first start; tailnet only (see below) |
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
- **Revalidated on every request.** An OAuth token's owner must still be on the allow-list, with the
  same bound provider subject, and OAuth must still be offered; otherwise the request gets `401`.
  The token's own entry and the approval it came from must also still be valid in `identity.db`.
- **Disconnect.** **MCP Access** lists the apps approved by the signed-in user. **Disconnect**
  revokes that user's grants and tokens for the app. It can connect again through the consent page.
- **Disconnect for all users.** A console session signed in with the admin token is the instance
  admin. Its **MCP Access** page lists the apps of every user, and **Disconnect for all users**
  revokes every approval and token issued to the app, for example when a client is compromised.
  Each user must connect the app and approve it again. When token login is off (it turns off after
  the first provider sign-in), set `AdminAuth:AllowTokenLogin` to `true` to sign in with the token.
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

Accounts and keys created in the console after signing in with Google or Microsoft are assigned
to that sign-in email. Removing the owner from the admin allow-list cuts off their owned keys
and connected apps. A OneDrive calendar can use another account's Microsoft credentials only
when both accounts have the same owner and organization.

Accounts without an `Owner` remain in the legacy shared scope. Existing keys without an owner,
keys from admin-token sessions, and an unassigned `ADJUTANT_MCP_KEY` can use only that scope.
Existing OAuth approvals still work for their original user and can reach legacy shared
accounts within their grant. The default organization is `default`.

Before adding more people to the allow-list, assign each private account an `Owner` in
`Adjutant:Accounts` in `appsettings.json` and use an owned key or OAuth grant for its owner.
Use the person's allow-listed sign-in email. Assign a OneDrive calendar and its lender to the
same owner. When replacing an account with one for a different owner, use a new account ID and
authenticate it again. Provider credential caches use the account ID. Removing an owned account
deletes its stored tokens, including the macOS Keychain entry for Microsoft accounts. When an
account is removed, or its owner or provider settings change, the server closes its IMAP
connection, drops its cached feeds, files and in-memory Microsoft tokens, and cancels its
pending sign-in. Account configuration and provider sign-in still use the instance admin console.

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
  person; without binding, that reassignment would inherit console access.
- **No cookie for an unauthorized identity.** The allow-list check runs inside the OIDC
  `OnTicketReceived` event, before any cookie is issued, so a refused sign-in leaves no session
  behind.
- **Claim-gated first run.** While the allow-list is empty, the first sign-in must also present
  a one-time code from the startup log. This is what stops a publicly reachable server from
  being claimed by whoever finds it first. The code alone grants nothing; it is only accepted
  alongside a provider-verified identity.
- **Break-glass token login.** The admin token can log in to the console until the first
  successful provider sign-in is recorded in `admin-users.json`, and is hidden automatically
  from then on. A provider that is configured but has never worked does not turn it off, so a
  mistake in the provider settings can't lock the operator out. It is compared in fixed time.
  Override with `AdminAuth:AllowTokenLogin`, or from **Settings** in the console. It is never
  accepted over Tailscale Funnel, only from inside the tailnet.
- **Client secrets encrypted at rest.** A secret entered through the console is protected with
  DataProtection before being written to `appsettings.json`, using the keyring in the data
  directory. Secrets set by hand or through environment variables remain plaintext and keep
  working, so both forms are accepted.

Anyone who signs in to the console has full administrative control of every configured account.
The allow-list is the whole authorization model — there are no console roles.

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
- **Live sessions are revalidated every minute.** Removing someone from the allow-list, or
  turning off token login, ends their open console circuit rather than waiting out the cookie.
  Subject-binding changes end it too.

Changing `ExternalBaseUrl` from HTTP to HTTPS changes the cookie name, which signs everyone out
once. That is expected.

### Rate Limiting

Sign-in, the MCP endpoint and the MCP OAuth endpoints are rate limited; everything else is unlimited.

| Surface | Limit | Partitioned by |
|---|---|---|
| `/admin/ui/login`, `/admin/ui/claim`, `/admin/auth/*` | 10/minute | client address |
| `/`, `/sse`, `/message`, `/attachments/*` | 240/minute | API key or OAuth token (hashed), or address when absent |
| `/connect/register` | 10/hour | client address |
| other `/connect/*`, `/.well-known/*` | 60/minute | client address |

Rejections return `429` with `Retry-After`. The limiter runs before authentication, so
credential guessing is throttled before it reaches any validation work.

The client address is whatever `UseForwardedHeaders` resolved. With the default `ForwardLimit`
of 1, that is the entry appended by the nearest proxy rather than one a client can supply
itself — but it does mean the limit is only as trustworthy as the proxy in front of the server.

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
  account's host can reach the hosts on the list, so keep it short.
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
