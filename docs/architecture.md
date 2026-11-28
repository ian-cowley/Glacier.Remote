# Glacier.Remote Architecture

`Glacier.Remote` splits control/input signaling over an authenticated TLS 1.3 TCP channel from encrypted high-rate UDP video slice delivery.

---

## Session & Transport Flow

```mermaid
sequenceDiagram
    participant C as Client / App
    participant H as Glacier.Remote.Host
    Note over H: Broadcast UDP :47890 (optional)
    C->>H: TCP :47891 Connect + TLS 1.3 (ephemeral ECDSA P-256)
    H->>C: Server Cert SHA-256 Challenge
    C->>H: Cert-Bound Mutual HMAC-SHA256 PSK (<= 3s)
    C->>H: HandshakeRequest (ClientUdpPort, PreferredCodec)
    H->>C: HandshakeResponse (Width, Height, ActiveCodec, MonitorCount)
    loop Frame Loop
        H-->>C: UDP :47892 EncryptedVideoSlice (AES-256-GCM AEAD + Replay Window)
        C->>H: TCP Input / RequestIdr / SwitchMonitor / ClipboardText / Ping
    end
```

---

## Solution Modules

1. **`Glacier.Remote.Protocol`:**
   - **Security (`RemoteAuthCrypto`):** Establishes TLS 1.3 (`SslStream`) with an in-memory ephemeral ECDSA P-256 server certificate, runs mutual HMAC-SHA256 PSK authentication bound to the TLS certificate SHA-256 hash inside `DefaultHandshakeTimeout` (`3s`), and derives UDP session keys via HKDF-SHA256 (`RemoteSessionKeys`).
   - **UDP Streaming (`UdpVideoSlicer`, `UdpFrameReassembler`):** Splits encoded H.264 access units or `SimdXorLz4` delta frames to fit `ProtocolConstants.MaxUdpDatagramBytes`, encrypting slices with AES-256-GCM AEAD (`PacketType.EncryptedVideoSlice`), authenticating `PacketHeader` as AAD, and enforcing a post-authentication `256`-packet sliding anti-replay window.
   - **Fallback Codec (`SimdXorLz4Codec`):** Computes frame-to-frame XOR deltas using `Vector256<byte>` SIMD and compresses slices with LZ4 when hardware H.264 is unavailable or the cross-platform Avalonia viewer requests `SimdXorLz4`.
2. **`Glacier.Remote.Capture.Windows` & `Glacier.Remote.Client`:**
   - Captures via `DxgiDesktopDuplicator` (`DXGI 1.2`) and cursor shape/position callbacks, converts BGRA -> NV12 on GPU (`ID3D11VideoProcessorBlt`), encodes with Media Foundation H.264 MFT (`MfH264HardwareEncoder`), decodes with D3D11VA (`MfH264HardwareDecoder`), and presents onto `IDXGISwapChain1` (`DXGI_PRESENT_ALLOW_TEARING`).
3. **`Glacier.Remote.Capture.Linux`:**
   - Acquires Wayland compositor nodes via `XdgScreenCastPortalClient` (`Tmds.DBus.Protocol`) + `NativeGStreamer` (`[LibraryImport]` bindings), falls back to `X11ShmScreenCapture` (`0600` MIT-SHM), and injects input across multi-monitor coordinate bounds through `/dev/uinput`.
4. **Concurrency & Bounds:**
   - `Program.cs` enforces a `preAuthGate` (`SemaphoreSlim(8, 8)`) against unauthenticated flood connections and an `activeSessionGate` (`SemaphoreSlim(1, 1)`) ensuring single active desktop ownership.
