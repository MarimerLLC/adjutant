# MCP Tools

## Overview

Adjutant exposes tools through the Model Context Protocol (MCP) that AI assistants can use to query and manage emails, calendars, and contacts across multiple accounts.

## Core Tools

### Account Management

#### `list_accounts`
List the active accounts within the credential's scope, with what each one allows. Inactive
accounts are left out, matching the fan-out tools, which never query them. `includeDisabled`
only adds accounts within the same scope.

**Parameters**:
- `includeDisabled` (default: false): Also list inactive accounts. Every entry carries `enabled`
  (true only for an active account) and `status`, which says why an account is off:

| `status` | Meaning | Who can fix it |
|---|---|---|
| `active` | The account can be used. | |
| `disabled` | Its owner turned it off. | The owner, in the console |
| `disabledByAdministrator` | An instance administrator turned it off. | Only an instance administrator |
| `providerUnavailable` | Its provider record is missing, disabled or does not fit the account. | An instance administrator, on **Providers**, or the owner, with another record |
| `providerChanged` | An administrator changed the settings of its provider record. | The owner, with **Review change** on **My accounts** |
| `ownerDisabled` | An administrator disabled its owner. | An instance administrator, on **Users** |

**Returns**:
```json
{
  "accounts": [
    {
      "accountId": "work-account",
      "provider": "microsoft365",
      "displayName": "Work Account",
      "domains": ["example.com"],
      "enabled": true,
      "status": "active",
      "capabilities": [
        { "name": "calendar", "readOnly": false },
        { "name": "email", "readOnly": true }
      ],
      "permissions": {
        "emailRead": true,
        "emailDraft": true,
        "emailSend": false,
        "calendarRead": true,
        "calendarWrite": true,
        "contactsRead": false,
        "contactsWrite": false
      }
    }
  ]
}
```

