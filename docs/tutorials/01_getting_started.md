# Getting Started with Glacier.Remote

This tutorial covers building `Glacier.Remote`, starting an authenticated peer-to-peer host on Windows or Linux, and connecting with either the native Windows D3D11VA viewer or the cross-platform Avalonia desktop manager.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/)
- **Windows:** Windows 8 or newer with Direct3D 11 GPU hardware (`NVENC`, `AMD VCN`, or `Intel QuickSync` for H.264, or `SimdXorLz4` fallback)
- **Linux:** Wayland (`xdg-desktop-portal`, PipeWire, GStreamer `pipewiresrc` + `openh264enc`, `/dev/uinput`) or X11 (`libX11`, `libXext`)

## 1. Build and Run Unit Tests

From the `Glacier.Remote` directory:

```powershell
dotnet build Glacier.Remote.slnx -c Release
dotnet test Glacier.Remote.slnx -c Release --filter "FullyQualifiedName!~WindowsGpu_"
```

Skip `WindowsGpu_` only on headless CI agents without a physical display adapter; run the full suite locally when a GPU and desktop session are active.

## 2. Configure a Pre-Shared Key (PSK)

Both `Glacier.Remote.Host` and `Glacier.Remote.Client` fail closed if no PSK is supplied. Set `GLACIER_REMOTE_PSK` in your shell environment rather than passing `--psk` on a shared command line:

```powershell
$env:GLACIER_REMOTE_PSK = "replace-with-strong-local-secret"
```

On production hosts or background services, store the key in a `0600` file and pass `--psk-file /path/to/host.psk`.

## 3. Start the Host

Launch the host daemon on the machine you want to control:

```powershell
dotnet run --project src/Glacier.Remote.Host -c Release
```

By default, the host listens on `TCP :47891` (TLS 1.3 + Protocol v3 `ML-KEM-1024 + HQC-256` + `Argon2id` PSK authentication) and streams AES-256-GCM encrypted video slices on `UDP :47892`. If you plan to connect from the cross-platform Avalonia viewer, pass `--codec lz4`.

## 4. Connect from a Viewer

On Windows, use the low-latency `D3D11VA` / `DXGI` client (pass `--host` or let UDP `:47890` LAN discovery locate the host):

```powershell
dotnet run --project src/Glacier.Remote.Client -c Release -- --host 127.0.0.1
```

On Windows or Linux, launch the Avalonia desktop manager and cross-platform `SimdXorLz4` viewer:

```powershell
dotnet run --project src/Glacier.Remote.App -c Release
```

Saved host entries in `Glacier.Remote.App` encrypt stored PSKs via Windows DPAPI on Windows or AAD-bound AES-256-GCM (`RemoteSecretStore` V3) on Linux.

## Next Steps

- [User Manual](../manual.md) — CLI flags for `Host` and `Client`, Linux Wayland/uinput permissions, and `systemd --user` service setup
- [Architecture](../architecture.md) — TCP control vs UDP video transport, `SimdXorLz4Codec`, and capture backends
- [Security Protocol v3 Spec](../security-protocol.md) — Handshake layout, BLAKE3 transcript binding, and 256-packet anti-replay window
- [Security Policy](../../SECURITY.md) — Threat model and LAN/VPN exposure rules
