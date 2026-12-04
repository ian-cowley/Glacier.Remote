using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Glacier.Remote.App.Models;
using Glacier.Remote.App.Services;
using Glacier.Remote.Capture.Linux;
using Glacier.Remote.Protocol.Security;
using Glacier.Remote.Protocol.Transport;
using Glacier.Remote.Protocol.Wire;
using Xunit;

namespace Glacier.Remote.Tests;

public sealed class SecurityAndHardeningTests
{
    [Fact]
    public void Host_Help_PrintsPsk_And_StartupWithoutPsk_FailsClosed()
    {
        string hostDll = Path.Combine(AppContext.BaseDirectory, "Glacier.Remote.Host.dll");
        Assert.True(File.Exists(hostDll), $"Expected Host assembly at {hostDll}");

        // 1. --help exits 0 without PSK and exposes --psk
        var helpPsi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        helpPsi.ArgumentList.Add(hostDll);
        helpPsi.ArgumentList.Add("--help");
        helpPsi.Environment[RemoteAuthCrypto.PskEnvironmentVariable] = "";

        using (var p = Process.Start(helpPsi)!)
        {
            string stdout = p.StandardOutput.ReadToEnd();
            Assert.True(p.WaitForExit(10_000));
            Assert.Equal(0, p.ExitCode);
            Assert.Contains("--psk", stdout, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Normal startup without PSK fails closed (exit 1)
        var failPsi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        failPsi.ArgumentList.Add(hostDll);
        failPsi.Environment[RemoteAuthCrypto.PskEnvironmentVariable] = "";

        using (var p = Process.Start(failPsi)!)
        {
            string stderr = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(10_000));
            Assert.Equal(1, p.ExitCode);
            Assert.Contains("PSK", stderr, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Client --help exits 0 and Client without PSK fails closed (exit 1)
        string clientDll = Path.Combine(AppContext.BaseDirectory, "Glacier.Remote.Client.dll");
        Assert.True(File.Exists(clientDll), $"Expected Client assembly at {clientDll}");

        var cliHelpPsi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        cliHelpPsi.ArgumentList.Add(clientDll);
        cliHelpPsi.ArgumentList.Add("--help");
        cliHelpPsi.Environment[RemoteAuthCrypto.PskEnvironmentVariable] = "";

        using (var p = Process.Start(cliHelpPsi)!)
        {
            string stdout = p.StandardOutput.ReadToEnd();
            Assert.True(p.WaitForExit(10_000));
            Assert.Equal(0, p.ExitCode);
            Assert.Contains("--psk", stdout, StringComparison.OrdinalIgnoreCase);
        }

        var cliFailPsi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        cliFailPsi.ArgumentList.Add(clientDll);
        cliFailPsi.Environment[RemoteAuthCrypto.PskEnvironmentVariable] = "";

        using (var p = Process.Start(cliFailPsi)!)
        {
            string stderr = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(10_000));
            Assert.Equal(1, p.ExitCode);
            Assert.Contains("PSK", stderr, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Tls13AndPskMutualAuth_LoopbackRoundtrip_DerivesMatchingAeadKeys()
    {
        const string psk = "glacier-test-psk-2026-lan-secret";
        using X509Certificate2 cert = RemoteAuthCrypto.CreateEphemeralServerCertificate();
        byte[] certSha256 = RemoteAuthCrypto.ComputeCertificateSha256(cert);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = Task.Run(async () =>
        {
            Socket serverSock = await listener.AcceptSocketAsync(cts.Token);
            (SslStream ssl, byte[] hash) = await RemoteAuthCrypto.AuthenticateServerTlsAsync(serverSock, cert, cts.Token);
            Assert.Equal(certSha256, hash);
            await using var ctrl = new TcpControlChannel(ssl, serverSock);
            using RemoteSessionKeys keys = await RemoteAuthCrypto.PerformServerAuthAsync(ctrl, hash, psk, cts.Token);
            var (_, req) = await ctrl.ReceiveExactAsync<HandshakeRequestPayload>(PacketType.HandshakeRequest, cts.Token);
            Assert.Equal((ushort)55123, req.ClientUdpPort);
            return (keys.AesKey.ToArray(), keys.NonceSalt.ToArray());
        }, cts.Token);

        var clientSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await clientSock.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        (SslStream clientSsl, byte[] rxCertHash) = await RemoteAuthCrypto.AuthenticateClientTlsAsync(clientSock, cts.Token);
        Assert.Equal(certSha256, rxCertHash);

        await using var clientCtrl = new TcpControlChannel(clientSsl, clientSock);
        using RemoteSessionKeys clientKeys = await RemoteAuthCrypto.PerformClientAuthAsync(clientCtrl, rxCertHash, psk, cts.Token);
        await clientCtrl.SendAsync(PacketType.HandshakeRequest, new HandshakeRequestPayload
        {
            Version = ProtocolConstants.Version,
            ClientUdpPort = 55123,
            PreferredCodec = VideoCodecId.SimdXorLz4,
            MaxDatagramBytes = ProtocolConstants.MaxUdpDatagramBytes
        }, cancellationToken: cts.Token);

        var (serverAes, serverSalt) = await serverTask;
        Assert.Equal(serverAes, clientKeys.AesKey.ToArray());
        Assert.Equal(serverSalt, clientKeys.NonceSalt.ToArray());
    }

    [Fact]
    public async Task Tls13AndPskMutualAuth_WrongPsk_And_SpoofedCert_AreRejected()
    {
        using X509Certificate2 cert = RemoteAuthCrypto.CreateEphemeralServerCertificate();
        byte[] certSha256 = RemoteAuthCrypto.ComputeCertificateSha256(cert);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 1. Wrong PSK rejected on both sides
        var srvWrong = Task.Run(async () =>
        {
            Socket s = await listener.AcceptSocketAsync(cts.Token);
            (SslStream ssl, byte[] hash) = await RemoteAuthCrypto.AuthenticateServerTlsAsync(s, cert, cts.Token);
            await using var ctrl = new TcpControlChannel(ssl, s);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                RemoteAuthCrypto.PerformServerAuthAsync(ctrl, hash, "server-secret", cts.Token));
        }, cts.Token);

        var cliWrong = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await cliWrong.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        (SslStream cSsl, byte[] rxHash) = await RemoteAuthCrypto.AuthenticateClientTlsAsync(cliWrong, cts.Token);
        await using (var cCtrl = new TcpControlChannel(cSsl, cliWrong))
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                RemoteAuthCrypto.PerformClientAuthAsync(cCtrl, rxHash, "wrong-client-secret", cts.Token));
        }
        await srvWrong;

        // 2. Spoofed server cert SHA-256 (MITM binding mismatch) rejected
        var srvSpoof = Task.Run(async () =>
        {
            Socket s = await listener.AcceptSocketAsync(cts.Token);
            (SslStream ssl, byte[] hash) = await RemoteAuthCrypto.AuthenticateServerTlsAsync(s, cert, cts.Token);
            await using var ctrl = new TcpControlChannel(ssl, s);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                RemoteAuthCrypto.PerformServerAuthAsync(ctrl, hash, "shared-secret", cts.Token));
        }, cts.Token);

        var cliSpoof = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await cliSpoof.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        (SslStream cSsl2, byte[] _) = await RemoteAuthCrypto.AuthenticateClientTlsAsync(cliSpoof, cts.Token);
        byte[] fakeCertHash = new byte[32];
        RandomNumberGenerator.Fill(fakeCertHash);
        await using (var cCtrl2 = new TcpControlChannel(cSsl2, cliSpoof))
        {
            await Assert.ThrowsAnyAsync<Exception>(() =>
                RemoteAuthCrypto.PerformClientAuthAsync(cCtrl2, fakeCertHash, "shared-secret", cts.Token));
        }
        await srvSpoof;
    }

    [Fact]
    public async Task HandshakeTimeout_SilentClient_AbortsPromptly()
    {
        using X509Certificate2 cert = RemoteAuthCrypto.CreateEphemeralServerCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        using var silentClient = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var acceptTask = listener.AcceptSocketAsync();
        await silentClient.ConnectAsync(IPAddress.Loopback, port);
        Socket serverSocket = await acceptTask;

        var sw = Stopwatch.StartNew();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
        using var abortReg = timeoutCts.Token.Register(static s =>
        {
            try { ((Socket)s!).Dispose(); }
            catch (ObjectDisposedException) { }
        }, serverSocket);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            RemoteAuthCrypto.AuthenticateServerTlsAsync(serverSocket, cert, timeoutCts.Token));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected prompt abort on silent socket, took {sw.Elapsed}");
    }

