# Single-Use Attachment Links

**Date:** 2026-12-14
**Version:** 3.0.0
**Issue:** [#153](https://github.com/MarimerLLC/adjutant/issues/153) (PR #154)

---

## What changed

An agent that talks to the HTTP server usually does not hold the MCP credential itself: the API key
or OAuth token lives in its MCP client. So it could not send a local file without writing it out as
base64 in tool arguments, and it could not read an attachment over the 1 MB inline limit.

Two HTTP-server-only tools now hand out a single-use link that acts as the caller who asked for it:

| Tool | Then |
|---|---|
| `create_attachment_upload_link()` | `curl -sS -F "file=@report.pdf" '<url>'` returns the same JSON as `POST /attachments` (an `attachmentId` for `send_email`) |
| `create_attachment_download_link(attachmentId)` | `curl -sS -f -o report.pdf '<url>'` saves the bytes; the attachment stays in the store |

Links live under `/attachments/links/{token}`. The token is the authorization.

## Security

- The token is 32 random bytes, kept in memory only and never logged.
- A link works once, for 5 minutes. A request with the wrong method does not use it up.
- A link carries the creator's caller context, so owner isolation and account scope apply as for
  the creator. When the link is used, the server checks again that the credential still works: a
  revoked or expired key, an invalid OAuth authorization or an owner who is no longer on the
  allow-list or is disabled makes the link fail.
- A download link is made only for an attachment that the caller can read.
- At most 50 open links for each credential, and 1000 on the server.
- Responses send `Cache-Control: no-store`, `Referrer-Policy: no-referrer` and
  `X-Content-Type-Options: nosniff`.
