# Existing Console Users Are Bound to Their Sign-in Provider's Authority

**Date:** 2026-12-26
**Version:** 3.2.0

---

## What changed

- **Console users from before the authority check are bound at the upgrade** (#159). Before, such a user
  took the authority of their next sign-in. Until then, an instance administrator could point the
  sign-in provider at an issuer that they control and sign in as that user. Now the first start binds
  each of these users to the authority that their provider has at that moment.
- A user whose provider is not configured at that start stays unbound until their next sign-in. The
  server logs a warning with the number of such users.

## Upgrade notes

- The binding runs once and trusts the current sign-in providers. If you do not trust an earlier change,
  check **Settings → Sign-in providers** before you upgrade.
- `admin-users.json` gets `"version": 3`, which records that the binding ran. If a user is refused after
  you moved a provider, remove the `authority` value of their record and restart, as before.
