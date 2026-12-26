# Provider Authority Changes Cannot Lock Everyone Out

**Date:** 2026-12-26

---

## What changed

- **Settings → Sign-in providers** checks a changed **Authority** before it saves (#158). Each user is
  bound to the authority of their first sign-in, so the change refuses every user that the provider
  bound.
  - A change that could leave no way into the console is refused. Set admin token login to **Always
    on** first.
  - Any other change that refuses users shows how many, and needs a confirmation.
  - A different spelling of the same authority (a trailing slash, the case of the host) is not a
    change.
- **Automatic admin token login** comes back when the only instance administrators are bound to an
  authority that their provider no longer uses. Before, it stayed off, and nobody could sign in. This
  also applies when the authority was changed in `appsettings.json`.
