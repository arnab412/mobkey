# Security Policy

## Supported Versions

| Version | Supported |
|---|---|
| `v1.0.x` (Latest Release) | ✅ Actively Supported |
| Older snapshots | ❌ Please upgrade to latest release |

---

## Security Architecture Overview

MobKey is designed around local-network privacy and authenticated input:

- **Cryptographic Session PIN**: Random 6-digit PIN generated via CSPRNG (`RNGCryptoServiceProvider`), enforced on the PC server before accepting any mouse, keyboard, or trust commands.
- **Brute-Force Lockout**: 5 consecutive invalid PIN or trust-token attempts lock out the client for 30 seconds.
- **Encrypted Transport (`TLS 1.2` / `WSS`)**: Uses an isolated per-PC local Root CA (`mobkey-ca.crt`) and Subject Alternative Name leaf TLS certificate (`server.pfx`) stored in `%LocalAppData%\MobKey\certs\`.
- **Trusted Devices (`trusted-devices.json`)**: Trust tokens are stored on the PC as **SHA-256 hashes** (never plaintext tokens) and can be revoked anytime from the PC Companion UI.
- **Port `8440` Isolation**: The HTTP CA setup port (`:8440`) serves only `/`, `/setup`, `/ca.crt`, and `/api/info` — never WebSocket upgrades or desktop input injection.

---

## Reporting a Vulnerability

If you discover a security vulnerability in MobKey (authentication bypass, certificate handling issue, local privilege escalation, or input injection flaw):

1. **Please do NOT disclose unpatched security vulnerabilities in public GitHub Issues first.**
2. Use GitHub's **Private Vulnerability Reporting** under the **Security** tab (`https://github.com/arnab412/mobkey/security/advisories`), or contact `@arnab412` directly via GitHub.
3. Include steps to reproduce, affected Windows/Android versions, and impact assessment.

We will acknowledge reports promptly and publish a verified fix & release as soon as possible.
