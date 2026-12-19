using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using Glacier.Remote.Capture.Windows;
using Glacier.Remote.Protocol.Codecs;
using Glacier.Remote.Protocol.Discovery;
using Glacier.Remote.Protocol.Security;
using Glacier.Remote.Protocol.Transport;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.Client;

[SupportedOSPlatform("windows6.2")]
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? hostArg = null;
        int controlPort = ProtocolConstants.DefaultControlPort;
        bool viewOnly = false;
        string? pskArg = null;
        string? pskFileArg = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--host" when i + 1 < args.Length:
                    hostArg = args[++i];
                    break;
                case "--port" when i + 1 < args.Length:
                    controlPort = int.Parse(args[++i]);
                    break;
                case "--psk" when i + 1 < args.Length:
                    pskArg = args[++i];
                    break;
                case "--psk-file" when i + 1 < args.Length:
                    pskFileArg = args[++i];
                    break;
                case "--view-only":
                    viewOnly = true;
                    break;
                case "-h" or "--help":
                    PrintUsage();
                    return 0;
            }
        }

        string? psk;
        try
        {
            psk = RemoteAuthCrypto.ResolvePsk(pskArg, pskFileArg);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Glacier.Remote.Client] Failed to load PSK: {ex.Message}");
            return 1;
        }

        if (string.IsNullOrWhiteSpace(psk))
        {
            Console.Error.WriteLine(
                $"[Glacier.Remote.Client] Error: a pre-shared key (PSK) is required. Pass --psk <secret>, --psk-file <path>, or set {RemoteAuthCrypto.PskEnvironmentVariable}.");
            return 1;
        }

        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("[Glacier.Remote.Client] Native Win32/D3D11VA viewer runs on Windows. Use Glacier.Remote.App on Linux.");
            return 1;
        }

        IPAddress targetIp;
        if (string.IsNullOrWhiteSpace(hostArg))
        {
            Console.WriteLine($"[Client] Listening for LAN hosts on UDP :{ProtocolConstants.DefaultDiscoveryPort} (5s timeout)...");
            using var listener = new LanDiscoveryListener();
            var discovered = await listener.DiscoverFirstAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (discovered is null)
            {
                Console.Error.WriteLine("[Client] No Glacier.Remote host discovered on LAN. Pass --host <ip> (e.g. --host 127.0.0.1).");
                return 1;
            }

            targetIp = discovered.Value.Address;
            controlPort = discovered.Value.ControlPort;
            Console.WriteLine($"[Client] Discovered host '{discovered.Value.HostName}' at {targetIp}:{controlPort} ({discovered.Value.Width}x{discovered.Value.Height})");
        }
        else
        {
            if (!IPAddress.TryParse(hostArg, out targetIp!))
            {
                var addrs = await Dns.GetHostAddressesAsync(hostArg).ConfigureAwait(false);
                targetIp = addrs.First(a => a.AddressFamily == AddressFamily.InterNetwork);
            }
        }

        using var cts = new CancellationTokenSource();

        // Bind local ephemeral UDP port for receiving video slices
        using var udpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udpSocket.ReceiveBufferSize = 8 * 1024 * 1024;
        udpSocket.Bind(new IPEndPoint(IPAddress.Any, 0));
        ushort localUdpPort = (ushort)((IPEndPoint)udpSocket.LocalEndPoint!).Port;

        Console.WriteLine($"[Client] Connecting TLS 1.3 + Hybrid PQC + PSK control to {targetIp}:{controlPort} (local UDP :{localUdpPort})...");
        var tcpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        TcpControlChannel? control = null;
        RemoteSessionKeys? sessionKeys = null;
        HandshakeResponsePayload handshake;

        try
        {
            using var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            handshakeCts.CancelAfter(RemoteAuthCrypto.DefaultHandshakeTimeout);
            using var abortReg = handshakeCts.Token.Register(static s =>
            {
                try { ((Socket)s!).Dispose(); }
                catch (ObjectDisposedException) { }
            }, tcpSocket);

            await tcpSocket.ConnectAsync(new IPEndPoint(targetIp, controlPort), handshakeCts.Token).ConfigureAwait(false);

            (SslStream sslStream, byte[] serverCertSha256) = await RemoteAuthCrypto.AuthenticateClientTlsAsync(
                tcpSocket,
                handshakeCts.Token).ConfigureAwait(false);

            control = new TcpControlChannel(sslStream, tcpSocket);

            sessionKeys = await RemoteAuthCrypto.PerformClientAuthAsync(
                control,
                serverCertSha256,
                psk,
                handshakeCts.Token).ConfigureAwait(false);

            await control.SendAsync(PacketType.HandshakeRequest, new HandshakeRequestPayload
            {
                Version = ProtocolConstants.Version,
                ClientUdpPort = localUdpPort,
                PreferredCodec = VideoCodecId.H264,
                Flags = 0,
                MaxDatagramBytes = ProtocolConstants.MaxUdpDatagramBytes
            }, cancellationToken: handshakeCts.Token).ConfigureAwait(false);

            (_, handshake) = await control.ReceiveExactAsync<HandshakeResponsePayload>(
                PacketType.HandshakeResponse,
                handshakeCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Client] TLS/PSK handshake failed: {ex.Message}");
            sessionKeys?.Dispose();
            if (control is not null) await control.DisposeAsync().ConfigureAwait(false);
            else tcpSocket.Dispose();
            return 1;
        }

        await using var _controlScope = control;
        using var _keysScope = sessionKeys;

        // Send authenticated UDP punch packet to open stateful firewall conntrack
        var hostUdpEndPoint = new IPEndPoint(targetIp, handshake.HostUdpPort);
        byte[] punchPacket = new byte[ProtocolConstants.PacketHeaderSize + RemoteAuthCrypto.HmacSize];
        int punchLen = RemoteAuthCrypto.WriteAuthenticatedUdpPunch(
            punchPacket,
            sessionKeys.AesKey,
            sessionKeys.NonceSalt,
            Stopwatch.GetTimestamp());
        udpSocket.SendTo(punchPacket, 0, punchLen, SocketFlags.None, hostUdpEndPoint);

        Console.WriteLine(
            $"[Client] Authenticated! Stream: {handshake.Width}x{handshake.Height} @ {handshake.RefreshRateHz}Hz | Codec: {handshake.Codec} | AEAD: AES-256-GCM | Mode: {(viewOnly ? "VIEW-ONLY" : "INTERACTIVE")}");

        double latestRttMs = 0;
        var clipboardSync = new ClipboardSyncAgent(new Win32Clipboard());
        var clipboardWatchTask = viewOnly ? Task.CompletedTask : clipboardSync.RunWatchLoopAsync(control, cts.Token);

        using var window = new Win32ViewerWindow(
            handshake.Width,
            handshake.Height,
            viewOnly,
            $"Glacier.Remote — {targetIp} ({handshake.Width}x{handshake.Height})",
            monitorCount: Math.Max(1, (int)handshake.MonitorCount),
            activeMonitorIndex: handshake.ActiveMonitorIndex);

        window.OnMouseMove += mm => _ = control.SendAsync(PacketType.MouseMove, mm, cancellationToken: cts.Token);
        window.OnMouseButton += mb => _ = control.SendAsync(PacketType.MouseButton, mb, cancellationToken: cts.Token);
        window.OnMouseWheel += mw => _ = control.SendAsync(PacketType.MouseWheel, mw, cancellationToken: cts.Token);
        window.OnKeyEvent += ke => _ = control.SendAsync(PacketType.KeyEvent, ke, cancellationToken: cts.Token);
        window.OnSwitchMonitor += idx => _ = control.SendAsync(PacketType.SwitchMonitor, new SwitchMonitorPayload { MonitorIndex = idx }, cancellationToken: cts.Token);
        window.OnRequestIdr += () => _ = control.SendAsync(PacketType.RequestIdr, new RequestIdrPayload(), cancellationToken: cts.Token);
        window.OnClosed += () => cts.Cancel();

        var controlReadTask = Task.Run(async () =>
        {
            try
            {
                await control.ReadLoopAsync((header, payload) =>
                {
                    if (header.Type == PacketType.Pong && PacketCodec.TryReadPayload<PingPayload>(payload, out var pong))
                    {
                        long elapsed = Stopwatch.GetTimestamp() - pong.ClientTimestampTicks;
                        double rttMs = elapsed * 1000.0 / Stopwatch.Frequency;
                        Volatile.Write(ref latestRttMs, rttMs);
                    }
                    else if (header.Type == PacketType.CursorShape)
                    {
                        window.UpdateRemoteCursor(payload);
                    }
                    else if (header.Type == PacketType.CursorPosition && PacketCodec.TryReadPayload<CursorPositionPayload>(payload, out var pos))
                    {
                        window.UpdateRemoteCursorPosition(in pos);
                    }
                    else if (header.Type == PacketType.MonitorSwitched && PacketCodec.TryReadPayload<MonitorSwitchedPayload>(payload, out var sw))
                    {
                        window.NotifyMonitorSwitched(sw.ActiveMonitorIndex, sw.MonitorCount, sw.Width, sw.Height);
                    }
                    else if (header.Type == PacketType.ClipboardText)
                    {
                        clipboardSync.ApplyRemoteUtf8(payload);
                    }
                }, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Console.WriteLine($"[Client] Control channel closed: {ex.Message}");
            }
            finally
            {
                cts.Cancel();
                window.RequestClose();
            }
        });

        var pingTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await control.SendAsync(
                        PacketType.Ping,
                        new PingPayload { ClientTimestampTicks = Stopwatch.GetTimestamp() },
                        cancellationToken: cts.Token).ConfigureAwait(false);
                    await Task.Delay(1000, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[Client] Ping loop ended: {ex.Message}");
                    break;
                }
            }
        });

        byte[] aesKeyCopy = sessionKeys.AesKey.ToArray();
        byte[] nonceSaltCopy = sessionKeys.NonceSalt.ToArray();

        var videoRecvTask = Task.Factory.StartNew(() =>
        {
            Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
            using var reassembler = new UdpFrameReassembler(slotCount: 4);
            reassembler.ConfigureAead(aesKeyCopy, nonceSaltCopy);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(aesKeyCopy);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(nonceSaltCopy);

            using var lz4Decoder = new SimdXorLz4Decoder();

            D3D11SwapChainRenderer? gpuRenderer = null;
            MfH264HardwareDecoder? h264Decoder = null;
            string codecLabel = handshake.Codec == VideoCodecId.H264 ? "H.264" : "LZ4+XOR";

            if (handshake.Codec == VideoCodecId.H264)
            {
                gpuRenderer = window.WaitForRenderer(cts.Token);
                if (gpuRenderer is not null)
                {
                    unsafe
                    {
                        h264Decoder = new MfH264HardwareDecoder(
                            gpuRenderer.Device,
                            handshake.Width,
                            handshake.Height,
                            handshake.RefreshRateHz);
                    }
                    codecLabel = h264Decoder.IsHardwareAccelerated ? "H.264 D3D11VA" : "H.264 MFT";
                    Console.WriteLine($"[Client] Decoder : {codecLabel}");
                }
            }

            if (handshake.Width <= 0 || handshake.Height <= 0 || handshake.Width > 16384 || handshake.Height > 16384)
            {
                throw new InvalidDataException($"Invalid handshake frame dimensions: {handshake.Width}x{handshake.Height}.");
            }
            long frameBytes64 = checked((long)handshake.Width * handshake.Height * 4L);
            if (frameBytes64 > Array.MaxLength)
            {
                throw new InvalidDataException($"Handshake frame buffer ({frameBytes64} bytes) exceeds supported limit.");
            }
            byte[] datagramBuf = new byte[2048];
            byte[]? cpuFrameBuffer = handshake.Codec == VideoCodecId.SimdXorLz4
                ? new byte[(int)frameBytes64]
                : null;
            EndPoint remoteEp = new IPEndPoint(IPAddress.Any, 0);

            long statsStart = Stopwatch.GetTimestamp();
            long connectStart = statsStart;
            long framesInWindow = 0;
            long totalFramesPresented = 0;
            long bytesInWindow = 0;
            long lastIdrSentTicks = 0;
            uint lastCompleteFrameId = 0;

            udpSocket.ReceiveTimeout = 500;

            try
            {
                while (!cts.IsCancellationRequested)
                {
                    int received = 0;
                    try
                    {
                        received = udpSocket.ReceiveFrom(datagramBuf, ref remoteEp);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.TimedOut)
                    {
                        received = 0;
                    }
                    catch (ObjectDisposedException)
                    {
                        break;
                    }
                    catch (SocketException)
                    {
                        if (cts.IsCancellationRequested) break;
                        received = 0;
                    }
                    if (received > 0 && remoteEp is IPEndPoint senderEp && !senderEp.Address.Equals(targetIp))
                    {
                        continue;
                    }

                    if (received > 0)
                    {
                        bytesInWindow += received;

                        var status = reassembler.ProcessDatagram(datagramBuf.AsSpan(0, received), out var frame);
                        if (status == ReassembleStatus.FrameComplete)
                        {
                            lastCompleteFrameId = frame.FrameId;

                            if (frame.Codec == VideoCodecId.H264 && h264Decoder is not null && gpuRenderer is not null)
                            {
                                if (h264Decoder.DecodeAndPresent(frame.Payload, gpuRenderer))
                                {
                                    if (framesInWindow == 0 && lastCompleteFrameId <= 5)
                                    {
                                        Console.WriteLine($"[Client] H.264 frame #{frame.FrameId} ({frame.Payload.Length}B) decoded & presented via D3D11VA!");
                                    }
                                    framesInWindow++;
                                    totalFramesPresented++;
                                }
                            }
                            else if (cpuFrameBuffer is not null)
                            {
                                bool decoded = lz4Decoder.Decode(frame.Payload, frame.Flags, frame.Width, frame.Height, cpuFrameBuffer);
                                if (decoded)
                                {
                                    window.UpdateFrame(cpuFrameBuffer);
                                    framesInWindow++;
                                    totalFramesPresented++;
                                }
                                else
                                {
                                    TryRequestIdr(control, lastCompleteFrameId, frame.FrameId, ref lastIdrSentTicks, cts.Token);
                                }
                            }
                        }

                        if (reassembler.NeedsIdrRequest)
                        {
                            reassembler.ClearIdrRequest();
                            TryRequestIdr(control, lastCompleteFrameId, reassembler.LastDroppedFrameId, ref lastIdrSentTicks, cts.Token);
                        }
                    }

                    long now = Stopwatch.GetTimestamp();

                    if (totalFramesPresented == 0 && now - connectStart >= Stopwatch.Frequency * 7 / 10)
                    {
                        if (now - lastIdrSentTicks >= Stopwatch.Frequency * 12 / 10)
                        {
                            TryRequestIdr(control, 0, 0, ref lastIdrSentTicks, cts.Token);
                        }
                    }

                    long elapsed = now - statsStart;
                    if (elapsed >= Stopwatch.Frequency / 2)
                    {
                        double sec = (double)elapsed / Stopwatch.Frequency;
                        double fps = framesInWindow / sec;
                        double mbps = (bytesInWindow * 8.0) / (sec * 1_000_000.0);
                        double rtt = Volatile.Read(ref latestRttMs);
                        string modeTag = viewOnly ? " [VIEW-ONLY]" : "";

                        window.UpdateTitle(
                            $"Glacier.Remote{modeTag} [{window.RendererName} | {codecLabel}] — {handshake.Width}x{handshake.Height} | {fps:F1} FPS | {rtt:F2} ms RTT | {mbps:F2} Mbps | Drops: {reassembler.TotalFramesDropped}");
                        window.UpdateTelemetry(
                            $"{codecLabel}  •  {fps:F0} FPS  •  {rtt:F1} ms  •  {mbps:F2} Mbps  •  Drops: {reassembler.TotalFramesDropped}");

                        statsStart = now;
                        framesInWindow = 0;
                        bytesInWindow = 0;
                    }
                }
            }
            finally
            {
                h264Decoder?.Dispose();
            }
        }, cts.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        window.RunMessageLoop();

        cts.Cancel();
        try { udpSocket.Close(); }
        catch (ObjectDisposedException) { }
        catch (SocketException ex) { Trace.WriteLine($"[Client] UDP socket close ignored: {ex.Message}"); }

        try { await Task.WhenAll(controlReadTask, pingTask, videoRecvTask, clipboardWatchTask).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Trace.WriteLine($"[Client] Task shutdown warning: {ex.Message}"); }

        return 0;
    }

    private static void TryRequestIdr(
        TcpControlChannel control,
        uint lastCompleteFrameId,
        uint droppedFrameId,
        ref long lastIdrSentTicks,
        CancellationToken ct)
    {
        long now = Stopwatch.GetTimestamp();
        if (now - lastIdrSentTicks < Stopwatch.Frequency * 4 / 10)
        {
            return;
        }

        lastIdrSentTicks = now;
        _ = control.SendAsync(PacketType.RequestIdr, new RequestIdrPayload
        {
            LastCompleteFrameId = lastCompleteFrameId,
            DroppedFrameId = droppedFrameId
        }, cancellationToken: ct);
    }

    internal static void PrintUsage()
    {
        Console.WriteLine("Usage: Glacier.Remote.Client [options]");
        Console.WriteLine("  --host <ip|name>    Host IP/hostname (omit to auto-discover on LAN)");
        Console.WriteLine("  --port <port>       TCP control port (default: 47891)");
        Console.WriteLine("  --psk <secret>      Pre-shared key for TLS 1.3 + HMAC authentication (or --psk-file / GLACIER_REMOTE_PSK)");
        Console.WriteLine("  --psk-file <path>   Read pre-shared key from file");
        Console.WriteLine("  --view-only         Disable sending mouse/keyboard input (safe for loopback tests)");
    }
}
