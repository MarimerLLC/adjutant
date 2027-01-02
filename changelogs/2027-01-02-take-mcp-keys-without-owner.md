# Keep an MCP Key When Accounts Get an Owner

**Date:** 2027-01-02

---

## What changed

- **Assign to me on MCP Access.** An MCP key without an owner reaches only accounts without an owner.
  After **Assign owner**, such a key lost the account, and the client needed a new key. An instance
  administrator can now become the owner of the key. The client keeps using the same key.
- **Assign owner names the keys that lose the account** before you confirm, with the
  `ADJUTANT_MCP_KEY` environment key.
- **The console says how to link an old account to a provider record.** The edit page shows the
  choice of a record only when there is one for the account's type. Without one, the page now says so
  and links to **Providers**. The error on **All accounts** links there too.

## Access rules

- An administrator can take a key only for themselves. Whoever has the secret of a key reaches its
  owner's accounts, so giving a key to another user would open that user's accounts.
- The key keeps its secret, expiry and account scope. You cannot undo the change; you can only revoke
  the key. A key that has an owner never gets another one.
- A session with the admin token has no address, so it cannot take a key.
- The environment key gets its owner from `ADJUTANT_MCP_KEY_OWNER`, as before.

## Give old accounts an owner without a new key

1. On **MCP Access**, select **Assign to me** for the key that your client uses. If the client uses the
   environment key, set `ADJUTANT_MCP_KEY_OWNER` to your sign-in email and restart the server.
2. On **Providers**, add a record for each account type that has none.
3. On the edit page of each account, choose the record and save.
4. On **All accounts**, use **Assign owner**.
