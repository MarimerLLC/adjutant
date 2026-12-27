# Pinned Emails in Outlook

**Date:** 2026-12-26
**Version:** 3.2.0
**Issue:** [#165](https://github.com/MarimerLLC/adjutant/issues/165)

---

## What changed

- **`isPinned`** on the results of `get_emails`, `search_emails`, `get_email_details` and
  `get_contextual_email_summary`: Outlook's pin, which keeps an email at the top of its folder. It is
  `null` where the account has no pins.
- **`pinnedOnly`** (default `false`) on `get_emails` and `search_emails`. It covers the same folder as
  the call without it. Over all accounts, it skips accounts without pins.
- **`pin_email`** (`accountId`, `emailId`, `isPinned`): pins or unpins one email. Like `flag_email`, it
  needs `emailRead`.
- **`emailPins`** on `list_accounts`: whether the account supports the above.

Pins work on Microsoft 365 and Outlook.com accounts. Gmail and IMAP have none, and Exchange (EWS) pins
aren't supported yet.

## Known limits

- Microsoft doesn't document how Outlook stores a pin (the MAPI properties `0x0F01` and `0x0F02`, set
  to 4500-09-01), so it could change.
- Microsoft Graph can't search by pin. `search_emails` reads the pinned emails first and matches the
  search results against them, which adds a request to every search on these accounts. As with
  `flaggedOnly`, Graph returns at most 1,000 results for a search, and a pinned message beyond them is
  not found.
