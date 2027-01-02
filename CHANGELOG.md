# Changelog

All notable changes to `Glacier.Remote` are documented here.

## 2027-01-01 (`PR #35`)

- Added `desk_live_capture` MCP tool and live cursor `MouseTakeoverGuard` hook for `Glacier.Desk`.

## 2026-12-31 (`PR #33`)

- Added `Glacier.Desk` orchestrator, dirty-tile loop, and Native AOT 7-tool MCP server.

## 2026-12-30 (`PR #31`)

- Added FlashCUA RIL parser, executor, and loop controller.

## Protocol v3 (2026-12-04)

Upgraded authentication, key derivation, and at-rest secret storage to Protocol v3 (`c746a34`, `a864d32`).

- **Post-Quantum Mutual Authentication (`RemoteAuthCrypto`):**
  - Replaced legacy v1/v2 PSK-only auth with `AuthProtocolVersion = 3` inside TLS 1.3 (`DefaultHandshakeTimeout = 5s`), pairing ephemeral `HybridKem.MlKem1024Hqc256` (`ML-KEM-1024` + `HQC-256`) with memory-hard RFC 9106 `Argon2id` PSK root-key derivation (`RemoteAuthOptions` enforcing `>= 64 MiB`, `>= 3` passes in production, hard ceilings `t <= 32`, `m <= 2 GiB`, `p <= 16`).
  - Added `RemoteHostAuthContext` to precompute `PskSalt` and `PskRootKey` once at host startup so unauthenticated TCP connections cannot trigger per-connection 64 MiB Argon2id allocations.
  - Bound `serverCertSha256`, `AuthProtocolVersion`, `PskSalt`, `ServerNonce`, `ClientNonce`, `KemPublicKey` (`8,813 B`), and `KemCiphertext` (`15,989 B`) into a BLAKE3 transcript digest, deriving directional HMAC-SHA256 tags and `SecureMemory`-backed `RemoteSessionKeys` via HKDF-SHA256.
  - Normalized KEM and PSK failures to `UnauthorizedAccessException("PSK/PQ authentication failed.")` and removed legacy v1/v2 wire structs (`AuthChallengePayload`, `AuthProofPayload`, `AuthResultPayload`) and helpers.
- **Pre-Allocation Control Framing (`TcpControlChannel`):**
  - Added `ReceiveExactRawAsync` and `SendRawAsync`, validating `PacketHeader` magic, `PacketType`, and min/max payload bounds before reading or allocating variable-length KEM frames.
- **At-Rest Secret Integrity (`RemoteSecretStore` V3):**
  - Upgraded keyfile encryption to V3 (`"GCM3:"` / `"GLR\x03"` magic bound as AES-256-GCM AAD) with atomic race-free `0600` `local.key` creation (`FileStreamOptions` + `File.Move(..., overwrite: false)`), keeping read-only `"GCM2:"` (`"GLR\x02"`) compatibility.
- **Dependencies & Verification:**
  - Aligned `Glacier.Codec` dependency to `1.5.0`, added [docs/security-protocol.md](docs/security-protocol.md), and expanded `SecurityAndHardeningTests`.

## Documentation & CI Alignment (2026-11-28)

- Standardized `README.md`, `docs/manual.md`, and `docs/architecture.md`.
- Resolved `NU1507` multi-source Central Package Management restore issues and fixed the Linux `--psk` check in `Glacier.Remote.Client`.
- Completed adversarial review hardening, zero-warning remediation, Wayland `XdgScreenCastPortalClient` (`Tmds.DBus.Protocol`) + `NativeGStreamer` capture, `DoubleBufferedFrameSwap`, and `UdpFrameReassembler` / `UdpVideoSlicer` bounds hardening (`2026-11-27`–`2026-11-28`).

## Desktop Polish & Rendering Fixes (2026-11-20)

- Added cached VRAM frame replay on static-desktop IDR requests (`DxgiDesktopDuplicator`) and retained the last H.264 GPU frame across viewer resize (`D3D11SwapChainRenderer`).
- Added custom application icons (`glacier-remote.ico` / `.png`) and eliminated blocking UI calls in `Glacier.Remote.App`.

## v2.0.0 (2026-11-19)

- Initial release of `Glacier.Remote` for Windows (DXGI 1.2, Media Foundation H.264, D3D11VA) and Linux (Wayland PipeWire, X11 MIT-SHM, `/dev/uinput`), `SimdXorLz4` fallback codec, bidirectional clipboard sync (`Win32` / `wl-copy` / `xclip`), LAN discovery (`UDP :47890`), and community documentation.
