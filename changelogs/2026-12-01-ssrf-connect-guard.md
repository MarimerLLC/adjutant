# Outbound Connections Reach Only Public Addresses

**Date:** 2026-12-01
**Version:** 3.0.0
**Issue:** [#124](https://github.com/MarimerLLC/adjutant/issues/124)

---

## Upgrade note (breaking for LAN hosts)

The server now connects only to public addresses. An account whose server is on your own network
(a Nextcloud or Baikal DAV server, an ICS feed, on-premises Exchange, a home IMAP/SMTP server)
stops working after the upgrade. The error names the host and the setting to change:

```text
Connection blocked: the host resolves to a private or reserved address. To allow it, add the host to Adjutant:Network:AllowedPrivateHosts. Host: 'nextcloud.lan'.
```

Add each such host to the new setting:

```json
{ "Adjutant": { "Network": { "AllowedPrivateHosts": ["nextcloud.lan", "192.168.1.0/24"] } } }
```

The environment-variable form is `ADJUTANT_Adjutant__Network__AllowedPrivateHosts__0`.

## What changed

- A shared SSRF guard (`NetworkGuard` in `Adjutant.Core.Security`) resolves each host at connect
  time and connects only to public addresses or to allowed private ones. DNS rebinding can't get
  around it.
- The guard covers the DAV, ICS, EWS and one-click unsubscribe HTTP clients (each redirect hop
  too), and IMAP and SMTP. MailKit still validates TLS against the host name.
- New setting `Adjutant:Network:AllowedPrivateHosts`: host names (not case-sensitive), IP
  addresses and CIDR networks, IPv4 or IPv6. The server reads it on each new connection, so a
  change applies without a restart.
- One-click unsubscribe links are always public-only, because the email's sender picks the URL.
  The allowlist does not apply to them.
- A blocked connection's error names the host and the setting, but not the addresses the host
  resolved to; the server log records those. The setting comes first, so a long host name
  can't push it past the error-detail length cap.
- IMAP and SMTP connections keep MailKit's connect timeout (two minutes by default).
- The guarded HTTP clients ignore proxy settings, because the guard must check the real target.
- The OAuth client metadata fetch uses the same guard but stays public-only.
- These ranges are now also non-public: NAT64 (`64:ff9b::/96`, `64:ff9b:1::/48`), 6to4
  (`2002::/16`, relay `192.88.99.0/24`), IETF protocol assignments including Teredo and
  benchmarking (`2001::/23`), IPv4-compatible (`::/96`), discard-only (`100::/64`),
  documentation (`3fff::/20`) and SRv6 SIDs (`5f00::/16`).
- The CLI probe commands do not use the guard. They run as the local operator.
