using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using Glacier.Remote.Capture.Linux;
using Glacier.Remote.Capture.Windows;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Codecs;
using Glacier.Remote.Protocol.Discovery;
using Glacier.Remote.Protocol.Security;
using Glacier.Remote.Protocol.Transport;
using Glacier.Remote.Protocol.Wire;
using TerraFX.Interop.DirectX;

namespace Glacier.Remote.Host;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        int controlPort = ProtocolConstants.DefaultControlPort;
        int videoPort = ProtocolConstants.DefaultVideoPort;
        int targetFps = 60;
        int downscale = 1;
        int monitorIndex = 0;
        int bitrateMbps = 16;
        VideoCodecId preferredCodec = VideoCodecId.H264;
        bool enableInput = true;
        bool enableDiscovery = true;
        bool probeOnly = false;
        string? pskArg = null;
        string? pskFileArg = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port" when i + 1 < args.Length:
                    controlPort = int.Parse(args[++i]);
                    break;
                case "--udp-port" when i + 1 < args.Length:
                    videoPort = int.Parse(args[++i]);
                    break;
                case "--fps" when i + 1 < args.Length:
                    targetFps = Math.Clamp(int.Parse(args[++i]), 1, 240);
                    break;
                case "--scale" when i + 1 < args.Length:
                    downscale = int.Parse(args[++i]);
                    break;
                case "--monitor" when i + 1 < args.Length:
                    monitorIndex = int.Parse(args[++i]);
                    break;
                case "--bitrate" when i + 1 < args.Length:
                    bitrateMbps = Math.Clamp(int.Parse(args[++i]), 2, 100);
                    break;
                case "--codec" when i + 1 < args.Length:
                    preferredCodec = args[++i].Equals("lz4", StringComparison.OrdinalIgnoreCase)
                        ? VideoCodecId.SimdXorLz4
                        : VideoCodecId.H264;
                    break;
                case "--psk" when i + 1 < args.Length:
                    pskArg = args[++i];
                    break;
                case "--psk-file" when i + 1 < args.Length:
                    pskFileArg = args[++i];
                    break;
                case "--no-input":
                    enableInput = false;
                    break;
                case "--no-discovery":
                    enableDiscovery = false;
                    break;
                case "--probe":
                    probeOnly = true;
                    break;
                case "-h" or "--help":
                    PrintUsage();
                    return 0;
            }
        }

        bool isWindows = OperatingSystem.IsWindowsVersionAtLeast(6, 2);
        bool isLinux = OperatingSystem.IsLinux();
        if (!isWindows && !isLinux)
        {
            Console.Error.WriteLine("[Glacier.Remote.Host] Supported host platforms: Windows 8+ (DXGI) and Linux (Wayland PipeWire / X11 MIT-SHM + /dev/uinput).");
            return 1;
        }

        string? psk = null;
        if (!probeOnly)
        {
            try
            {
                psk = RemoteAuthCrypto.ResolvePsk(pskArg, pskFileArg);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Glacier.Remote.Host] Failed to load PSK: {ex.Message}");
                return 1;
            }

            if (string.IsNullOrWhiteSpace(psk))
            {
                Console.Error.WriteLine(
                    $"[Glacier.Remote.Host] Error: a pre-shared key (PSK) is required. Pass --psk <secret>, --psk-file <path>, or set {RemoteAuthCrypto.PskEnvironmentVariable}.");
                return 1;
            }
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        Console.WriteLine("============================================================");
        Console.WriteLine($"  Glacier.Remote Host ({(isWindows ? "Windows DXGI + GPU H.264" : "Linux Wayland PipeWire / X11-SHM + /dev/uinput")})");
        Console.WriteLine("============================================================");

        IScreenCapture? capture = null;
        object? linuxH264Obj = null;
        IInputInjector? injector = null;
        HostPlatform platform;
        int hostWidth, hostHeight;

        if (OperatingSystem.IsWindowsVersionAtLeast(6, 2))
        {
            capture = new DxgiDesktopDuplicator(monitorIndex, downscale);
            injector = enableInput ? new Win32InputInjector() : null;
            platform = HostPlatform.Windows;
            hostWidth = capture.Width;
            hostHeight = capture.Height;
        }
        else if (OperatingSystem.IsLinux())
        {
            platform = HostPlatform.Linux;
            hostWidth = 0;
            hostHeight = 0;

            if (preferredCodec == VideoCodecId.H264)
            {
                try
                {
                    var h264Src = new WaylandH264StreamSource(downscale, Math.Min(bitrateMbps, 12) * 1_000_000);
                    Console.WriteLine($"  Capture      : Wayland Portal PipeWire -> H.264 (openh264enc, node={h264Src.PipeWireNodeId})");
                    linuxH264Obj = h264Src;
                    hostWidth = h264Src.Width;
                    hostHeight = h264Src.Height;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Host] Wayland H.264 unavailable ({ex.Message}); trying raw PipeWire/X11...");
                    preferredCodec = VideoCodecId.SimdXorLz4;
                }
            }

            if (linuxH264Obj is null)
            {
                try
                {
                    var pwCap = new WaylandPipeWireCapture(downscale);
                    Console.WriteLine($"  Capture      : Wayland Portal PipeWire (node={pwCap.PipeWireNodeId})");
                    capture = pwCap;
                }
                catch (Exception pwEx)
                {
                    Console.WriteLine($"[Host] Wayland PipeWire unavailable ({pwEx.Message}); trying X11 MIT-SHM...");
                    capture = new X11ShmScreenCapture(downscale);
                    Console.WriteLine("  Capture      : X11 MIT-SHM");
                }
                hostWidth = capture.Width;
                hostHeight = capture.Height;
            }

            if (enableInput)
            {
                try
                {
                    injector = new UInputInjector();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Host] Warning: /dev/uinput unavailable ({ex.Message}); running view-only.");
                }
            }
        }
        else
        {
            return 1;
        }

        using var _capScope = capture;
        using var _h264Scope = linuxH264Obj as IDisposable;
        using var _injScope = injector;

        Console.WriteLine($"  Platform     : {platform}");
        Console.WriteLine($"  Monitor      : #{monitorIndex} ({hostWidth}x{hostHeight}, scale 1/{downscale})");
        Console.WriteLine($"  Codec        : {preferredCodec} ({(preferredCodec == VideoCodecId.H264 ? $"{bitrateMbps} Mbps H.264" : "SIMD XOR+LZ4")})");

        if (probeOnly && capture is not null)
        {
            byte[] buf = new byte[capture.Width * capture.Height * 4];
            for (int attempt = 0; attempt < 20; attempt++)
            {
                var st = capture.TryAcquireFrame(buf, 100, out var meta);
                if (st == CaptureStatus.FrameCaptured)
                {
                    long nonZero = 0;
                    for (int i = 0; i < buf.Length; i += 4)
                    {
                        if ((buf[i] | buf[i + 1] | buf[i + 2]) != 0) nonZero++;
                    }
                    Console.WriteLine($"[Probe] Captured {meta.Width}x{meta.Height} | Non-black pixels: {nonZero:N0} / {(buf.Length / 4):N0}");
                    return nonZero > 0 ? 0 : 2;
                }
            }
            Console.WriteLine("[Probe] Timed out waiting for a desktop frame.");
            return 3;
        }

        using X509Certificate2 serverCert = RemoteAuthCrypto.CreateEphemeralServerCertificate();
        byte[] serverCertSha256 = RemoteAuthCrypto.ComputeCertificateSha256(serverCert);
        using RemoteHostAuthContext hostAuth = RemoteAuthCrypto.CreateHostAuthContext(psk!);

        Console.WriteLine($"  Target FPS   : {targetFps}");
        Console.WriteLine($"  Control TCP  : 0.0.0.0:{controlPort} (TLS 1.3 + Hybrid PQC ML-KEM-1024+HQC-256 + Argon2id PSK, {RemoteAuthCrypto.DefaultHandshakeTimeout.TotalSeconds:0}s handshake timeout)");
        Console.WriteLine($"  Video UDP    : 0.0.0.0:{videoPort} (AES-256-GCM AEAD, MTU={ProtocolConstants.MaxUdpDatagramBytes}B)");
        Console.WriteLine($"  Input Inject : {(injector is not null ? (isWindows ? "ENABLED (Win32 SendInput)" : "ENABLED (/dev/uinput)") : "DISABLED")}");
        Console.WriteLine($"  LAN Beacon   : {(enableDiscovery ? $"UDP :{ProtocolConstants.DefaultDiscoveryPort}" : "DISABLED")}");
        Console.WriteLine("------------------------------------------------------------");

        LanDiscoveryBroadcaster? broadcaster = null;
        Task? discoveryTask = null;
        if (enableDiscovery)
        {
            broadcaster = new LanDiscoveryBroadcaster(
                (ushort)controlPort,
                (ushort)videoPort,
                (ushort)hostWidth,
                (ushort)hostHeight,
                platform);
            discoveryTask = broadcaster.RunAsync(TimeSpan.FromSeconds(1), cts.Token);
        }

        using var tcpListener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        tcpListener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        tcpListener.Bind(new IPEndPoint(IPAddress.Any, controlPort));
        tcpListener.Listen(8);

        using var udpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        udpSocket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udpSocket.SendBufferSize = 4 * 1024 * 1024;
        udpSocket.Bind(new IPEndPoint(IPAddress.Any, videoPort));

        Console.WriteLine("[Host] Waiting for authenticated client connection...");

        using var preAuthGate = new SemaphoreSlim(8, 8);
        using var activeSessionGate = new SemaphoreSlim(1, 1);
        var activeTasks = new List<Task>();
        var tasksLock = new object();

        try
        {
            while (!cts.IsCancellationRequested)
            {
                Socket clientSocket;
                try
                {
                    clientSocket = await tcpListener.AcceptAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (!preAuthGate.Wait(0))
                {
                    Console.WriteLine("[Host] Dropping excess unauthenticated connection (pre-auth queue full).");
                    clientSocket.Dispose();
                    continue;
                }

                Task connTask = Task.Run(async () =>
                {
                    try
                    {
                        await HandleAuthenticatedConnectionAsync(
                            clientSocket,
                            udpSocket,
                            (ushort)videoPort,
                            serverCert,
                            serverCertSha256,
                            hostAuth,
                            activeSessionGate,
                            capture,
                            linuxH264Obj,
                            injector,
                            targetFps,
                            (byte)downscale,
                            preferredCodec,
                            bitrateMbps,
                            cts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        preAuthGate.Release();
                    }
                });

                lock (tasksLock)
                {
                    activeTasks.RemoveAll(static t => t.IsCompleted);
                    activeTasks.Add(connTask);
                }
            }
        }
        finally
        {
            broadcaster?.Dispose();
            if (discoveryTask is not null)
            {
                try { await discoveryTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Console.WriteLine($"[Host] Discovery shutdown warning: {ex.Message}"); }
            }

            Task[] remaining;
            lock (tasksLock) { remaining = [.. activeTasks]; }
            if (remaining.Length > 0)
            {
                try { await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch (Exception ex) { Trace.WriteLine($"[Host] Session cleanup wait ended: {ex.Message}"); }
            }
        }

        return 0;
    }

    private static async Task HandleAuthenticatedConnectionAsync(
        Socket clientSocket,
        Socket udpSocket,
        ushort hostUdpPort,
        X509Certificate2 serverCert,
        byte[] serverCertSha256,
        RemoteHostAuthContext hostAuth,
        SemaphoreSlim activeSessionGate,
        IScreenCapture? capture,
        object? linuxH264Obj,
        IInputInjector? injector,
        int targetFps,
        byte downscale,
        VideoCodecId preferredCodec,
        int bitrateMbps,
        CancellationToken hostCancellation)
    {
        var remoteIp = ((IPEndPoint)clientSocket.RemoteEndPoint!).Address;
        Console.WriteLine($"[Session] Incoming TCP connection from {remoteIp}");

        TcpControlChannel? control = null;
        RemoteSessionKeys? sessionKeys = null;
        bool holdsSessionGate = false;

        try
        {
            HandshakeRequestPayload req;
            using (var handshakeCts = CancellationTokenSource.CreateLinkedTokenSource(hostCancellation))
            {
                handshakeCts.CancelAfter(RemoteAuthCrypto.DefaultHandshakeTimeout);
                using var abortReg = handshakeCts.Token.Register(static s =>
                {
                    try { ((Socket)s!).Dispose(); }
                    catch (ObjectDisposedException) { }
                }, clientSocket);

                (SslStream sslStream, byte[] certHash) = await RemoteAuthCrypto.AuthenticateServerTlsAsync(
                    clientSocket,
                    serverCert,
                    handshakeCts.Token).ConfigureAwait(false);

                control = new TcpControlChannel(sslStream, clientSocket);

                sessionKeys = await RemoteAuthCrypto.PerformServerAuthAsync(
                    control,
                    certHash.Length == 32 ? certHash : serverCertSha256,
                    hostAuth,
                    handshakeCts.Token).ConfigureAwait(false);

                (_, req) = await control.ReceiveExactAsync<HandshakeRequestPayload>(
                    PacketType.HandshakeRequest,
                    handshakeCts.Token).ConfigureAwait(false);
            }

            if (!await activeSessionGate.WaitAsync(TimeSpan.FromMilliseconds(250), hostCancellation).ConfigureAwait(false))
            {
                Console.WriteLine($"[Session] Rejecting {remoteIp}: another streaming session is already active.");
                return;
            }
            holdsSessionGate = true;

            await RunClientSessionAsync(
                remoteIp,
                control,
                sessionKeys,
                req,
                udpSocket,
                hostUdpPort,
                capture,
                linuxH264Obj,
                injector,
                targetFps,
                downscale,
                preferredCodec,
                bitrateMbps,
                hostCancellation).ConfigureAwait(false);

            Console.WriteLine("[Host] Client disconnected. Waiting for next connection...");
        }
        catch (OperationCanceledException) when (!hostCancellation.IsCancellationRequested)
        {
            Console.WriteLine($"[Session] Handshake timed out (>3s) for {remoteIp}; closed.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Session] Handshake/auth rejected for {remoteIp}: {ex.Message}");
        }
        finally
        {
            if (holdsSessionGate) activeSessionGate.Release();
            sessionKeys?.Dispose();
            if (control is not null)
            {
                await control.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                try { clientSocket.Dispose(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private static async Task RunClientSessionAsync(
        IPAddress remoteIp,
        TcpControlChannel control,
        RemoteSessionKeys sessionKeys,
        HandshakeRequestPayload req,
        Socket udpSocket,
        ushort hostUdpPort,
        IScreenCapture? capture,
        object? linuxH264Obj,
        IInputInjector? injector,
        int targetFps,
        byte downscale,
        VideoCodecId preferredCodec,
        int bitrateMbps,
        CancellationToken hostCancellation)
    {
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(hostCancellation);

        // Negotiate codec: Windows GPU H.264 MFT, Linux Wayland GStreamer H.264, or SIMD XOR+LZ4
        VideoCodecId activeCodec = preferredCodec;
        object? h264EncoderObj = null;
        IScreenCapture? sessionOwnedCapture = null;
        IScreenCapture? activeCapture = capture;
        int streamWidth = activeCapture?.Width ?? 0;
        int streamHeight = activeCapture?.Height ?? 0;

        byte monitorCount = 1;
        byte activeMonitorIdx = 0;

        if (OperatingSystem.IsLinux() && linuxH264Obj is WaylandH264StreamSource linuxH264)
        {
            if (req.PreferredCodec == VideoCodecId.SimdXorLz4)
            {
                // Honor client SimdXorLz4 preference instead of blindly streaming H.264 to a non-H.264 viewer.
                if (activeCapture is null)
                {
                    try
                    {
                        sessionOwnedCapture = new X11ShmScreenCapture(downscale);
                        activeCapture = sessionOwnedCapture;
                        Console.WriteLine("[Session] Client requested SimdXorLz4 on Linux; using X11 MIT-SHM fallback.");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[Session] X11 fallback unavailable for SimdXorLz4 ({ex.Message}); keeping H.264.");
                    }
                }

                if (activeCapture is not null)
                {
                    activeCodec = VideoCodecId.SimdXorLz4;
                    streamWidth = activeCapture.Width;
                    streamHeight = activeCapture.Height;
                }
                else
                {
                    activeCodec = VideoCodecId.H264;
                    streamWidth = linuxH264.Width;
                    streamHeight = linuxH264.Height;
                    monitorCount = (byte)Math.Clamp(linuxH264.MonitorCount, 1, 8);
                    activeMonitorIdx = (byte)linuxH264.ActiveMonitorIndex;
                }
            }
            else
            {
                activeCodec = VideoCodecId.H264;
                streamWidth = linuxH264.Width;
                streamHeight = linuxH264.Height;
                monitorCount = (byte)Math.Clamp(linuxH264.MonitorCount, 1, 8);
                activeMonitorIdx = (byte)linuxH264.ActiveMonitorIndex;

                if (injector is UInputInjector uinput)
                {
                    uinput.SetActiveMonitorBounds(linuxH264.ActiveMonitorNativeRect, linuxH264.CombinedVirtualBounds);
                }
            }
        }
        else if (activeCodec == VideoCodecId.H264 &&
            req.PreferredCodec == VideoCodecId.H264 &&
            OperatingSystem.IsWindowsVersionAtLeast(6, 2) &&
            activeCapture is DxgiDesktopDuplicator dxgiCap)
        {
            monitorCount = (byte)Math.Clamp(dxgiCap.MonitorCount, 1, 8);
            activeMonitorIdx = (byte)dxgiCap.ActiveMonitorIndex;
            if (injector is Win32InputInjector winIn)
            {
                var a = dxgiCap.ActiveDesktopRect;
                var v = dxgiCap.VirtualDesktopRect;
                winIn.SetActiveMonitorBounds(a.Left, a.Top, a.Width, a.Height, v.Left, v.Top, v.Width, v.Height);
            }
            try
            {
                MfH264HardwareEncoder h264;
                unsafe
                {
                    h264 = new MfH264HardwareEncoder(
                        dxgiCap.Device,
                        dxgiCap.Context,
                        dxgiCap.NativeWidth,
                        dxgiCap.NativeHeight,
                        targetFps,
                        bitrateMbps * 1_000_000);
                }
                h264EncoderObj = h264;
                streamWidth = h264.Width;
                streamHeight = h264.Height;
                Console.WriteLine($"[Session] GPU Encoder: {h264.EncoderName} ({(h264.IsHardware ? "Hardware" : "Software")}, {bitrateMbps} Mbps)");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Session] H.264 MFT init failed ({ex.Message}); falling back to SIMD XOR+LZ4.");
                activeCodec = VideoCodecId.SimdXorLz4;
            }
        }
        else
        {
            activeCodec = VideoCodecId.SimdXorLz4;
            if (OperatingSystem.IsWindowsVersionAtLeast(6, 2) && activeCapture is DxgiDesktopDuplicator dxgiFallback)
            {
                monitorCount = (byte)Math.Clamp(dxgiFallback.MonitorCount, 1, 8);
                activeMonitorIdx = (byte)dxgiFallback.ActiveMonitorIndex;
            }
        }

        var resp = new HandshakeResponsePayload
        {
            Version = ProtocolConstants.Version,
            HostUdpPort = hostUdpPort,
            Width = streamWidth,
            Height = streamHeight,
            RefreshRateHz = targetFps,
            Codec = activeCodec,
            DownscaleFactor = activeCodec == VideoCodecId.H264 ? (byte)1 : downscale,
            MonitorCount = monitorCount,
            ActiveMonitorIndex = activeMonitorIdx
        };
        await control.SendAsync(PacketType.HandshakeResponse, resp, cancellationToken: sessionCts.Token).ConfigureAwait(false);

        var clientUdpEndPoint = new IPEndPoint(remoteIp, req.ClientUdpPort);
        Console.WriteLine($"[Session] Streaming {streamWidth}x{streamHeight} @ {targetFps}Hz [{activeCodec}, AEAD=AES-256-GCM] -> {clientUdpEndPoint}");

        int forceIdr = 1;
        long idrRequests = 0;
        int pendingWinMonitorSwitch = -1;

        IClipboardProvider? clipboardProvider = OperatingSystem.IsWindowsVersionAtLeast(6, 1)
            ? new Win32Clipboard()
            : OperatingSystem.IsLinux() ? new LinuxClipboard() : null;
        var clipboardSync = clipboardProvider is not null ? new ClipboardSyncAgent(clipboardProvider) : null;
        Task? clipboardTask = clipboardSync?.RunWatchLoopAsync(control, sessionCts.Token);

        Action<byte[]>? onCursorShape = null;
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 2) && activeCapture is DxgiDesktopDuplicator dxgiForCursor)
        {
            onCursorShape = packet =>
            {
                _ = control.SendRawAsync(PacketType.CursorShape, packet, cancellationToken: sessionCts.Token);
            };
            dxgiForCursor.CursorShapeChanged += onCursorShape;

            if (dxgiForCursor.LastCursorShapePacket is { } initialCursor)
            {
                await control.SendRawAsync(PacketType.CursorShape, initialCursor, cancellationToken: sessionCts.Token).ConfigureAwait(false);
            }
        }

        Action<CursorPositionPayload> onCursorPos = pos =>
        {
            _ = control.SendAsync(PacketType.CursorPosition, pos, cancellationToken: sessionCts.Token);
        };

        // Start capture/encode/send worker on a dedicated thread for deterministic frame pacing
        var videoTask = Task.Factory.StartNew(
            () =>
            {
                if (activeCodec == VideoCodecId.H264 && OperatingSystem.IsLinux() && linuxH264Obj is WaylandH264StreamSource linuxH264Run)
                {
                    RunLinuxH264Pipeline(
                        linuxH264Run,
                        sessionKeys,
                        udpSocket,
                        clientUdpEndPoint,
                        ref forceIdr,
                        ref idrRequests,
                        sessionCts.Token);
                }
                else if (activeCodec == VideoCodecId.H264 &&
                    OperatingSystem.IsWindowsVersionAtLeast(6, 2) &&
                    activeCapture is DxgiDesktopDuplicator dxgiRun &&
                    h264EncoderObj is MfH264HardwareEncoder h264Run)
                {
                    RunGpuH264Pipeline(
                        dxgiRun,
                        ref h264Run,
                        bitrateMbps,
                        injector as Win32InputInjector,
                        control,
                        sessionKeys,
                        udpSocket,
                        clientUdpEndPoint,
                        targetFps,
                        onCursorPos,
                        ref pendingWinMonitorSwitch,
                        ref forceIdr,
                        ref idrRequests,
                        sessionCts.Token);
                    h264EncoderObj = h264Run;
                }
                else if (activeCapture is not null)
                {
                    RunVideoPipeline(
                        activeCapture,
                        sessionKeys,
                        udpSocket,
                        clientUdpEndPoint,
                        targetFps,
                        downscale,
                        onCursorPos,
                        ref forceIdr,
                        ref idrRequests,
                        sessionCts.Token);
                }
            },
            sessionCts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        // Run TCP control/input loop on current async context
        try
        {
            await control.ReadLoopAsync((header, payload) =>
            {
                switch (header.Type)
                {
                    case PacketType.MouseMove when injector is not null && PacketCodec.TryReadPayload<MouseMovePayload>(payload, out var mm):
                        injector.InjectMouseMove(in mm);
                        break;

                    case PacketType.MouseButton when injector is not null && PacketCodec.TryReadPayload<MouseButtonPayload>(payload, out var mb):
                        injector.InjectMouseButton(in mb);
                        break;

                    case PacketType.MouseWheel when injector is not null && PacketCodec.TryReadPayload<MouseWheelPayload>(payload, out var mw):
                        injector.InjectMouseWheel(in mw);
                        break;

                    case PacketType.KeyEvent when injector is not null && PacketCodec.TryReadPayload<KeyEventPayload>(payload, out var ke):
                        injector.InjectKey(in ke);
                        break;

                    case PacketType.RequestIdr:
                        Volatile.Write(ref forceIdr, 1);
                        Interlocked.Increment(ref idrRequests);
                        break;

                    case PacketType.SwitchMonitor when PacketCodec.TryReadPayload<SwitchMonitorPayload>(payload, out var sm):
                        if (OperatingSystem.IsLinux() && linuxH264Obj is WaylandH264StreamSource linuxSw && activeCodec == VideoCodecId.H264)
                        {
                            if (linuxSw.SwitchMonitor(sm.MonitorIndex))
                            {
                                if (injector is UInputInjector uinj)
                                {
                                    uinj.SetActiveMonitorBounds(linuxSw.ActiveMonitorNativeRect, linuxSw.CombinedVirtualBounds);
                                }
                                Console.WriteLine($"[Session] Switched to Monitor #{sm.MonitorIndex + 1} ({linuxSw.Width}x{linuxSw.Height})");
                                _ = control.SendAsync(PacketType.MonitorSwitched, new MonitorSwitchedPayload
                                {
                                    ActiveMonitorIndex = (byte)linuxSw.ActiveMonitorIndex,
                                    MonitorCount = (byte)linuxSw.MonitorCount,
                                    Width = linuxSw.Width,
                                    Height = linuxSw.Height
                                }, cancellationToken: sessionCts.Token);
                            }
                        }
                        else if (OperatingSystem.IsWindowsVersionAtLeast(6, 2) && activeCapture is DxgiDesktopDuplicator)
                        {
                            Volatile.Write(ref pendingWinMonitorSwitch, sm.MonitorIndex);
                        }
                        break;

                    case PacketType.ClipboardText:
                        clipboardSync?.ApplyRemoteUtf8(payload);
                        break;

                    case PacketType.Ping when PacketCodec.TryReadPayload<PingPayload>(payload, out var ping):
                        _ = control.SendAsync(PacketType.Pong, ping, header.TimestampTicks, sessionCts.Token);
                        break;
                }
            }, sessionCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Session] Control channel closed: {ex.Message}");
        }
        finally
        {
            if (onCursorShape is not null && OperatingSystem.IsWindowsVersionAtLeast(6, 2) && activeCapture is DxgiDesktopDuplicator dxgiCleanup)
            {
                dxgiCleanup.CursorShapeChanged -= onCursorShape;
            }
            sessionCts.Cancel();
            try { await videoTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Trace.WriteLine($"[Session] Video worker ended with exception: {ex.Message}"); }

            if (clipboardTask is not null)
            {
                try { await clipboardTask.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Trace.WriteLine($"[Session] Clipboard worker ended with exception: {ex.Message}"); }
            }

            (h264EncoderObj as IDisposable)?.Dispose();
            sessionOwnedCapture?.Dispose();
        }
    }

    [SupportedOSPlatform("linux")]
    private static void RunLinuxH264Pipeline(
        WaylandH264StreamSource source,
        RemoteSessionKeys sessionKeys,
        Socket udpSocket,
        IPEndPoint clientUdpEndPoint,
        ref int forceIdr,
        ref long idrRequests,
        CancellationToken ct)
    {
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;

        int width = source.Width;
        int height = source.Height;
        int rawFrameBytes = width * height * 4;
        using var slicer = new UdpVideoSlicer(sessionKeys.AesKey, sessionKeys.NonceSalt);

        byte[] auBuf = ArrayPool<byte>.Shared.Rent(2 * 1024 * 1024);
        uint frameId = 0;

        long statsWindowStart = Stopwatch.GetTimestamp();
        long statsFramesSent = 0;
        long statsBytesSent = 0;

        source.RequestKeyFrame();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (Interlocked.Exchange(ref forceIdr, 0) != 0)
                {
                    source.RequestKeyFrame();
                }

                int bytes = source.ReadNextAccessUnit(auBuf, out bool isKeyFrame, out _, ct);
                if (bytes <= 0) break;

                width = source.Width;
                height = source.Height;
                rawFrameBytes = width * height * 4;

                frameId++;
                var flags = isKeyFrame ? VideoFrameFlags.KeyFrame : VideoFrameFlags.None;
                slicer.SendFrame(
                    udpSocket,
                    clientUdpEndPoint,
                    frameId,
                    auBuf.AsSpan(0, bytes),
                    (ushort)width,
                    (ushort)height,
                    flags,
                    VideoCodecId.H264,
                    Stopwatch.GetTimestamp());

                statsFramesSent++;
                statsBytesSent += bytes;

                long elapsedStats = Stopwatch.GetTimestamp() - statsWindowStart;
                if (elapsedStats >= Stopwatch.Frequency * 2)
                {
                    double sec = (double)elapsedStats / Stopwatch.Frequency;
                    double fps = statsFramesSent / sec;
                    double mbps = (statsBytesSent * 8.0) / (sec * 1_000_000.0);
                    double avgFrameKb = statsFramesSent > 0 ? (statsBytesSent / (double)statsFramesSent) / 1024.0 : 0;
                    double ratio = statsFramesSent > 0 ? (rawFrameBytes * statsFramesSent) / (double)Math.Max(1, statsBytesSent) : 0;

                    Console.WriteLine(
                        $"[Host H264] {fps,5:F1} FPS | {mbps,6:F2} Mbps | {avgFrameKb,6:F1} KB/f ({ratio,5:F0}x) | IDRs: {Interlocked.Read(ref idrRequests)}");

                    statsWindowStart = Stopwatch.GetTimestamp();
                    statsFramesSent = 0;
                    statsBytesSent = 0;
                }
            }
        }
        catch (SocketException ex)
        {
            Console.WriteLine($"[Video] UDP send ended: {ex.Message}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Host H264 ERROR] {ex}");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(auBuf);
        }
    }

    [SupportedOSPlatform("windows6.2")]
    private static unsafe void RunGpuH264Pipeline(
        DxgiDesktopDuplicator capture,
        ref MfH264HardwareEncoder encoder,
        int bitrateMbps,
        Win32InputInjector? winInjector,
        TcpControlChannel control,
        RemoteSessionKeys sessionKeys,
        Socket udpSocket,
        IPEndPoint clientUdpEndPoint,
        int targetFps,
        Action<CursorPositionPayload> onCursorPos,
        ref int pendingMonitorSwitch,
        ref int forceIdr,
        ref long idrRequests,
        CancellationToken ct)
    {
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;

        int width = encoder.Width;
        int height = encoder.Height;
        int rawFrameBytes = width * height * 4;
        using var slicer = new UdpVideoSlicer(sessionKeys.AesKey, sessionKeys.NonceSalt);

        byte[] bitstreamBuf = ArrayPool<byte>.Shared.Rent(2 * 1024 * 1024);
        uint frameId = 0;

        long frameIntervalTicks = Stopwatch.Frequency / targetFps;
        long nextFrameDeadline = Stopwatch.GetTimestamp();

        long statsWindowStart = Stopwatch.GetTimestamp();
        long statsFramesSent = 0;
        long statsBytesSent = 0;
        double statsEncodeMsSum = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int reqMonitor = Interlocked.Exchange(ref pendingMonitorSwitch, -1);
                if (reqMonitor >= 0 && capture.SwitchMonitor(reqMonitor))
                {
                    encoder.Dispose();
                    encoder = new MfH264HardwareEncoder(
                        capture.Device,
                        capture.Context,
                        capture.NativeWidth,
                        capture.NativeHeight,
                        targetFps,
                        bitrateMbps * 1_000_000);
                    width = encoder.Width;
                    height = encoder.Height;
                    rawFrameBytes = width * height * 4;
                    Volatile.Write(ref forceIdr, 1);

                    if (winInjector is not null)
                    {
                        var a = capture.ActiveDesktopRect;
                        var v = capture.VirtualDesktopRect;
                        winInjector.SetActiveMonitorBounds(a.Left, a.Top, a.Width, a.Height, v.Left, v.Top, v.Width, v.Height);
                    }

                    Console.WriteLine($"[Session] Switched to Windows Monitor #{reqMonitor + 1} ({width}x{height})");
                    _ = control.SendAsync(PacketType.MonitorSwitched, new MonitorSwitchedPayload
                    {
                        ActiveMonitorIndex = (byte)capture.ActiveMonitorIndex,
                        MonitorCount = (byte)Math.Clamp(capture.MonitorCount, 1, 8),
                        Width = width,
                        Height = height
                    }, cancellationToken: ct);
                }

                long now = Stopwatch.GetTimestamp();
                if (now < nextFrameDeadline)
                {
                    int sleepMs = (int)((nextFrameDeadline - now) * 1000 / Stopwatch.Frequency);
                    if (sleepMs > 1) Thread.Sleep(sleepMs - 1);
                    else Thread.Yield();
                    continue;
                }
                nextFrameDeadline = now + frameIntervalTicks;

                int encodedBytes = 0;
                bool isKeyFrame = false;
                double encodeMs = 0;
                bool idrRequested = Interlocked.Exchange(ref forceIdr, 0) != 0;
                var activeEncoder = encoder;

                var status = capture.TryAcquireGpuFrame(16, texPtr =>
                {
                    long encStart = Stopwatch.GetTimestamp();
                    encodedBytes = activeEncoder.EncodeGpuTexture(
                        (ID3D11Texture2D*)texPtr,
                        idrRequested,
                        bitstreamBuf,
                        out isKeyFrame);
                    encodeMs = (Stopwatch.GetTimestamp() - encStart) * 1000.0 / Stopwatch.Frequency;
                }, out var meta);

                if (meta.PointerUpdated)
                {
                    onCursorPos(new CursorPositionPayload
                    {
                        X = meta.PointerX,
                        Y = meta.PointerY,
                        Visible = meta.PointerVisible ? (byte)1 : (byte)0
                    });
                }

                if (status != CaptureStatus.FrameCaptured)
                {
                    if (idrRequested && capture.TryReplayLastGpuFrame(texPtr =>
                    {
                        long encStart = Stopwatch.GetTimestamp();
                        encodedBytes = activeEncoder.EncodeGpuTexture(
                            (ID3D11Texture2D*)texPtr,
                            forceKeyFrame: true,
                            bitstreamBuf,
                            out isKeyFrame);
                        encodeMs = (Stopwatch.GetTimestamp() - encStart) * 1000.0 / Stopwatch.Frequency;
                    }) && encodedBytes > 0)
                    {
                        // Fall through to send replayed IDR keyframe immediately.
                    }
                    else
                    {
                        if (idrRequested) Volatile.Write(ref forceIdr, 1);
                        continue;
                    }
                }

                if (encodedBytes <= 0)
                {
                    continue;
                }

                var flags = isKeyFrame ? VideoFrameFlags.KeyFrame : VideoFrameFlags.None;
                frameId++;
                slicer.SendFrame(
                    udpSocket,
                    clientUdpEndPoint,
                    frameId,
                    bitstreamBuf.AsSpan(0, encodedBytes),
                    (ushort)width,
                    (ushort)height,
                    flags,
                    VideoCodecId.H264,
                    meta.CaptureTimestampTicks == 0 ? Stopwatch.GetTimestamp() : meta.CaptureTimestampTicks);

                statsFramesSent++;
                statsBytesSent += encodedBytes;
                statsEncodeMsSum += encodeMs;

                long elapsedStats = Stopwatch.GetTimestamp() - statsWindowStart;
                if (elapsedStats >= Stopwatch.Frequency * 2)
                {
                    double sec = (double)elapsedStats / Stopwatch.Frequency;
                    double fps = statsFramesSent / sec;
                    double mbps = (statsBytesSent * 8.0) / (sec * 1_000_000.0);
                    double avgEnc = statsFramesSent > 0 ? statsEncodeMsSum / statsFramesSent : 0;
                    double avgFrameKb = statsFramesSent > 0 ? (statsBytesSent / (double)statsFramesSent) / 1024.0 : 0;
                    double ratio = statsFramesSent > 0 ? (rawFrameBytes * statsFramesSent) / (double)Math.Max(1, statsBytesSent) : 0;

                    Console.WriteLine(
                        $"[Host H264] {fps,5:F1} FPS | {mbps,6:F2} Mbps | {avgFrameKb,6:F1} KB/f ({ratio,5:F0}x) | GPU Enc {avgEnc,4:F2} ms | IDRs: {Interlocked.Read(ref idrRequests)}");

                    statsWindowStart = Stopwatch.GetTimestamp();
                    statsFramesSent = 0;
                    statsBytesSent = 0;
                    statsEncodeMsSum = 0;
                }
            }
        }
        catch (SocketException ex)
        {
            Console.WriteLine($"[Video] UDP send ended: {ex.Message}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Host H264 ERROR] {ex}");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bitstreamBuf);
        }
    }

    private static void RunVideoPipeline(
        IScreenCapture capture,
        RemoteSessionKeys sessionKeys,
        Socket udpSocket,
        IPEndPoint clientUdpEndPoint,
        int targetFps,
        byte downscale,
        Action<CursorPositionPayload> onCursorPos,
        ref int forceIdr,
        ref long idrRequests,
        CancellationToken ct)
    {
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;

        int width = capture.Width;
        int height = capture.Height;
        int rawFrameBytes = width * height * 4;

        using var encoder = new SimdXorLz4Encoder();
        using var slicer = new UdpVideoSlicer(sessionKeys.AesKey, sessionKeys.NonceSalt);

        byte[] frameBuffer = ArrayPool<byte>.Shared.Rent(rawFrameBytes);
        byte[] encodeBuffer = ArrayPool<byte>.Shared.Rent(encoder.GetMaxEncodedSize(width, height));
        bool hasCapturedAnyFrame = false;
        uint frameId = 0;

        long frameIntervalTicks = Stopwatch.Frequency / targetFps;
        long nextFrameDeadline = Stopwatch.GetTimestamp();

        long statsWindowStart = Stopwatch.GetTimestamp();
        long statsFramesSent = 0;
        long statsBytesSent = 0;
        double statsEncodeMsSum = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                long now = Stopwatch.GetTimestamp();
                if (now < nextFrameDeadline)
                {
                    int sleepMs = (int)((nextFrameDeadline - now) * 1000 / Stopwatch.Frequency);
                    if (sleepMs > 1) Thread.Sleep(sleepMs - 1);
                    else Thread.Yield();
                    continue;
                }
                nextFrameDeadline = now + frameIntervalTicks;

                var status = capture.TryAcquireFrame(frameBuffer.AsSpan(0, rawFrameBytes), timeoutMs: 16, out var meta);

                if (meta.PointerUpdated)
                {
                    onCursorPos(new CursorPositionPayload
                    {
                        X = meta.PointerX,
                        Y = meta.PointerY,
                        Visible = meta.PointerVisible ? (byte)1 : (byte)0
                    });
                }

                bool idrRequested = Interlocked.Exchange(ref forceIdr, 0) != 0;
                bool shouldSend = false;

                if (status == CaptureStatus.FrameCaptured)
                {
                    hasCapturedAnyFrame = true;
                    shouldSend = true;
                }
                else if (status == CaptureStatus.AccessLostReinitialized)
                {
                    encoder.Reset();
                    Volatile.Write(ref forceIdr, 1);
                    continue;
                }
                else if (idrRequested && hasCapturedAnyFrame)
                {
                    shouldSend = true;
                }

                if (!shouldSend)
                {
                    continue;
                }

                long encStart = Stopwatch.GetTimestamp();
                var encoded = encoder.Encode(
                    frameBuffer.AsSpan(0, rawFrameBytes),
                    width,
                    height,
                    forceKeyFrame: idrRequested,
                    encodeBuffer);
                double encodeMs = (Stopwatch.GetTimestamp() - encStart) * 1000.0 / Stopwatch.Frequency;

                var flags = encoded.Flags;
                if (downscale == 2) flags |= VideoFrameFlags.Downscaled2x;

                frameId++;
                slicer.SendFrame(
                    udpSocket,
                    clientUdpEndPoint,
                    frameId,
                    encodeBuffer.AsSpan(0, encoded.BytesWritten),
                    (ushort)width,
                    (ushort)height,
                    flags,
                    encoded.Codec,
                    meta.CaptureTimestampTicks == 0 ? encStart : meta.CaptureTimestampTicks);

                statsFramesSent++;
                statsBytesSent += encoded.BytesWritten;
                statsEncodeMsSum += encodeMs;

                long elapsedStats = Stopwatch.GetTimestamp() - statsWindowStart;
                if (elapsedStats >= Stopwatch.Frequency * 2)
                {
                    double sec = (double)elapsedStats / Stopwatch.Frequency;
                    double fps = statsFramesSent / sec;
                    double mbps = (statsBytesSent * 8.0) / (sec * 1_000_000.0);
                    double avgEnc = statsFramesSent > 0 ? statsEncodeMsSum / statsFramesSent : 0;
                    double avgFrameKb = statsFramesSent > 0 ? (statsBytesSent / (double)statsFramesSent) / 1024.0 : 0;
                    double ratio = statsFramesSent > 0 ? (rawFrameBytes * statsFramesSent) / (double)Math.Max(1, statsBytesSent) : 0;

                    Console.WriteLine(
                        $"[Host] {fps,5:F1} FPS | {mbps,6:F2} Mbps | {avgFrameKb,6:F1} KB/f ({ratio,5:F1}x) | Enc {avgEnc,4:F2} ms | IDRs: {Interlocked.Read(ref idrRequests)}");

                    statsWindowStart = Stopwatch.GetTimestamp();
                    statsFramesSent = 0;
                    statsBytesSent = 0;
                    statsEncodeMsSum = 0;
                }
            }
        }
        catch (SocketException ex)
        {
            Console.WriteLine($"[Video] UDP send ended: {ex.Message}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Host Video ERROR] {ex}");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frameBuffer);
            ArrayPool<byte>.Shared.Return(encodeBuffer);
        }
    }

    internal static void PrintUsage()
    {
        Console.WriteLine("Usage: Glacier.Remote.Host [options]");
        Console.WriteLine("  --psk <secret>      Pre-shared key for TLS 1.3 + HMAC authentication (required unless --psk-file or GLACIER_REMOTE_PSK is set)");
        Console.WriteLine("  --psk-file <path>   Read pre-shared key from a protected file (0600)");
        Console.WriteLine("  --port <port>       TCP control port (default: 47891)");
        Console.WriteLine("  --udp-port <port>   UDP video port (default: 47892)");
        Console.WriteLine("  --fps <1..240>      Target capture FPS (default: 60)");
        Console.WriteLine("  --scale <1|2>       1 = native resolution, 2 = 2x downscale (default: 1)");
        Console.WriteLine("  --codec <h264|lz4>  Video codec (default: h264 zero-copy GPU MFT / Wayland openh264)");
        Console.WriteLine("  --bitrate <mbps>    H.264 target bitrate in Mbps (default: 16)");
        Console.WriteLine("  --monitor <index>   Monitor output index (default: 0)");
        Console.WriteLine("  --no-input          Disable input injection (safe for view-only / loopback tests)");
        Console.WriteLine("  --no-discovery      Disable LAN UDP broadcast beacon");
        Console.WriteLine("  --probe             Capture one local frame and exit (no network listener)");
    }
}
