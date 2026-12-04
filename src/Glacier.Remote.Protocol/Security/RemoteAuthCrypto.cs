using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Glacier.Codec.Cryptography.Kdf;
using Glacier.Codec.Cryptography.PostQuantum;
using Glacier.Codec.Hashing.Blake3;
using Glacier.Codec.Memory;
using Glacier.Remote.Protocol.Transport;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.Protocol.Security;

/// <summary>
/// Holds derived UDP AEAD session keys in unmanaged <see cref="SecureMemory"/>,
/// scrubbing physical RAM on disposal.
/// </summary>
public sealed class RemoteSessionKeys : IDisposable
{
    private readonly SecureMemory _aesKey;
    private readonly SecureMemory _nonceSalt;
    private int _disposed;

    public ReadOnlySpan<byte> AesKey
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _aesKey.ReadOnlySpan;
        }
    }

    public ReadOnlySpan<byte> NonceSalt
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _nonceSalt.ReadOnlySpan;
        }
    }

    internal RemoteSessionKeys(ReadOnlySpan<byte> aesKey, ReadOnlySpan<byte> nonceSalt)
    {
        _aesKey = new SecureMemory(aesKey);
        try
        {
            _nonceSalt = new SecureMemory(nonceSalt);
        }
        catch
        {
            _aesKey.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _aesKey.Dispose();
            _nonceSalt.Dispose();
        }
    }
}

/// <summary>
/// Configuration for Protocol v3 Argon2id PSK root-key derivation.
/// Enforces RFC 9106 cost floors by default unless <see cref="AllowUnsafeWeakArgon2idForTesting"/> is explicitly set.
/// </summary>
public sealed class RemoteAuthOptions
{
    public const int DefaultArgon2idIterations = 3;
    public const int DefaultArgon2idMemoryKb = 65_536; // 64 MiB (RFC 9106 §4.2)
    public const int DefaultArgon2idParallelism = 4;

    public const int HardMaxArgon2idIterations = 32;
    public const int HardMaxArgon2idMemoryKb = 2_097_152; // 2 GiB
    public const int HardMaxArgon2idParallelism = 16;

    public int Argon2idIterations { get; set; } = DefaultArgon2idIterations;
    public int Argon2idMemoryKb { get; set; } = DefaultArgon2idMemoryKb;
    public int Argon2idParallelism { get; set; } = DefaultArgon2idParallelism;

    /// <summary>
    /// Allows sub-RFC-9106 Argon2id cost parameters for high-iteration unit/fuzz tests ONLY.
    /// MUST remain <c>false</c> in production.
    /// </summary>
    public bool AllowUnsafeWeakArgon2idForTesting { get; set; }

    internal void Validate()
    {
        if (Argon2idIterations < 1 || Argon2idIterations > HardMaxArgon2idIterations)
        {
            throw new ArgumentOutOfRangeException(
                nameof(Argon2idIterations),
                Argon2idIterations,
                $"Argon2id iterations must be in [1, {HardMaxArgon2idIterations}].");
        }

        if (Argon2idParallelism < 1 || Argon2idParallelism > HardMaxArgon2idParallelism)
        {
            throw new ArgumentOutOfRangeException(
                nameof(Argon2idParallelism),
                Argon2idParallelism,
                $"Argon2id parallelism must be in [1, {HardMaxArgon2idParallelism}].");
        }

        if ((long)Argon2idMemoryKb < 8L * Argon2idParallelism || Argon2idMemoryKb > HardMaxArgon2idMemoryKb)
        {
            throw new ArgumentOutOfRangeException(
                nameof(Argon2idMemoryKb),
                Argon2idMemoryKb,
                $"Argon2id memory must be in [{8L * Argon2idParallelism}, {HardMaxArgon2idMemoryKb}] KiB.");
        }

        if (!AllowUnsafeWeakArgon2idForTesting)
        {
            bool meetsFloor =
                (Argon2idMemoryKb >= DefaultArgon2idMemoryKb && Argon2idIterations >= DefaultArgon2idIterations) ||
                (Argon2idMemoryKb >= HardMaxArgon2idMemoryKb && Argon2idIterations >= 1);

            if (!meetsFloor)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(Argon2idMemoryKb),
                    $"Argon2id parameters (t={Argon2idIterations}, m={Argon2idMemoryKb} KiB, p={Argon2idParallelism}) are below the mandatory RFC 9106 production floor (>=64 MiB & >=3 passes, or >=2 GiB & >=1 pass).");
            }
        }
    }
}

/// <summary>
/// Precomputed per-host-boot Argon2id PSK root context stored in unmanaged <see cref="SecureMemory"/>.
/// Prevents unauthenticated TCP connections from triggering per-connection Argon2id DoS on the host.
/// </summary>
public sealed class RemoteHostAuthContext : IDisposable
{
    private readonly byte[] _pskSalt;
    private readonly SecureMemory _pskRootKey;
    private int _disposed;

