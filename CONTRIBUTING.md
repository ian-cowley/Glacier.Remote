# Contributing to Glacier.Remote

Contributions, bug reports, and performance improvements are welcome!

## Engineering Principles

`Glacier.Remote` is built around **zero-allocation, mechanical-sympathy engineering** in C# (.NET 10.0):
- Keep hot paths (`PacketCodec`, `UdpVideoSlicer`, `UdpFrameReassembler`, `SimdXor`) allocation-free using `Span<T>`, `MemoryMarshal`, and `ArrayPool<byte>`.
- Keep video frames on the GPU wherever possible (DXGI → VRAM NV12 → Hardware MFT → D3D11VA → SwapChain).
- Minimize external dependencies; prefer source-generated `[LibraryImport]` and `TerraFX.Interop.Windows` for native OS bindings.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/)
- **Windows**: Windows 10/11 x64 with a Direct3D 11 GPU (NVIDIA NVENC, AMD VCN, or Intel QuickSync)
- **Linux**: Wayland (GNOME/KDE/Hyprland/Sway with `xdg-desktop-portal`, PipeWire, GStreamer `pipewiresrc` + `openh264enc`) or X11 (`libX11`, `libXext`)

## Building & Testing

```powershell
# Build entire solution
dotnet build Glacier.Remote.slnx -c Release

# Run xUnit protocol, codec, loopback & GPU tests
dotnet test Glacier.Remote.slnx -c Release
```

## Pull Requests

1. Verify `dotnet build Glacier.Remote.slnx -c Release` succeeds with **0 errors**.
2. Confirm all tests in `Glacier.Remote.Tests` pass.
3. Never commit secrets, certificates (`.pfx`/`.cer`), or build artifacts (`dist/`, `bin/`, `obj/`).
