# Owners Confirm Provider Record Changes

**Date:** 2026-12-26
**Version:** 3.2.0

---

## What changed

- **A changed provider record stops the accounts of other users until each owner confirms it** (#157).
  Before, an instance administrator could point an IMAP, Exchange or DAV record at another server, and
  the server sent the stored passwords there at the next connection.
  - A changed host, port, URL, preset, client ID, tenant ID or scope needs a confirmation. A changed
    display name, enabled state, client secret or `AllowedHosts` does not.
  - **My accounts** shows **Review change** with the old and the new values. Only the owner can
    confirm. Until then the account has the new status `providerChanged`, and no tool can use it.
  - The account form shows the settings of the record that the user chooses.
  - The **Providers** page warns how many accounts of other users stop before the change is saved, and
    shows how many wait for their owners. The administrator's own accounts go on,
    unless they already waited for a confirmation.
  - Accounts without an owner are not affected.
- **A provider record can supply only the settings of its type.** The server ignores other keys and
  logs a warning with their names. The [table by type](../docs/configuration.md#provider-records)
  lists the keys.
- **`tenantId` must be a GUID, a domain name, or a name such as `common`**, on a record and on an
  account. It goes into the sign-in URL.

## Upgrade notes

- The first start confirms the current records for the owned accounts that use one, once, and sets
  `Adjutant:ProviderLinksConfirmed`. Nothing stops at the upgrade. Check your records first if you do
  not trust an earlier change.
- When `appsettings.json` is read-only, the server cannot store the confirmations, and owned accounts
  that use a record are inactive. Make the file writable for this start.
- A record that supplied a key outside the table, for example `icsUrl` or an IMAP folder name, no
  longer does. Set the value on the account.
