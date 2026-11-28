# Security Policy

## Scope & Threat Model

`Glacier.Remote` is designed for **direct peer-to-peer LAN control** across your own Windows and Linux machines — without third-party relay servers, cloud accounts, or internet NAT hole-punching.

- **Transport & Authentication**:
  - **TCP Control Channel (`47891`)**: Protected by **TLS 1.3** (`SslStream` with ephemeral ECDSA P-256 server certificates) and **certificate-SHA256-bound mutual HMAC-SHA256 pre-shared key (PSK)** challenge-response (`CryptographicOperations.FixedTimeEquals`), enforced within a strict **3-second handshake timeout**.
  - **UDP Video Stream (`47892`)**: Protected by per-session **AES-256-GCM AEAD** (`PacketType.EncryptedVideoSlice`) using a 32-byte key and 4-byte nonce salt derived via **HKDF-SHA256**, authenticating the `PacketHeader` as AAD and enforcing a **256-packet post-authentication sliding anti-replay window**. Plaintext video slices are rejected fail-closed when AEAD is active.
  - **Fail-Closed Startup**: Both `Glacier.Remote.Host` and `Glacier.Remote.Client` require a PSK (`--psk`, `--psk-file`, or `GLACIER_REMOTE_PSK`) and exit non-zero before opening listeners if none is provided.
- **Local Secret & Shared Memory Hygiene**:
  - Saved machine PSKs in `Glacier.Remote.App` are encrypted at rest via **Windows DPAPI** (`crypt32.dll` `[LibraryImport]`) on Windows and **AES-256-GCM V2** backed by a `0600` `local.key` file on Linux.
  - Managed host services pass secrets via `0600` `host.psk` (`--psk-file`) or process environment variables (`GLACIER_REMOTE_PSK`), never via command-line `--psk` arguments.
  - Linux X11 MIT-SHM desktop pixel buffers (`X11ShmScreenCapture`) are created with owner-only `0600` (`0x180`) permissions.
- **Network Exposure**: Do not expose TCP `47891` or UDP `47890` / `47892` directly to the public internet. If you need remote access outside your LAN, tunnel traffic through a VPN such as WireGuard or Tailscale.
- **Zero Telemetry & Windows Authenticode Signing**: `Glacier.Remote` does not phone home or collect analytics. `installers/build-installers.ps1` generates a local self-signed code-signing certificate inside your own Windows Certificate Store (`Cert:\CurrentUser\My`). Private keys never leave the Windows Certificate Store and are never committed to this repository.

## Supported Versions

| Version | Supported |
| :--- | :--- |
| `2.0.x` (.NET 10.0) | Yes |

## Reporting a Vulnerability

If you discover a security vulnerability in `Glacier.Remote` (for example, a wire-protocol parser bounds issue, buffer overflow in native interop, or privilege escalation in installer scripts):

1. **Please do not open a public GitHub issue** with exploit details.
2. Use **GitHub Private Vulnerability Reporting** under the **Security** tab of this repository to submit a confidential report.
3. Include reproduction steps, affected platform/OS, and any suggested mitigation. We will acknowledge reports promptly and coordinate a fix prior to public disclosure.