    internal ReadOnlySpan<byte> PskSalt
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _pskSalt;
        }
    }

    internal ReadOnlySpan<byte> PskRootKey
    {
        get
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return _pskRootKey.ReadOnlySpan;
        }
    }

    private RemoteHostAuthContext(byte[] pskSalt, SecureMemory pskRootKey)
    {
        _pskSalt = pskSalt;
        _pskRootKey = pskRootKey;
    }

    public static RemoteHostAuthContext Create(ReadOnlySpan<char> psk, RemoteAuthOptions? options = null)
    {
        if (psk.IsEmpty || psk.IsWhiteSpace())
        {
            throw new ArgumentException("PSK must not be empty.", nameof(psk));
        }

        byte[] salt = RandomNumberGenerator.GetBytes(RemoteAuthCrypto.PskSaltSize);
        var rootKey = new SecureMemory(RemoteAuthCrypto.HmacSize);
        try
        {
            RemoteAuthCrypto.DerivePskRootKey(psk, salt, rootKey.Span, options);
            return new RemoteHostAuthContext(salt, rootKey);
        }
        catch
        {
            rootKey.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _pskRootKey.Dispose();
            CryptographicOperations.ZeroMemory(_pskSalt);
        }
    }
}

/// <summary>
/// Protocol v3 authentication: TLS 1.3 + ephemeral dual-PQC HybridKem (ML-KEM-1024 + HQC-256)
/// + RFC 9106 Argon2id PSK + BLAKE3 transcript binding + HKDF-SHA256 UDP AEAD session keys.
/// AOT-compatible with zero reflection.
/// </summary>
public static class RemoteAuthCrypto
{
    public const string PskEnvironmentVariable = "GLACIER_REMOTE_PSK";
    public const ushort AuthProtocolVersion = ProtocolConstants.AuthProtocolVersion; // 3
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(5);

    public const int NonceSize = 32;
    public const int PskSaltSize = 32;
    public const int HmacSize = 32;
    public const int AesKeySize = 32;
    public const int NonceSaltSize = 4;
    public const int AeadCounterSize = 8;
    public const int AeadTagSize = 16;

    public static readonly int KemPublicKeySize = HybridKem.MlKem1024Hqc256.PublicKeySizeInBytes; // 8,813
    public static readonly int KemCiphertextSize = HybridKem.MlKem1024Hqc256.CiphertextSizeInBytes; // 15,989
    public const int KemSharedSecretSize = 32;

    public static readonly int AuthChallengeV3Size = 2 + 2 + NonceSize + PskSaltSize + KemPublicKeySize; // 8,881
    public static readonly int AuthProofV3Size = 2 + 2 + NonceSize + KemCiphertextSize + HmacSize; // 16,057
    public const int AuthResultV3Size = 2 + 1 + HmacSize; // 35

    private const string AuthFailureMessage = "PSK/PQ authentication failed.";

    private static ReadOnlySpan<byte> DefaultPskDomainSalt => "Glacier.Remote.v3.PskRoot.Salt01"u8; // 32 B
    private static ReadOnlySpan<byte> Argon2idAdPrefix => "Glacier.Remote.v3.Argon2id.RootKey"u8;
    private static ReadOnlySpan<byte> TranscriptPrefix => "Glacier.Remote.v3.Transcript"u8; // 28 B
    private static ReadOnlySpan<byte> HybridIkmPrefix => "Glacier.Remote.v3.HybridIkm"u8;   // 27 B
    private static ReadOnlySpan<byte> ClientAuthInfo => "glacier-remote-v3-client-auth"u8;
    private static ReadOnlySpan<byte> ServerAuthInfo => "glacier-remote-v3-server-auth"u8;
    private static ReadOnlySpan<byte> ClientTagPrefix => "client"u8;
    private static ReadOnlySpan<byte> ServerTagPrefix => "server"u8;
    private static ReadOnlySpan<byte> UdpKeyInfoPrefix => "glacier-remote-v3-udp-aead"u8; // 26 B

    public static string? ResolvePsk(string? cliPsk, string? pskFile)
    {
        if (!string.IsNullOrWhiteSpace(cliPsk))
        {
            return cliPsk.Trim();
        }

        if (!string.IsNullOrWhiteSpace(pskFile))
        {
            if (!File.Exists(pskFile))
            {
                throw new FileNotFoundException($"PSK file not found: '{pskFile}'.", pskFile);
            }

            string text = File.ReadAllText(pskFile).Trim();
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new InvalidDataException($"PSK file '{pskFile}' is empty.");
            }

            return text;
        }

        string? env = Environment.GetEnvironmentVariable(PskEnvironmentVariable);
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    public static X509Certificate2 CreateEphemeralServerCertificate()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=Glacier.Remote", ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));

