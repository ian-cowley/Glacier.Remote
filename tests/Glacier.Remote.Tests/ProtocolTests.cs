using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Glacier.Remote.Capture.Windows;
using Glacier.Remote.Protocol.Codecs;
using Glacier.Remote.Protocol.Discovery;
using Glacier.Remote.Protocol.Transport;
using Glacier.Remote.Protocol.Wire;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Xunit;
using static TerraFX.Interop.DirectX.D3D_DRIVER_TYPE;
using static TerraFX.Interop.DirectX.D3D_FEATURE_LEVEL;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;

namespace Glacier.Remote.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void PacketHeader_IsCompact16Bytes_AndRoundTripsZeroAlloc()
    {
        Assert.Equal(16, Unsafe.SizeOf<PacketHeader>());
        Assert.Equal(20, Unsafe.SizeOf<VideoSliceHeader>());

        Span<byte> buf = stackalloc byte[64];
        var move = new MouseMovePayload { NormalizedX = 32768, NormalizedY = 65535, Flags = 1 };
        long ts = Stopwatch.GetTimestamp();

        int written = PacketCodec.WritePacket(buf, PacketType.MouseMove, 42, ts, in move);
        Assert.Equal(16 + Unsafe.SizeOf<MouseMovePayload>(), written);

        Assert.True(PacketCodec.TryReadHeader(buf.Slice(0, written), out var header));
        Assert.Equal(ProtocolConstants.Magic, header.Magic);
        Assert.Equal(PacketType.MouseMove, header.Type);
        Assert.Equal(42u, header.SequenceNumber);
        Assert.Equal(ts, header.TimestampTicks);

        Assert.True(PacketCodec.TryReadPayload<MouseMovePayload>(buf.Slice(16, header.PayloadLength), out var parsed));
        Assert.Equal(32768, parsed.NormalizedX);
        Assert.Equal(65535, parsed.NormalizedY);
        Assert.Equal(1, parsed.Flags);

        // Corrupt magic must fail
        buf[0] = 0x00;
        Assert.False(PacketCodec.TryReadHeader(buf, out _));
    }

    [Fact]
    public void UdpSlicerAndReassembler_HandlesOutOfOrderAndDuplicates()
    {
        var slicer = new UdpVideoSlicer();
        using var reassembler = new UdpFrameReassembler(slotCount: 4);

        byte[] payload = new byte[50_000];
        Random.Shared.NextBytes(payload);

        var datagrams = new List<byte[]>();
        int packetCount = slicer.SliceFrame(
            frameId: 1,
            payload,
            width: 1920,
            height: 1080,
            VideoFrameFlags.KeyFrame | VideoFrameFlags.Lz4Compressed,
            VideoCodecId.SimdXorLz4,
            timestampTicks: 123456,
            dg => datagrams.Add(dg.ToArray()));

        Assert.True(packetCount > 30);

        // Shuffle out of order and duplicate a couple of packets
        var shuffled = datagrams.OrderBy(_ => Random.Shared.Next()).ToList();
        shuffled.Insert(5, datagrams[0]);
        shuffled.Insert(10, datagrams[^1]);

        bool completed = false;
        byte[]? reassembledBytes = null;

        foreach (var dg in shuffled)
        {
            var status = reassembler.ProcessDatagram(dg, out var frame);
            if (status == ReassembleStatus.FrameComplete)
            {
                completed = true;
                Assert.Equal(1u, frame.FrameId);
                Assert.Equal(1920, frame.Width);
                Assert.Equal(1080, frame.Height);
                reassembledBytes = frame.Payload.ToArray();
            }
        }

        Assert.True(completed);
        Assert.NotNull(reassembledBytes);
        Assert.Equal(payload, reassembledBytes);
        Assert.False(reassembler.NeedsIdrRequest);
        Assert.Equal(1, reassembler.TotalFramesCompleted);
        Assert.Equal(0, reassembler.TotalFramesDropped);
    }

    [Fact]
    public void UdpReassembler_DetectsDroppedPFrame_AndRequestsIdr_ThenClearsOnKeyFrame()
    {
        var slicer = new UdpVideoSlicer();
        using var reassembler = new UdpFrameReassembler(slotCount: 4);

        byte[] frame1 = new byte[4000];
        byte[] frame2 = new byte[4000];
        byte[] frame3 = new byte[4000];
        byte[] frame4Idr = new byte[4000];
        Random.Shared.NextBytes(frame1);
        Random.Shared.NextBytes(frame2);
        Random.Shared.NextBytes(frame3);
        Random.Shared.NextBytes(frame4Idr);

        // Frame 1 (KeyFrame) arrives completely
        slicer.SliceFrame(1, frame1, 640, 480, VideoFrameFlags.KeyFrame, VideoCodecId.SimdXorLz4, 1, dg =>
        {
            reassembler.ProcessDatagram(dg.Span, out _);
        });
        Assert.Equal(1, reassembler.TotalFramesCompleted);
        Assert.False(reassembler.NeedsIdrRequest);

        // Frame 2 (Delta) drops its last packet
        var f2Packets = new List<byte[]>();
        slicer.SliceFrame(2, frame2, 640, 480, VideoFrameFlags.XorDelta, VideoCodecId.SimdXorLz4, 2, dg => f2Packets.Add(dg.ToArray()));
        Assert.True(f2Packets.Count >= 3);
        for (int i = 0; i < f2Packets.Count - 1; i++)
        {
            Assert.Equal(ReassembleStatus.Pending, reassembler.ProcessDatagram(f2Packets[i], out _));
        }

        // Frame 3 (Delta) arrives completely -> should trigger NeedsIdrRequest because Frame 2 was dropped!
        bool f3Complete = false;
        slicer.SliceFrame(3, frame3, 640, 480, VideoFrameFlags.XorDelta, VideoCodecId.SimdXorLz4, 3, dg =>
        {
            if (reassembler.ProcessDatagram(dg.Span, out _) == ReassembleStatus.FrameComplete)
            {
                f3Complete = true;
            }
        });

        Assert.True(f3Complete);
        Assert.True(reassembler.NeedsIdrRequest);
        Assert.True(reassembler.TotalFramesDropped >= 1);

        // Frame 4 (IDR KeyFrame) arrives completely -> clears NeedsIdrRequest
        slicer.SliceFrame(4, frame4Idr, 640, 480, VideoFrameFlags.KeyFrame, VideoCodecId.SimdXorLz4, 4, dg =>
        {
            reassembler.ProcessDatagram(dg.Span, out _);
        });
        Assert.False(reassembler.NeedsIdrRequest);
    }

    [Fact]
    public void SimdXorLz4Codec_RoundTripsKeyFrame_StaticDelta_AndDirtyRegion()
    {
        const int width = 320;
        const int height = 180;
        int frameBytes = width * height * 4;

        using var encoder = new SimdXorLz4Encoder();
        using var decoder = new SimdXorLz4Decoder();

        byte[] srcFrame = new byte[frameBytes];
        byte[] encodedBuf = new byte[encoder.GetMaxEncodedSize(width, height)];
        byte[] decodedFrame = new byte[frameBytes];

        // Create a realistic gradient desktop pattern
        for (int i = 0; i < frameBytes; i += 4)
        {
            srcFrame[i] = (byte)((i / 4) & 0xFF);
            srcFrame[i + 1] = (byte)(((i / 4) >> 4) & 0xFF);
            srcFrame[i + 2] = 0x30;
            srcFrame[i + 3] = 0xFF;
        }

        // 1. Keyframe
        var kf = encoder.Encode(srcFrame, width, height, forceKeyFrame: false, encodedBuf);
        Assert.True((kf.Flags & VideoFrameFlags.KeyFrame) != 0);
        Assert.True(decoder.Decode(encodedBuf.AsSpan(0, kf.BytesWritten), kf.Flags, width, height, decodedFrame));
        Assert.Equal(srcFrame, decodedFrame);

        // 2. Identical frame -> XOR produces all 0x00 -> LZ4 compresses > 100x
        var staticDelta = encoder.Encode(srcFrame, width, height, forceKeyFrame: false, encodedBuf);
        Assert.True((staticDelta.Flags & VideoFrameFlags.XorDelta) != 0);
        double compressionRatio = (double)frameBytes / staticDelta.BytesWritten;
        Assert.True(compressionRatio > 100.0, $"Expected >100x compression on static delta, got {compressionRatio:F1}x");
        Assert.True(decoder.Decode(encodedBuf.AsSpan(0, staticDelta.BytesWritten), staticDelta.Flags, width, height, decodedFrame));
        Assert.Equal(srcFrame, decodedFrame);

        // 3. Modify a small 32x32 dirty rect
        for (int y = 20; y < 52; y++)
        {
            for (int x = 40; x < 72; x++)
            {
                int idx = (y * width + x) * 4;
                srcFrame[idx] = 0xAA;
                srcFrame[idx + 1] = 0xBB;
                srcFrame[idx + 2] = 0xCC;
            }
        }

        var dirtyDelta = encoder.Encode(srcFrame, width, height, forceKeyFrame: false, encodedBuf);
        Assert.True(dirtyDelta.BytesWritten < frameBytes / 20);
        Assert.True(decoder.Decode(encodedBuf.AsSpan(0, dirtyDelta.BytesWritten), dirtyDelta.Flags, width, height, decodedFrame));
        Assert.Equal(srcFrame, decodedFrame);
    }

    [Fact]
    public void SimdXor_HandlesUnalignedTailLengths()
    {
        // 77 bytes = 2x Vector256 (64 bytes) + 13-byte scalar tail
        byte[] a = new byte[77];
        byte[] b = new byte[77];
        byte[] xorOut = new byte[77];
        Random.Shared.NextBytes(a);
        Random.Shared.NextBytes(b);

        SimdXor.Xor(a, b, xorOut);
        for (int i = 0; i < a.Length; i++)
        {
            Assert.Equal((byte)(a[i] ^ b[i]), xorOut[i]);
        }

        // XorInPlace(b, xorOut) must reconstruct a
        SimdXor.XorInPlace(b, xorOut);
        Assert.Equal(a, b);
    }

    [Fact]
    public void DiscoveryCodec_RoundTripsHostMetadata()
    {
        Span<byte> buf = stackalloc byte[128];
        int len = DiscoveryCodec.WriteBeacon(buf, 47891, 47892, 2560, 1440, HostPlatform.Windows, "GLACIER-WORKSTATION");

        Assert.True(DiscoveryCodec.TryReadBeacon(buf.Slice(0, len), IPAddress.Parse("192.168.1.50"), out var host));
        Assert.Equal(IPAddress.Parse("192.168.1.50"), host.Address);
        Assert.Equal(47891, host.ControlPort);
        Assert.Equal(47892, host.VideoPort);
        Assert.Equal(2560, host.Width);
        Assert.Equal(1440, host.Height);
        Assert.Equal(HostPlatform.Windows, host.Platform);
        Assert.Equal("GLACIER-WORKSTATION", host.HostName);
    }

    [Fact]
    public async Task Loopback_DualChannel_Handshake_Input_And_VideoStream_EndToEnd()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        int tcpPort = ((IPEndPoint)listener.LocalEndPoint!).Port;

        using var hostUdp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        hostUdp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        ushort hostUdpPort = (ushort)((IPEndPoint)hostUdp.LocalEndPoint!).Port;

        using var clientUdp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        clientUdp.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        ushort clientUdpPort = (ushort)((IPEndPoint)clientUdp.LocalEndPoint!).Port;

        var acceptTask = listener.AcceptAsync();

        var clientTcp = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await clientTcp.ConnectAsync(new IPEndPoint(IPAddress.Loopback, tcpPort));
        var serverTcp = await acceptTask;

        await using var clientCtrl = new TcpControlChannel(clientTcp);
        await using var serverCtrl = new TcpControlChannel(serverTcp);

        // Handshake
        await clientCtrl.SendAsync(PacketType.HandshakeRequest, new HandshakeRequestPayload
        {
            Version = ProtocolConstants.Version,
            ClientUdpPort = clientUdpPort,
            PreferredCodec = VideoCodecId.SimdXorLz4,
            MaxDatagramBytes = ProtocolConstants.MaxUdpDatagramBytes
        });

        var (_, req) = await serverCtrl.ReceiveExactAsync<HandshakeRequestPayload>(PacketType.HandshakeRequest);
        Assert.Equal(clientUdpPort, req.ClientUdpPort);

        const int w = 128, h = 64;
        await serverCtrl.SendAsync(PacketType.HandshakeResponse, new HandshakeResponsePayload
        {
            Version = ProtocolConstants.Version,
            HostUdpPort = hostUdpPort,
            Width = w,
            Height = h,
            RefreshRateHz = 60,
            Codec = VideoCodecId.SimdXorLz4,
            DownscaleFactor = 1
        });

        var (_, resp) = await clientCtrl.ReceiveExactAsync<HandshakeResponsePayload>(PacketType.HandshakeResponse);
        Assert.Equal(w, resp.Width);
        Assert.Equal(h, resp.Height);

        // Send a synthetic encoded video frame over UDP loopback
        using var encoder = new SimdXorLz4Encoder();
        using var decoder = new SimdXorLz4Decoder();
        var slicer = new UdpVideoSlicer();
        using var reassembler = new UdpFrameReassembler();

        byte[] raw = new byte[w * h * 4];
        Random.Shared.NextBytes(raw);
        byte[] encBuf = new byte[encoder.GetMaxEncodedSize(w, h)];
        var encoded = encoder.Encode(raw, w, h, forceKeyFrame: true, encBuf);

        int sentPackets = slicer.SendFrame(
            hostUdp,
            new IPEndPoint(IPAddress.Loopback, clientUdpPort),
            frameId: 1,
            encBuf.AsSpan(0, encoded.BytesWritten),
            w,
            h,
            encoded.Flags,
            encoded.Codec,
            Stopwatch.GetTimestamp());

        byte[] rxBuf = new byte[2048];
        byte[] decoded = new byte[w * h * 4];
        bool frameDecoded = false;

        for (int i = 0; i < sentPackets; i++)
        {
            int n = clientUdp.Receive(rxBuf);
            if (reassembler.ProcessDatagram(rxBuf.AsSpan(0, n), out var frame) == ReassembleStatus.FrameComplete)
            {
                frameDecoded = decoder.Decode(frame.Payload, frame.Flags, frame.Width, frame.Height, decoded);
            }
        }

        Assert.True(frameDecoded);
        Assert.Equal(raw, decoded);
    }

    [Fact]
    public unsafe void WindowsGpu_H264HardwareEncoder_EncodesSyntheticTexture()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 2)) return;

        D3D_FEATURE_LEVEL* levels = stackalloc D3D_FEATURE_LEVEL[] { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
        D3D_FEATURE_LEVEL chosen = default;
        ID3D11Device* device = null;
        ID3D11DeviceContext* context = null;

        HRESULT hr = D3D11CreateDevice(
            null, D3D_DRIVER_TYPE_HARDWARE, HMODULE.NULL,
            (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            levels, 2, D3D11.D3D11_SDK_VERSION, &device, &chosen, &context);
        if (FAILED(hr) || device == null) return;

        ID3D11Texture2D* tex = null;
        try
        {
            ID3D10Multithread* mt = null;
            Guid mtGuid = typeof(ID3D10Multithread).GUID;
            if (SUCCEEDED(device->QueryInterface(&mtGuid, (void**)&mt)) && mt != null)
            {
                mt->SetMultithreadProtected(TRUE);
                mt->Release();
            }

            const int w = 1280, h = 720;
            byte[] pixels = new byte[w * h * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = 0x40; pixels[i + 1] = 0x80; pixels[i + 2] = 0xC0; pixels[i + 3] = 0xFF;
            }

            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = w, Height = h, MipLevels = 1, ArraySize = 1,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_SHADER_RESOURCE
            };

            fixed (byte* p = pixels)
            {
                var init = new D3D11_SUBRESOURCE_DATA { pSysMem = p, SysMemPitch = w * 4 };
                hr = device->CreateTexture2D(&desc, &init, &tex);
                Assert.True(SUCCEEDED(hr));
            }

            using var encoder = new MfH264HardwareEncoder(device, context, w, h, 60, 8_000_000);
            byte[] outBuf = new byte[512 * 1024];
            int totalBytes = 0;

            for (int f = 0; f < 5; f++)
            {
                int written = encoder.EncodeGpuTexture(tex, forceKeyFrame: f == 0, outBuf, out bool isKf);
                totalBytes += written;
            }

            Assert.True(totalBytes > 0, $"Expected H.264 output bytes from '{encoder.EncoderName}', got 0.");
        }
        finally
        {
            if (tex != null) tex->Release();
            if (context != null) context->Release();
            if (device != null) device->Release();
        }
    }

    [Fact]
    public void UdpReassembler_RejectsOversizedPayload_AndHandlesFrameIdWraparound()
    {
        using var reassembler = new UdpFrameReassembler(slotCount: 4);

        // 1. Oversized TotalPayloadBytes (e.g. int.MaxValue) must be safely ignored without OOM
        byte[] malicious = new byte[Unsafe.SizeOf<PacketHeader>() + Unsafe.SizeOf<VideoSliceHeader>() + 16];
        var hdr = new PacketHeader
        {
            Magic = ProtocolConstants.Magic,
            Type = PacketType.VideoSlice,
            SequenceNumber = 1,
            PayloadLength = (ushort)(Unsafe.SizeOf<VideoSliceHeader>() + 16),
            TimestampTicks = 1
        };
        var sliceHdr = new VideoSliceHeader
        {
            FrameId = 10,
            PacketIndex = 0,
            TotalPackets = 1,
            TotalPayloadBytes = int.MaxValue,
            Width = 1920,
            Height = 1080,
            Flags = VideoFrameFlags.KeyFrame,
            Codec = VideoCodecId.SimdXorLz4
        };
        MemoryMarshal.Write(malicious.AsSpan(0), in hdr);
        MemoryMarshal.Write(malicious.AsSpan(Unsafe.SizeOf<PacketHeader>()), in sliceHdr);
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(malicious, out _));

        // 2. FrameId wraparound from uint.MaxValue -> 0 must not falsely mark dropped frames or request IDR
        var slicer = new UdpVideoSlicer();
        byte[] payload = new byte[256];
        Random.Shared.NextBytes(payload);

        Assert.Equal(ReassembleStatus.FrameComplete, DeliverSingleSlice(slicer, reassembler, uint.MaxValue, payload, VideoFrameFlags.KeyFrame));
        Assert.False(reassembler.NeedsIdrRequest);
        Assert.Equal(0, reassembler.TotalFramesDropped);

        Assert.Equal(ReassembleStatus.FrameComplete, DeliverSingleSlice(slicer, reassembler, 0u, payload, VideoFrameFlags.XorDelta));
        Assert.False(reassembler.NeedsIdrRequest);
        Assert.Equal(0, reassembler.TotalFramesDropped);

        static ReassembleStatus DeliverSingleSlice(UdpVideoSlicer s, UdpFrameReassembler r, uint frameId, byte[] data, VideoFrameFlags flags)
        {
            ReassembleStatus status = ReassembleStatus.Ignored;
            s.SliceFrame(frameId, data, 320, 180, flags, VideoCodecId.SimdXorLz4, frameId, dg =>
            {
                status = r.ProcessDatagram(dg.Span, out _);
            });
            return status;
        }
    }
}