`permissions` are *effective* — the operator's grants intersected with what the provider can
actually do. A `false` value means every tool needing it will refuse this account, so choose an
account whose permissions cover the operation. See [Account permissions](#account-permissions).

### Account permissions

Each account carries seven independent grants. Tools map onto them as follows:

| Permission | Tools it gates |
|---|---|
| `emailRead` | `get_emails`, `search_emails`, `get_email_details`, `get_email_attachment`, `get_contextual_email_summary`, `get_unsubscribe_info`, `delete_email`, `move_email`, `mark_email_as_read`, `flag_email`, `pin_email`, `bulk_delete_emails`, `bulk_move_emails`, `bulk_mark_emails_as_read` |
| `emailDraft` | `create_draft`, `create_response_draft` (which also needs `emailRead`), `update_draft`, `delete_draft` |
| `emailSend` | `send_email`, `send_draft`, `unsubscribe_from_email` |
| `calendarRead` | `list_calendars`, `get_calendar_events`, `get_calendar_event_details` |
| `calendarWrite` | `create_event`, `update_event`, `delete_event`, `respond_to_event` |
| `contactsRead` | `get_contacts`, `search_contacts`, `get_contact_details` |
| `contactsWrite` | `create_contact`, `update_contact`, `delete_contact` |

Mailbox management (delete, move, mark read, flag, pin) sits under `emailRead` rather than `emailSend`:
`emailSend` is strictly about putting new mail into the world on the account's behalf.
`emailDraft` writes drafts into the mailbox, which reach no one until a person sends them (or
`send_draft` does, which needs `emailSend`). The review-first setup is `emailDraft: true` with
`emailSend: false`: the assistant does the whole job and the person reviews and sends from their
own mail client.

Two behaviours differ by how the account was chosen:

- **Named explicitly** (`accountId` passed) — a missing permission is an error naming what the
  account *does* permit, so the caller can pick a different one. `get_calendar_events` is the
  exception: it returns an empty result with a warning, matching how it already handles
  email-only accounts.
- **Fan-out** (`accountId` omitted) — only enabled accounts are queried, and those lacking the
  permission are silently skipped; the caller asked for "all accounts", and a scoped-out account
  isn't part of that set. If enabled accounts exist but none qualify, the email and contacts
  tools error with `No accounts permit ...`, while `list_calendars` and `get_calendar_events`
  return an empty result with one `warnings` entry carrying the same text. If the server has no
  enabled accounts at all, the tool returns an empty result plus a `warnings` entry (see
  [No accounts configured](#no-accounts-configured)).

Smart routing (`send_email`, `create_event`, `create_contact`, `delete_event`,
`respond_to_event`) only ever selects enabled accounts that permit the operation. `send_email`
prefers the accounts whose `domains` contain the first recipient's domain. When several accounts are
left, the one with the highest [`priority`](configuration.md#microsoft-365-accounts) is used, and among
equals the first one in the configuration.

An HTTP credential's [account scope](security.md#mcp-account-scoping) applies before account
permissions. Naming one of the caller's own accounts that the credential excludes returns an
authorization error (`This credential is not authorized for account '<id>'.`). Naming an account
that belongs to another user, or a legacy shared account that the caller cannot reach, returns
`Account '<id>' not found`, as for an unknown account. Fan-out and smart routing skip both.

An **inactive** account (see the `status` values above) can't be used by any tool. Naming it with
`accountId` fails with an error for its reason; in a `bulk_*` tool only the items on that account
fail:

- `disabled`: `Account '<id>' is disabled. ...`
- `disabledByAdministrator`: `Account '<id>' was disabled by an administrator of this server. Only an administrator can enable it again. ...`
- `providerUnavailable`: `Account '<id>' cannot be used because its provider is unavailable ...`
- `providerChanged`: `Account '<id>' is paused because an administrator changed the settings of its provider. Its owner must review and confirm the change ...`
- `ownerDisabled`: `Account '<id>' cannot be used because an administrator disabled its owner.`

An inactive account is also left out of `list_accounts` (unless `includeDisabled` is true), every
fan-out and smart routing. Its credentials are switched off too: a JSON calendar on OneDrive that
borrows them through `authAccountId` can't read its files while the account is inactive. Its reads fail with
`Account '<json-id>' gets its OneDrive credentials from '<id>', which is disabled. ...`, which a
fan-out reports as that JSON account's `warnings` entry.

`bulk_*` tools check per item, so one scoped-out account fails only its own entries rather than
the whole batch.

### Email Operations

#### `get_emails`
Get emails (unread/read, filtered by count) for specific account or all accounts.

**Parameters**:
- `accountId` (optional): Specific account ID, or omit for all accounts
- `count` (default: 20): Number of emails to retrieve
- `unreadOnly` (default: false): Only return unread emails
- `flaggedOnly` (default: false): Only return flagged emails (starred on Gmail)
- `pinnedOnly` (default: false): Only return emails pinned in Outlook (see [`pin_email`](#pin_email))

**Returns**:
```json
{
  "emails": [
    {
      "id": "msg-123",
      "accountId": "work-account",
      "subject": "Project Update",
      "from": "colleague@example.com",
      "receivedDateTime": "2025-12-04T10:30:00Z",
      "isRead": false,
      "isFlagged": false,
      "isPinned": false,
      "hasAttachments": true
    }
  ]
}
```

#### `search_emails`
Search emails by sender/subject/criteria for specific account or all accounts.

**Parameters**:
- `accountId` (optional): Specific account ID, or omit for all accounts
- `query`: Search query string
- `count` (default: 20): Max results
- `fromDate` (optional): Start date for search range
- `toDate` (optional): End date for search range, included. A date without a time covers that whole day
- `flaggedOnly` (default: false): Only return flagged emails (starred on Gmail)
- `pinnedOnly` (default: false): Only return emails pinned in Outlook (see [`pin_email`](#pin_email))

**Returns**: Same format as `get_emails`

Microsoft Graph can't search by flag, so on Microsoft 365 and Outlook.com `flaggedOnly` picks the
flagged messages out of the search results. Graph returns at most 1,000 results for a search; a
flagged message beyond them is not found. `get_emails` has no such limit. `pinnedOnly` works the same
way and has the same limit.

#### `flag_email`
Flag or unflag an email: the follow-up flag on Microsoft 365, Outlook.com and Exchange, the star on
Gmail, and `\Flagged` on IMAP. Clearing the flag also clears a flag that was marked complete.

**Parameters**:
- `accountId`: Account that owns the email
- `emailId`: Email ID from `get_emails` or `search_emails`
- `isFlagged`: `true` to flag, `false` to remove the flag

**Returns**: `{ success, emailId, accountId, isFlagged, message }`

#### `pin_email`
Pin an email to the top of its folder in Outlook, or unpin it. A pin is separate from the follow-up
flag.

**Parameters**:
- `accountId`: Account that owns the email
- `emailId`: Email ID from `get_emails` or `search_emails`
- `isPinned`: `true` to pin, `false` to unpin

**Returns**: `{ success, emailId, accountId, isPinned, message }`

Pins work on Microsoft 365 and Outlook.com accounts, which `list_accounts` marks with
`emailPins: true`. Gmail and IMAP have no pins, and Exchange (EWS) pins aren't supported yet: naming
such an account in `pin_email` or with `pinnedOnly` is an error, and a `pinnedOnly` call over all
accounts skips it. `isPinned` on an email is `null` when the account has no pins, or when a search
could not read them.

Microsoft Graph has no pin property. Adjutant reads and writes the MAPI properties Outlook itself
uses (`0x0F01` and `0x0F02`, set to 4500-09-01), which Microsoft doesn't document.

#### `get_contextual_email_summary`
Get a summary of recent emails across all accounts, grouped by topic, with an overview of each account and a list of emails that seem to belong to another account.

An email goes to the first topic that has one of its words. The built-in topics are fixed keyword lists (meetings, project updates, action required, financial, HR, support, newsletters, social); keywords from `topics` that no built-in topic covers get their own `Custom: <keyword>` topic. Matching is by whole word, including common English endings such as "invoices" for "invoice", and doesn't interpret the text. An assistant that needs a finer grouping can group the results of `get_emails` itself.

**Parameters**:
- `topics` (optional): Topic keywords to focus on (comma-separated). Each keyword is searched for separately, in the default scope of `search_emails`, and the results are merged. If omitted, analyzes the most recent emails.
- `countPerAccount` (default: 50): Number of emails to analyze per account, and per keyword when `topics` is given
- `unreadOnly` (default: false): Only analyze unread emails. With `topics`, read emails are dropped after the search, so there can be fewer than `countPerAccount`.
- `includeBodyPreview` (default: false): Include short body preview in results
- `maxSamplesPerCluster` (default: 5): Maximum sample emails per topic cluster

**Returns**:
```json
{
  "totalEmails": 127,
  "accountsSearched": 3,
  "searchKeywords": ["project", "update"],
  "topicClusters": [
    {
      "topic": "Project Updates",
      "keywords": ["milestone", "sprint", "deployment"],
      "emailCount": 23,
      "unreadCount": 5,
      "accountIds": ["work-account", "tenant2-account"],
      "earliestDate": "2025-12-01T08:00:00Z",
      "latestDate": "2025-12-04T16:30:00Z",
      "uniqueSenders": ["pm@example.com", "dev@company.com"],
      "sampleEmails": [
        {
          "id": "msg-123",
          "accountId": "work-account",
          "subject": "Sprint 23 Complete",
          "from": "pm@example.com",
          "fromName": "Project Manager",
          "receivedDateTime": "2025-12-04T16:30:00Z",
          "isRead": false,
          "hasAttachments": true,
          "bodyPreview": "The sprint has been completed successfully..."
        }
      ]
    },
    {
      "topic": "Meeting/Calendar",
      "keywords": ["meeting", "schedule", "call"],
      "emailCount": 18,
      "unreadCount": 3,
      "accountIds": ["work-account", "personal-gmail"],
      "earliestDate": "2025-12-02T09:00:00Z",
      "latestDate": "2025-12-04T14:00:00Z",
      "uniqueSenders": ["colleague@example.com", "friend@gmail.com"],
      "sampleEmails": []
    }
  ],
  "accountMismatches": [
    {
      "email": {
        "id": "msg-456",
        "accountId": "personal-gmail",
        "subject": "Re: Work Project",
        "from": "client@example.com",
        "receivedDateTime": "2025-12-04T10:00:00Z",
        "isRead": true
      },
      "receivedOnAccount": "personal-gmail",
      "expectedAccount": "work-account",
      "reason": "Sender from example.com typically communicates via Work Account",
      "confidence": 0.8
    }
  ],
  "personaContexts": [
    {
      "accountId": "work-account",
      "personaName": "Work Account",
      "domains": ["example.com"],
      "emailCount": 65,
      "unreadCount": 12,
      "primaryTopics": ["Project Updates", "Meeting/Calendar", "Action Required"],
      "topSenderDomains": [
        { "domain": "example.com", "emailCount": 45, "isInternalDomain": true },
        { "domain": "client.com", "emailCount": 12, "isInternalDomain": false }
      ]
    },
    {
      "accountId": "personal-gmail",
      "personaName": "Personal Gmail",
      "domains": ["gmail.com"],
      "emailCount": 42,
      "unreadCount": 8,
      "primaryTopics": ["Social/Personal", "Newsletters/Marketing"],
      "topSenderDomains": [
        { "domain": "gmail.com", "emailCount": 15, "isInternalDomain": true },
        { "domain": "newsletter.com", "emailCount": 10, "isInternalDomain": false }
      ]
    }
  ]
}
```

**Key Features**:
- **Topic Clustering**: Automatically groups emails by detected topics (Meeting/Calendar, Project Updates, Action Required, Financial, HR/Admin, Support/Issues, Newsletters/Marketing, Social/Personal)
- **Account Mismatch Detection**: Identifies emails that may have been sent to the "wrong" account based on sender domain and content analysis
- **Persona Context**: Shows which "hat" you're wearing when people email you, with topic breakdowns per account
- **Cross-Account Analysis**: Reveals which topics span multiple accounts

#### `get_email_details`
Get full email content including body and attachment metadata. Each
attachment in the response includes an `attachmentId`; pass it to
`get_email_attachment` to fetch the bytes.

**Parameters**:
- `accountId`: Specific account ID (required)
- `emailId`: Email message ID (required)

**Returns**:
```json
{
  "id": "msg-123",
  "accountId": "work-account",
  "subject": "Project Update",
  "from": "colleague@example.com",
  "to": ["me@example.com"],
  "cc": [],
  "body": "Full email body content...",
  "bodyFormat": "html",
  "receivedDateTime": "2025-12-04T10:30:00Z",
  "attachments": [
    {
      "name": "report.pdf",
      "size": 524288,
      "contentType": "application/pdf",
      "attachmentId": "AAMkAG..."
    }
  ]
}
```

#### `get_email_attachment`
Fetch the bytes of one inbound attachment. Two modes.

> **Parameter name reminder**: the email parameter is `emailId`, not
> `messageId`. Same convention as `get_email_details`,
> `delete_email`, and friends.

- **`stash`** (default): server downloads from the upstream provider, drops
  the bytes into the same store used by `POST /attachments`, returns an
  `attachmentId` you can pass directly to `send_email`. Bytes never round
  trip through the LLM. This is the right mode for forward / re-attach
  flows.
- **`inline`**: returns base64 bytes directly. Capped at **1 MB**; larger
  attachments must use `stash`. Use only when the agent itself needs to
  read the file content.

**Parameters**:
- `accountId` (required): Account that owns the email.
- `emailId` (required): Email message ID, from `get_email_details`.
- `attachmentId` (required): Provider-side ID, from the `attachments[]`
  array on `get_email_details`.
- `mode` (default: `"stash"`): `"stash"` or `"inline"`.

**Returns** (stash mode):
```json
{
  "attachmentId": "AbCdEf1234...",
  "name": "report.pdf",
  "contentType": "application/pdf",
  "size": 524288,
  "expiresAt": "2026-05-03T15:42:00+00:00"
}
```

**Returns** (inline mode):
```json
{
  "name": "report.pdf",
  "contentType": "application/pdf",
  "size": 524288,
  "base64Content": "<base64>"
}
```

#### `send_email`
Send email from specific account (requires explicit account selection or smart routing).

**Parameters**:
- `accountId` (optional): Specific account, or omit it to let the server choose
- `to`: Recipient email address (can be array)
- `subject`: Email subject
- `body`: Email body content
- `bodyFormat` (default: "html"): `"html"`, `"text"`, or `"multipart"`
  - `"html"`: `body` must contain real HTML markup (Markdown is not converted)
  - `"text"`: `body` is sent as plain text
  - `"multipart"`: sends a `multipart/alternative` message with both a plain-text
    fallback and an HTML part. Requires `textBody` and `htmlBody` instead of `body`.
    **Note:** Microsoft 365 and Outlook.com do not support native multipart/alternative
    via the Graph API; for those providers only `htmlBody` is sent (a warning is logged).
- `textBody` (optional): plain-text body, required when `bodyFormat` is `"multipart"`
- `htmlBody` (optional): HTML body, required when `bodyFormat` is `"multipart"`
- `cc` (optional): CC recipients
- `bcc` (optional): BCC recipients, hidden from the other recipients
- `attachments` (optional): File attachments. JSON array of objects. Each item
  must use one of two shapes:

  **Preferred — by ID (out-of-band upload):**
  ```json
  [{ "attachmentId": "AbCdEf1234..." }]
  ```
  Upload the file to `POST /attachments` first (see [Attachment uploads](#attachment-uploads-http-mode)),
  then pass the returned `attachmentId`. Avoids inflating the JSON tool call
  with megabytes of base64. `name` and `contentType` from the upload are used
  by default; pass them on the attachment object to override.

  **Inline — by base64 (fallback):**
  ```json
  [{
    "name": "report.pdf",
    "contentType": "application/pdf",
    "base64Content": "<base64-encoded file bytes>"
  }]
  ```
  - `name` (required): file name as it should appear on the email
  - `contentType` (optional): MIME type; sniffed by the provider if omitted
  - `base64Content` (required): the file's bytes encoded as a single base64 string

  Use inline only for small files or when no out-of-band upload channel is
  available (e.g. stdio MCP clients).

  Limits: total decoded payload per message must stay under **25 MB**.
  Microsoft 365 and Outlook.com additionally cap each individual attachment at
  **3 MB** (the Graph SendMail endpoint limit). Larger files are rejected with
  a clear error. ICS and JSON file providers are read-only and reject any send.

### Drafts

The draft tools save mail in the account's Drafts folder for a person to review, edit and send
from their own mail client. Every one of them needs an explicit `accountId`; there is no smart
routing, because a draft in the wrong mailbox is invisible to the person who should review it.
List and read drafts with `get_emails` / `search_emails` / `get_email_details` and
`folder: "drafts"`; results carry `isDraft` and `draftId`.

Draft writes (`create_draft`, `create_response_draft`, `update_draft`) return:

```json
{
  "success": true,
  "accountId": "work",
  "draftId": "AAMkAD...",
  "emailId": "AAMkAD...",
  "webLink": "https://outlook.office365.com/owa/?ItemID=...",
  "threaded": true
}
```

- `draftId` is what `update_draft`, `delete_draft` and `send_draft` take. On Gmail it differs
  from the message id (`emailId`); elsewhere they are equal. IMAP gives the draft a new id on every
  update, so use the returned one.
- `webLink` opens the draft in the provider's web client: Graph's `webLink` (Microsoft 365,
  Outlook.com), a Gmail drafts URL, or an Outlook on the web link on the EWS host. It is `null` on
  IMAP.
- `threaded` is false when a response draft could not be attached to the original's thread.

#### `create_draft`
Saves a new message to Drafts. Needs `emailDraft`.

**Parameters**: `accountId`, `to` (array), `subject`, `body`, `bodyFormat` (default `"html"`;
`"text"` or `"multipart"`), `cc`, `bcc`, `attachments`, `textBody`, `htmlBody` — the same rules as
`send_email`, including stash `attachmentId`s, which a refused call leaves unconsumed.

#### `create_response_draft`
A reply, reply-all or forward of an existing message, threaded with it. Needs `emailDraft` and
`emailRead` (it reads the original).

**Parameters**:
- `accountId`, `emailId`: the original message
- `kind` (default `"reply"`): `"reply"`, `"replyAll"` or `"forward"`
- `body`, `bodyFormat` (`"html"` default, or `"text"`): the new text, which goes above the quote of
  the original that the provider adds
- `to`: required for `"forward"`; for replies, recipients added to the original's
- `cc`, `bcc`, `attachments`
- `includeOriginalAttachments` (default true): a forward keeps the original's attachments

Per provider: Graph `createReply` / `createReplyAll` / `createForward` and a PATCH of the body;
Gmail `drafts.create` with the original's `threadId` and `In-Reply-To` / `References`; IMAP builds
the MIME with those headers and APPENDs it to Drafts; EWS `ReplyToItem` / `ReplyAllToItem` /
`ForwardItem` with `MessageDisposition=SaveOnly`.

#### `update_draft`
Replaces only the fields given: `to`, `cc`, `bcc`, `subject`, `body` (with `bodyFormat`),
`attachments`. A list replaces the whole list and an empty list clears it. Works on any draft,
including ones the person wrote; refuses an id that isn't a draft. Needs `emailDraft`.

#### `delete_draft`
Discards any draft; refuses an id that isn't a draft, so it can't stand in for `delete_email`.
Needs `emailDraft`.

#### `send_draft`
Sends the draft exactly as it is stored now, including edits the person made by hand, and returns
`messageId` and `accountUsed` like `send_email`. Needs `emailSend`. Refuses an id that isn't a
draft and a draft with no recipients.

#### Draft marker
Agent-made drafts are tagged so a person can see them together: a category on Microsoft 365,
Outlook.com and Exchange, a label on Gmail, and a keyword (`$Adjutant`) on IMAP. The name comes from
the server setting `Adjutant:Drafts:MarkerName` (default `Adjutant`; environment variable
`ADJUTANT_Adjutant__Drafts__MarkerName`); empty turns it off. The marker is never a header, and
`send_draft` removes it before sending where the provider would keep it on the sent copy.

Limits: Exchange (EWS) drafts don't take attachments. IMAP accounts need a SPECIAL-USE `\Drafts`
folder, one top-level folder named `Drafts`, or the `draftsFolder` setting in `providerConfig`.

### Attachment uploads (HTTP mode)

Available only on the HTTP server (`Adjutant.HttpServer`). Stdio clients
must use `base64Content` inline.

`POST /attachments` accepts `multipart/form-data` with exactly one `file`
part and returns:

```json
{
  "attachmentId": "AbCdEf1234...",
  "name": "report.pdf",
  "contentType": "application/pdf",
  "size": 524288,
  "expiresAt": "2026-05-03T15:42:00+00:00"
}
```

Pass the returned `attachmentId` in a subsequent `send_email` call. Entries
are **single-use** (the server consumes the bytes on send) and expire **15
minutes** after upload. Per-upload limit: **10 MB**. Server-wide cap on the
live attachment store: **100 MB**. These are defaults; see
[Attachment Limits](configuration.md#attachment-limits) to change them.

Storage is in-process memory only — no disk, no PVC. Pod restart drops any
unsent uploads; the agent should re-upload on retry.

curl example:
```sh
curl -F file=@report.pdf https://adjutant.tail920062.ts.net/attachments
```

#### Attachment links (no credential in the HTTP client)

An agent usually holds no MCP credential itself: the key or OAuth token lives
in its MCP client, so its own `curl` cannot call `/attachments`. Two tools
hand out a **single-use link** instead:

| Tool | Returns | Then |
|---|---|---|
| `create_attachment_upload_link()` | `url`, `method: POST`, `formField: file`, `maxBytes`, `expiresAt`, `example` | `curl -sS -F "file=@report.pdf" '<url>'` returns the same JSON as `POST /attachments` |
| `create_attachment_download_link(attachmentId)` | `url`, `method: GET`, `name`, `contentType`, `size`, `expiresAt`, `example` | `curl -sS -f -o report.pdf '<url>'` saves the bytes; the attachment stays in the store |

Rules:

- A link works **once** and expires **5 minutes** after it is made. A request
  with the wrong method (GET on an upload link) is refused and does not use it up.
- The link acts as the credential that made it: uploads belong to that caller,
  and a download is checked again against that caller's access when it is used.
  A download link is only made for an attachment the caller can read now.
  A link stops working if its credential is revoked or expires, or its owner
  is taken off the allow list, before it is used.
- The token is 32 random bytes, kept in memory only, never logged. Responses
  carry `Cache-Control: no-store` and `Referrer-Policy: no-referrer`.
- An unknown, used, or expired link returns `404`. At most 1000 links are open
  at once, server-wide, and 50 per credential.

#### `GET /attachments/{attachmentId}`

Reads the bytes of a stored attachment **without consuming it**. Returns
raw bytes with `Content-Type` and `Content-Disposition` headers populated
from the upload metadata. Useful when the agent has HTTP access and the
attachment is too large for `get_email_attachment(mode="inline")`'s 1 MB
cap.

The entry stays in the store until `send_email` consumes it,
`DELETE /attachments/{id}` removes it, or the 15 min TTL expires. Multiple
GETs against the same ID are fine.

An attachment from `get_email_attachment` can be downloaded, deleted, or passed to `send_email`
only when the credential can access its source account. This account check also applies when
the attachment is forwarded from a different account.

Returns `404` if the entry is unknown, expired, already consumed, or outside the credential's scope.

```sh
curl -OJ https://adjutant.tail920062.ts.net/attachments/AbCdEf1234
```

#### `DELETE /attachments/{attachmentId}`

Removes an attachment from the store before its TTL. Returns `204` on
success, `404` if the entry was already gone. Polite cleanup for agents
that uploaded an attachment they decided not to send. An entry outside the credential's scope
also returns `404`.

```sh
curl -X DELETE https://adjutant.tail920062.ts.net/attachments/AbCdEf1234
```

**Returns**:
```json
{
  "success": true,
  "messageId": "sent-msg-456",
  "accountUsed": "work-account"
}
```

### Calendar Operations

#### `list_calendars`
List all calendars from specific account or all accounts.

**Parameters**:
- `accountId` (optional): Specific account ID, or omit for all accounts

**Returns**:
```json
{
  "calendars": [
    {
      "id": "cal-123",
      "accountId": "work-account",
      "name": "Calendar",
      "owner": "me@example.com",
      "canEdit": true,
      "isDefault": true
    }
  ]
}
```

#### `get_calendar_events`
Get events (past/present/future) for specific account or all accounts.

**Parameters**:
- `accountId` (optional): Specific account ID, or omit for all accounts
- `calendarId` (optional): Specific calendar ID
- `startDate`: Start of date range (ISO 8601)
- `endDate`: End of date range (ISO 8601)
- `count` (default: 50): Max events to return
- `includeAttendeeDetails` (default: false): Add `attendeeDetails`, each attendee's response, to every event

**Returns**:
```json
{
  "events": [
    {
      "id": "evt-123",
      "accountId": "work-account",
      "calendarId": "cal-123",
      "subject": "Team Meeting",
      "start": "2025-12-05T14:00:00Z",
      "end": "2025-12-05T15:00:00Z",
      "location": "Conference Room A",
      "attendees": ["colleague@example.com"],
      "isAllDay": false,
      "organizer": "boss@example.com",
      "responseStatus": "tentative",
      "attendeeDetails": [
        {
          "email": "colleague@example.com",
          "name": "Colleague",
          "responseStatus": "accepted",
          "type": "required",
          "isOrganizer": false
        }
      ]
    }
  ]
}
```

#### `find_available_times`
Find free meeting slots for an on-premises Exchange (`exchange`) account. The tool checks the
account owner's own events and, when `attendees` is supplied, EWS free/busy for those mailboxes.
Other providers don't support this tool yet.

**Parameters**:
- `timeZone` (required): IANA timezone, e.g. `Europe/Moscow`
- `startDate` (optional): first local date (`yyyy-MM-dd`); defaults to today
- `endDate` (optional): last local date inclusive; defaults to six days after `startDate`
- `durationMinutes` (default: 30): desired meeting length, 5..480
- `attendees` (optional): email addresses whose free/busy should be included
- `accountId` (optional): Exchange account ID; otherwise the enabled Exchange account with the highest priority
- `workDayStartHour` / `workDayEndHour` (defaults: 9 / 18): local working-hour bounds
- `maxSlots` (default: 20): maximum slots returned

**Returns**:
```json
{
  "availableSlots": [
    {
      "start": "2025-12-05T10:00:00Z",
      "end": "2025-12-05T11:00:00Z",
      "allAccountsFree": true,
      "busyAccounts": []
    }
  ]
}
```

#### `create_event`
Create calendar event in specific calendar (requires explicit account selection or smart routing).

**Parameters**:
- `accountId` (optional): Specific account, or omit it to let the server choose
- `calendarId` (optional): Specific calendar within account
- `subject`: Event subject
- `start`: Start date/time (ISO 8601)
- `end`: End date/time (ISO 8601)
- `location` (optional): Event location
- `attendees` (optional): Array of attendee emails
- `body` (optional): Event description
- `timeZone` (optional): IANA time zone for `start`/`end`
- `isAllDay` (optional): All-day event; `start`/`end` are dates, end exclusive
- `recurrence` (optional): RFC 5545 RRULE, e.g. `FREQ=WEEKLY;BYDAY=MO,WE;COUNT=10`
- `notifyAttendees` (optional, default `true`): Send invitations (see [Attendee notifications](#attendee-notifications))

**Returns**:
```json
{
  "success": true,
  "eventId": "evt-456",
  "accountUsed": "work-account",
  "calendarUsed": "cal-123",
  "notifications": "sent"
}
```

#### `update_event`
Update existing calendar event. Only the parameters passed are changed.

**Parameters**:
- `accountId`: Specific account ID (required)
- `calendarId`: Specific calendar ID (required)
- `eventId`: Event ID to update (required)
- `subject` (optional): New subject
- `start` (optional): New start time
- `end` (optional): New end time
- `location` (optional): New location; `none` clears it (`""` leaves it unchanged)
- `attendees` (optional): New attendee list (replaces it; attendees already invited keep their response)
- `timeZone` (optional): IANA time zone for `start`/`end` and the recurrence
- `isAllDay` (optional): Convert to all-day (`true`) or timed (`false`); needs `start` and `end`
- `body` (optional): New description (HTML allowed); `none` clears it (`""` leaves it unchanged)
- `recurrence` (optional): RRULE to set or replace the recurrence, or `none` to make it a single event.
  Always applies to the whole series: given an occurrence id, the update goes to its series and the
  result's `eventId` is the series id. Other changes made through an occurrence id change only that
  occurrence (Microsoft 365, Outlook.com, Google)
- `notifyAttendees` (optional, default `true`): Send the update to attendees

**Returns**:
```json
{
  "success": true,
  "eventId": "evt-456",
  "accountUsed": "work-account",
  "calendarUsed": "cal-123",
  "notifications": "sent"
}
```

#### Attendee notifications

`create_event` and `update_event` report what attendees were told in `notifications`:

| Provider | `notifyAttendees=true` | `notifyAttendees=false` |
|----------|------------------------|-------------------------|
| Google | Emails attendees (`sent`) | No email (`not sent`) |
| Exchange (EWS) | Emails attendees (`sent`) | No email (`not sent`) |
| Microsoft 365 / Outlook.com | Always emailed; Graph has no switch | Still emailed (the result says so) |
| CalDAV | Up to the server's scheduling support | Same |

#### Recurrence rules

Google and CalDAV take any valid RRULE. Microsoft 365, Outlook.com and Exchange store recurrence as
structured patterns, so only rules they can express are accepted: daily (`FREQ=DAILY`, or
`FREQ=DAILY;BYDAY=MO,TU,WE,TH,FR` for weekdays), weekly on given days, monthly on a day
(`BYMONTHDAY=15`) or an nth weekday (`BYDAY=2TU`, `BYDAY=-1FR`, or `BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1`),
and yearly on a month day or an nth weekday of a month. End with `COUNT=n` or `UNTIL=...`, or leave it
open. Anything else (`BYHOUR`, several `BYMONTHDAY` values, a fifth-week day, several numbered days
such as `1MO,1WE`, a yearly `BYDAY`/`BYMONTHDAY` without `BYMONTH`, ...) is refused with a message
rather than approximated. Exchange also refuses yearly rules with `INTERVAL` above 1. A date-only
`UNTIL` on a timed event is sent to Google and CalDAV as the end of that day in `timeZone`, in UTC.

When an event has no attendees, `notifications` is `none (the event has no attendees)`.

#### `delete_event`
Delete calendar event (requires organizer permissions or edit access).

**Parameters**:
- `eventId`: Event ID to delete (required)
- `accountId` (optional): Specific account, or omit it to let the server choose
- `calendarId` (optional): Specific calendar within account

**Returns**:
```json
{
  "success": true,
  "message": "Event deleted successfully",
  "eventId": "evt-456",
  "accountUsed": "work-account",
  "calendarUsed": "default"
}
```

#### `respond_to_event`
Respond to a calendar event invitation with accept, tentative, or decline.

**Parameters**:
- `eventId`: Event ID to respond to (required)
- `response`: Response type - 'accept', 'tentative', or 'decline' (required)
- `accountId` (optional): Specific account, or omit it to let the server choose
- `calendarId` (optional): Specific calendar within account
- `comment` (optional): Optional comment to include with response

**Returns**:
```json
{
  "success": true,
  "message": "Event response sent: decline",
  "eventId": "evt-456",
  "response": "declined",
  "accountUsed": "work-account",
  "calendarUsed": "default"
}
```

**Note**: The difference between `delete_event` and `respond_to_event` with "decline":
- **delete_event**: Permanently removes the event from your calendar (requires organizer or edit permissions)
- **respond_to_event (decline)**: Sends a decline response to the meeting organizer and removes it from your calendar (used when you're an attendee)

### Contact Operations

#### `get_contacts`
Get contacts from specific account or all accounts.

**Parameters**:
- `accountId` (optional): Specific account ID, or omit for all accounts
- `count` (default: 50): Number of contacts to retrieve

**Returns**:
```json
{
  "contacts": [
    {
      "id": "contact-123",
      "accountId": "work-account",
      "displayName": "Jane Doe",
      "emailAddresses": ["jane@example.com"],
      "phoneNumbers": ["555-0100"],
      "companyName": "Acme Corp",
      "jobTitle": "Engineer"
    }
  ]
}
```

#### `search_contacts`
Search contacts by name, email, company, or other criteria. Microsoft accounts match the start of a
name or company, and an email address only in full.

**Parameters**:
- `accountId` (optional): Specific account ID, or omit for all accounts
- `query`: Search query string (required)
- `count` (default: 50): Max results

**Returns**: Same format as `get_contacts`

#### `get_contact_details`
Get full contact details including addresses, birthday, and notes.

**Parameters**:
- `accountId`: Specific account ID (required)
- `contactId`: Contact ID (required)

**Returns**:
```json
{
  "id": "contact-123",
  "accountId": "work-account",
  "displayName": "Jane Doe",
  "givenName": "Jane",
  "surname": "Doe",
  "emailAddresses": [
    { "address": "jane@example.com", "type": "work" }
  ],
  "phoneNumbers": [
    { "number": "555-0100", "type": "mobile" }
  ],
  "jobTitle": "Engineer",
  "companyName": "Acme Corp",
  "department": "Engineering",
  "addresses": [
    { "street": "123 Main St", "city": "Anytown", "state": "CA", "postalCode": "90210", "type": "home" }
  ],
  "birthday": "1990-01-15",
  "notes": "Met at conference",
  "etag": "abc123"
}
```

#### `create_contact`
Create a new contact in a specific account.

**Parameters**:
- `accountId` (optional): Specific account, or use first writable account
- `addressBookName` (optional): Exact CardDAV address book name (case-insensitive). Requires an explicit `accountId`. If omitted or blank, CardDAV uses the first writable address book. Only writable books are targets; if the name matches no writable book, the error lists the writable books' names.
- `displayName` (optional): Full display name
- `givenName` (optional): First name
- `surname` (optional): Last name
- `email` (optional): Email address (or comma-separated list)
- `phone` (optional): Phone number (or comma-separated list)
- `jobTitle` (optional): Job title
- `companyName` (optional): Company name
- `notes` (optional): Notes

**Returns**:
```json
{
  "success": true,
  "contactId": "contact-456",
  "accountUsed": "work-account"
}
```

#### `update_contact`
Update an existing contact's information.

**Parameters**:
- `accountId`: Specific account ID (required)
- `contactId`: Contact ID (required)
- `displayName` (optional): Updated display name
- `givenName` (optional): Updated first name
- `surname` (optional): Updated last name
- `email` (optional): Updated email (or comma-separated list)
- `phone` (optional): Updated phone (or comma-separated list)
- `jobTitle` (optional): Updated job title
- `companyName` (optional): Updated company
- `notes` (optional): Updated notes

**Returns**:
```json
{
  "success": true,
  "contactId": "contact-123",
  "accountId": "work-account"
}
```

#### `delete_contact`
Delete a contact from a specific account.

**Parameters**:
- `accountId`: Specific account ID (required)
- `contactId`: Contact ID (required)

**Returns**:
```json
{
  "success": true,
  "contactId": "contact-123",
  "accountId": "work-account"
}
```

## Multi-Account Aggregation

### Read Operations

For read operations (get_emails, get_calendar_events, get_contacts, etc.), when `accountId` is omitted, the workflow engine:

1. **Parallel Execution**: Queries all accounts simultaneously using `Task.WhenAll`
2. **Result Merging**: Combines results from all accounts
3. **Deduplication**: Removes duplicates based on message/event IDs
4. **Sorting**: Orders by relevance (date, unread status, etc.)
5. **Metadata**: Includes `accountId` in each result for traceability

**Example**:
```
User: "Show me my unread emails"
→ MCP tool: get_emails(unreadOnly=true)
→ No accountId: run on all accounts
→ Parallel queries: [work-account, tenant2-account, personal-gmail]
→ Results merged: 45 unread emails across 3 accounts
→ Sorted by date descending
→ Return to AI assistant
```

### Write Operations

For write operations (send_email, create_event, create_contact, etc.), exactly ONE account must be selected:

1. **Named account**: `accountId`, when given
2. **Otherwise a default**: for `send_email` the accounts whose `domains` contain the first recipient's domain, or else every account that permits the operation. The highest `priority` wins
3. **Execution**: Perform operation on selected account only
4. **Confirmation**: Return which account was used

**Example**:
```
User: "Send email to john@acme.com about project update"
→ MCP tool: send_email(to="john@acme.com", ...)
→ Extract domain "acme.com" → matches "acme-work" account
→ Execute: Send via acme-work account
→ Return: { success: true, accountUsed: "acme-work" }
```

## Workflow Examples

### Example 1: Email Summary Across All Accounts
```
AI Assistant receives: "Summarize my unread emails from the last 24 hours"

Workflow:
1. Call get_emails(unreadOnly=true, accountId=null)
2. Filter results to last 24 hours
3. Group by account
4. Generate summary:
   "You have 15 unread emails:
   - Work Account: 8 emails (3 urgent)
   - Tenant2 Account: 5 emails (1 from client)
   - Personal Gmail: 2 emails (1 newsletter)"
```

### Example 2: Contextual Email Analysis
```
AI Assistant receives: "What's going on across my email accounts? Are there any emails that should have gone elsewhere?"

Workflow:
1. Call get_contextual_email_summary()
2. Analyze returned topic clusters:
   "Your emails are organized into these main topics:
   - Project Updates (23 emails across Work and Tenant2, 5 unread)
   - Meeting Requests (18 emails, 3 unread)
   - Action Required (8 emails, all unread - needs attention!)
   
   ⚠️ Potential misrouted emails:
   - Email from client@example.com received on Personal Gmail
     → Should probably have gone to your Work account
   
   📊 Persona breakdown:
   - Work Account: Mostly project updates and client communications
   - Personal Gmail: Social and newsletters"
```

### Example 3: Topic-Focused Summary
```
AI Assistant receives: "What project-related emails do I have across all accounts?"

Workflow:
1. Call get_contextual_email_summary(topics="project,milestone,sprint,update")
2. Focus on matching clusters
3. Present topic-focused view:
   "Found 31 project-related emails across 2 accounts:
   - Tenant1: 23 emails about current sprint and deployments
   - Tenant2: 8 emails about project updates
   
   Key senders: pm@tenant1.com, dev@tenant2.com
   5 unread requiring attention"
```

### Example 4: Find Meeting Time Across All Calendars
```
AI Assistant receives: "Find a 1-hour slot next week where I'm free across all calendars"

Workflow:
1. Calculate date range (next week)
2. Call get_calendar_events(timeZone, startDate, endDate) without accountId
3. Look for gaps that are free in every account
4. Present options to user
```

`find_available_times` does this on the server, but only for one on-premises Exchange account and its
attendees.

### Example 5: Smart Email Sending
```
AI Assistant receives: "Send email to sarah@example.com saying I'll be 10 minutes late"

Workflow:
1. Call send_email(to="sarah@example.com", body="...")
2. The server takes the domain "example.com"
3. It finds the account with matching domain: "work-account"
4. Send via work-account
5. Confirm: "Sent from your work account"
```

## Error Handling

All tools return consistent error responses:

```json
{
  "success": false,
  "error": {
    "code": "ACCOUNT_NOT_FOUND",
    "message": "Account 'invalid-account' not found",
    "details": {
      "availableAccounts": ["work-account", "personal-gmail"]
    }
  }
}
```

Common error codes:
- `ACCOUNT_NOT_FOUND`: Specified account doesn't exist
- `AUTH_FAILED`: Authentication failed for account
- `PERMISSION_DENIED`: Insufficient permissions
- `RATE_LIMIT`: API rate limit exceeded
- `NETWORK_ERROR`: Network connectivity issue
- `INVALID_PARAMETER`: Invalid parameter value

### Per-account failures in read tools

Read tools that query accounts (`get_emails`, `search_emails`, `list_calendars`,
`get_calendar_events`, `get_contacts`, `search_contacts`, `get_contextual_email_summary`)
return whatever the healthy accounts produced and list each account that failed in a
`warnings` array (`null` when none failed), so a failure is never indistinguishable from an
account with no data:

```json
{
  "emails": [ ... ],
  "warnings": [
    { "accountId": "work", "error": "Account 'work' requires re-authentication (no valid cached credential). Run 'adjutant-cli reauth work' or re-authenticate it from the admin UI." }
  ]
}
```

The `error` text distinguishes the cases a user can act on:

- **Re-authentication required**: no cached credential, or the refresh token expired or was revoked.
- **Provider API error**: e.g. `Microsoft Graph returned HTTP 403 (ErrorAccessDenied)`. A 401/403
  usually means the account was consented without the scope the operation needs.
- **Network error**: the provider could not be reached.

Single-item tools (`get_email_details`, `get_calendar_event_details`, `get_contact_details`,
`get_email_attachment`, …) and write tools return the re-authentication message as their tool
error. A genuine "not found" (HTTP 404) is still reported as not found.

### No accounts configured

When `accountId` is omitted and the server has no enabled accounts, the same read tools return
their normal empty result rather than an error, with one `warnings` entry that has no `accountId`:

```json
{
  "emails": [],
  "warnings": [
    { "warning": "No enabled accounts are configured on this server. Add one in the admin console (HTTP server) or with the CLI (e.g. 'adjutant-cli add-m365-account'), or enable an existing one." }
  ]
}
```

`get_contextual_email_summary` returns its "no emails found" payload (`accountsSearched: 0`) with
the same warning. `get_calendar_events` given only a `calendarId` returns `events: []` with the
warning rather than "No calendar found". An explicit `accountId` that doesn't exist is still an
error.

## Transport

Tools are exposed via MCP protocol with multiple transport options:

- **stdio** (primary): Standard input/output for local AI assistants
- **SSE**: Server-Sent Events for web-based clients
- **WebSocket**: Bidirectional communication for interactive clients

Configuration in Claude Desktop:
```json
{
  "mcpServers": {
    "adjutant": {
      "command": "dotnet",
      "args": ["run", "--project", "path/to/Adjutant.Server.dll"],
      "env": {
        "ADJUTANT_CONFIG": "path/to/appsettings.json"
      }
    }
  }
}
```
