# Glacier.Remote Architecture

`Glacier.Remote` splits control/input signaling over an authenticated TLS 1.3 TCP channel from encrypted high-rate UDP video slice delivery.

---

## Session & Transport Flow

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {
  'background': '#0f1014',
  'primaryColor': '#181a20',
  'primaryTextColor': '#e5e7eb',
  'primaryBorderColor': '#06b6d4',
  'lineColor': '#8b93a3',
  'secondaryColor': '#131419',
  'tertiaryColor': '#1e2028',
  'fontFamily': 'Inter, Segoe UI, sans-serif'
}}}%%
sequenceDiagram
    participant C as Client / App
    participant H as Glacier.Remote.Host
    Note over H: Broadcast UDP :47890 (optional)
    C->>H: TCP :47891 Connect + TLS 1.3 (ephemeral ECDSA P-256)
    H->>C: AuthChallenge v3 (ServerNonce + PskSalt + ML-KEM-1024+HQC-256 PK)
    C->>H: AuthProof v3 (ClientNonce + KEM Ciphertext + ClientHmac <= 5s)
    H->>C: AuthResult v3 (Accepted + ServerHmac)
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
   - **Security (`RemoteAuthCrypto` v3 & `RemoteSecretStore` V3):** Establishes TLS 1.3 (`SslStream`) with an in-memory ephemeral ECDSA P-256 server certificate, runs Protocol v3 (`AuthProtocolVersion = 3`, `5s` `DefaultHandshakeTimeout`) combining a startup-cached RFC 9106 `Argon2id` PSK root key (`RemoteHostAuthContext`, `>= 64 MiB`, `>= 3` passes) with per-connection ephemeral `HybridKem.MlKem1024Hqc256` (`ML-KEM-1024` + `HQC-256` via `Glacier.Codec`), binds the handshake over BLAKE3 (`certSha256`, nonces, `PskSalt`, `KemPublicKey`, `KemCiphertext`), and derives `SecureMemory`-backed `RemoteSessionKeys` via HKDF-SHA256. Control framing validates packet headers before allocation (`TcpControlChannel.ReceiveExactRawAsync`), and `RemoteSecretStore` V3 protects local PSKs with Windows DPAPI or `"GCM3:"` (`GLR\x03` AAD-bound AES-256-GCM) using atomic `0600` `local.key` files.
   - **UDP Streaming (`UdpVideoSlicer`, `UdpFrameReassembler`):** Splits encoded H.264 access units or `SimdXorLz4` delta frames to fit `ProtocolConstants.MaxUdpDatagramBytes`, encrypting slices with AES-256-GCM AEAD (`PacketType.EncryptedVideoSlice`), authenticating `PacketHeader` as AAD, and enforcing a post-authentication `256`-packet sliding anti-replay window.
   - **Fallback Codec (`SimdXorLz4Codec`):** Computes frame-to-frame XOR deltas using `Vector256<byte>` SIMD and compresses slices with LZ4 when hardware H.264 is unavailable or the cross-platform Avalonia viewer requests `SimdXorLz4`.
2. **`Glacier.Remote.Capture.Windows` & `Glacier.Remote.Client`:**
   - Captures via `DxgiDesktopDuplicator` (`DXGI 1.2`) and cursor shape/position callbacks, converts BGRA -> NV12 on GPU (`ID3D11VideoProcessorBlt`), encodes with Media Foundation H.264 MFT (`MfH264HardwareEncoder`), decodes with D3D11VA (`MfH264HardwareDecoder`), and presents onto `IDXGISwapChain1` (`DXGI_PRESENT_ALLOW_TEARING`).
3. **`Glacier.Remote.Capture.Linux`:**
   - Acquires Wayland compositor nodes via `XdgScreenCastPortalClient` (`Tmds.DBus.Protocol`) + `NativeGStreamer` (`[LibraryImport]` bindings), falls back to `X11ShmScreenCapture` (`0600` MIT-SHM), and injects input across multi-monitor coordinate bounds through `/dev/uinput`.
4. **Concurrency & Bounds:**
   - `Program.cs` enforces a `preAuthGate` (`SemaphoreSlim(8, 8)`) against unauthenticated flood connections and an `activeSessionGate` (`SemaphoreSlim(1, 1)`) ensuring single active desktop ownership.
