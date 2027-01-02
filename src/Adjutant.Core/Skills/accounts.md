# Accounts

Every tool in Adjutant operates against one or more configured
accounts. Understanding the account model is prerequisite to anything
else you do here.

## Discover accounts first

Call **`list_accounts`** at the start of any new session. It returns:

```json
{
  "accounts": [
    {
      "accountId": "work-m365",
      "provider": "microsoft365",
      "displayName": "Work (M365)",
      "domains": ["lhotka.net"],
      "capabilities": [
        { "name": "calendar", "readOnly": false },
        { "name": "email",    "readOnly": false },
        { "name": "contacts", "readOnly": false }
      ]
    },
    {
      "accountId": "family-cal",
      "provider": "ics",
      "displayName": "Family Calendar",
      "domains": [],
      "capabilities": [
        { "name": "calendar", "readOnly": true }
      ]
    }
  ]
}
```

Use these fields to decide what's possible before calling other tools:

- **`accountId`** — the only identifier other tools accept. Pass it
  verbatim; don't reformat or guess.
- **`provider`** — informs behavior (Gmail uses labels, M365 uses folders,
  ICS is read-only, etc.). See `providers` for details.
- **`domains`** — the email domains this account "owns." Used by
  smart-routing in `send_email`.
- **`capabilities`** — which categories the account supports and whether
  they are read-only. Always check this before calling a write tool.
- **`permissions`** — what the operator allows on the account:
  `emailRead`, `emailDraft`, `emailSend`, `calendarRead`, `calendarWrite`,
  `contactsRead`, `contactsWrite`. A false value means every tool needing it
  is refused. `emailDraft: true` with `emailSend: false` means "draft for
  the user to review, never send": use `create_draft` /
  `create_response_draft`, not `send_email` or `send_draft`.

## Provider type values

The `provider` field returned by `list_accounts` uses these canonical
strings:

| Value | Description |
|---|---|
| `microsoft365` | Microsoft 365 / Entra ID (Graph) |
| `google` | Google Workspace / Gmail |
| `outlook.com` | Consumer Outlook.com / Hotmail (Graph) |
| `imap` | IMAP + SMTP (unattended mailboxes) |
| `dav` | CalDAV + CardDAV (iCloud, Nextcloud, Fastmail, custom; aliases `caldav` / `carddav`) |
| `exchange` | On-premises Exchange via EWS/Basic (calendar + email; no contacts) |
| `ics` | Subscribed iCalendar URL (calendar only, read-only) |
| `json` | JSON file (read-only; calendar + optional email/contacts) |

## Always pass `accountId` explicitly

Most tools accept `accountId` as optional. When you omit it, the server
either targets the account with the highest configured priority or uses
smart routing — both can silently target the wrong account. Treat the `accountId` parameter as
effectively required for any tool that writes data
(`send_email`, `create_event`, `create_contact`, `delete_email`, etc.).
The draft tools (`create_draft`, `create_response_draft`, `update_draft`,
`delete_draft`, `send_draft`) require it outright.

The exceptions where omitting `accountId` is fine:

- `get_emails`, `search_emails`, `list_calendars`, `get_calendar_events`,
  `get_contacts`, `search_contacts` — these fan out across all enabled
  accounts when `accountId` is omitted, which is often what you want.
- `get_contextual_email_summary` — always fans out across all enabled
  accounts.

Disabled accounts are never part of a fan-out.

The calendar fan-outs (`list_calendars`, `get_calendar_events`)
automatically skip accounts that lack a `calendar` capability (e.g.
email-only IMAP accounts), so those don't produce errors or warnings
while at least one account can be read. If that skips every account,
the result is empty plus one warning, `No accounts permit reading
calendars. ...`, rather than an error. Targeting such an account
explicitly via `accountId` returns no events plus an actionable warning.

If the server has no enabled accounts at all, every fan-out (including
`get_contextual_email_summary`, and `get_calendar_events` given only a
`calendarId`) returns an empty result plus one `warnings` entry with no
`accountId`:
`{ "warning": "No enabled accounts are configured on this server. ..." }`.
Tell the user to add an account (admin console on the HTTP server, or
the CLI) rather than reporting "no emails" or "no events". If enabled
accounts exist but none permit the operation, the email and contacts
fan-outs error with `No accounts permit ...`; the calendar fan-outs
return the warning above instead.

## Capability checking before write operations

Before calling a write tool (e.g. `create_event`), confirm the chosen
account isn't read-only for that category:

```text
capability = account.capabilities.find(c => c.name === "calendar")
if !capability || capability.readOnly == true:
  pick a different account (or surface an error to the user)
```

This avoids calling `create_event` against an `ics` or `json` account,
which will fail at the provider layer with a less helpful message.

## Smart routing in `send_email`

`send_email` accepts a missing `accountId`. When omitted:

1. Extract domain from the first recipient (`to[0]` after `@`).
2. Look up enabled accounts whose `domains` array contains that domain.
3. If exactly one matches, send from it.
4. If multiple match, the one with the highest configured `Priority` is
   used (the first configured one among equals).
5. If none match, the same rule picks from all enabled accounts that may
   send.

This is convenient for casual replies but **unsafe for production
workflows** — always pass `accountId` when correctness matters (e.g.
sending from a specific persona, replying within the same account that
received the original).

## Multi-account fan-out

`get_emails`, `search_emails`, and `get_contextual_email_summary` query
all accounts in parallel and merge results, sorting newest-first. Each
returned email carries its own `accountId` — use that to call
`get_email_details`, `move_email`, etc. Never assume the original
`accountId` you might have used for filtering; always echo it back from
the result.

## Disabled accounts

An account can be inactive for several reasons: its owner disabled it,
an administrator disabled it, its provider record is unavailable or
changed, or an administrator disabled its owner. An inactive account is switched off
for every tool: `list_accounts` leaves it out, the fan-outs and smart
routing never pick it, and naming it explicitly fails with an error that
names the reason (in a `bulk_*` tool, just that item fails). If a
previously-known `accountId` stops working, re-call `list_accounts` to
refresh.

To find out why an account the user expects is missing, call
`list_accounts(includeDisabled=true)`. Every entry carries `enabled` and
`status`:

- `disabled`: the owner can enable it again in the console.
- `disabledByAdministrator`: only an administrator of the server can
  enable it again.
- `providerUnavailable`: an administrator must fix the provider record
  (Providers page), or the owner must choose another record.
- `providerChanged`: an administrator changed the provider's settings. The
  owner must review and confirm the change on the My accounts page of the
  console. Do not advise them to confirm without checking the new server
  or app with the administrator.
- `ownerDisabled`: an administrator disabled the account's owner.

Tell the user who can fix it rather than working around it. An account
that belongs to another user is never listed, and naming it gives
`Account '<id>' not found`, as for an unknown account.
