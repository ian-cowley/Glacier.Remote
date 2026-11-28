using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Glacier.Remote.Protocol.Transport;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.Protocol.Security;

public sealed class RemoteSessionKeys : IDisposable
{
    private readonly byte[] _aesKey;
    private readonly byte[] _nonceSalt;
    private bool _disposed;

    public ReadOnlySpan<byte> AesKey
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _aesKey;
        }
    }

    public ReadOnlySpan<byte> NonceSalt
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _nonceSalt;
        }
    }

    internal RemoteSessionKeys(byte[] aesKey, byte[] nonceSalt)
    {
        _aesKey = aesKey;
        _nonceSalt = nonceSalt;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_aesKey);
        CryptographicOperations.ZeroMemory(_nonceSalt);
    }
}

/// <summary>
/// TLS 1.3 + cert-bound mutual PSK challenge-response + HKDF-SHA256 UDP AEAD key derivation.
/// AOT-compatible with zero external dependencies.
/// </summary>
public static class RemoteAuthCrypto
{
    public const string PskEnvironmentVariable = "GLACIER_REMOTE_PSK";
    public static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(3);

    public const int NonceSize = 32;
    public const int HmacSize = 32;
    public const int AesKeySize = 32;
    public const int NonceSaltSize = 4;
    public const int AeadCounterSize = 8;
    public const int AeadTagSize = 16;

    private static ReadOnlySpan<byte> ClientLabel => "glacier-remote-v2-client"u8;
    private static ReadOnlySpan<byte> ServerLabel => "glacier-remote-v2-server"u8;
    private static ReadOnlySpan<byte> UdpKeyInfoPrefix => "glacier-remote-v2-udp-aead"u8;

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

    public static unsafe RemoteSessionKeys PerformServerAuthSyncForBuffers(
        ReadOnlySpan<byte> pskKey,
        ReadOnlySpan<byte> certSha256,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> receivedClientHmac,
        out byte[] serverHmacOut)
    {
        byte[] expectedClientHmac = new byte[HmacSize];
        ComputeAuthHmac(pskKey, ClientLabel, certSha256, serverNonce, clientNonce, expectedClientHmac);
        if (!CryptographicOperations.FixedTimeEquals(expectedClientHmac, receivedClientHmac))
        {
            CryptographicOperations.ZeroMemory(expectedClientHmac);
            serverHmacOut = [];
            throw new UnauthorizedAccessException("Client PSK authentication failed.");
        }
        CryptographicOperations.ZeroMemory(expectedClientHmac);

        serverHmacOut = new byte[HmacSize];
        ComputeAuthHmac(pskKey, ServerLabel, certSha256, serverNonce, clientNonce, serverHmacOut);
        return DeriveUdpSessionKeys(pskKey, certSha256, serverNonce, clientNonce);
    }

    public static async Task<RemoteSessionKeys> PerformServerAuthAsync(
        TcpControlChannel control,
        ReadOnlyMemory<byte> certSha256,
        string psk,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(control);
        if (string.IsNullOrWhiteSpace(psk)) throw new ArgumentException("PSK must not be empty.", nameof(psk));
        if (certSha256.Length != 32) throw new ArgumentException("Certificate SHA-256 must be 32 bytes.", nameof(certSha256));

        byte[] serverNonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] pskKey = DerivePskRootKey(psk);

