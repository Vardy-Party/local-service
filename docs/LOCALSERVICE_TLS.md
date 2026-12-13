# LocalService HTTPS

LocalService serves HTTPS on the LAN with its own certificate, next to the plain HTTP listener that older Clients still use. This page is the LocalService side; the Client side and the trust decision are in the Client repo's `docs/MULLVAD_VPN_PLAN.md` ("LocalService over HTTPS").

## Listeners

| Listener | Port | Notes |
| --- | --- | --- |
| HTTP | first free of 5019, 5137, 5273, 5417, 5573 | Deprecated. Kept for one release for Clients that predate HTTPS. Responses carry `Deprecation: true` and `Warning: 299`. `Tls:HttpEnabled=false` turns LAN HTTP off now; a loopback listener stays so `ComputeHostAgent` can still self-call `http://127.0.0.1:{port}`. |
| HTTPS | first free of 5020, 5138, 5274, 5418, 5572 | TLS 1.2 and 1.3, HTTP/1.1 only (the websocket carrier upgrades over it as `wss`). |

Every HTTPS port is inside the 5019-5573 firewall range that the installers, the Windows service (`WindowsFirewallRuleService`, which also adds a rule for the exact port) and the docs already open. Kestrel owns the sockets, so Windows needs no http.sys URL ACL or `netsh http add sslcert`. The snap's `network-bind` plug covers the listener; on Linux with `ufw`, the existing 5019-5573 allow rule covers it.

The loopback probe mode (`VARDYPARTY_LOOPBACK_AUTH_BYPASS=1`) stays plain HTTP on 127.0.0.1 only.

## Certificate

- Self-generated at first start: ECDSA P-256, SHA-256, 20 years, `CN=vardy-party-local-service`.
- Stored sealed in `tls-cert.dat`, beside `host-share.dat` (override with `Tls:CertificatePath`). The PFX is protected with the same ASP.NET Core Data Protection keys as the saved host-share credentials (key ring under `keys/`, DPAPI-wrapped on Windows) and the file is owner-only. Nothing is in source or in any package.
- The fingerprint (SHA-256 of the DER, lowercase hex) is therefore stable across restarts. It is logged at startup, carried in discovery replies (`certSha256`) and on `/health`.
- Rotate by stopping the service and deleting `tls-cert.dat`. If the file is confirmed corrupt or cannot be unsealed (different account, lost key ring, tampering) a new certificate is made and a warning is logged: pinned Clients refuse the new one until their user resets trust.
- A transient read failure (sharing violation, a briefly unavailable profile) is retried with back-off. If it still fails, the file is left untouched and an in-memory certificate is served for this run (logged as an error); the next start recovers the saved identity.
- If a new certificate cannot be written HTTPS still works, but the fingerprint will change on restart (logged as an error).

## Discovery

The UDP reply and `/health` add `httpsPort` and `certSha256` (absent when no HTTPS is served). The fingerprint rides an unauthenticated broadcast, so Clients treat it only as a consistency check on first contact, never as the trust anchor.
