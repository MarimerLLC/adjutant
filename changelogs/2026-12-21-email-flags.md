# Email Flags and Stars

**Date:** 2026-12-21
**Version:** Unreleased

---

## What changed

- **`isFlagged`** on the results of `get_emails`, `search_emails`, `get_email_details` and
  `get_contextual_email_summary`: the follow-up flag on Microsoft 365, Outlook.com, Exchange and
  IMAP, the star on Gmail. A flag marked complete counts as not flagged. JSON email exports report
  it from Graph's `flag.flagStatus`.
- **`flaggedOnly`** (default `false`) on `get_emails` and `search_emails`. It covers the same folder
  as the call without it.
- **`flag_email`** (`accountId`, `emailId`, `isFlagged`): flags or unflags one email. Like
  `mark_email_as_read`, it needs `emailRead`. JSON accounts are read-only and refuse it.

## Known limit

Microsoft Graph can't search by flag, so `search_emails` with `flaggedOnly` picks the flagged
messages out of the search results on Microsoft 365 and Outlook.com. Graph returns at most 1,000
results for a search, so a flagged message beyond them is not found.
