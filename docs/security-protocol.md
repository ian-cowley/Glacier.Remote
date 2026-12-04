# Glacier.Remote Security Protocol v3 Specification

**Status:** Draft v1.1 (Stage 1 Spec Debate — Revised)  
**Target Solution:** `Glacier.Remote` (`net10.0`, `IsAotCompatible=true`, `TreatWarningsAsErrors=true`)  
**Primary Assemblies:** `Glacier.Remote.Protocol`, `Glacier.Remote.Host`, `Glacier.Remote.Client`, `Glacier.Remote.App`

---

## 1. Threat Model & Security Objectives

`Glacier.Remote` streams real-time desktop frames (UDP AES-256-GCM) and interactive input/control messages (TCP over TLS 1.3) across a LAN or VPN. Protocol v3 hardens authentication, key derivation, and at-rest secret storage against:

1. **Harvest-Now, Decrypt-Later / Quantum Adversaries:** Layer ephemeral post-quantum dual-assumption **`HybridKem.MlKem1024Hqc256`** (`ML-KEM-1024` Module-LWE + `HQC-256` code-based syndrome decoding) inside the TLS 1.3 mutual-PSK handshake, mixing the PQ shared secret into both mutual authentication keys and UDP session AEAD keys.
2. **Offline PSK Brute-Force / Rainbow Tables:** Replace single-round `SHA256(psk)` in `DerivePskRootKey` with memory-hard **RFC 9106 `Argon2id`** (`t >= 3`, `m >= 64 MiB`, `p = 4` production floor) using a per-host-boot 256-bit random `PskSalt` (or explicit caller salt) and strict domain separation.
3. **Host Pre-Auth KDF DoS:** Precompute `RemoteHostAuthContext` once at `Host` startup so unauthenticated TCP connections cannot trigger per-connection 64 MiB Argon2id allocations on the host.
4. **Protocol Downgrade / MITM / Certificate Substitution:** Strictly enforce `AuthProtocolVersion = 3` (`Flags = 0`, exact v3 packet sizes) with zero fallback to v1/v2, remove legacy v2 wire/key-derivation symbols, and bind `serverCertSha256`, `AuthProtocolVersion`, `PskSalt`, `ServerNonce`, `ClientNonce`, `KemPublicKey`, and `KemCiphertext` into a BLAKE3 transcript digest authenticating both sides.
5. **Oracle-Free Auth Errors & Secret Zeroization:** Uniform failure exceptions (`UnauthorizedAccessException("PSK/PQ authentication failed.")`) without distinguishing KEM public-key validation failure, KEM decapsulation failure, PSK mismatch, or cert mismatch; `SecureMemory` (including inside `RemoteSessionKeys`) and `CryptographicOperations.ZeroMemory` in every `finally`.
6. **At-Rest Secret Integrity (`RemoteSecretStore` V3):** Upgrade local keyfile encryption to V3 (`"GCM3:"` / `"GLR\x03"`) binding the header magic as AES-256-GCM AAD, atomic race-free `0600` keyfile creation via `FileStreamOptions` + `File.Move(..., overwrite: false)`, preserving strict read-only V2 (`"GCM2:"` / `"GLR\x02"`) compatibility.

---

## 2. Build & `Glacier.Codec` Dependency Integration

### 2.1 `Glacier.Remote/Directory.Packages.props`
Inside `<ItemGroup Condition="'$(_RootPackagesPropsLoaded)' != 'true'">`, register:
```xml
<PackageVersion Include="Glacier.Codec" Version="1.3.0" />
```
*(Uses `1.3.0` APIs only: `HybridKem.MlKem1024Hqc256`, `Argon2id`, `Blake3Hasher`, `SecureMemory`, ensuring identical compilation whether built locally inside `PolarsPlus` or standalone from NuGet.)*

