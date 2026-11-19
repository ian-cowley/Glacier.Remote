# Security Policy

## Scope & Threat Model

`Glacier.Remote` is designed specifically for **trusted local-area networks (LAN)** across your own Windows and Linux machines — intentionally bypassing third-party relay servers, cloud accounts, and internet NAT hole-punching.

- **Do not expose TCP `47891` or UDP `47890` / `47892` directly to the public internet.** If you need remote access outside your LAN, tunnel traffic through a VPN such as WireGuard or Tailscale.
- **Zero telemetry & zero secrets**: `Glacier.Remote` does not phone home, collect analytics, or store credentials.
- **Windows Authenticode signing**: `installers/build-installers.ps1` generates a local self-signed code-signing certificate inside your own Windows Certificate Store (`Cert:\CurrentUser\My`). Private keys never leave the Windows Certificate Store and are never committed to this repository.

## Supported Versions

| Version | Supported |
| :--- | :--- |
| `2.0.x` (.NET 10.0) | Yes |

## Reporting a Vulnerability

If you discover a security vulnerability in `Glacier.Remote` (for example, a wire-protocol parser bounds issue, buffer overflow in native interop, or privilege escalation in installer scripts):

1. **Please do not open a public GitHub issue** with exploit details.
2. Use **GitHub Private Vulnerability Reporting** under the **Security** tab of this repository to submit a confidential report.
3. Include reproduction steps, affected platform/OS, and any suggested mitigation. We will acknowledge reports promptly and coordinate a fix prior to public disclosure.
