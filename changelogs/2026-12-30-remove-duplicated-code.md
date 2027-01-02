# Remove Duplicated Code

**Date:** 2026-12-30
**Version:** Unreleased
**Issue:** [#176](https://github.com/MarimerLLC/adjutant/issues/176)

---

## What changed

- **Microsoft providers:** the Outlook.com provider is now a small class derived from the Microsoft 365
  provider, so each Graph fix is made once.
- **Unsupported operations:** `IProviderService` answers them itself, and the providers no longer list
  them.
- **Account configuration:** the server, the console and the CLI read accounts with the same code, and
  all `add-*` commands write them with the same code.
  - The console no longer fails on hand-written numbers such as `"imapPort": 993`.
  - The CLI finds the `Adjutant` and `Accounts` sections whatever their case. It used to add a second
    section to a file with `adjutant`, and the server then couldn't load it.
- **MCP tools:** the bulk tools, the queries across accounts and the choice of the default account are
  shared. Both servers register the tools with one method. The tool schemas and results are the same.
- **stdio server:** a call without a required parameter gets an error that names the parameter, as on
  the HTTP server.
- **Add Account and Edit Account** use the same component for the account fields. The Edit page now shows
  the same hints as the Add page.

## Account IDs in the CLI

All `add-*` commands now accept only lowercase letters, digits, hyphens and underscores in a new account
ID, as the console does. Accounts with another ID keep working, but an `add-*` command can no longer
replace them. Edit them in the console or in the file.
