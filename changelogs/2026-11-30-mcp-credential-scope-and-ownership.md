# MCP Credential Scope and Account Ownership

**Date:** 2026-11-30
**Version:** 3.0.0
**Issue:** [#124](https://github.com/MarimerLLC/adjutant/issues/124) (parts 1 and 2: PRs #145 and #146)

---

## What changed

### Credential scope (#145)

- When you create an MCP API key or approve an OAuth app, you can grant all accounts or select
  specific accounts.
- The scope applies everywhere an MCP call reaches accounts: account discovery, explicit tool
  calls, fan-out, automatic account selection and bulk operations. Stashed email attachments keep
  the scope of their source account.
- Refreshing an OAuth token keeps its account grant. Tool audit logs record the caller and the
  credential ID.

### Ownership (#146)

- Accounts and API keys that a user creates in a Google or Microsoft console session belong to that
  user. MCP access is the intersection of ownership and the key's or OAuth consent's scope.
- Console users see and disconnect their own OAuth grants, also when two users authorize the same
  client registration.
- Attachment upload, download, deletion and use in email are limited to the owner, with a byte cap
  for each owner.
- A JSON calendar can borrow OneDrive credentials (`authAccountId`) only from an account with the
  same owner and organization. Console and CLI edits keep the owner.

## Upgrade notes

- Existing keys and OAuth grants keep access to all accounts.
- Existing accounts and keys have no owner. They are in the legacy shared scope; see
  [Console Roles and Provider Records](2026-12-16-multi-user-roles-and-provider-records.md) for who
  can reach it in this release, and [docs/security.md](../docs/security.md) for how to assign
  private accounts.
