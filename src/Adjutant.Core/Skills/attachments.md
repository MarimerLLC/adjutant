# Attachments

Attachments are the most non-obvious part of Adjutant because the
bytes generally **do not transit through the agent**. Two pathways
exist; pick by direction.

## Outbound (sending a file)

`send_email` accepts `attachments[]` where each item has one of:

- **`{ "attachmentId": "abc..." }`** — preferred. The bytes were
  previously uploaded to the server's attachment store. Single-use:
  consumed when `send_email` succeeds.
- **`{ "name": "x.pdf", "base64Content": "...", "contentType": "..." }`** —
  the agent encodes the file inline. Use only for very small files; the
  total decoded payload per message is capped at **25 MB** by this
  server, and most providers (M365/Outlook.com) cap each individual
  attachment at **3 MB**.

### Getting an `attachmentId` (HTTP server only)

On the HTTP transport, the file is uploaded out-of-band:

```http
POST /attachments              ← multipart/form-data with the file
→ 201 Created
  { "attachmentId": "abc...", "name": "...", "contentType": "...",
    "size": 123456, "expiresAt": "..." }
```

An agent that holds no MCP credential itself (it lives in the MCP
client) asks for a single-use upload link instead, and runs curl:

```
create_attachment_upload_link()
→ { "url": "https://host/attachments/links/<token>", "method": "POST",
    "formField": "file", "expiresAt": "...",
    "example": "curl -sS -F \"file=@/path/to/file.pdf\" '<url>'" }

curl -sS -F "file=@/path/to/report.pdf" '<url>'
→ { "attachmentId": "abc...", ... }   ← same as POST /attachments
```

The link works once, for 5 minutes, and stores the file as the caller
that asked for it. Ask for one link per file.

Then in the tool call:

```json
{
  "tool": "send_email",
  "arguments": {
    "to": ["alice@example.com"],
    "subject": "Q4 report",
    "body": "<p>See attached.</p>",
    "attachments": [{ "attachmentId": "abc..." }]
  }
}
```

Single-use: a successful send removes the ID. If the send fails, the ID
remains usable until it expires; re-call `send_email`.

The stdio transport does not have an HTTP upload endpoint, so on stdio
you can only send via inline `base64Content` (small files), or by first
calling `get_email_attachment` in `stash` mode to get an ID for forwarding.

## Inbound (reading/forwarding a file)

`get_email_attachment(accountId, emailId, attachmentId, mode="stash")`
fetches an attachment from a received email. Two modes:

### `mode="stash"` (default)

Downloads the file into the server's attachment store and returns:

```json
{
  "attachmentId": "xyz...",
  "name": "report.pdf",
  "contentType": "application/pdf",
  "size": 4500000,
  "expiresAt": "..."
}
```

The bytes never round-trip through the agent. Hand the returned
`attachmentId` directly to `send_email` to forward. To read the file
on the agent's disk (HTTP server only, no 1 MB cap), call
`create_attachment_download_link(attachmentId)` and run the returned
curl command; the link works once, for 5 minutes, and does not consume
the attachment. Clients that hold the credential can also use
`GET /attachments/{id}`.

### `mode="inline"`

Returns the bytes as `base64Content` in the response, capped at
**1 MB**. Use only when the agent itself needs to read the file
content (e.g., to OCR an image, parse a small PDF). Files larger than
1 MB are refused with an error directing you to `stash` mode; stash
them and use `create_attachment_download_link`.

## Forwarding flow (the most common pattern)

> **Prompt shortcut:** the `forward_with_attachments` prompt wraps this
> entire flow. Pass `emailId`, `accountId`, `forwardTo`, and an optional
> `note`; the prompt expands to the same steps shown below. Prefer it
> when the host supports MCP prompts.

```
get_email_details(accountId, emailId)
  → response.attachments[]   // each has provider-side attachmentId

For each attachment to forward:
  get_email_attachment(accountId, emailId, attachmentId, mode="stash")
  → response.attachmentId     // server-stash ID (different from provider's)

send_email(
  to=[<forward target>],
  subject="...",
  body="...",
  attachments=[
    { "attachmentId": <first server-stash ID> },
    { "attachmentId": <second server-stash ID> }
  ]
)
```

Two distinct `attachmentId` namespaces exist:

| Source | What it identifies | Where it's used |
|---|---|---|
| `get_email_details.attachments[].attachmentId` | Provider-side ID (Gmail `part-0`, Graph opaque ID) | Input to `get_email_attachment` |
| `get_email_attachment` (stash) / `POST /attachments` | Server-side store ID | Input to `send_email` |

Don't mix them — passing a provider-side ID directly to `send_email`
fails.

## Size limits

| Limit | Value | Enforced by |
|---|---|---|
| Total decoded payload per outbound message | 25 MB | This server |
| Per-attachment cap | 3 MB (M365 / Outlook.com), 25 MB (Google) | Upstream provider |
| Inline mode (`get_email_attachment mode="inline"`) | 1 MB | This server |
| Server store per-item | 10 MB by default, configurable (admin) | This server |

Exceeding the total or per-attachment caps results in `McpException`
with a descriptive message — surface it to the user; don't retry blindly.

## Pitfalls

- **Stash IDs are single-use** for sending; consume them by passing to
  `send_email`. Re-stash if needed.
- **IDs expire** (after 15 minutes by default, server-configurable). Treat
  them as transient — get-and-use within the same conversation turn
  when possible.
- **Don't put bytes in tool responses unnecessarily.** Prefer `stash`
  over `inline` whenever you don't need to inspect the content.
- **No filename-only attachments.** Every entry must have either
  `attachmentId` (with optional `name` override) or `base64Content`
  with `name`.
