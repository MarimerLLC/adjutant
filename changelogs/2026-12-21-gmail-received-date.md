# Gmail Received Dates

**Date:** 2026-12-21
**Version:** 3.1.1

---

## What changed

- **`receivedDateTime`** on Gmail accounts is now the time Gmail received the email. It was the
  sender's `Date` header, so it can differ slightly from what earlier versions returned.
- Emails whose `Date` header ends in a zone comment, such as `+0000 (UTC)`, no longer come back dated
  `0001-01-01` and sorted last.