    [Fact]
    public void UdpAead_EncryptsDecrypts_RejectsTamperPlaintextAndReplay()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] salt = RandomNumberGenerator.GetBytes(4);

        using var slicer = new UdpVideoSlicer(key, salt, maxDatagramBytes: 512);
        using var reassembler = new UdpFrameReassembler(slotCount: 4, maxDatagramBytes: 512);
        reassembler.ConfigureAead(key, salt);

        byte[] payload = new byte[1800];
        Random.Shared.NextBytes(payload);

        var datagrams = new List<byte[]>();
        int count = slicer.SliceFrame(
            frameId: 10,
            payload,
            width: 640,
            height: 360,
            VideoFrameFlags.KeyFrame | VideoFrameFlags.Lz4Compressed,
            VideoCodecId.SimdXorLz4,
            timestampTicks: 999,
            dg => datagrams.Add(dg.ToArray()));
        Assert.True(count >= 4);

        // 1. Plaintext VideoSlice must be rejected fail-closed when AEAD is configured
        var plainSlicer = new UdpVideoSlicer(maxDatagramBytes: 512);
        byte[]? plainDg = null;
        plainSlicer.SliceFrame(1, [1, 2, 3, 4], 64, 64, VideoFrameFlags.KeyFrame, VideoCodecId.SimdXorLz4, 1, dg => plainDg = dg.ToArray());
        Assert.NotNull(plainDg);
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(plainDg, out _));

        // 2. Tampering ciphertext or AAD header must be rejected AND must not advance replay window
        byte[] tamperedCipher = datagrams[0].ToArray();
        tamperedCipher[^5] ^= 0xFF;
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(tamperedCipher, out _));

        byte[] tamperedHeader = datagrams[0].ToArray();
        tamperedHeader[4] ^= 0x01; // SequenceNumber inside PacketHeader AAD
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(tamperedHeader, out _));

        // 3. Original untampered slices still succeed out-of-order (proves tamper did not poison replay window!)
        byte[]? reassembled = null;
        for (int i = datagrams.Count - 1; i >= 0; i--)
        {
            if (reassembler.ProcessDatagram(datagrams[i], out var frame) == ReassembleStatus.FrameComplete)
            {
                reassembled = frame.Payload.ToArray();
            }
        }
        Assert.Equal(payload, reassembled);

        // 4. Replaying an already-accepted datagram must be rejected by anti-replay window
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(datagrams[0], out _));
    }

    [Fact]
    public void RemoteSecretStore_RoundTripsKeyFileEncryption_And_RejectsTamper()
    {
        string tempDir = Path.Combine(AppContext.BaseDirectory, $"glacier-secret-test-{Guid.NewGuid():N}");
        try
        {
            const string secret = "p@ssw0rd-with-unicode-★-and-spaces";
            string cipher = RemoteSecretStore.EncryptWithKeyFile(secret, tempDir);
            Assert.DoesNotContain(secret, cipher, StringComparison.Ordinal);
            Assert.Equal(secret, RemoteSecretStore.DecryptWithKeyFile(cipher, tempDir));

            // Empty secret roundtrips cleanly as empty string
            Assert.Equal("", RemoteSecretStore.EncryptWithKeyFile("", tempDir));
            Assert.Equal("", RemoteSecretStore.DecryptWithKeyFile("", tempDir));
            Assert.Equal("", RemoteSecretStore.Encrypt(""));
            Assert.Equal("", RemoteSecretStore.Decrypt(""));

            // Platform-native Encrypt/Decrypt roundtrip (DPAPI on Windows, keyfile on Linux)
            string nativeCipher = RemoteSecretStore.Encrypt(secret);
            Assert.Equal(secret, RemoteSecretStore.Decrypt(nativeCipher));

            // Deterministic decoded-byte tampering across header magic, nonce, GCM tag, and ciphertext tail
            const string gcmPrefix = "GCM3:";
            Assert.StartsWith(gcmPrefix, cipher, StringComparison.Ordinal);
            byte[] raw = Convert.FromBase64String(cipher[gcmPrefix.Length..]);
            Assert.Equal((byte)'G', raw[0]);
            Assert.Equal((byte)'L', raw[1]);
            Assert.Equal((byte)'R', raw[2]);
            Assert.Equal(0x03, raw[3]);

            int[] tamperOffsets = [0, 3, 4, 16, raw.Length - 1];
            foreach (int offset in tamperOffsets)
            {
                byte[] mutated = (byte[])raw.Clone();
                mutated[offset] ^= 0x01;
                string tamperedCipher = gcmPrefix + Convert.ToBase64String(mutated);
                Assert.ThrowsAny<CryptographicException>(() =>
                    RemoteSecretStore.DecryptWithKeyFile(tamperedCipher, tempDir));
            }

            // Read-only V2 ("GCM2:" / "GLR\x02") backward compatibility
            byte[] key = File.ReadAllBytes(Path.Combine(tempDir, "local.key"));
            byte[] v2Nonce = RandomNumberGenerator.GetBytes(12);
            byte[] v2Tag = new byte[16];
            byte[] v2Plain = Encoding.UTF8.GetBytes(secret);
            byte[] v2Ct = new byte[v2Plain.Length];
            using (var aes = new AesGcm(key, 16))
            {
                aes.Encrypt(v2Nonce, v2Plain, v2Ct, v2Tag);
            }
            byte[] v2Blob = [.. new byte[] { (byte)'G', (byte)'L', (byte)'R', 0x02 }, .. v2Nonce, .. v2Tag, .. v2Ct];
            string v2Cipher = "GCM2:" + Convert.ToBase64String(v2Blob);
            Assert.Equal(secret, RemoteSecretStore.DecryptWithKeyFile(v2Cipher, tempDir));

            // Prefixless Base64 and mismatched prefix/magic fail closed
            Assert.ThrowsAny<CryptographicException>(() =>
                RemoteSecretStore.DecryptWithKeyFile(Convert.ToBase64String(raw), tempDir));
            Assert.ThrowsAny<CryptographicException>(() =>
                RemoteSecretStore.DecryptWithKeyFile("GCM2:" + Convert.ToBase64String(raw), tempDir));

            // Truncated payload and invalid Base64 both fail closed with CryptographicException
            Assert.ThrowsAny<CryptographicException>(() =>
                RemoteSecretStore.DecryptWithKeyFile(gcmPrefix + Convert.ToBase64String(raw[..16]), tempDir));
            Assert.ThrowsAny<CryptographicException>(() =>
                RemoteSecretStore.DecryptWithKeyFile(gcmPrefix + "!!!invalid-base64!!!", tempDir));

            // Corrupt local.key length is rejected rather than silently overwritten
            File.WriteAllBytes(Path.Combine(tempDir, "local.key"), new byte[16]);
            Assert.ThrowsAny<CryptographicException>(() =>
                RemoteSecretStore.DecryptWithKeyFile(cipher, tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task RemoteSecretStore_Dpapi_RejectsTamperedBlobPromptlyWithoutUiHang()
    {
        if (!OperatingSystem.IsWindows()) return;

        const string secret = "p@ssw0rd-with-unicode-★-and-spaces";
        const string dpapiPrefix = "DPAPI:";
        string nativeCipher = RemoteSecretStore.Encrypt(secret);
        Assert.StartsWith(dpapiPrefix, nativeCipher, StringComparison.Ordinal);

        byte[] dpRaw = Convert.FromBase64String(nativeCipher[dpapiPrefix.Length..]);
        Assert.True(dpRaw.Length > 40);

        byte[] mutatedFlags = (byte[])dpRaw.Clone();
        mutatedFlags[40] ^= 0x01; // DPAPI dwFlags header field
        string tamperedFlagsCipher = dpapiPrefix + Convert.ToBase64String(mutatedFlags);

        byte[] mutatedTail = (byte[])dpRaw.Clone();
        mutatedTail[^1] ^= 0x01; // DPAPI ciphertext tail
        string tamperedTailCipher = dpapiPrefix + Convert.ToBase64String(mutatedTail);

        byte[] mutatedBoth = (byte[])dpRaw.Clone();
        mutatedBoth[40] ^= 0x01;
        mutatedBoth[^1] ^= 0x01;
        string tamperedBothCipher = dpapiPrefix + Convert.ToBase64String(mutatedBoth);

        foreach (string tamperedCipher in new[] { tamperedFlagsCipher, tamperedTailCipher, tamperedBothCipher })
        {
            var sw = Stopwatch.StartNew();
            await Task.Run(() =>
                Assert.ThrowsAny<CryptographicException>(() => RemoteSecretStore.Decrypt(tamperedCipher)))
                .WaitAsync(TimeSpan.FromSeconds(5));
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"DPAPI tamper decryption took too long: {sw.Elapsed}");
        }
    }

    [Fact]
    public async Task DoubleBufferedFrameSwap_ConcurrentProducerConsumer_NeverTears()
    {
        const int frameBytes = 16 * 1024;
        var swap = new DoubleBufferedFrameSwap(frameBytes);
        var errors = new List<string>();
        using var done = new ManualResetEventSlim(false);

        var producer = Task.Run(() =>
        {
            byte[] buf = new byte[frameBytes];
            for (int iter = 1; iter <= 300; iter++)
            {
                byte marker = (byte)((iter % 250) + 1);
                Array.Fill(buf, marker);
                swap.PublishFrame(buf);
            }
            done.Set();
        });

        int consumedCount = 0;
        while (!done.IsSet || consumedCount == 0)
        {
            swap.ConsumeLatest(front =>
            {
                byte expected = front[0];
                for (int i = 1; i < front.Length; i++)
                {
                    if (front[i] != expected)
                    {
                        errors.Add($"Torn frame at byte {i}: expected 0x{expected:X2}, got 0x{front[i]:X2}");
                        break;
                    }
                }
                consumedCount++;
            });
            await Task.Yield();
        }

        await producer;
        Assert.Empty(errors);
        Assert.True(consumedCount > 0);
    }

    [Fact]
    public async Task DoubleBufferedFrameSwap_20kDispatcherPattern_VariableSizes_NoTornNoZeroNoRegression()
    {
        int[] sizes = [4096, 16384, 65536, 8192, 131072];
        var swap = new DoubleBufferedFrameSwap(sizes[0]);
        using var uiQueue = new BlockingCollection<int>();

        int consumed = 0;
        int torn = 0;
        int zeroFrames = 0;
        int regressions = 0;
        int lastIter = 0;

        var consumer = Task.Run(() =>
        {
            foreach (int _ in uiQueue.GetConsumingEnumerable())
            {
                swap.ConsumeLatest(front =>
                {
                    consumed++;
                    int headIter = BitConverter.ToInt32(front.Slice(0, 4));
                    int tailIter = BitConverter.ToInt32(front.Slice(front.Length - 4, 4));
                    if (headIter == 0)
                    {
                        zeroFrames++;
                        return;
                    }

                    int expectedSize = sizes[(headIter - 1) % sizes.Length];
                    byte expectedFill = (byte)((headIter % 250) + 1);
                    if (headIter != tailIter || front.Length != expectedSize || front[4] != expectedFill || front[^5] != expectedFill)
                    {
                        torn++;
                    }

                    if (headIter <= lastIter)
                    {
                        regressions++;
                    }
                    lastIter = headIter;
                });
            }
        });

        var producer = Task.Run(() =>
        {
            byte[] buf = new byte[sizes.Max()];
            for (int iter = 1; iter <= 20_000; iter++)
            {
                int size = sizes[(iter - 1) % sizes.Length];
                if (iter % 1000 == 0)
                {
                    swap.Resize(size);
                }

                byte fill = (byte)((iter % 250) + 1);
                buf.AsSpan(0, size).Fill(fill);
                BitConverter.TryWriteBytes(buf.AsSpan(0, 4), iter);
                BitConverter.TryWriteBytes(buf.AsSpan(size - 4, 4), iter);

                if (swap.PublishFrame(buf.AsSpan(0, size)))
                {
                    uiQueue.Add(1);
                }
            }
            uiQueue.CompleteAdding();
        });

        await Task.WhenAll(producer, consumer);

        Assert.True(consumed > 0);
        Assert.Equal(0, torn);
        Assert.Equal(0, zeroFrames);
        Assert.Equal(0, regressions);
        Assert.Equal(20_000, lastIter);
        Assert.False(swap.ConsumeLatest(_ => { }));
    }

    [Fact]
    public void X11ShmScreenCapture_ShmPermissions_IsOwnerReadWrite0600()
    {
#pragma warning disable CA1416 // Inspecting compile-time SHM permission constant on Windows build host
        Assert.Equal(0x180, X11ShmScreenCapture.ShmPermissions);
#pragma warning restore CA1416
    }

    [Fact]
    public void HostServiceManager_ArgBuilders_UseDiscreteArgumentsAndPskFile()
    {
        string exeWithSpaces = @"C:\Program Files\Glacier Remote\Glacier.Remote.Host.exe";
        string pskFileWithSpaces = @"C:\Users\Test User\AppData\Roaming\Glacier.Remote\host.psk";

        IReadOnlyList<string> args = HostServiceManager.BuildWindowsSchtasksCreateArgs(
            "GlacierRemoteHost",
            exeWithSpaces,
            fps: 60,
            bitrateMbps: 16,
            pskFileWithSpaces);

        Assert.Equal(["/Create", "/F", "/SC", "ONLOGON", "/TN", "GlacierRemoteHost", "/TR"], args.Take(7).ToArray());
        Assert.Contains("--psk-file", args[7], StringComparison.Ordinal);
        Assert.DoesNotContain("--psk ", args[7], StringComparison.Ordinal);
        Assert.Contains(exeWithSpaces, args[7], StringComparison.Ordinal);

        string unit = HostServiceManager.BuildLinuxSystemdUnitContent(
            "/opt/glacier/Glacier.Remote.Host",
            60,
            6,
            "/home/user/.config/Glacier.Remote/host.psk");
        Assert.Contains(
            "ExecStart=\"/opt/glacier/Glacier.Remote.Host\" --fps 60 --bitrate 6 --psk-file \"/home/user/.config/Glacier.Remote/host.psk\"",
            unit,
            StringComparison.Ordinal);
        Assert.DoesNotContain("--psk ", unit, StringComparison.Ordinal);

        string unitWithSpaces = HostServiceManager.BuildLinuxSystemdUnitContent(
            "/opt/Glacier Remote/Glacier.Remote.Host",
            60,
            6,
            "/home/john doe/.config/Glacier.Remote/host.psk");
        Assert.Contains(
            "ExecStart=\"/opt/Glacier Remote/Glacier.Remote.Host\" --fps 60 --bitrate 6 --psk-file \"/home/john doe/.config/Glacier.Remote/host.psk\"",
            unitWithSpaces,
            StringComparison.Ordinal);

        string unitWithQuotes = HostServiceManager.BuildLinuxSystemdUnitContent(
            "/opt/glacier\"v2/Glacier.Remote.Host",
            60,
            6,
            "/home/user\\dir/host\"1.psk");
        Assert.Contains(
            "ExecStart=\"/opt/glacier\\\"v2/Glacier.Remote.Host\" --fps 60 --bitrate 6 --psk-file \"/home/user\\\\dir/host\\\"1.psk\"",
            unitWithQuotes,
            StringComparison.Ordinal);

        string unitWithSpecifiersAndEnv = HostServiceManager.BuildLinuxSystemdUnitContent(
            "/opt/Glacier$Remote/100%/Glacier.Remote.Host",
            60,
            6,
            "/home/$USER/%u/host.psk");
        Assert.Contains(
            "ExecStart=\"/opt/Glacier$$Remote/100%%/Glacier.Remote.Host\" --fps 60 --bitrate 6 --psk-file \"/home/$$USER/%%u/host.psk\"",
            unitWithSpecifiersAndEnv,
            StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => HostServiceManager.BuildLinuxSystemdUnitContent(
            "/opt/glacier/Glacier.Remote.Host\nExecStartPre=/bin/evil", 60, 6, "/home/user/host.psk"));
        Assert.Throws<ArgumentException>(() => HostServiceManager.BuildLinuxSystemdUnitContent(
            "/opt/glacier/Glacier.Remote.Host", 60, 6, "/home/user/host\r.psk"));
        Assert.Throws<ArgumentException>(() => HostServiceManager.BuildLinuxSystemdUnitContent(
            "/opt/glacier/Glacier.Remote.Host\0", 60, 6, "/home/user/host.psk"));
        Assert.Throws<ArgumentException>(() => HostServiceManager.BuildLinuxSystemdUnitContent(
            "   ", 60, 6, "/home/user/host.psk"));
    }

    [Fact]
    public void UdpFrameReassembler_RejectsTruncatedSlices_AndMismatchedSlotHeaders()
    {
        using var reassembler = new UdpFrameReassembler(slotCount: 4, maxDatagramBytes: 512);
        int pktHdrSize = Unsafe.SizeOf<PacketHeader>();
        int sliceHdrSize = Unsafe.SizeOf<VideoSliceHeader>();

        // 1. Truncated single-packet slice (TotalPayloadBytes = 100, chunkLen = 50) must be ignored
        byte[] truncatedSingle = new byte[pktHdrSize + sliceHdrSize + 50];
        MemoryMarshal.Write(truncatedSingle.AsSpan(0), new PacketHeader
        {
            Magic = ProtocolConstants.Magic,
            Type = PacketType.VideoSlice,
            SequenceNumber = 1,
            PayloadLength = (ushort)(sliceHdrSize + 50),
            TimestampTicks = 10
        });
        MemoryMarshal.Write(truncatedSingle.AsSpan(pktHdrSize), new VideoSliceHeader
        {
            FrameId = 1,
            PacketIndex = 0,
            TotalPackets = 1,
            TotalPayloadBytes = 100,
            Width = 320,
            Height = 180,
            Flags = VideoFrameFlags.KeyFrame,
            Codec = VideoCodecId.SimdXorLz4
        });
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(truncatedSingle, out _));

        // 2. Truncated non-last slice (PacketIndex = 0 of 2, chunkLen < maxSlicePayloadBytes) must be ignored
        byte[] truncatedMiddle = new byte[pktHdrSize + sliceHdrSize + 100];
        MemoryMarshal.Write(truncatedMiddle.AsSpan(0), new PacketHeader
        {
            Magic = ProtocolConstants.Magic,
            Type = PacketType.VideoSlice,
            SequenceNumber = 2,
            PayloadLength = (ushort)(sliceHdrSize + 100),
            TimestampTicks = 20
        });
        MemoryMarshal.Write(truncatedMiddle.AsSpan(pktHdrSize), new VideoSliceHeader
        {
            FrameId = 2,
            PacketIndex = 0,
            TotalPackets = 2,
            TotalPayloadBytes = 600,
            Width = 320,
            Height = 180,
            Flags = VideoFrameFlags.KeyFrame,
            Codec = VideoCodecId.SimdXorLz4
        });
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(truncatedMiddle, out _));

        // 3. Mismatched slot headers for an existing active FrameId must be ignored without corrupting the frame
        var slicer = new UdpVideoSlicer(maxDatagramBytes: 512);
        byte[] validPayload = new byte[700];
        Random.Shared.NextBytes(validPayload);
        var slices = new List<byte[]>();
        slicer.SliceFrame(10, validPayload, 320, 180, VideoFrameFlags.KeyFrame, VideoCodecId.SimdXorLz4, 30, dg => slices.Add(dg.ToArray()));
        Assert.Equal(2, slices.Count);

        Assert.Equal(ReassembleStatus.Pending, reassembler.ProcessDatagram(slices[0], out _));

        // Forge packet 1 of FrameId 10 with mismatched TotalPackets / TotalPayloadBytes
        byte[] forged = new byte[pktHdrSize + sliceHdrSize + 50];
        MemoryMarshal.Write(forged.AsSpan(0), new PacketHeader
        {
            Magic = ProtocolConstants.Magic,
            Type = PacketType.VideoSlice,
            SequenceNumber = 99,
            PayloadLength = (ushort)(sliceHdrSize + 50),
            TimestampTicks = 31
        });
        MemoryMarshal.Write(forged.AsSpan(pktHdrSize), new VideoSliceHeader
        {
            FrameId = 10,
            PacketIndex = 1,
            TotalPackets = 3,
            TotalPayloadBytes = 1050,
            Width = 320,
            Height = 180,
            Flags = VideoFrameFlags.KeyFrame,
            Codec = VideoCodecId.SimdXorLz4
        });
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(forged, out _));

        // Legitimate second slice still completes cleanly with intact payload
        Assert.Equal(ReassembleStatus.FrameComplete, reassembler.ProcessDatagram(slices[1], out var completed));
        Assert.Equal(validPayload, completed.Payload.ToArray());
    }

    [Fact]
    public void MachineStore_EncryptsPskAtRest_And_BacksUpCorruptJson()
    {
        string tempDir = Path.Combine(AppContext.BaseDirectory, $"glacier-store-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string jsonPath = Path.Combine(tempDir, "machines.json");
            var entry = new MachineEntry
            {
                Name = "Lab Linux",
                Host = "192.168.1.55",
                Port = 47891,
                Platform = "Linux",
                Psk = "super-secret-lan-key"
            };
            Assert.False(string.IsNullOrWhiteSpace(entry.EncryptedPsk));
            Assert.DoesNotContain("super-secret-lan-key", entry.EncryptedPsk, StringComparison.Ordinal);

            MachineStore.SaveToPath(jsonPath, [entry]);
            string rawJson = File.ReadAllText(jsonPath);
            Assert.DoesNotContain("super-secret-lan-key", rawJson, StringComparison.Ordinal);

            List<MachineEntry> loaded = MachineStore.LoadFromPath(jsonPath);
            Assert.Single(loaded);
            Assert.Equal("super-secret-lan-key", loaded[0].Psk);
            Assert.Null(MachineStore.LastLoadError);

            // Corrupt JSON triggers backup + LastLoadError instead of silent data loss
            File.WriteAllText(jsonPath, "{ invalid json !!!");
            List<MachineEntry> corruptLoaded = MachineStore.LoadFromPath(jsonPath);
            Assert.Empty(corruptLoaded);
            Assert.NotNull(MachineStore.LastLoadError);
            Assert.NotEmpty(Directory.GetFiles(tempDir, "machines.json.corrupt.*"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void CaptureLinux_ContainsZeroExternalInterpreterSubprocesses_And_DeadStubRemoved()
    {
        string? repoRemoteDir = FindGlacierRemoteRoot();
        if (repoRemoteDir is null) return;

        string captureLinuxDir = Path.Combine(repoRemoteDir, "src", "Glacier.Remote.Capture.Linux");
        Assert.False(File.Exists(Path.Combine(captureLinuxDir, "PipeWireCaptureStub.cs")));

        string forbiddenInterpreter = string.Concat("py", "thon");
        string forbiddenGstCli = string.Concat("gst-", "launch-1.0");
        string forbiddenDllImport = string.Concat("[Dll", "Import");

        foreach (string file in Directory.EnumerateFiles(captureLinuxDir, "*.cs", SearchOption.AllDirectories))
        {
            string text = File.ReadAllText(file);
            Assert.DoesNotContain(forbiddenInterpreter, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(forbiddenGstCli, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(forbiddenDllImport, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ProtocolV3_Argon2idProductionFloor_EnforcedAndSalted()
    {
        const string psk = "glacier-remote-v3-argon2id-test";
        byte[] salt1 = RandomNumberGenerator.GetBytes(RemoteAuthCrypto.PskSaltSize);
        byte[] salt2 = RandomNumberGenerator.GetBytes(RemoteAuthCrypto.PskSaltSize);

        byte[] k1 = RemoteAuthCrypto.DerivePskRootKey(psk, salt1);
        byte[] k1Again = RemoteAuthCrypto.DerivePskRootKey(psk, salt1);
        byte[] k2 = RemoteAuthCrypto.DerivePskRootKey(psk, salt2);
        byte[] kDefault = RemoteAuthCrypto.DerivePskRootKey(psk);

        Assert.Equal(32, k1.Length);
        Assert.Equal(k1, k1Again);
        Assert.NotEqual(k1, k2);
        Assert.NotEqual(k1, kDefault);

        // Weak Argon2id parameters rejected by default
        var weakOpts = new RemoteAuthOptions { Argon2idIterations = 1, Argon2idMemoryKb = 64, Argon2idParallelism = 1 };
        Assert.Throws<ArgumentOutOfRangeException>(() => RemoteAuthCrypto.DerivePskRootKey(psk, salt1, weakOpts));

        // Explicit test-only opt-in succeeds
        weakOpts.AllowUnsafeWeakArgon2idForTesting = true;
        byte[] weakKey = RemoteAuthCrypto.DerivePskRootKey(psk, salt1, weakOpts);
        Assert.Equal(32, weakKey.Length);
        Assert.NotEqual(k1, weakKey);
    }

    [Fact]
    public async Task ProtocolV3_DowngradeToV1OrV2_And_BadFlags_AreRejected()
    {
        using X509Certificate2 cert = RemoteAuthCrypto.CreateEphemeralServerCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // 1. Rogue server sends legacy v2 36-byte AuthChallenge -> rejected immediately by ReceiveExactRawAsync
        var srvTask = Task.Run(async () =>
        {
            Socket s = await listener.AcceptSocketAsync(cts.Token);
            (SslStream ssl, _) = await RemoteAuthCrypto.AuthenticateServerTlsAsync(s, cert, cts.Token);
            await using var ctrl = new TcpControlChannel(ssl, s);
            byte[] legacyChallenge = new byte[36];
            BinaryPrimitives.WriteUInt16LittleEndian(legacyChallenge.AsSpan(0, 2), 1);
            await ctrl.SendRawAsync(PacketType.AuthChallenge, legacyChallenge, cancellationToken: cts.Token);
        }, cts.Token);

        var cliSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await cliSock.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        (SslStream cSsl, byte[] rxHash) = await RemoteAuthCrypto.AuthenticateClientTlsAsync(cliSock, cts.Token);
        await using (var cCtrl = new TcpControlChannel(cSsl, cliSock))
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                RemoteAuthCrypto.PerformClientAuthAsync(cCtrl, rxHash, "shared-secret", cts.Token));
        }
        await srvTask;

        // 2. Rogue server sends v3-sized AuthChallenge with Version=2 (or non-zero Flags) -> rejected
        var srvDowngrade = Task.Run(async () =>
        {
            Socket s = await listener.AcceptSocketAsync(cts.Token);
            (SslStream ssl, _) = await RemoteAuthCrypto.AuthenticateServerTlsAsync(s, cert, cts.Token);
            await using var ctrl = new TcpControlChannel(ssl, s);
            byte[] fakeChallenge = new byte[RemoteAuthCrypto.AuthChallengeV3Size];
            BinaryPrimitives.WriteUInt16LittleEndian(fakeChallenge.AsSpan(0, 2), 2);
            await ctrl.SendRawAsync(PacketType.AuthChallenge, fakeChallenge, cancellationToken: cts.Token);
        }, cts.Token);

        var cliSock2 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await cliSock2.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        (SslStream cSsl2, byte[] rxHash2) = await RemoteAuthCrypto.AuthenticateClientTlsAsync(cliSock2, cts.Token);
        await using (var cCtrl2 = new TcpControlChannel(cSsl2, cliSock2))
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                RemoteAuthCrypto.PerformClientAuthAsync(cCtrl2, rxHash2, "shared-secret", cts.Token));
        }
        await srvDowngrade;
    }

    [Fact]
    public async Task ProtocolV3_RemoteHostAuthContext_ReuseAcrossMultipleSessions()
    {
        const string psk = "host-boot-precomputed-argon2id-psk";
        using RemoteHostAuthContext hostAuth = RemoteAuthCrypto.CreateHostAuthContext(psk);
        using X509Certificate2 cert = RemoteAuthCrypto.CreateEphemeralServerCertificate();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        byte[]? firstAesKey = null;
        for (int i = 0; i < 2; i++)
        {
            var srvTask = Task.Run(async () =>
            {
                Socket s = await listener.AcceptSocketAsync(cts.Token);
                (SslStream ssl, byte[] hash) = await RemoteAuthCrypto.AuthenticateServerTlsAsync(s, cert, cts.Token);
                await using var ctrl = new TcpControlChannel(ssl, s);
                using RemoteSessionKeys keys = await RemoteAuthCrypto.PerformServerAuthAsync(ctrl, hash, hostAuth, cts.Token);
                return (keys.AesKey.ToArray(), keys.NonceSalt.ToArray());
            }, cts.Token);

            var cli = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await cli.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            (SslStream cSsl, byte[] rxHash) = await RemoteAuthCrypto.AuthenticateClientTlsAsync(cli, cts.Token);
            await using var cCtrl = new TcpControlChannel(cSsl, cli);
            using RemoteSessionKeys cKeys = await RemoteAuthCrypto.PerformClientAuthAsync(cCtrl, rxHash, psk, cts.Token);

            var (sAes, sSalt) = await srvTask;
            Assert.Equal(sAes, cKeys.AesKey.ToArray());
            Assert.Equal(sSalt, cKeys.NonceSalt.ToArray());
            if (firstAesKey is null)
                firstAesKey = sAes;
            else
                Assert.NotEqual(firstAesKey, sAes); // Fresh ephemeral PQ KEM + nonces -> distinct session keys
        }
    }

    private static string? FindGlacierRemoteRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Glacier.Remote.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }
}
