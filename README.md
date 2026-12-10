![Glacier.Remote Banner](assets/banner.jpg)

# Glacier.Remote

[![CI](https://github.com/ian-cowley/Glacier.Remote/actions/workflows/ci.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Remote/actions/workflows/ci.yml)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![Platforms](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux-0EA5E9)](#platform--compatibility)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)

`Glacier.Remote` is a peer-to-peer LAN remote desktop engine for .NET 10+ across Windows and Linux machines, built without cloud accounts, brokers, or external relay servers.

---

## Install & Build

```bash
git clone https://github.com/ian-cowley/Glacier.Remote.git
cd Glacier.Remote
dotnet build Glacier.Remote.slnx -c Release
dotnet test Glacier.Remote.slnx -c Release --filter "FullyQualifiedName!~WindowsGpu_"
```

---

## Quick Start

A pre-shared key (PSK) is mandatory on both host and viewer (`--psk`, `--psk-file`, or `GLACIER_REMOTE_PSK`):

```powershell
# Start headless host (uses GLACIER_REMOTE_PSK environment variable)
$env:GLACIER_REMOTE_PSK = "replace-with-strong-local-secret"
dotnet run --project src/Glacier.Remote.Host -c Release

# Connect native Windows D3D11VA / DXGI viewer (auto-discovers LAN host or pass --host)
dotnet run --project src/Glacier.Remote.Client -c Release -- --host 127.0.0.1

# Launch cross-platform Avalonia Desktop Manager & SimdXorLz4 viewer (Windows or Linux)
dotnet run --project src/Glacier.Remote.App -c Release
```

*Tip:* When connecting from `Glacier.Remote.App`'s cross-platform viewer (`CrossPlatformViewerWindow`), pass `--codec lz4` on the host. Use `Glacier.Remote.Client` on Windows for hardware D3D11VA H.264 playback.

---

## What You Can Do

- **Hardware-Accelerated Windows Pipeline (`Glacier.Remote.Host`, `Glacier.Remote.Client`):** Capture desktops via DXGI 1.2 Desktop Duplication, encode via GPU H.264 MFT (NVENC, AMD VCN, QuickSync) or `SimdXorLz4` fallback, and present frames with `D3D11VA` + `IDXGISwapChain1` tearing support, hardware cursor streaming, multi-monitor switching, and Win32 clipboard sync.
- **Native Linux Capture & Input (`Glacier.Remote.Capture.Linux`):** Capture Wayland desktops through pure C# `org.freedesktop.portal.ScreenCast` D-Bus calls (`Tmds.DBus.Protocol`) and in-process GStreamer 1.0 (`pipewiresrc` -> `openh264enc` or raw `BGRA`), fall back to `0600` X11 MIT-SHM (`XShmGetImage`), inject events via split `/dev/uinput` virtual pointer/keyboard devices, and sync clipboards via `wl-copy` / `xclip`.
- **Desktop Manager App (`Glacier.Remote.App`):** Manage saved machines, encrypt stored PSKs (`RemoteSecretStore` V3: Windows DPAPI on Windows, `"GCM3:"` / `GLR\x03` AAD-bound AES-256-GCM with atomic `0600` `local.key` creation on Linux), discover LAN hosts over UDP `:47890`, and start/stop Windows User Services or Linux `systemd --user` daemons.
- **Post-Quantum Authenticated Transport (`RemoteAuthCrypto` v3):** Secure control channels (`TCP :47891`) with TLS 1.3 + ephemeral `HybridKem.MlKem1024Hqc256` (`ML-KEM-1024` + `HQC-256`) + RFC 9106 `Argon2id` PSK (`RemoteHostAuthContext`, `5s` timeout) + BLAKE3 transcript binding, and authenticate every video UDP slice (`UDP :47892`) with `SecureMemory`-backed `RemoteSessionKeys` (AES-256-GCM AEAD) and a 256-packet sliding anti-replay window.

---

## Platform & Compatibility

- **Windows Hosts & Viewers:** Windows 8+ (`net10.0-windows` / DXGI 1.2, Media Foundation H.264, D3D11VA, `Win32InputInjector`, DPAPI secret storage).
- **Linux Hosts & Manager:** Ubuntu / Wayland (`libgst-1.0`, `pipewiresrc`, `openh264enc`, `/dev/uinput`) or X11 MIT-SHM; Avalonia manager + `SimdXorLz4` viewer (`Glacier.Remote.App`).
- **macOS:** Not supported (`HostPlatform.MacOS` exists only as a reserved protocol enum value).

---

## Documentation

- [User Manual](docs/manual.md) — Complete CLI flags for `Host` and `Client`, `Glacier.Remote.App` usage, Linux setup notes, and service integration
- [Architecture](docs/architecture.md) — Control/video wire protocol, Protocol v3 (`ML-KEM-1024+HQC-256` + `Argon2id`) & AES-256-GCM AEAD security model, codecs, and capture backends
- [Security Protocol v3 Spec](docs/security-protocol.md) — Exact Protocol v3 handshake wire layout, transcript derivation, and `RemoteSecretStore` V3 specification
- [Changelog](CHANGELOG.md) — Release and protocol history
- [Security Policy](SECURITY.md) — Cryptographic guarantees and vulnerability reporting
- [Accessibility](ACCESSIBILITY.md) — Accessibility statement and keyboard/UI notes

---

## License & Credits

Licensed under the [MIT License](LICENSE). See [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md) and [CONTRIBUTING.md](CONTRIBUTING.md) for contribution guidelines.

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
