# Glacier.Remote

[![CI](https://github.com/ian-cowley/Glacier.Remote/actions/workflows/ci.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Remote/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platforms](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux-0EA5E9)](#)

**Low-latency LAN remote desktop engine** built in C# (.NET 10.0) for direct peer-to-peer control across Windows and Linux machines without cloud accounts or relays.

---

## Platform Scope & Capabilities

- **Windows Host & Native Viewer (`Glacier.Remote.Host`, `Glacier.Remote.Client`)**:
  - `DXGI 1.2 Desktop Duplication` → VRAM `ID3D11VideoProcessorBlt` (BGRA → NV12) → **Windows Media Foundation Hardware H.264 MFT** (NVENC / AMD VCN / Intel QuickSync, falling back to `SimdXorLz4`) → **D3D11VA Hardware Decode** → **`IDXGISwapChain1` (`DXGI_PRESENT_ALLOW_TEARING`)**.
  - Hardware cursor shape/position streaming, multi-monitor switching, and Win32 clipboard sync.
- **Linux Host (`Glacier.Remote.Capture.Linux`)** *(Linux runtime only; compile-verified and static-checked on Windows builds)*:
  - **Wayland**: Pure C# **XDG Desktop Portal (`org.freedesktop.portal.ScreenCast`)** via `Tmds.DBus.Protocol` + in-process `[LibraryImport]` **GStreamer 1.0** (`pipewiresrc` → `openh264enc` H.264 or raw `BGRA` for `SimdXorLz4`), with zero `python3` or `gst-launch-1.0` subprocesses.
  - **X11**: `[LibraryImport]` **MIT-SHM (`XShmGetImage`)** with owner-only `0600` (`0x180`) shared-memory permissions.
  - **Input & Clipboard**: Split `/dev/uinput` Virtual Pointer + Keyboard devices (`UInputInjector`) and `wl-copy`/`wl-paste`/`xclip` (`LinuxClipboard`).
- **Cross-Platform Desktop Manager & Viewer (`Glacier.Remote.App`)**:
  - Avalonia UI manager for Windows & Linux with encrypted saved PSKs (DPAPI on Windows, `0600` keyfile AES-256-GCM on Linux), LAN discovery (`UDP :47890`), and Windows User Service / Linux `systemd --user` host control.
  - Built-in `CrossPlatformViewerWindow` decodes **`SimdXorLz4`** streams (use `--codec lz4` on hosts targeting the cross-platform viewer; Windows clients launch `Glacier.Remote.Client` for D3D11VA H.264).
- **macOS**: Not supported (`HostPlatform.MacOS` is a reserved protocol enum value only).

---

## Security Architecture

- **Mandatory PSK + TLS 1.3**: Control connections (`TCP :47891`) negotiate **TLS 1.3** (`SslStream` with an ephemeral ECDSA P-256 certificate) followed by **cert-SHA256-bound mutual HMAC-SHA256 PSK** challenge-response within a strict **3-second handshake timeout**.
- **Authenticated UDP Video (`UDP :47892`)**: Video slices use **AES-256-GCM AEAD** (`PacketType.EncryptedVideoSlice`) keyed via **HKDF-SHA256** with `PacketHeader` AAD authentication and a **256-packet post-authentication sliding anti-replay window**.

---

## Solution Structure

| Project | Description |
| :--- | :--- |
| `src/Glacier.Remote.Protocol` | Wire framing (`PacketHeader`, `VideoSliceHeader`), `TcpControlChannel` (`Socket`/`SslStream`), `RemoteAuthCrypto` / `RemoteSecretStore`, `UdpVideoSlicer` / `UdpFrameReassembler` (with optional AES-256-GCM AEAD), `DoubleBufferedFrameSwap`, LAN discovery beacon, and `Vector256<byte>` SIMD XOR + LZ4 codec. |
| `src/Glacier.Remote.Capture.Windows` | `TerraFX.Interop.Windows` DXGI Desktop Duplication, GPU `MfH264HardwareEncoder`, hardware cursor capture, and `Win32InputInjector`. |
| `src/Glacier.Remote.Capture.Linux` | Pure C# `XdgScreenCastPortalClient` (`Tmds.DBus.Protocol`), `NativeGStreamer` (`[LibraryImport]`), `WaylandH264StreamSource`, `WaylandPipeWireCapture`, `X11ShmScreenCapture` (`0600` SHM), `UInputInjector`, and `LinuxClipboard`. |
| `src/Glacier.Remote.Host` | Cross-platform headless host daemon requiring `--psk`, `--psk-file`, or `GLACIER_REMOTE_PSK`. |
| `src/Glacier.Remote.Client` | Native Windows `D3D11-Tearing` + `D3D11VA` viewer with multi-monitor toolbar and TLS 1.3 + PSK + AEAD support. |
| `src/Glacier.Remote.App` | Cross-platform Avalonia UI desktop manager and `SimdXorLz4` viewer. |
| `tests/Glacier.Remote.Tests` | xUnit test suite covering protocol framing, TLS 1.3 + PSK + 3s timeout, UDP AEAD + replay protection, `RemoteSecretStore`, `DoubleBufferedFrameSwap`, service arg builders, and static/Linux safety checks. |

---

## Quick Start

```powershell
# Build & test (requires --psk / --psk-file / GLACIER_REMOTE_PSK when running Host or Client)
dotnet build Glacier.Remote.slnx -c Release
dotnet test Glacier.Remote.slnx -c Release --filter "FullyQualifiedName!~WindowsGpu_"

# Run Host (example using env var)
$env:GLACIER_REMOTE_PSK = "replace-with-strong-local-secret"
dotnet run --project src/Glacier.Remote.Host -c Release

# Launch the Desktop Manager App (Windows or Linux)
dotnet run --project src/Glacier.Remote.App -c Release
```

---

## Security & License

- See [SECURITY.md](SECURITY.md) for the security model and vulnerability reporting.
- Licensed under the [MIT License](LICENSE).
