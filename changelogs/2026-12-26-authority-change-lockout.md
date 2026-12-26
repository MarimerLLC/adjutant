# Sign-in Provider Changes Cannot Lock Everyone Out

**Date:** 2026-12-26
**Version:** 3.1.2

---

## What changed

- **Settings → Sign-in providers** checks a changed **Authority**, and a changed **Client ID** of the
  Microsoft provider, before it saves (#158). Each user is bound to the authority and the subject of
  their first sign-in, and Microsoft gives a user a different subject for each client ID. So either
  change refuses every user that the provider bound.
  - A change that could leave no way into the console is refused. Set admin token login to **Always
    on** first.
  - Any other change that refuses users shows how many, and needs a confirmation.
  - A different spelling of the same authority (a trailing slash, the case of the host) is not a
    change. Neither is a changed Google client ID, because Google's subjects stay the same.
- **Automatic admin token login** comes back when the only instance administrators are bound to an
  authority or a Microsoft client ID that their provider no longer uses. Before, it stayed off, and
  nobody could sign in. This also applies when the setting was changed in `appsettings.json`.
- `admin-users.json` keeps the client ID of each user's last sign-in (`clientId`). Records from before
  this version get it at the next sign-in, or when the client ID is changed in **Settings**. Until
  then, a client ID that is changed directly in `appsettings.json` is not noticed for them.
