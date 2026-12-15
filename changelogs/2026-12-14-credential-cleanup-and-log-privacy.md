# Credential Cleanup and Log Privacy Follow-ups

**Date:** 2026-12-14
**Version:** Unreleased
**Issues:** [#147](https://github.com/MarimerLLC/adjutant/issues/147), [#148](https://github.com/MarimerLLC/adjutant/issues/148), [#149](https://github.com/MarimerLLC/adjutant/issues/149), [#150](https://github.com/MarimerLLC/adjutant/issues/150)

---

## What changed

- **Microsoft tokens stay deleted (#147).** Deleting an account's MSAL token cache now takes the
  same cross-process lock that MSAL holds while it writes the cache. A token request that is
  writing when credentials are cleared finishes first, and its tokens are then deleted. (The
  in-memory client was already unregistered from the store in #146.) The client's cache is now
  kept in the store by Adjutant's own callbacks instead of `MsalCacheHelper`: forgetting a client
  can no longer drop the callback that releases the lock, which made the delete wait 60 seconds
  and fail when a token request was waiting for the lock at that moment.
- **Correct Microsoft sign-in status on macOS (#148).** The Dashboard and Authentication pages
  use `ConfigurationPaths.HasMsalTokenCache`, which checks the cache file and the macOS Keychain.
  An account ID that is not a valid file name shows as "not signed in" and does not break the page.
- **No personal data in logs (#149).** Logs no longer contain search queries (now their length),
  contact or account display names, unsubscribe `mailto:` and one-click URLs (now the host only),
  unsubscribe response bodies, attachment file names, or Google RSVP comments. A test (`LogPrivacyTests`) fails when a
  log template uses a personal-data placeholder such as `{Query}`, `{Subject}`, `{DisplayName}`,
  `{FileName}`, `{Email}`, `{To}`, `{From}` or `{Body}`.
- **CLI finds Google tokens in the configured data directory (#150).** `logout` and `remove` use
  `ConfigurationPaths.GetGoogleCredentialsDirectory`, so they follow `ADJUTANT_CONFIG` (Docker,
  Kubernetes) like the server does.

## Upgrade notes

None. Log output has fewer fields; dashboards or alerts that parsed `query=`, `displayName=` or
attachment `name=` from log lines must change.
