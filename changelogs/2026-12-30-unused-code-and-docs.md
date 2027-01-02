# Unused Code, Settings Without Effect and Outdated Documentation

**Date:** 2026-12-30
**Version:** Unreleased
**Issue:** [#177](https://github.com/MarimerLLC/adjutant/issues/177)

---

## What changed

- **`get_contextual_email_summary` matches whole words.** "three" no longer counts as HR/Admin because
  of `hr`, and "automatically" no longer as Meeting/Calendar because of `call`. Common English endings
  still match ("invoices" for `invoice`).
- **`topics` works on every account type.** Each keyword is searched for separately and the results are
  merged. IMAP and JSON accounts used to search for the literal text `invoice OR budget` and return
  nothing. `countPerAccount` now applies to each keyword.
- **`unreadOnly` also applies when `topics` is given.**
- **`Priority` has an effect.** When a call names no `accountId`, `send_email`, `create_event`,
  `delete_event`, `respond_to_event`, `create_contact` and `find_available_times` use the qualifying
  account with the highest `Priority`. For `send_email`, accounts whose `Domains` contain the
  recipient's domain still come first. Among equal priorities it is the first account configured, as
  before.
- **Removed:** the `Adjutant:Telemetry` settings, which nothing read, unused code
  (`ToolArgumentParser`, `TimeSlot`, `AccountExistsAsync`, `MapOnlineMeetingProvider`,
  `M365Scopes.CalendarsReadOnly`, `mcp.bat`) and package references that weren't used.
- **`Scalar.AspNetCore` is pinned** to 3.6.0. It had the version `*`.
- **Documentation:** the Google token location, the tool list in the README, account selection, logging,
  the test project and broken links are corrected.
- **Deleted documents:** `docs/routing.md` and `docs/local-models.md` described account routing by a
  language model, which doesn't exist. `docs/DESIGN.md`, `docs/implementation-plan.md`,
  `docs/IMPLEMENTATION-STATUS.md`, `docs/IMPLEMENTATION-SUMMARY.md`, `docs/research/`,
  `UNSUBSCRIBE_README.md`, `changelogs/UNSUBSCRIBE_*.md` and `changelogs/IMPLEMENTATION-SUMMARY.md` were
  plans and summaries of finished work.

## Upgrade notes

- If your accounts have different `Priority` values, calls without an `accountId` may now pick another
  account. Check the values, or pass `accountId`.
- A `Telemetry` section left in `appsettings.json` is ignored, as before.