        try
        {
            AuthChallengePayload challenge = BuildChallengePayload(serverNonce);
            await control.SendAsync(PacketType.AuthChallenge, challenge, cancellationToken: cancellationToken).ConfigureAwait(false);

            var (_, proof) = await control.ReceiveExactAsync<AuthProofPayload>(
                PacketType.AuthProof,
                cancellationToken).ConfigureAwait(false);

            ExtractProofBytes(in proof, out byte[] clientNonce, out byte[] clientHmac);

            byte[] expectedClientHmac = new byte[HmacSize];
            ComputeAuthHmac(pskKey, ClientLabel, certSha256.Span, serverNonce, clientNonce, expectedClientHmac);
            bool ok = CryptographicOperations.FixedTimeEquals(expectedClientHmac, clientHmac);
            CryptographicOperations.ZeroMemory(expectedClientHmac);

            if (!ok)
            {
                var reject = new AuthResultPayload { Accepted = 0 };
                try
                {
                    await control.SendAsync(PacketType.AuthResult, reject, cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[RemoteAuthCrypto] Failed to send AuthResult rejection: {ex.Message}");
                }
                throw new UnauthorizedAccessException("Client PSK authentication failed.");
            }

            byte[] serverHmac = new byte[HmacSize];
            ComputeAuthHmac(pskKey, ServerLabel, certSha256.Span, serverNonce, clientNonce, serverHmac);
            AuthResultPayload accept = BuildResultPayload(accepted: true, serverHmac);
            await control.SendAsync(PacketType.AuthResult, accept, cancellationToken: cancellationToken).ConfigureAwait(false);

            return DeriveUdpSessionKeys(pskKey, certSha256.Span, serverNonce, clientNonce);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pskKey);
        }
    }

    public static async Task<RemoteSessionKeys> PerformClientAuthAsync(
        TcpControlChannel control,
        ReadOnlyMemory<byte> serverCertSha256,
        string psk,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(control);
        if (string.IsNullOrWhiteSpace(psk)) throw new ArgumentException("PSK must not be empty.", nameof(psk));
        if (serverCertSha256.Length != 32) throw new ArgumentException("Certificate SHA-256 must be 32 bytes.", nameof(serverCertSha256));

        byte[] pskKey = DerivePskRootKey(psk);
        byte[] clientNonce = RandomNumberGenerator.GetBytes(NonceSize);

        try
        {
            var (_, challenge) = await control.ReceiveExactAsync<AuthChallengePayload>(
                PacketType.AuthChallenge,
                cancellationToken).ConfigureAwait(false);

            if (challenge.Version != ProtocolConstants.Version)
            {
                throw new InvalidDataException($"Unsupported auth challenge version {challenge.Version}.");
            }

            byte[] serverNonce = ExtractChallengeNonce(in challenge);
            byte[] clientHmac = new byte[HmacSize];
            ComputeAuthHmac(pskKey, ClientLabel, serverCertSha256.Span, serverNonce, clientNonce, clientHmac);

            AuthProofPayload proof = BuildProofPayload(clientNonce, clientHmac);
            await control.SendAsync(PacketType.AuthProof, proof, cancellationToken: cancellationToken).ConfigureAwait(false);

            var (_, result) = await control.ReceiveExactAsync<AuthResultPayload>(
                PacketType.AuthResult,
                cancellationToken).ConfigureAwait(false);

            if (result.Accepted != 1)
            {
                throw new UnauthorizedAccessException("Host rejected PSK authentication.");
            }

            byte[] serverHmac = ExtractResultHmac(in result);
            byte[] expectedServerHmac = new byte[HmacSize];
            ComputeAuthHmac(pskKey, ServerLabel, serverCertSha256.Span, serverNonce, clientNonce, expectedServerHmac);
            bool serverOk = CryptographicOperations.FixedTimeEquals(expectedServerHmac, serverHmac);
            CryptographicOperations.ZeroMemory(expectedServerHmac);

            if (!serverOk)
            {
                throw new UnauthorizedAccessException("Server authentication proof failed (possible MITM or PSK mismatch).");
            }

            return DeriveUdpSessionKeys(pskKey, serverCertSha256.Span, serverNonce, clientNonce);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pskKey);
        }
    }

    public static byte[] DerivePskRootKey(string psk) => SHA256.HashData(Encoding.UTF8.GetBytes(psk));

    public static void ComputeAuthHmac(
        ReadOnlySpan<byte> pskKey,
        ReadOnlySpan<byte> label,
        ReadOnlySpan<byte> certSha256,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientNonce,
        Span<byte> destination32)
    {
        Span<byte> msg = stackalloc byte[label.Length + certSha256.Length + serverNonce.Length + clientNonce.Length];
        int offset = 0;
        label.CopyTo(msg[offset..]); offset += label.Length;
        certSha256.CopyTo(msg[offset..]); offset += certSha256.Length;
        serverNonce.CopyTo(msg[offset..]); offset += serverNonce.Length;
        clientNonce.CopyTo(msg[offset..]);
        HMACSHA256.HashData(pskKey, msg, destination32);
    }

    public static RemoteSessionKeys DeriveUdpSessionKeys(
        ReadOnlySpan<byte> pskKey,
        ReadOnlySpan<byte> certSha256,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientNonce)
    {
        Span<byte> salt = stackalloc byte[serverNonce.Length + clientNonce.Length];
        serverNonce.CopyTo(salt);
        clientNonce.CopyTo(salt[serverNonce.Length..]);

        Span<byte> info = stackalloc byte[UdpKeyInfoPrefix.Length + certSha256.Length];
        UdpKeyInfoPrefix.CopyTo(info);
        certSha256.CopyTo(info[UdpKeyInfoPrefix.Length..]);

        Span<byte> okm = stackalloc byte[AesKeySize + NonceSaltSize];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, pskKey, okm, salt, info);
            byte[] aesKey = okm[..AesKeySize].ToArray();
            byte[] nonceSalt = okm.Slice(AesKeySize, NonceSaltSize).ToArray();
            return new RemoteSessionKeys(aesKey, nonceSalt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(okm);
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

    private static unsafe AuthChallengePayload BuildChallengePayload(ReadOnlySpan<byte> serverNonce)
    {
        AuthChallengePayload p = new()
        {
            Version = ProtocolConstants.Version,
            Flags = 0
        };
        serverNonce.CopyTo(new Span<byte>(p.ServerNonce, NonceSize));
        return p;
    }

    private static unsafe byte[] ExtractChallengeNonce(in AuthChallengePayload challenge)
    {
        byte[] nonce = new byte[NonceSize];
        fixed (byte* ptr = challenge.ServerNonce)
        {
            new ReadOnlySpan<byte>(ptr, NonceSize).CopyTo(nonce);
        }
        return nonce;
    }

    private static unsafe AuthProofPayload BuildProofPayload(ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> clientHmac)
    {
        AuthProofPayload p = default;
        clientNonce.CopyTo(new Span<byte>(p.ClientNonce, NonceSize));
        clientHmac.CopyTo(new Span<byte>(p.ClientHmac, HmacSize));
        return p;
    }

    private static unsafe void ExtractProofBytes(in AuthProofPayload proof, out byte[] clientNonce, out byte[] clientHmac)
    {
        clientNonce = new byte[NonceSize];
        clientHmac = new byte[HmacSize];
        fixed (byte* nPtr = proof.ClientNonce)
        fixed (byte* hPtr = proof.ClientHmac)
        {
            new ReadOnlySpan<byte>(nPtr, NonceSize).CopyTo(clientNonce);
            new ReadOnlySpan<byte>(hPtr, HmacSize).CopyTo(clientHmac);
        }
    }

    private static unsafe AuthResultPayload BuildResultPayload(bool accepted, ReadOnlySpan<byte> serverHmac)
    {
        AuthResultPayload p = new() { Accepted = accepted ? (byte)1 : (byte)0 };
        serverHmac.CopyTo(new Span<byte>(p.ServerHmac, HmacSize));
        return p;
    }

    private static unsafe byte[] ExtractResultHmac(in AuthResultPayload result)
    {
        byte[] hmac = new byte[HmacSize];
        fixed (byte* ptr = result.ServerHmac)
        {
            new ReadOnlySpan<byte>(ptr, HmacSize).CopyTo(hmac);
        }
        return hmac;
    }
}

