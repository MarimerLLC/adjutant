# New Mail Webhook

**Date:** 2026-12-30
**Issue:** [#182](https://github.com/MarimerLLC/adjutant/issues/182)

---

## What changed

- **New mail webhook.** The HTTP server can call a webhook when mail arrives in the inbox of the
  accounts listed in `Adjutant:NewMailWebhook`. It is off by default.
- **IMAP IDLE.** IMAP accounts are watched with IDLE, so the call goes out within seconds. Other email
  accounts, and IMAP servers without IDLE, are checked every `PollIntervalSeconds` (default 60).
- **The request** holds the account ID and the email IDs, no addresses, subjects or content. Custom
  headers can authenticate it. Their values and the URL are not logged.
- **Retries.** A failed request is repeated, and mail that arrived while the server was stopped
  is reported after it starts. The state is in `new-mail-webhook.json` in the data directory.

See [New Mail Webhook](../docs/configuration.md#new-mail-webhook) for the settings and the details.

## Known limits

- One request lists at most the 50 newest emails.
- An email can be reported more than once. A repeated request has the same `eventId`.
- Gmail accounts are polled with up to 6 API calls per check, because the message list has no dates.