        DateTimeOffset now = DateTimeOffset.UtcNow;
        X509Certificate2 cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));

        if (!OperatingSystem.IsWindows())
        {
            return cert;
        }

        // Windows Schannel requires an exportable/persisted key handle rather than pure CNG ephemeral.
        byte[] pfx = cert.Export(X509ContentType.Pfx);
        cert.Dispose();
        try
        {
            return X509CertificateLoader.LoadPkcs12(
                pfx,
                password: null,
                keyStorageFlags: X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfx);
        }
    }

    public static byte[] ComputeCertificateSha256(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return SHA256.HashData(certificate.RawData);
    }

    public static async Task<(SslStream Stream, byte[] CertSha256)> AuthenticateServerTlsAsync(
        Socket connectedSocket,
        X509Certificate2 serverCertificate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connectedSocket);
        ArgumentNullException.ThrowIfNull(serverCertificate);

        connectedSocket.NoDelay = true;
        var netStream = new NetworkStream(connectedSocket, ownsSocket: true);
        var ssl = new SslStream(netStream, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = serverCertificate,
                ClientCertificateRequired = false,
                EnabledSslProtocols = SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, cancellationToken).ConfigureAwait(false);

            return (ssl, ComputeCertificateSha256(serverCertificate));
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<(SslStream Stream, byte[] ServerCertSha256)> AuthenticateClientTlsAsync(
        Socket connectedSocket,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connectedSocket);

        connectedSocket.NoDelay = true;
        byte[]? capturedCertSha256 = null;
        var netStream = new NetworkStream(connectedSocket, ownsSocket: true);
        var ssl = new SslStream(
            netStream,
            leaveInnerStreamOpen: false,
            userCertificateValidationCallback: (_, cert, _, _) =>
            {
                if (cert is null) return false;
                capturedCertSha256 = SHA256.HashData(cert.GetRawCertData());
                return true;
            });

        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "Glacier.Remote",
                EnabledSslProtocols = SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, cancellationToken).ConfigureAwait(false);

            if (capturedCertSha256 is not { Length: 32 })
            {
                throw new AuthenticationException("Server failed to present an X.509 certificate during TLS 1.3 handshake.");
            }

            return (ssl, capturedCertSha256);
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static RemoteHostAuthContext CreateHostAuthContext(string psk, RemoteAuthOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(psk);
        return RemoteHostAuthContext.Create(psk.AsSpan(), options);
    }

    /// <summary>
    /// Derives a 32-byte PSK root key using RFC 9106 Argon2id with default domain-separated salt.
    /// </summary>
    public static byte[] DerivePskRootKey(string psk)
    {
        ArgumentNullException.ThrowIfNull(psk);
        byte[] rootKey = new byte[HmacSize];
        DerivePskRootKey(psk.AsSpan(), DefaultPskDomainSalt, rootKey, options: null);
        return rootKey;
    }

    /// <summary>
    /// Derives a 32-byte PSK root key using RFC 9106 Argon2id with an explicit salt and options.
    /// </summary>
    public static byte[] DerivePskRootKey(string psk, ReadOnlySpan<byte> salt, RemoteAuthOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(psk);
        byte[] rootKey = new byte[HmacSize];
        DerivePskRootKey(psk.AsSpan(), salt, rootKey, options);
        return rootKey;
    }

    /// <summary>
    /// Derives a 32-byte PSK root key using RFC 9106 Argon2id into <paramref name="destination32"/>
    /// with unmanaged <see cref="SecureMemory"/> passphrase handling and deterministic scrubbing.
    /// </summary>
    public static void DerivePskRootKey(
        ReadOnlySpan<char> psk,
        ReadOnlySpan<byte> salt,
        Span<byte> destination32,
        RemoteAuthOptions? options = null)
    {
        if (psk.IsEmpty || psk.IsWhiteSpace())
            throw new ArgumentException("PSK must not be empty.", nameof(psk));
        if (destination32.Length < HmacSize)
            throw new ArgumentException($"Destination buffer must be at least {HmacSize} bytes.", nameof(destination32));
        if (!salt.IsEmpty && salt.Length < 16)
            throw new ArgumentException("Salt must be empty (domain default) or at least 16 bytes.", nameof(salt));

        RemoteAuthOptions opts = options ?? new RemoteAuthOptions();
        opts.Validate();

        ReadOnlySpan<byte> effectiveSalt = salt.IsEmpty ? DefaultPskDomainSalt : salt;
        int utf8ByteCount = Encoding.UTF8.GetByteCount(psk);
        using var pskMem = new SecureMemory(utf8ByteCount);
        int written = Encoding.UTF8.GetBytes(psk, pskMem.Span);
        if (written != utf8ByteCount)
            throw new CryptographicException("UTF-8 encoding length mismatch.");

        Argon2id.DeriveKey(
            pskMem.ReadOnlySpan,
            effectiveSalt,
            ReadOnlySpan<byte>.Empty,
            Argon2idAdPrefix,
            destination32.Slice(0, HmacSize),
            opts.Argon2idIterations,
            opts.Argon2idMemoryKb,
            opts.Argon2idParallelism);
    }

    /// <summary>
    /// Performs Protocol v3 mutual authentication on the server using a precomputed <see cref="RemoteHostAuthContext"/>
    /// and a fresh ephemeral <see cref="HybridKem.MlKem1024Hqc256"/> key pair per connection.
    /// </summary>
    public static async Task<RemoteSessionKeys> PerformServerAuthAsync(
        TcpControlChannel control,
        ReadOnlyMemory<byte> certSha256,
        RemoteHostAuthContext hostAuth,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(control);
        ArgumentNullException.ThrowIfNull(hostAuth);
        if (certSha256.Length != 32)
            throw new ArgumentException("Certificate SHA-256 must be 32 bytes.", nameof(certSha256));

        byte[] serverNonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] kemPk = new byte[KemPublicKeySize];
        using var kemSk = new SecureMemory(HybridKem.MlKem1024Hqc256.SecretKeySizeInBytes);
        HybridKem.MlKem1024Hqc256.GenerateKeyPair(kemPk, kemSk.Span);

        byte[] challengeBuf = new byte[AuthChallengeV3Size];
        BinaryPrimitives.WriteUInt16LittleEndian(challengeBuf.AsSpan(0, 2), AuthProtocolVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(challengeBuf.AsSpan(2, 2), 0);
        serverNonce.CopyTo(challengeBuf.AsSpan(4, NonceSize));
        hostAuth.PskSalt.CopyTo(challengeBuf.AsSpan(4 + NonceSize, PskSaltSize));
        kemPk.CopyTo(challengeBuf.AsSpan(4 + NonceSize + PskSaltSize, KemPublicKeySize));

        await control.SendRawAsync(PacketType.AuthChallenge, challengeBuf, cancellationToken: cancellationToken).ConfigureAwait(false);

        var (_, proofBytes) = await control.ReceiveExactRawAsync(
            PacketType.AuthProof,
            AuthProofV3Size,
            AuthProofV3Size,
            cancellationToken).ConfigureAwait(false);

        ushort proofVersion = BinaryPrimitives.ReadUInt16LittleEndian(proofBytes.AsSpan(0, 2));
        ushort proofFlags = BinaryPrimitives.ReadUInt16LittleEndian(proofBytes.AsSpan(2, 2));
        if (proofVersion != AuthProtocolVersion || proofFlags != 0)
        {
            await TrySendRejectResultAsync(control, cancellationToken).ConfigureAwait(false);
            throw new UnauthorizedAccessException(AuthFailureMessage);
        }

        ReadOnlySpan<byte> clientNonce = proofBytes.AsSpan(4, NonceSize);
        ReadOnlySpan<byte> kemCt = proofBytes.AsSpan(4 + NonceSize, KemCiphertextSize);
        ReadOnlySpan<byte> clientHmac = proofBytes.AsSpan(4 + NonceSize + KemCiphertextSize, HmacSize);

        bool verified = VerifyAndDeriveServerAuth(
            certSha256.Span,
            hostAuth.PskRootKey,
            hostAuth.PskSalt,
            serverNonce,
            clientNonce,
            kemPk,
            kemSk.ReadOnlySpan,
            kemCt,
            clientHmac,
            out byte[] resultBuf,
            out RemoteSessionKeys? sessionKeys);

        if (!verified || sessionKeys is null)
        {
            await TrySendRejectResultAsync(control, cancellationToken).ConfigureAwait(false);
            throw new UnauthorizedAccessException(AuthFailureMessage);
        }

        try
        {
            await control.SendRawAsync(PacketType.AuthResult, resultBuf, cancellationToken: cancellationToken).ConfigureAwait(false);
            return sessionKeys;
        }
        catch
        {
            sessionKeys.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Convenience/test compatibility overload that derives a transient <see cref="RemoteHostAuthContext"/> per call.
    /// Production hosts MUST use <see cref="CreateHostAuthContext"/> once at startup to prevent per-connection Argon2id DoS.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static async Task<RemoteSessionKeys> PerformServerAuthAsync(
        TcpControlChannel control,
        ReadOnlyMemory<byte> certSha256,
        string psk,
        CancellationToken cancellationToken,
        RemoteAuthOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(psk))
            throw new ArgumentException("PSK must not be empty.", nameof(psk));

        using var hostAuth = RemoteHostAuthContext.Create(psk.AsSpan(), options);
        return await PerformServerAuthAsync(control, certSha256, hostAuth, cancellationToken).ConfigureAwait(false);
    }

    private static bool VerifyAndDeriveServerAuth(
        ReadOnlySpan<byte> certSha256,
        ReadOnlySpan<byte> pskRootKey,
        ReadOnlySpan<byte> pskSalt,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> kemPk,
        ReadOnlySpan<byte> kemSk,
        ReadOnlySpan<byte> kemCt,
        ReadOnlySpan<byte> clientHmac,
        out byte[] resultBuf,
        out RemoteSessionKeys? sessionKeys)
    {
        Span<byte> kemSs = stackalloc byte[KemSharedSecretSize];
        Span<byte> transcriptHash = stackalloc byte[32];
        Span<byte> combinedIkm = stackalloc byte[32];
        Span<byte> clientAuthKey = stackalloc byte[32];
        Span<byte> serverAuthKey = stackalloc byte[32];
        Span<byte> expectedClientHmac = stackalloc byte[HmacSize];
        Span<byte> serverHmac = stackalloc byte[HmacSize];

        resultBuf = Array.Empty<byte>();
        sessionKeys = null;

        try
        {
            try
            {
                HybridKem.MlKem1024Hqc256.Decapsulate(kemSk, kemCt, kemSs);
            }
            catch (CryptographicException)
            {
                return false;
            }

            ComputeTranscriptHash(certSha256, pskSalt, serverNonce, clientNonce, kemPk, kemCt, transcriptHash);
            DeriveHybridIkm(pskRootKey, kemSs, transcriptHash, combinedIkm);
            DeriveAuthKeys(combinedIkm, transcriptHash, clientAuthKey, serverAuthKey);
            ComputeClientTag(clientAuthKey, transcriptHash, expectedClientHmac);

            if (!CryptographicOperations.FixedTimeEquals(expectedClientHmac, clientHmac))
            {
                return false;
            }

            ComputeServerTag(serverAuthKey, transcriptHash, clientHmac, serverHmac);
            resultBuf = BuildResultBytes(accepted: true, serverHmac);
            sessionKeys = DeriveUdpSessionKeysV3(combinedIkm, transcriptHash, certSha256);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kemSs);
            CryptographicOperations.ZeroMemory(transcriptHash);
            CryptographicOperations.ZeroMemory(combinedIkm);
            CryptographicOperations.ZeroMemory(clientAuthKey);
            CryptographicOperations.ZeroMemory(serverAuthKey);
            CryptographicOperations.ZeroMemory(expectedClientHmac);
            CryptographicOperations.ZeroMemory(serverHmac);
        }
    }

    /// <summary>
    /// Performs Protocol v3 mutual authentication on the client inside TLS 1.3 using
    /// ephemeral <see cref="HybridKem.MlKem1024Hqc256"/> encapsulation and RFC 9106 Argon2id PSK derivation.
    /// </summary>
    public static async Task<RemoteSessionKeys> PerformClientAuthAsync(
        TcpControlChannel control,
        ReadOnlyMemory<byte> serverCertSha256,
        string psk,
        CancellationToken cancellationToken,
        RemoteAuthOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(control);
        if (string.IsNullOrWhiteSpace(psk))
            throw new ArgumentException("PSK must not be empty.", nameof(psk));
        if (serverCertSha256.Length != 32)
            throw new ArgumentException("Certificate SHA-256 must be 32 bytes.", nameof(serverCertSha256));

        RemoteAuthOptions opts = options ?? new RemoteAuthOptions();
        opts.Validate();

        var (_, challengeBytes) = await control.ReceiveExactRawAsync(
            PacketType.AuthChallenge,
            AuthChallengeV3Size,
            AuthChallengeV3Size,
            cancellationToken).ConfigureAwait(false);

        ushort chalVersion = BinaryPrimitives.ReadUInt16LittleEndian(challengeBytes.AsSpan(0, 2));
        ushort chalFlags = BinaryPrimitives.ReadUInt16LittleEndian(challengeBytes.AsSpan(2, 2));
        if (chalVersion != AuthProtocolVersion || chalFlags != 0)
        {
            throw new UnauthorizedAccessException(AuthFailureMessage);
        }

        byte[] clientNonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] proofBuf = new byte[AuthProofV3Size];
        using var pskRootKeyMem = new SecureMemory(HmacSize);
        using var kemSsMem = new SecureMemory(KemSharedSecretSize);
        using var combinedIkmMem = new SecureMemory(32);
        using var clientAuthKeyMem = new SecureMemory(32);
        using var serverAuthKeyMem = new SecureMemory(32);
        byte[] transcriptHash = new byte[32];

        try
        {
            ReadOnlySpan<byte> serverNonce = challengeBytes.AsSpan(4, NonceSize);
            ReadOnlySpan<byte> pskSalt = challengeBytes.AsSpan(4 + NonceSize, PskSaltSize);
            ReadOnlySpan<byte> kemPk = challengeBytes.AsSpan(4 + NonceSize + PskSaltSize, KemPublicKeySize);

            DerivePskRootKey(psk.AsSpan(), pskSalt, pskRootKeyMem.Span, opts);

            BinaryPrimitives.WriteUInt16LittleEndian(proofBuf.AsSpan(0, 2), AuthProtocolVersion);
            BinaryPrimitives.WriteUInt16LittleEndian(proofBuf.AsSpan(2, 2), 0);
            clientNonce.CopyTo(proofBuf.AsSpan(4, NonceSize));

            Span<byte> kemCt = proofBuf.AsSpan(4 + NonceSize, KemCiphertextSize);
            Span<byte> clientHmac = proofBuf.AsSpan(4 + NonceSize + KemCiphertextSize, HmacSize);

            try
            {
                HybridKem.MlKem1024Hqc256.Encapsulate(kemPk, kemCt, kemSsMem.Span);
            }
            catch (CryptographicException)
            {
                throw new UnauthorizedAccessException(AuthFailureMessage);
            }

            ComputeTranscriptHash(serverCertSha256.Span, pskSalt, serverNonce, clientNonce, kemPk, kemCt, transcriptHash);
            DeriveHybridIkm(pskRootKeyMem.ReadOnlySpan, kemSsMem.ReadOnlySpan, transcriptHash, combinedIkmMem.Span);
            DeriveAuthKeys(combinedIkmMem.ReadOnlySpan, transcriptHash, clientAuthKeyMem.Span, serverAuthKeyMem.Span);
            ComputeClientTag(clientAuthKeyMem.ReadOnlySpan, transcriptHash, clientHmac);

            await control.SendRawAsync(PacketType.AuthProof, proofBuf, cancellationToken: cancellationToken).ConfigureAwait(false);

            var (_, resultBytes) = await control.ReceiveExactRawAsync(
                PacketType.AuthResult,
                AuthResultV3Size,
                AuthResultV3Size,
                cancellationToken).ConfigureAwait(false);

            ushort resVersion = BinaryPrimitives.ReadUInt16LittleEndian(resultBytes.AsSpan(0, 2));
            byte accepted = resultBytes[2];
            if (resVersion != AuthProtocolVersion || accepted != 1)
            {
                throw new UnauthorizedAccessException(AuthFailureMessage);
            }

            ReadOnlySpan<byte> serverHmac = resultBytes.AsSpan(3, HmacSize);
            Span<byte> expectedServerHmac = stackalloc byte[HmacSize];
            try
            {
                ComputeServerTag(serverAuthKeyMem.ReadOnlySpan, transcriptHash, proofBuf.AsSpan(4 + NonceSize + KemCiphertextSize, HmacSize), expectedServerHmac);
                if (!CryptographicOperations.FixedTimeEquals(expectedServerHmac, serverHmac))
                {
                    throw new UnauthorizedAccessException(AuthFailureMessage);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(expectedServerHmac);
            }

            return DeriveUdpSessionKeysV3(combinedIkmMem.ReadOnlySpan, transcriptHash, serverCertSha256.Span);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(transcriptHash);
        }
    }

    internal static void ComputeTranscriptHash(
        ReadOnlySpan<byte> certSha256,
        ReadOnlySpan<byte> pskSalt,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> kemPk,
        ReadOnlySpan<byte> kemCt,
        Span<byte> destination32)
    {
        Span<byte> verFlags = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(verFlags.Slice(0, 2), AuthProtocolVersion);
        BinaryPrimitives.WriteUInt16LittleEndian(verFlags.Slice(2, 2), 0);

        using var hasher = new Blake3Hasher();
        hasher.Append(TranscriptPrefix);
        hasher.Append(verFlags);
        hasher.Append(certSha256);
        hasher.Append(pskSalt);
        hasher.Append(serverNonce);
        hasher.Append(clientNonce);
        hasher.Append(kemPk);
        hasher.Append(kemCt);
        hasher.Finalize(destination32);
    }

    internal static void DeriveHybridIkm(
        ReadOnlySpan<byte> pskRootKey32,
        ReadOnlySpan<byte> kemSs32,
        ReadOnlySpan<byte> transcriptHash32,
        Span<byte> combinedIkm32)
    {
        Span<byte> input = stackalloc byte[27 + 32 + 32];
        try
        {
            HybridIkmPrefix.CopyTo(input.Slice(0, 27));
            kemSs32.CopyTo(input.Slice(27, 32));
            transcriptHash32.CopyTo(input.Slice(59, 32));
            Blake3Hasher.HashKeyed(input, pskRootKey32, combinedIkm32);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    internal static void DeriveAuthKeys(
        ReadOnlySpan<byte> combinedIkm32,
        ReadOnlySpan<byte> transcriptHash32,
        Span<byte> clientAuthKey32,
        Span<byte> serverAuthKey32)
    {
        HKDF.DeriveKey(HashAlgorithmName.SHA256, combinedIkm32, clientAuthKey32, transcriptHash32, ClientAuthInfo);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, combinedIkm32, serverAuthKey32, transcriptHash32, ServerAuthInfo);
    }

    internal static void ComputeClientTag(
        ReadOnlySpan<byte> clientAuthKey32,
        ReadOnlySpan<byte> transcriptHash32,
        Span<byte> destination32)
    {
        Span<byte> msg = stackalloc byte[6 + 32];
        try
        {
            ClientTagPrefix.CopyTo(msg.Slice(0, 6));
            transcriptHash32.CopyTo(msg.Slice(6, 32));
            HMACSHA256.HashData(clientAuthKey32, msg, destination32);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(msg);
        }
    }

    internal static void ComputeServerTag(
        ReadOnlySpan<byte> serverAuthKey32,
        ReadOnlySpan<byte> transcriptHash32,
        ReadOnlySpan<byte> clientHmac32,
        Span<byte> destination32)
    {
        Span<byte> msg = stackalloc byte[6 + 32 + 32];
        try
        {
            ServerTagPrefix.CopyTo(msg.Slice(0, 6));
            transcriptHash32.CopyTo(msg.Slice(6, 32));
            clientHmac32.CopyTo(msg.Slice(38, 32));
            HMACSHA256.HashData(serverAuthKey32, msg, destination32);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(msg);
        }
    }

    internal static RemoteSessionKeys DeriveUdpSessionKeysV3(
        ReadOnlySpan<byte> combinedIkm32,
        ReadOnlySpan<byte> transcriptHash32,
        ReadOnlySpan<byte> certSha256)
    {
        Span<byte> info = stackalloc byte[26 + certSha256.Length];
        Span<byte> okm = stackalloc byte[AesKeySize + NonceSaltSize];
        try
        {
            UdpKeyInfoPrefix.CopyTo(info.Slice(0, 26));
            certSha256.CopyTo(info.Slice(26));
            HKDF.DeriveKey(HashAlgorithmName.SHA256, combinedIkm32, okm, transcriptHash32, info);
            return new RemoteSessionKeys(okm.Slice(0, AesKeySize), okm.Slice(AesKeySize, NonceSaltSize));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(okm);
        }
    }

    private static byte[] BuildResultBytes(bool accepted, ReadOnlySpan<byte> serverHmac32)
    {
        byte[] buf = new byte[AuthResultV3Size];
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), AuthProtocolVersion);
        buf[2] = accepted ? (byte)1 : (byte)0;
        if (accepted)
        {
            serverHmac32.CopyTo(buf.AsSpan(3, HmacSize));
        }
        return buf;
    }

    private static async Task TrySendRejectResultAsync(TcpControlChannel control, CancellationToken cancellationToken)
    {
        byte[] reject = BuildResultBytes(accepted: false, ReadOnlySpan<byte>.Empty);
        try
        {
            await control.SendRawAsync(PacketType.AuthResult, reject, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[RemoteAuthCrypto] Failed to send AuthResult rejection: {ex.Message}");
        }
    }

    public static int WriteAuthenticatedUdpPunch(
        Span<byte> destination,
        ReadOnlySpan<byte> aesKey32,
        ReadOnlySpan<byte> nonceSalt4,
        long timestampTicks)
    {
        int total = ProtocolConstants.PacketHeaderSize + HmacSize;
        if (destination.Length < total)
        {
            throw new ArgumentException($"Destination too small ({destination.Length} < {total}).", nameof(destination));
        }

        PacketCodec.WriteRawPacket(destination, PacketType.Ping, 0, timestampTicks, ReadOnlySpan<byte>.Empty);
        Span<byte> macInput = stackalloc byte[nonceSalt4.Length + ProtocolConstants.PacketHeaderSize];
        nonceSalt4.CopyTo(macInput);
        destination[..ProtocolConstants.PacketHeaderSize].CopyTo(macInput[nonceSalt4.Length..]);
        HMACSHA256.HashData(aesKey32, macInput, destination.Slice(ProtocolConstants.PacketHeaderSize, HmacSize));
        return total;
    }
}