/// <summary>
/// Self-contained secret storage for saved machine PSKs and host secrets.
/// Uses Windows DPAPI (<c>crypt32.dll</c> via <see cref="LibraryImportAttribute"/>) on Windows,
/// and AES-256-GCM V2 with a 0600 local keyfile on Linux/macOS.
/// </summary>
public static unsafe partial class RemoteSecretStore
{
    private const string DpapiPrefix = "DPAPI:";
    private const string GcmV2Prefix = "GCM2:";
    private const int CryptProtectUiForbidden = 0x01;
    private static readonly byte[] MagicHeaderV2 = [(byte)'G', (byte)'L', (byte)'R', 0x02];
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
                Trace.WriteLine($"[RemoteSecretStore] DPAPI CryptProtectData failed ({ex.Message}); falling back to AES-256-GCM keyfile.");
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
                    if (blobOut.PbData != null) LocalFree((nint)blobOut.PbData);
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
                aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag);
            }

            byte[] output = new byte[MagicHeaderV2.Length + nonce.Length + tag.Length + cipherBytes.Length];
            Buffer.BlockCopy(MagicHeaderV2, 0, output, 0, MagicHeaderV2.Length);
            Buffer.BlockCopy(nonce, 0, output, MagicHeaderV2.Length, nonce.Length);
            Buffer.BlockCopy(tag, 0, output, MagicHeaderV2.Length + nonce.Length, tag.Length);
            Buffer.BlockCopy(cipherBytes, 0, output, MagicHeaderV2.Length + nonce.Length + tag.Length, cipherBytes.Length);
            return GcmV2Prefix + Convert.ToBase64String(output);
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

        string payload = cipherText.StartsWith(GcmV2Prefix, StringComparison.Ordinal)
            ? cipherText[GcmV2Prefix.Length..]
            : cipherText;

        byte[] cipherBytes = DecodeBase64SecretPayload(payload);
        if (cipherBytes.Length < MagicHeaderV2.Length + 12 + 16 ||
            !cipherBytes.AsSpan(0, MagicHeaderV2.Length).SequenceEqual(MagicHeaderV2))
        {
            throw new CryptographicException("Invalid encrypted secret header.");
        }

        byte[]? key = null;
        byte[]? plainBytes = null;
        try
        {
            key = GetOrCreateLocalAesKey(keyDirectory);
            int nonceOffset = MagicHeaderV2.Length;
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
                    plainBytes);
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
                byte[] existing = File.ReadAllBytes(keyPath);
                if (existing.Length == 32)
                {
                    return existing;
                }
                CryptographicOperations.ZeroMemory(existing);
            }

            Directory.CreateDirectory(keyDirectory);
            byte[] newKey = RandomNumberGenerator.GetBytes(32);
            string tempPath = Path.Combine(keyDirectory, $"local.key.{Guid.NewGuid():N}.tmp");
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    File.WriteAllBytes(tempPath, newKey);
                }
                else
                {
                    using (var fs = File.Open(tempPath, new FileStreamOptions
                    {
                        Mode = FileMode.Create,
                        Access = FileAccess.Write,
                        Share = FileShare.None,
                        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                    }))
                    {
                        fs.Write(newKey);
                    }
                    File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                File.Move(tempPath, keyPath, overwrite: true);
                return newKey;
            }
            catch
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); }
                    catch (Exception ex) { Trace.WriteLine($"[RemoteSecretStore] Cleanup temp key failed: {ex.Message}"); }
                }
                CryptographicOperations.ZeroMemory(newKey);
                throw;
            }
        }
    }
}
