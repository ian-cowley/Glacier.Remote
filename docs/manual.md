# Glacier.Remote User Manual

This manual documents `Glacier.Remote.Host`, `Glacier.Remote.Client`, and `Glacier.Remote.App` based on `src/`.

---

## 1. Secret Management (Mandatory PSK)

All live network sessions require a pre-shared key resolved by `RemoteAuthCrypto.ResolvePsk` in this order:

1. CLI `--psk <secret>`
2. CLI `--psk-file <path>` (read trimmed secret from a local file; use `chmod 0600` on Linux)
3. `GLACIER_REMOTE_PSK` environment variable

Protocol v3 (`RemoteAuthCrypto.AuthProtocolVersion == 3`) derives a 256-bit PSK root key with RFC 9106 `Argon2id` (`RemoteAuthOptions`: `t=3`, `m=64 MiB`, `p=4` production floor) and pairs it with ephemeral `HybridKem.MlKem1024Hqc256` inside TLS 1.3 within `DefaultHandshakeTimeout` (`5s`). `Glacier.Remote.Host` precomputes `RemoteHostAuthContext` once at startup so incoming TCP handshakes do not trigger per-connection 64 MiB Argon2id allocations.

---

## 2. Headless Host (`Glacier.Remote.Host`)

```bash
Glacier.Remote.Host [options]
```

| Flag | Default | Description |
| :--- | :--- | :--- |
| `--psk <secret>` | — | Pre-shared key for Protocol v3 (`ML-KEM-1024+HQC-256` + `Argon2id`) auth inside TLS 1.3 |
| `--psk-file <path>` | — | Read pre-shared key from file |
| `--port <port>` | `47891` | TCP control listener port |
| `--udp-port <port>` | `47892` | UDP video stream port |
| `--fps <1..240>` | `60` | Target capture frame rate (`Math.Clamp(fps, 1, 240)`) |
| `--scale <1\|2>` | `1` | `1` = native resolution, `2` = 2x downscale |
| `--codec <h264\|lz4>` | `h264` | Preferred video codec (`SimdXorLz4` when `lz4`) |
| `--bitrate <mbps>` | `16` | Target H.264 bitrate in Mbps (`2..100`; capped at `12` Mbps on Wayland `openh264enc`) |
| `--monitor <index>` | `0` | Target monitor index |
| `--no-input` | `false` | Disable mouse/keyboard injection (view-only host) |
| `--no-discovery` | `false` | Disable UDP `:47890` LAN discovery broadcast beacon |
| `--probe` | `false` | Capture one local frame, report non-black pixel count, and exit (`0` if non-black) |
| `-h`, `--help` | — | Print usage and exit |

---

## 3. Native Windows Viewer (`Glacier.Remote.Client`)

```bash
Glacier.Remote.Client [options]
```

| Flag | Default | Description |
| :--- | :--- | :--- |
| `--host <ip-or-name>` | Auto-discover (`5s` timeout on UDP `:47890`) | Host IPv4 address or hostname |
| `--port <port>` | `47891` | Remote host TCP control port |
| `--psk <secret>` | — | Pre-shared key matching the host |
| `--psk-file <path>` | — | File containing pre-shared key |
| `--view-only` | `false` | Disable sending local input events to the host |
| `-h`, `--help` | — | Print usage and exit |

Requires Windows 8+ (`windows6.2`) for `D3D11SwapChainRenderer` and `MfH264HardwareDecoder` (`D3D11VA`). Linux users connect via `Glacier.Remote.App`.

---

## 4. Cross-Platform Desktop Manager & Viewer (`Glacier.Remote.App`)

- **Machine Store (`MachineStore` & `RemoteSecretStore` V3):** Persists saved connection profiles and encrypts PSKs using Windows DPAPI (`CryptProtectData`, prefix `"DPAPI:"`) on Windows or `"GCM3:"` (`GLR\x03` header magic bound as AES-256-GCM AAD) with atomic race-free `0600` `local.key` creation on Linux (retaining read-only `"GCM2:"` compatibility).
- **LAN Discovery (`LanDiscovery`):** Listens on UDP `:47890` for reachable hosts advertising IP, control/UDP ports, desktop resolution, and platform.
- **Built-in Viewer (`CrossPlatformViewerWindow`):** Decodes `SimdXorLz4` streams directly on Windows and Linux Avalonia desktops (configure the host with `--codec lz4` or let negotiation fall back). On Windows targeting H.264 GPU streams, `Glacier.Remote.App` launches `Glacier.Remote.Client`.
- **Service Control (`HostServiceManager`):** Installs/starts/stops Windows User Services or Linux `systemd --user` background units cleanly without shell scripts holding plaintext secrets in logs.

---

## 5. Linux Runtime Notes (`Glacier.Remote.Capture.Linux`)

- **Wayland:** Requests ScreenCast permission through `org.freedesktop.portal.ScreenCast` (`Tmds.DBus.Protocol`) and streams PipeWire frames via in-process `[LibraryImport]` GStreamer 1.0 (`pipewiresrc` + `openh264enc` or raw `BGRA`).
- **X11 Fallback:** Uses MIT-SHM (`XShmGetImage`) with owner-only `0600` (`0x180`) shared-memory segment permissions.
- **Input & Clipboard:** `UInputInjector` creates split virtual pointer and keyboard devices on `/dev/uinput` (user needs write access to `/dev/uinput`). `LinuxClipboard` integrates with `wl-copy`/`wl-paste` on Wayland and `xclip` on X11.