### 2.2 `Glacier.Remote/src/Glacier.Remote.Protocol/Glacier.Remote.Protocol.csproj`
Dual reference pattern:
```xml
<ItemGroup>
  <ProjectReference Include="..\..\..\Glacier.Codec\src\Glacier.Codec\Glacier.Codec.csproj"
                    Condition="Exists('..\..\..\Glacier.Codec\src\Glacier.Codec\Glacier.Codec.csproj')" />
  <PackageReference Include="Glacier.Codec"
                    Condition="!Exists('..\..\..\Glacier.Codec\src\Glacier.Codec\Glacier.Codec.csproj')" />
</ItemGroup>
```

---

## 3. Protocol v3 Authentication Handshake (`RemoteAuthCrypto`)

### 3.1 Parameters, Options & RFC 9106 Floors

- `AuthProtocolVersion` = `3` (`ushort`).
- `DefaultHandshakeTimeout` = `TimeSpan.FromSeconds(5)` (Stage 2 scalar parity testing with `DOTNET_EnableHWIntrinsic=0` will explicitly verify `Argon2id(3, 65536, 4)` + `HybridKem.MlKem1024Hqc256` completes well within 5s).
- **Argon2id Configuration (`RemoteAuthOptions`):**
  - `Argon2idIterations` (default `3`), `Argon2idMemoryKb` (default `65_536` = 64 MiB), `Argon2idParallelism` (default `4`).
  - `AllowUnsafeWeakArgon2idForTesting` (default `false`).
  - **Mandatory Production Floor** (when `AllowUnsafeWeakArgon2idForTesting == false`):
    - `Parallelism >= 1`, `MemoryKb >= 8 * Parallelism`, AND
    - `(MemoryKb >= 65_536 && Iterations >= 3)` OR `(MemoryKb >= 2_097_152 && Iterations >= 1)`.
  - **Testing Floor** (only when `AllowUnsafeWeakArgon2idForTesting == true`):
    - `Iterations >= 1`, `Parallelism >= 1`, `MemoryKb >= 8 * Parallelism`.
  - **Anti-DoS Hard Ceilings** (always enforced):
    - `Iterations <= 32`, `MemoryKb <= 2_097_152` (2 GiB), `Parallelism <= 16`.
  - **Wire Isolation:** Argon2id cost parameters are **never** accepted from the network wire; both endpoints enforce their local configured `RemoteAuthOptions`.

### 3.2 `DerivePskRootKey`, `RemoteHostAuthContext`, & Legacy Symbol Removal

- `DefaultPskDomainSalt` (32 bytes): `"Glacier.Remote.v3.PskRoot.Salt01"u8`.
- `DerivePskRootKey(string psk)` / `DerivePskRootKey(ReadOnlySpan<char> psk, ReadOnlySpan<byte> salt, Span<byte> destination32, RemoteAuthOptions? options = null)`:
  1. Reject null/whitespace `psk`. Reject non-empty `salt` with `Length < 16`.
  2. Encode `psk` UTF-8 bytes into `SecureMemory` (scrubbed in `finally`).
  3. Derive 32 bytes via `Argon2id.DeriveKey(pskUtf8, effectiveSalt, secret: empty, associatedData: "Glacier.Remote.v3.Argon2id.RootKey"u8, destination32, iter, memKb, para)`.
- **`RemoteHostAuthContext : IDisposable`:**
  - `RemoteHostAuthContext.Create(ReadOnlySpan<char> psk, RemoteAuthOptions? options = null)` generates a random 32-byte `PskSalt` once at host startup, derives `PskRootKey` once into `SecureMemory(32)`, and reuses it across connections without re-running Argon2id per incoming TCP connection.
  - `PerformServerAuthAsync(TcpControlChannel, ReadOnlyMemory<byte> certSha256, RemoteHostAuthContext hostAuth, CancellationToken)` is the primary production host API.
  - `PerformServerAuthAsync(TcpControlChannel, ReadOnlyMemory<byte> certSha256, string psk, CancellationToken, RemoteAuthOptions? options = null)` is marked `[EditorBrowsable(EditorBrowsableState.Never)]` for test/legacy-signature compatibility and derives a transient `RemoteHostAuthContext` (disposed in `finally`).