/// <summary>
/// Self-contained secret storage for saved machine PSKs and host secrets.
/// Uses Windows DPAPI (<c>crypt32.dll</c> via <see cref="LibraryImportAttribute"/>) on Windows,
/// and AES-256-GCM V3 (<c>GLR\x03</c> bound as AAD, atomic <c>0600</c> keyfile) on Linux/macOS
/// with read-only V2 (<c>GLR\x02</c>) backward compatibility.
/// </summary>
public static unsafe partial class RemoteSecretStore
{
    private const string DpapiPrefix = "DPAPI:";
    private const string GcmV2Prefix = "GCM2:";
    private const string GcmV3Prefix = "GCM3:";
    private const int CryptProtectUiForbidden = 0x01;
    private static readonly byte[] MagicHeaderV2 = [(byte)'G', (byte)'L', (byte)'R', 0x02];
    private static readonly byte[] MagicHeaderV3 = [(byte)'G', (byte)'L', (byte)'R', 0x03];
    private static readonly object KeyFileLock = new();

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int CbData;
        public byte* PbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    [SupportedOSPlatform("windows")]
    private static partial bool CryptProtectData(
        DataBlob* pDataIn,
        string? szDataDescr,
        DataBlob* pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        DataBlob* pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    [SupportedOSPlatform("windows")]
    private static partial bool CryptUnprotectData(
        DataBlob* pDataIn,
        nint ppszDataDescr,
        DataBlob* pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        int dwFlags,
        DataBlob* pDataOut);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [SupportedOSPlatform("windows")]
    private static partial nint LocalFree(nint hMem);

    public static string DefaultKeyDirectory
    {
        get
        {
            string baseDir = OperatingSystem.IsWindows()
                ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            if (string.IsNullOrWhiteSpace(baseDir))
            {
                baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            return Path.Combine(baseDir, "Glacier.Remote");
        }
    }

    public static string Encrypt(string plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return "";

        if (OperatingSystem.IsWindows())
        {
            byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
            try
            {
                fixed (byte* pIn = plainBytes)
                {
                    var blobIn = new DataBlob { CbData = plainBytes.Length, PbData = pIn };
                    var blobOut = new DataBlob();
                    try
                    {
                        if (CryptProtectData(&blobIn, "Glacier.Remote.PSK", null, 0, 0, CryptProtectUiForbidden, &blobOut) && blobOut.PbData != null)
                        {
                            byte[] cipher = new byte[blobOut.CbData];
                            new ReadOnlySpan<byte>(blobOut.PbData, blobOut.CbData).CopyTo(cipher);
                            return DpapiPrefix + Convert.ToBase64String(cipher);
                        }
                    }
                    finally
                    {
                        if (blobOut.PbData != null) LocalFree((nint)blobOut.PbData);
                    }
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[RemoteSecretStore] DPAPI CryptProtectData failed ({ex.Message}); falling back to AES-256-GCM V3 keyfile.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plainBytes);
            }
        }

        return EncryptWithKeyFile(plainText, DefaultKeyDirectory);
    }

    public static string Decrypt(string cipherText)
    {
        if (string.IsNullOrWhiteSpace(cipherText)) return "";

        if (OperatingSystem.IsWindows() && cipherText.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            string b64 = cipherText[DpapiPrefix.Length..];
            byte[] cipherBytes = DecodeBase64SecretPayload(b64);
            fixed (byte* pIn = cipherBytes)
            {
                var blobIn = new DataBlob { CbData = cipherBytes.Length, PbData = pIn };
                var blobOut = new DataBlob();
                try
                {
                    if (CryptUnprotectData(&blobIn, 0, null, 0, 0, CryptProtectUiForbidden, &blobOut) && blobOut.PbData != null)
                    {
                        byte[] plain = new byte[blobOut.CbData];
                        try
                        {
                            new ReadOnlySpan<byte>(blobOut.PbData, blobOut.CbData).CopyTo(plain);
                            return Encoding.UTF8.GetString(plain);
                        }
                        finally
                        {
                            CryptographicOperations.ZeroMemory(plain);
                        }
                    }
                }
                finally
                {
                    if (blobOut.PbData != null)
                    {
                        CryptographicOperations.ZeroMemory(new Span<byte>(blobOut.PbData, blobOut.CbData));
                        LocalFree((nint)blobOut.PbData);
                    }
                }
            }

            throw new CryptographicException("DPAPI CryptUnprotectData failed for protected PSK.");
        }

        return DecryptWithKeyFile(cipherText, DefaultKeyDirectory);
    }

    public static string EncryptWithKeyFile(string plainText, string keyDirectory)
    {
        if (string.IsNullOrEmpty(plainText)) return "";
        ArgumentException.ThrowIfNullOrWhiteSpace(keyDirectory);

        byte[]? key = null;
        byte[]? plainBytes = null;
        try
        {
            key = GetOrCreateLocalAesKey(keyDirectory);
            plainBytes = Encoding.UTF8.GetBytes(plainText);

            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] tag = new byte[16];
            byte[] cipherBytes = new byte[plainBytes.Length];

            using (var aesGcm = new AesGcm(key, 16))
            {
                aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag, MagicHeaderV3);
            }

            byte[] output = new byte[MagicHeaderV3.Length + nonce.Length + tag.Length + cipherBytes.Length];
            Buffer.BlockCopy(MagicHeaderV3, 0, output, 0, MagicHeaderV3.Length);
            Buffer.BlockCopy(nonce, 0, output, MagicHeaderV3.Length, nonce.Length);
            Buffer.BlockCopy(tag, 0, output, MagicHeaderV3.Length + nonce.Length, tag.Length);
            Buffer.BlockCopy(cipherBytes, 0, output, MagicHeaderV3.Length + nonce.Length + tag.Length, cipherBytes.Length);
            return GcmV3Prefix + Convert.ToBase64String(output);
        }
        finally
        {
            if (plainBytes is not null) CryptographicOperations.ZeroMemory(plainBytes);
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }

    public static string DecryptWithKeyFile(string cipherText, string keyDirectory)
    {
        if (string.IsNullOrWhiteSpace(cipherText)) return "";
        ArgumentException.ThrowIfNullOrWhiteSpace(keyDirectory);

        bool isV3;
        string payload;
        if (cipherText.StartsWith(GcmV3Prefix, StringComparison.Ordinal))
        {
            isV3 = true;
            payload = cipherText[GcmV3Prefix.Length..];
        }
        else if (cipherText.StartsWith(GcmV2Prefix, StringComparison.Ordinal))
        {
            isV3 = false;
            payload = cipherText[GcmV2Prefix.Length..];
        }
        else
        {
            throw new CryptographicException("Invalid encrypted secret header.");
        }

        byte[] cipherBytes = DecodeBase64SecretPayload(payload);
        byte[] expectedMagic = isV3 ? MagicHeaderV3 : MagicHeaderV2;

        if (cipherBytes.Length < expectedMagic.Length + 12 + 16 ||
            !cipherBytes.AsSpan(0, expectedMagic.Length).SequenceEqual(expectedMagic))
        {
            throw new CryptographicException("Invalid encrypted secret header.");
        }

        byte[]? key = null;
        byte[]? plainBytes = null;
        try
        {
            key = GetOrCreateLocalAesKey(keyDirectory);
            int nonceOffset = expectedMagic.Length;
            int tagOffset = nonceOffset + 12;
            int bodyOffset = tagOffset + 16;
            int bodyLen = cipherBytes.Length - bodyOffset;

            plainBytes = new byte[bodyLen];
            using (var aesGcm = new AesGcm(key, 16))
            {
                aesGcm.Decrypt(
                    cipherBytes.AsSpan(nonceOffset, 12),
                    cipherBytes.AsSpan(bodyOffset, bodyLen),
                    cipherBytes.AsSpan(tagOffset, 16),
                    plainBytes,
                    isV3 ? MagicHeaderV3 : default);
            }

            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            if (plainBytes is not null) CryptographicOperations.ZeroMemory(plainBytes);
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DecodeBase64SecretPayload(string payload)
    {
        try
        {
            return Convert.FromBase64String(payload);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Invalid Base64 encoding in encrypted secret.", ex);
        }
    }

    private static byte[] GetOrCreateLocalAesKey(string keyDirectory)
    {
        string keyPath = Path.Combine(keyDirectory, "local.key");
        lock (KeyFileLock)
        {
            if (File.Exists(keyPath))
            {
                return ReadValidatedLocalKey(keyPath);
            }

            Directory.CreateDirectory(keyDirectory);
            byte[] newKey = RandomNumberGenerator.GetBytes(32);
            string tempPath = Path.Combine(keyDirectory, $"local.key.{Guid.NewGuid():N}.tmp");
            try
            {
                var streamOpts = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None
                };
                if (!OperatingSystem.IsWindows())
                {
                    streamOpts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                using (var fs = File.Open(tempPath, streamOpts))
                {
                    fs.Write(newKey);
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tempPath, keyPath, overwrite: false);
                return newKey;
            }
            catch (IOException) when (File.Exists(keyPath))
            {
                TryDeleteTempFile(tempPath);
                CryptographicOperations.ZeroMemory(newKey);
                return ReadValidatedLocalKey(keyPath);
            }
            catch
            {
                TryDeleteTempFile(tempPath);
                CryptographicOperations.ZeroMemory(newKey);
                throw;
            }
        }
    }

    private static byte[] ReadValidatedLocalKey(string keyPath)
    {
        byte[] existing = File.ReadAllBytes(keyPath);
        if (existing.Length != 32)
        {
            CryptographicOperations.ZeroMemory(existing);
            throw new CryptographicException("Corrupt local keyfile length.");
        }

        return existing;
    }

    private static void TryDeleteTempFile(string tempPath)
    {
        if (File.Exists(tempPath))
        {
            try { File.Delete(tempPath); }
            catch (Exception ex) { Trace.WriteLine($"[RemoteSecretStore] Cleanup temp key failed: {ex.Message}"); }
        }
    }
}
