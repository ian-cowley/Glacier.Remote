# Glacier.Remote

[![CI](https://github.com/ian-cowley/Glacier.Remote/actions/workflows/ci.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Remote/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platforms](https://img.shields.io/badge/Platform-Windows%20%7C%20Linux-0EA5E9)](#)

**Ultra-low-latency, zero-allocation LAN remote desktop engine** built in C# (.NET 10.0) with mechanical sympathy — designed for direct peer-to-peer control across your own Windows and Linux machines without cloud accounts, relays, or heavy third-party abstractions.

---

## Highlights

- **Sub-Millisecond LAN Transport**: Dual-channel architecture separating reliable ordered input/control (`TCP NoDelay` + `System.IO.Pipelines`) from MTU-sliced video (`UDP <= 1400 B`) with a pre-allocated `ArrayPool<byte>` bitmask ring-buffer reassembler and automatic dropped-frame IDR recovery.
- **Zero-Copy Windows GPU Pipeline**: `DXGI 1.2 Desktop Duplication` → VRAM `ID3D11VideoProcessorBlt` (BGRA → NV12) → **Windows Media Foundation Hardware H.264 MFT** (auto-matches GPU adapter LUID for **NVIDIA NVENC**, **AMD VCN/AMF**, or **Intel QuickSync**, `LowLatency = true`, 0 B-frames) → **D3D11VA Hardware Decode** → **`IDXGISwapChain1` (`DXGI_PRESENT_ALLOW_TEARING`)** with **0 CPU pixel copies end-to-end**.
- **Native Linux Wayland & X11 Host**:
  - **Wayland**: Universal **XDG Desktop Portal (`org.freedesktop.portal.ScreenCast`)** + **PipeWire** → `openh264enc` H.264 (`usage-type=screen`, `persist_mode=2` auto-restore) with multi-monitor support.
  - **X11**: Zero-dependency `[LibraryImport]` **MIT-SHM (`XShmGetImage`)** fallback.
  - **Raw Input Injection**: Split `/dev/uinput` Virtual Pointer + Virtual Keyboard devices (`EV_ABS`, `EV_REL`, `EV_KEY`) so `libinput` / Mutter route both mouse and full extended keyboard events cleanly.
- **Multi-Monitor Switching & RustDesk-Style Toolbar**: Switch live between **Screen 1 / Screen 2 / Screen 3 / Screen 4** (including hybrid iGPU + dGPU multi-adapter Windows 11 laptops!), toggle **Fullscreen (`F11`)**, and trigger on-demand **IDR Refresh** right from the viewer's top toolbar.
- **0 ms Hardware Cursor**: Streams DXGI `PointerShapeBuffer` + `PointerPosition` over TCP to render a native Win32 `HCURSOR` on your local GPU cursor plane (plus GPU `Stream 1` alpha-blended cursor overlay in `--view-only` mode).
- **Cross-Platform Desktop Manager (`Glacier.Remote.App`)**: Sleek dark Avalonia UI app for Windows & Linux with saved multi-machine address book, live LAN auto-discovery (`UDP :47890`), online status probing, and 1-click **Start / Stop / Auto-Start on Login** for Windows User Service & Linux `systemd --user`.
- **Pro Self-Contained Installers**: Build a signed Windows **`.msi`** (WiX v6 + SHA-256 Authenticode) and a single-file Linux **`.run`** installer with zero `.NET` runtime prerequisite on target machines.

---

## Pipeline Architecture

```text
WINDOWS HOST (0 CPU pixel copies):
  [DWM Desktop] ─(DXGI 1.2)─► [ID3D11Texture2D BGRA] ─(VideoProcessorBlt)─► [NV12 VRAM]
       ─► [Hardware H.264 MFT (NVENC/AMF/QSV)] ─(Span<byte>)─► [UDP MTU Slicer]

LINUX HOST (Wayland / X11):
  [XDG Portal ScreenCast] ─(PipeWire)─► [openh264enc H.264] ─► [UDP MTU Slicer]
  [TCP Control] ─► [Split /dev/uinput Virtual Pointer + Virtual Keyboard]

WINDOWS CLIENT (0 CPU pixel copies):
  [UDP Reassembler] ─► [D3D11VA Hardware Decoder] ─► [NV12 VRAM]
       ─(VideoProcessorBlt + Scale)─► [IDXGISwapChain1 (ALLOW_TEARING)]
```

---

## Solution Structure

| Project | Description |
| :--- | :--- |
| `src/Glacier.Remote.Protocol` | Zero-allocation `Span<T>` / `MemoryMarshal` wire framing (`PacketHeader` 16B, `VideoSliceHeader` 20B), `TcpControlChannel`, `UdpVideoSlicer`, `UdpFrameReassembler`, LAN discovery beacon, and `Vector256<byte>` SIMD XOR + LZ4 codec. |
| `src/Glacier.Remote.Capture.Windows` | `TerraFX.Interop.Windows` multi-adapter DXGI Desktop Duplication, GPU `MfH264HardwareEncoder`, hardware cursor capture, and multi-monitor `Win32InputInjector`. |
| `src/Glacier.Remote.Capture.Linux` | Wayland Portal PipeWire H.264 (`WaylandH264StreamSource`), X11 `X11ShmScreenCapture`, and split Pointer+Keyboard `/dev/uinput` (`UInputInjector`). |
| `src/Glacier.Remote.Host` | Cross-platform headless host daemon (Windows & Linux). |
| `src/Glacier.Remote.Client` | Native Windows `D3D11-Tearing` + `D3D11VA` viewer with RustDesk-style multi-monitor top toolbar. |
| `src/Glacier.Remote.App` | Cross-platform Avalonia UI desktop manager (saved machines, LAN discovery, local host service control, and built-in Linux viewer). |
| `tests/Glacier.Remote.Tests` | xUnit test suite covering zero-alloc packet framing, out-of-order UDP reassembly, IDR loss recovery, SIMD XOR+LZ4, discovery beacons, loopback E2E, and live GPU H.264 encoding. |

---

## Quick Start

### Build & Run from Source
```powershell
# Build & test
dotnet build Glacier.Remote.slnx -c Release
dotnet test Glacier.Remote.slnx -c Release

# Launch the Desktop Manager App (Windows or Linux)
dotnet run --project src/Glacier.Remote.App -c Release
```

### Build Pro Self-Contained Installers (Windows `.msi` + Linux `.run`)
Requires [WiX Toolset v6](https://wixtoolset.org/) (`dotnet tool install --global wix`) on Windows:
```powershell
powershell -ExecutionPolicy Bypass -File installers/build-installers.ps1
```
Outputs in `dist/`:
- **`Glacier.Remote-2.0.0-win-x64.msi`** *(Authenticode-signed)* + `GlacierSoftware.cer` & `trust-glacier-cert.cmd`
- **`Glacier.Remote-2.0.0-linux-x64.run`** *(self-extracting Linux installer with desktop shortcut, `/dev/uinput` udev rule, firewall rules, and `systemd --user` service)*

---

## Security & License

- See [SECURITY.md](SECURITY.md) for the LAN-first threat model and vulnerability reporting.
- Licensed under the [MIT License](LICENSE).