- **Removal of Legacy v1/v2 Symbols:**
  - Remove legacy v1/v2 structs `AuthChallengePayload`, `AuthProofPayload`, `AuthResultPayload` from `PacketTypes.cs` (zero external callers; prevents accidental v1/v2 use).
  - Remove legacy v2 helpers `PerformServerAuthSyncForBuffers`, `ComputeAuthHmac`, and `DeriveUdpSessionKeys` from `RemoteAuthCrypto` (zero external callers; replaced by v3 `ComputeTranscriptHash`, `DeriveHybridIkm`, `ComputeAuthHmacV3`, `DeriveUdpSessionKeysV3`).
- **`RemoteSessionKeys` Memory Hygiene:**
  - Stores `_aesKey` (`SecureMemory(32)`) and `_nonceSalt` (`SecureMemory(4)`) instead of raw managed `byte[]`, guaranteeing unmanaged zeroization on `Dispose()`.

### 3.3 Transport Framing (`TcpControlChannel.ReceiveExactRawAsync`)

Because `HybridKem.MlKem1024Hqc256` keys and ciphertexts exceed small fixed stack structs (`PublicKey = 8,813 B`, `Ciphertext = 15,989 B`) while fitting inside `PacketHeader.PayloadLength` (`ushort`, max `65,535 B`):
- Add `TcpControlChannel.ReceiveExactRawAsync(PacketType expectedType, int minPayloadBytes, int maxPayloadBytes, CancellationToken)` paired with `TcpControlChannel.SendRawAsync(PacketType, ReadOnlyMemory<byte>, ...)`.
- **Pre-Allocation Header Validation Invariant:** `ReceiveExactRawAsync` **MUST** validate `header.Magic == ProtocolConstants.Magic`, `header.Type == expectedType`, and `minPayloadBytes <= header.PayloadLength <= maxPayloadBytes` **immediately once `buffer.Length >= headerSize`** — **before** waiting for `frameSize` bytes or allocating `byte[header.PayloadLength]`. This blocks 64 KiB slowloris/oversized reads on wrong-type or malformed headers.

### 3.4 Exact Wire Messages (Little-Endian)

All authentication runs **inside** the TLS 1.3 (`SslProtocols.Tls13`) tunnel established by `AuthenticateServerTlsAsync` / `AuthenticateClientTlsAsync`.

#### Message 1: `PacketType.AuthChallenge` (Server -> Client, exact `8,881` bytes)
| Offset | Size | Field | Constraints |
| :--- | :--- | :--- | :--- |
| `0..1` | 2 | `Version` (`uint16` LE) | Must equal `3` (`AuthProtocolVersion`). |
| `2..3` | 2 | `Flags` (`uint16` LE) | Must equal `0x0000`. |
| `4..35` | 32 | `ServerNonce` | 256-bit CSPRNG nonce. |
| `36..67` | 32 | `PskSalt` | 256-bit salt from `RemoteHostAuthContext`. |
| `68..8880` | 8,813 | `KemPublicKey` | Fresh ephemeral `HybridKem.MlKem1024Hqc256` public key (per-connection; secret key stored in `SecureMemory(10_517)` and disposed in `finally`). |

#### Message 2: `PacketType.AuthProof` (Client -> Server, exact `16,057` bytes)
| Offset | Size | Field | Constraints |
| :--- | :--- | :--- | :--- |
| `0..1` | 2 | `Version` (`uint16` LE) | Must equal `3`. |
| `2..3` | 2 | `Flags` (`uint16` LE) | Must equal `0x0000`. |
| `4..35` | 32 | `ClientNonce` | 256-bit CSPRNG nonce. |
| `36..16024` | 15,989 | `KemCiphertext` | Output of `HybridKem.MlKem1024Hqc256.Encapsulate(serverKemPk, kemCt, kemSs)`. |
| `16025..16056` | 32 | `ClientHmac` | Mutual authentication tag (`HMAC-SHA256`). |

