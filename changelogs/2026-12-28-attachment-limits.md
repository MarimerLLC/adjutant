# Configurable Attachment Limits

**Date:** 2026-12-28
**Issue:** [#170](https://github.com/MarimerLLC/adjutant/issues/170)

---

## What changed

- The limits of the attachment store can be set in `Adjutant:Attachments`, or with environment
  variables such as `ADJUTANT_Adjutant__Attachments__MaxBytesPerAttachment`: `MaxBytesPerAttachment`,
  `MaxBytesPerOwner`, `MaxTotalBytes` and `Ttl`. The defaults are the same as before (10 MB, 50 MB,
  100 MB and 15 minutes). See [Attachment Limits](../docs/configuration.md#attachment-limits).
- The server does not start with limits that cannot work, such as a per-file limit above the total.
- `POST /attachments` and the upload links accept a request body as large as the per-file limit needs.
  Before, the web server refused bodies over about 28.6 MB.
- The "Attachment too large" error of an upload gives the configured limit, in bytes.

## Not changed

The 1 MB limit of `inline` mode, the 25 MB limit per sent message and the 3 MB limit per attachment on
Microsoft 365 and Outlook.com.
