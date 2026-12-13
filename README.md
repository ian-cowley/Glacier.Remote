![Glacier.Remote Banner](assets/banner.jpg)

# Glacier.Remote

[![CI](https://github.com/ian-cowley/Glacier.Remote/actions/workflows/ci.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Remote/actions/workflows/ci.yml)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-06b6d4.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)

`Glacier.Remote` is a zero-allocation peer-to-peer LAN remote desktop engine for `.NET 10+` across Windows and Linux, operating without cloud accounts, third-party brokers, or external relay servers.

Control and input travel over a TLS 1.3 TCP channel authenticated with Protocol v3 (`HybridKem.MlKem1024Hqc256` + RFC 9106 `Argon2id` PSK), while video frames stream over AES-256-GCM encrypted UDP slices backed by hardware H.264 pipelines or a SIMD XOR+LZ4 delta codec.

![Glacier.Remote Overview](assets/overview.jpg)

## Quick Start

Build and run the non-GPU tests from the `Glacier.Remote` root:

```powershell
dotnet build Glacier.Remote.slnx -c Release
dotnet test Glacier.Remote.slnx -c Release --filter "FullyQualifiedName!~WindowsGpu_"
```

Set a shared PSK in memory (`--psk`, `--psk-file`, or `GLACIER_REMOTE_PSK` is required on both host and viewer) and launch the host and client:

```powershell
$env:GLACIER_REMOTE_PSK = "replace-with-strong-local-secret"
dotnet run --project src/Glacier.Remote.Host -c Release

# Windows native D3D11VA / DXGI viewer (auto-discovers LAN host or pass --host)
dotnet run --project src/Glacier.Remote.Client -c Release -- --host 127.0.0.1

# Cross-platform Avalonia Desktop Manager & SimdXorLz4 viewer (pass --codec lz4 on host)
dotnet run --project src/Glacier.Remote.App -c Release
```

## Highlights

- **Windows Hardware Pipeline (`Host` & `Client`):** Captures screens via DXGI 1.2 Desktop Duplication, encodes via GPU H.264 MFT (NVENC, AMD VCN, QuickSync) or `SimdXorLz4`, and presents via `D3D11VA` + `IDXGISwapChain1` tearing support with hardware cursor streaming, multi-monitor switching, and Win32 clipboard sync.
- **Native Linux Capture & Input (`Glacier.Remote.Capture.Linux`):** Captures Wayland desktops via `org.freedesktop.portal.ScreenCast` D-Bus (`Tmds.DBus.Protocol`) and in-process GStreamer 1.0 (`pipewiresrc` -> `openh264enc` or raw `BGRA`), falls back to `0600` X11 MIT-SHM, injects input over `/dev/uinput`, and syncs clipboards via `wl-copy` / `xclip`.
- **Desktop Manager (`Glacier.Remote.App`):** Discovers LAN hosts on UDP `:47890`, manages Windows User Services or Linux `systemd --user` daemons, and encrypts saved PSKs with Windows DPAPI or `"GCM3:"` AES-256-GCM (`0600` `local.key`).
- **Post-Quantum Authenticated Transport (`RemoteAuthCrypto` v3):** Secures TCP `:47891` with TLS 1.3 + ephemeral `MlKem1024Hqc256` + `Argon2id` PSK + BLAKE3 transcript binding (`5s` timeout), and protects UDP `:47892` video slices with `SecureMemory`-backed AES-256-GCM AEAD and a 256-packet anti-replay window.

### Platform Support

- **Windows (`net10.0-windows`):** Windows 8+ with DXGI 1.2, Media Foundation H.264, D3D11VA, `Win32InputInjector`, and DPAPI secret storage.
- **Linux:** Ubuntu / Wayland (`libgst-1.0`, `pipewiresrc`, `openh264enc`, `/dev/uinput`) or X11 MIT-SHM (`0600`), plus the Avalonia `SimdXorLz4` manager/viewer.
- **macOS:** Not supported (`HostPlatform.MacOS` is a reserved protocol enum value only).

## Go Deeper

- [Getting Started Tutorial](docs/tutorials/01_getting_started.md) — First LAN host/viewer launch and PSK configuration
- [User Manual](docs/manual.md) — CLI flags, `Glacier.Remote.App`, Linux Wayland/uinput notes, and service setup
- [Architecture](docs/architecture.md) — Control/video wire protocol, codecs, capture backends, and concurrency gates
- [Security Protocol v3 Spec](docs/security-protocol.md) — Handshake layout, transcript derivation, and `RemoteSecretStore` V3
- [Security Policy](SECURITY.md) · [Accessibility](ACCESSIBILITY.md) · [Changelog](CHANGELOG.md)

## Part of the Glacier Ecosystem

`Glacier.Remote` builds on core transport and security libraries in [Glacier.Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem):

- [Glacier.Codec](https://github.com/ian-cowley/Glacier.Codec) — Supplies `HybridKem.MlKem1024Hqc256`, `Argon2id`, BLAKE3, AES-GCM, `SecureMemory`, and LZ4
- [Glacier.Shield](https://github.com/ian-cowley/Glacier.Shield) — Validates TLS and SSH post-quantum readiness across infrastructure
- [Glacier.Desktop](https://github.com/ian-cowley/Glacier.Desktop) — Retained-mode GPU UI engine and cross-platform surface abstractions
- [Glacier.Showcase](https://github.com/ian-cowley/Glacier.Showcase) — Mission Control dashboard exercising Glacier transport and telemetry libraries

## Credits & Support

Developed by **Ian Cowley**, Antigravity (Google DeepMind), and Claude — **[Glacier Software](https://glaciersoftware.dev/)** · MIT License ([LICENSE](LICENSE))

- **Website & Docs:** [glaciersoftware.dev](https://glaciersoftware.dev/)
- **Ecosystem Hub:** [Glacier.Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem)
- **All Repositories:** [github.com/ian-cowley](https://github.com/ian-cowley)
- **GitHub Sponsors:** [github.com/sponsors/ian-cowley](https://github.com/sponsors/ian-cowley)
- **Buy Me a Coffee:** [buymeacoffee.com/glaciersoftware](https://buymeacoffee.com/glaciersoftware)