#### Message 3: `PacketType.AuthResult` (Server -> Client, exact `35` bytes)
| Offset | Size | Field | Constraints |
| :--- | :--- | :--- | :--- |
| `0..1` | 2 | `Version` (`uint16` LE) | Must equal `3`. |
| `2` | 1 | `Accepted` | `1` = accepted, `0` = rejected. Any other value rejected. |
| `3..34` | 32 | `ServerHmac` | All `0x00` if `Accepted == 0`; 32B server key-confirmation tag if `Accepted == 1`. |

### 3.5 Transcript Binding, Hybrid Key Mixing & Session Keys

Given `certSha256[32]`, `pskSalt[32]`, `serverNonce[32]`, `clientNonce[32]`, `kemPk[8813]`, `kemCt[15989]`, `kemSs[32]`, and `pskRootKey[32]`:

1. **Transcript Digest (32 bytes via streaming `Blake3Hasher`):**
   ```text
   TranscriptHash = BLAKE3(
       "Glacier.Remote.v3.Transcript" || LE16(3) || LE16(0) ||
       certSha256[32] || pskSalt[32] || serverNonce[32] || clientNonce[32] ||
       kemPk[8813] || kemCt[15989])
   ```
2. **Hybrid PQ + Argon2id Input Keying Material (32 bytes):**
   ```text
   CombinedIkm = BLAKE3_Keyed(
       key: pskRootKey[32],
       input: "Glacier.Remote.v3.HybridIkm" || kemSs[32] || TranscriptHash[32])
   ```
3. **Directional Auth Keys & Mutual Tags:**
   ```text
   ClientAuthKey[32] = HKDF-SHA256(ikm: CombinedIkm, salt: TranscriptHash, info: "glacier-remote-v3-client-auth")
   ServerAuthKey[32] = HKDF-SHA256(ikm: CombinedIkm, salt: TranscriptHash, info: "glacier-remote-v3-server-auth")
   ClientHmac[32]    = HMAC-SHA256(key: ClientAuthKey, data: "client" || TranscriptHash)
   ServerHmac[32]    = HMAC-SHA256(key: ServerAuthKey, data: "server" || TranscriptHash || ClientHmac)
   ```
4. **UDP AEAD Session Keys (`RemoteSessionKeys`, backed by `SecureMemory`):**
   ```text
   Okm[36] = HKDF-SHA256(ikm: CombinedIkm, salt: TranscriptHash, info: "glacier-remote-v3-udp-aead" || certSha256[32])
   AesKey[32]    = Okm[0..32]
   NonceSalt[4]  = Okm[32..36]
   ```

### 3.6 Downgrade Rejection & Oracle-Free Failure Handling

- **No v1/v2 Wire Fallback:** Any `AuthChallenge`, `AuthProof`, or `AuthResult` with `Version != 3`, `Flags != 0`, or wrong byte length is rejected immediately.
- **Exception Normalization on Malformed `KemPublicKey` / KEM Errors:** `HybridKem.MlKem1024Hqc256.Encapsulate` validates ML-KEM-1024 public key coefficients (`< 3329`, throwing `CryptographicException` on malformed keys). Both `Encapsulate` and `Decapsulate` MUST be wrapped in `try/catch (CryptographicException)` and normalized to uniform `UnauthorizedAccessException("PSK/PQ authentication failed.")` so rogue peers cannot distinguish KEM key validation failure from PSK/HMAC failure.
- **Implicit Rejection & Uniform Error:** Server always decapsulates `kemCt` (ML-KEM-1024 + HQC-256 FO implicit rejection), derives `CombinedIkm` and `ExpectedClientHmac`, and compares with `FixedTimeEquals`. On failure, server sends `AuthResult(Version=3, Accepted=0, ServerHmac=0)` and throws `UnauthorizedAccessException("PSK/PQ authentication failed.")`.
- **Client Verification:** Client verifies `Accepted == 1` and `FixedTimeEquals(expectedServerHmac, serverHmac)` before returning `RemoteSessionKeys`.
- **Memory Hygiene:** `ephemeralKemSk`, `kemSs`, `pskRootKey`, `CombinedIkm`, `ClientAuthKey`, `ServerAuthKey`, `Okm`, and `TranscriptHash` are scrubbed via `SecureMemory.Dispose()` / `CryptographicOperations.ZeroMemory` in `finally`.

