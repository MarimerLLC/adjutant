# Responsive Admin Console

**Date:** 2027-01-01
**Issue:** [#184](https://github.com/MarimerLLC/adjutant/issues/184)

---

## What changed

- **The admin console works on phones and tablets.** Before, the sidebar left 150 px for the content on
  a 390 px phone, and some tables ran off the screen on a tablet.
  - Below 992 px the menu is a drawer behind a menu button. From 992 px the sidebar stays.
  - Tables become cards when there is no room for their columns. Each value has its label, and the
    icons have text. This also happens in a desktop window narrower than about 1150 px.
  - Forms use one column on a phone, with host and port side by side. Buttons, fields and links in the
    menu are at least 44 px high on touch screens.
- **Small fixes on every width**
  - Yellow buttons and the grey menu text have enough contrast.
  - A provider can be chosen with the keyboard on **Add account**.
  - A new API key and the redirect URI are shown in full, and one click or Tab selects all of it.
  - Forms are at most 960 px wide.

## Compatibility

- The menu uses the browser's popover API: Chrome and Edge 114, Safari 17, Firefox 125 or newer.
- Only the console's markup and styles change. There are no changes to settings, the admin API or MCP tools.
