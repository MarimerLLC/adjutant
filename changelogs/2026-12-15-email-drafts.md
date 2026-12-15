# Drafts for Human Review

**Date:** 2026-12-15
**Version:** Unreleased

---

## Upgrade note

A new per-account permission, `emailDraft`, defaults to **true**, like every other flag. An
account configured as read-only email (`emailRead: true`, `emailSend: false`) can now create,
change and delete drafts unless its `Permissions` block also sets `"emailDraft": false`. Drafts
reach no one until a person sends them, and `send_draft` still needs `emailSend`.

## What changed

- **`emailDraft` permission** (between `emailRead` and `emailSend`): gates `create_draft`,
  `create_response_draft`, `update_draft` and `delete_draft`. Shown by `list_accounts`, the CLI
  permission prompt and the admin console. The review-first setup is `emailDraft: true`,
  `emailSend: false`.
- **New tools**, all needing an explicit `accountId`:
  - `create_draft`: a new message in Drafts; same body and attachment rules as `send_email`.
  - `create_response_draft`: a threaded reply, reply-all or forward, new text above the provider's
    quote; forwards keep the original's attachments by default. Also needs `emailRead`.
  - `update_draft`: replaces only the fields given; works on any draft, refuses non-drafts.
  - `delete_draft`: discards any draft, refuses non-drafts.
  - `send_draft`: sends a draft exactly as stored (including hand edits); gated by `emailSend`.
- Draft writes return `{ success, accountId, draftId, emailId, webLink, threaded }`.
- **`send_email` gains `bcc`** on every provider.
- **`isDraft` and `draftId`** on email results.
- **Draft marker**: agent-made drafts get a category (Graph, EWS), label (Gmail) or keyword
  (`$Adjutant`, IMAP), named by `Adjutant:Drafts:MarkerName` (default `Adjutant`, empty turns it
  off). Never a header; `send_draft` strips it before sending.
- **IMAP `draftsFolder`** providerConfig key (and admin form field). Without it the server's
  SPECIAL-USE `\Drafts` folder is used; with neither, the draft tools fail with an error naming the
  setting.
- `draft_reply` and `forward_with_attachments` prompts save a draft when the account permits
  `emailDraft`.
- Attachment stash resolution moved to a shared helper; a refused draft leaves stash ids
  unconsumed, as a refused send does.

## Known limits

- Exchange (EWS) drafts don't take attachments (the existing EWS limit).
- On Gmail, `delete_draft` deletes the draft permanently (Gmail drafts don't go to Trash).
- IMAP `update_draft` re-keys the draft (append + expunge); the returned `draftId` is the new one.