### 3.7 Caller Wiring (`Host`, `Client`, `App`)

- **`Glacier.Remote.Host/Program.cs`:** Constructs `using RemoteHostAuthContext hostAuth = RemoteAuthCrypto.CreateHostAuthContext(psk);` once at startup, passes `hostAuth` to `PerformServerAuthAsync`, and displays `{RemoteAuthCrypto.DefaultHandshakeTimeout.TotalSeconds:0}s handshake timeout`.
- **`Glacier.Remote.Client/Program.cs` & `Glacier.Remote.App/Views/CrossPlatformViewerWindow.axaml.cs`:** Existing `PerformClientAuthAsync(control, serverCertSha256, psk, handshakeCts.Token)` calls automatically use Protocol v3 (optional `RemoteAuthOptions? options = null` appended).

---

## 4. `RemoteSecretStore` V3 (`"GLR\x03"`)

- **Windows:** Continues to use DPAPI (`CryptProtectData` with `CRYPTPROTECT_UI_FORBIDDEN`, prefix `"DPAPI:"`), with UTF-8 plaintext bytes scrubbed in `finally`.
- **Linux / macOS / Keyfile Mode:**
  - **V3 Format (all new encryptions via `EncryptWithKeyFile`):**
    - Prefix `"GCM3:"` + Base64(`MagicHeaderV3 ("GLR\x03") [4B] || Nonce [12B] || Tag [16B] || Ciphertext [N B]`).
    - `AesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag, associatedData: MagicHeaderV3)` binds `"GLR\x03"` header magic into the 128-bit GCM authentication tag.
  - **Strict Prefix/Magic Pairing (`DecryptWithKeyFile`):**
    - `"GCM3:"` MUST decode to `MagicHeaderV3 ("GLR\x03")` and decrypt with `associatedData: MagicHeaderV3`.
    - `"GCM2:"` (read-only compatibility) MUST decode to `MagicHeaderV2 ("GLR\x02")` and decrypt with `associatedData: default`.
    - Prefixless payloads or mismatched prefix/magic pairs MUST fail closed with `CryptographicException`.
  - **Atomic, Race-Free `0600` Keyfile Creation (`GetOrCreateLocalAesKey`):**
    - If `local.key` exists: read all bytes; if `Length != 32` (including `0`-byte corrupt keyfile), scrub and throw `CryptographicException("Corrupt local keyfile length.")`.
    - If `local.key` does not exist: write `newKey` to `local.key.<guid>.tmp` using `FileStreamOptions` (`Mode = FileMode.CreateNew`, `Access = FileAccess.Write`, `Share = FileShare.None`, and `UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite` on non-Windows), then atomically `File.Move(tempPath, keyPath, overwrite: false)`.
    - If `File.Move` throws `IOException` because another concurrent process created `local.key` first, delete `tempPath`, zeroize `newKey`, and re-read `local.key` (validating `Length == 32`).
  - **Test Update Note:** Existing `SecurityAndHardeningTests.RemoteSecretStore_RoundTripsKeyFileEncryption_And_RejectsTamper` (`"GCM2:"`) will be updated to verify `"GCM3:"` + AAD header-magic tamper rejection AND read-only `"GCM2:"` compatibility + prefixless rejection.
