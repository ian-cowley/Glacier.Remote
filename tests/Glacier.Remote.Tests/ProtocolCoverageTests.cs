using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Codecs;
using Glacier.Remote.Protocol.Discovery;
using Glacier.Remote.Protocol.Security;
using Glacier.Remote.Protocol.Transport;
using Glacier.Remote.Protocol.Wire;
using Xunit;

namespace Glacier.Remote.Tests;

public sealed class ProtocolCoverageTests
{
    private sealed class FakeClipboardProvider : IClipboardProvider
    {
        public string? NextReadText { get; set; }
        public Exception? ReadException { get; set; }
        public Exception? WriteException { get; set; }
        public List<string> WrittenTexts { get; } = [];

        public string? TryReadTextIfChanged()
        {
            if (ReadException is not null) throw ReadException;
            string? val = NextReadText;
            NextReadText = null;
            return val;
        }

        public void WriteText(string text)
        {
            if (WriteException is not null) throw WriteException;
            WrittenTexts.Add(text);
        }
    }

    private sealed class ChunkedReadStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _chunkSize;
        private int _pos;

        public ChunkedReadStream(byte[] data, int chunkSize = 5)
        {
            _data = data;
            _chunkSize = Math.Max(1, chunkSize);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _data.Length) return 0;
            int n = Math.Min(Math.Min(count, _chunkSize), _data.Length - _pos);
            Buffer.BlockCopy(_data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= _data.Length) return ValueTask.FromResult(0);
            int n = Math.Min(Math.Min(buffer.Length, _chunkSize), _data.Length - _pos);
            _data.AsSpan(_pos, n).CopyTo(buffer.Span);
            _pos += n;
            return ValueTask.FromResult(n);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    [Fact]
    public void PacketCodec_And_ProtocolConstants_GuardsAndEdgeCases()
    {
        Assert.Equal(16, ProtocolConstants.PacketHeaderSize);
        Assert.Equal(20, ProtocolConstants.VideoSliceHeaderSize);
        Assert.Equal(ProtocolConstants.MaxUdpDatagramBytes - 36, ProtocolConstants.MaxVideoSlicePayloadBytes);

        Span<byte> tiny = stackalloc byte[4];
        var ping = new PingPayload { ClientTimestampTicks = 99 };
        Assert.Throws<ArgumentException>(() =>
        {
            Span<byte> buf = stackalloc byte[4];
            PacketCodec.WritePacket(buf, PacketType.Ping, 1, 2, in ping);
        });
        Assert.Throws<ArgumentException>(() =>
        {
            Span<byte> buf = stackalloc byte[4];
            PacketCodec.WriteRawPacket(buf, PacketType.ClipboardText, 1, 2, "hi"u8);
        });

        Span<byte> rawBuf = stackalloc byte[32];
        int written = PacketCodec.WriteRawPacket(rawBuf, PacketType.RequestIdr, 7, 1234, ReadOnlySpan<byte>.Empty);
        Assert.Equal(16, written);
        Assert.True(PacketCodec.TryReadHeader(rawBuf[..written], out var hdr));
        Assert.Equal(0, hdr.PayloadLength);
        Assert.Equal(7u, hdr.SequenceNumber);

        Assert.False(PacketCodec.TryReadHeader(tiny, out _));
        Assert.False(PacketCodec.TryReadPayload<PingPayload>(tiny, out _));

        var meta = new CaptureMetadata(1920, 1080, 1, 10, 20, true, true, 500);
        Assert.Equal(1920, meta.Width);
        var enc = new EncodedFrameResult(128, VideoFrameFlags.KeyFrame, VideoCodecId.SimdXorLz4);
        Assert.Equal(128, enc.BytesWritten);
    }

    [Fact]
    public void DoubleBufferedFrameSwap_ResizeAndEmptyConsumeGuards()
    {
        var swap = new DoubleBufferedFrameSwap(64);
        Assert.Equal(64, swap.ByteLength);
        Assert.Throws<ArgumentOutOfRangeException>(() => swap.Resize(-1));
        Assert.Throws<ArgumentNullException>(() => swap.ConsumeLatest(null!));
        Assert.False(swap.ConsumeLatest(_ => { }));

        byte[] large = new byte[256];
        Array.Fill(large, (byte)0x5A);
        Assert.True(swap.PublishFrame(large));
        Assert.False(swap.PublishFrame(large)); // coalesces while blit scheduled
        Assert.Equal(256, swap.ByteLength);

        swap.Resize(128);
        Assert.Equal(128, swap.ByteLength);

        byte[]? consumed = null;
        Assert.True(swap.ConsumeLatest(span => consumed = span.ToArray()));
        Assert.NotNull(consumed);
        Assert.Equal(256, consumed!.Length);

        // Shrink resize clamps front length branch
        swap.Resize(64);
        Assert.Equal(64, swap.ByteLength);

        // Grow resize clears unconsumed frame
        Assert.True(swap.PublishFrame(large.AsSpan(0, 64)));
        swap.Resize(512);
        Assert.False(swap.ConsumeLatest(_ => { }));

        // 0-byte frame does not invoke consume callback
        Assert.True(swap.PublishFrame(ReadOnlySpan<byte>.Empty));
        bool called = false;
        Assert.False(swap.ConsumeLatest(_ => called = true));
        Assert.False(called);
    }

    [Fact]
    public async Task ClipboardSyncAgent_AppliesRemoteAndWatchesLocalOverLoopback()
    {
        Assert.Throws<ArgumentNullException>(() => new ClipboardSyncAgent(null!));

        var provider = new FakeClipboardProvider();
        var agent = new ClipboardSyncAgent(provider);

        // Empty and oversized payloads are ignored
        agent.ApplyRemoteUtf8(ReadOnlySpan<byte>.Empty);
        agent.ApplyRemoteUtf8(new byte[60_001]);
        Assert.Empty(provider.WrittenTexts);

        // Valid payload applies once and deduplicates repeat
        agent.ApplyRemoteUtf8("hello-glacier"u8);
        agent.ApplyRemoteUtf8("hello-glacier"u8);
        Assert.Single(provider.WrittenTexts);
        Assert.Equal("hello-glacier", provider.WrittenTexts[0]);

        // Provider write failure is caught cleanly
        provider.WriteException = new InvalidOperationException("clipboard busy");
        agent.ApplyRemoteUtf8("second-text"u8);
        provider.WriteException = null;

        // Loopback watch loop
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acceptTask = listener.AcceptSocketAsync();
        var cliSock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await cliSock.ConnectAsync(IPAddress.Loopback, port);
        var srvSock = await acceptTask;

        await using var cliCtrl = new TcpControlChannel(cliSock);
        await using var srvCtrl = new TcpControlChannel(srvSock);

        provider.NextReadText = "initial-clipboard";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var received = new List<string>();

        var readTask = srvCtrl.ReadLoopAsync((hdr, payload) =>
        {
            if (hdr.Type == PacketType.ClipboardText)
            {
                received.Add(Encoding.UTF8.GetString(payload));
            }
        }, cts.Token);

        var watchTask = agent.RunWatchLoopAsync(cliCtrl, cts.Token);
        await Task.Delay(350);
        // Oversized local clipboard is ignored; valid update is sent
        provider.NextReadText = new string('x', 61_000);
        await Task.Delay(350);
        provider.NextReadText = "updated-from-host";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (received.Count == 0 && sw.ElapsedMilliseconds < 2500)
        {
            await Task.Delay(50);
        }

        // Duplicate same text does not re-send; provider read exception is tolerated
        provider.ReadException = new IOException("transient");
        await Task.Delay(300);

        cts.Cancel();
        await watchTask;
        try { await readTask; } catch (OperationCanceledException) { }

        Assert.Single(received);
        Assert.Equal("updated-from-host", received[0]);
    }

    [Fact]
    public async Task LanDiscovery_CodecAndLoopbackBroadcastListener_WorkEndToEnd()
    {
        // Truncated & bad-magic beacon rejections
        Assert.False(DiscoveryCodec.TryReadBeacon(new byte[4], IPAddress.Loopback, out _));

        Span<byte> beacon = stackalloc byte[128];
        string longName = new string('A', 80);
        int len = DiscoveryCodec.WriteBeacon(beacon, 47891, 47892, 1920, 1080, HostPlatform.Linux, longName);
        Assert.True(len <= 128);
        Assert.True(DiscoveryCodec.TryReadBeacon(beacon[..len], IPAddress.Loopback, out var parsed));
        Assert.Equal(HostPlatform.Linux, parsed.Platform);
        Assert.Equal(64, parsed.HostName.Length);

        // Truncated hostname length
        Assert.False(DiscoveryCodec.TryReadBeacon(beacon[..(len - 1)], IPAddress.Loopback, out _));

        // Corrupt magic
        beacon[0] ^= 0xFF;
        Assert.False(DiscoveryCodec.TryReadBeacon(beacon[..len], IPAddress.Loopback, out _));

        // Real UDP listener timeout returns null
        int testPort = 47995;
        using (var timeoutListener = new LanDiscoveryListener(testPort))
        {
            var none = await timeoutListener.DiscoverFirstAsync(TimeSpan.FromMilliseconds(120));
            Assert.Null(none);
            timeoutListener.Dispose(); // idempotent
        }

        // Broadcaster -> Listener on ephemeral test port via loopback send
        using var broadcaster = new LanDiscoveryBroadcaster(47891, 47892, 1280, 720, HostPlatform.Windows, "TEST-NODE", testPort);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var runTask = broadcaster.RunAsync(TimeSpan.FromMilliseconds(50), cts.Token);

        // Also deliver directly to loopback in case Windows blocks broadcast delivery to Any on some adapters
        using var directSender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        byte[] directBuf = new byte[128];
        int dLen = DiscoveryCodec.WriteBeacon(directBuf, 47891, 47892, 1280, 720, HostPlatform.Windows, "TEST-NODE");

        using var listener = new LanDiscoveryListener(testPort);
        var discoverTask = listener.DiscoverFirstAsync(TimeSpan.FromSeconds(2), cts.Token);
        await Task.Delay(60);
        directSender.SendTo(directBuf, 0, dLen, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, testPort));

        var found = await discoverTask;
        Assert.NotNull(found);
        Assert.Equal("TEST-NODE", found!.Value.HostName);
        Assert.Equal(1280, found.Value.Width);

        cts.Cancel();
        await runTask;
        broadcaster.Dispose();
    }

    [Fact]
    public void SimdXorLz4Codec_EdgeCases_ResetResolutionChangeAndDisposed()
    {
        using var encoder = new SimdXorLz4Encoder();
        using var decoder = new SimdXorLz4Decoder();

        Assert.Equal(VideoCodecId.SimdXorLz4, encoder.CodecId);
        Assert.Equal(VideoCodecId.SimdXorLz4, decoder.CodecId);

        byte[] smallFrame = new byte[10];
        byte[] outBuf = new byte[4096];
        Assert.Throws<ArgumentException>(() => encoder.Encode(smallFrame, 64, 64, false, outBuf));
        Assert.Throws<ArgumentException>(() => decoder.Decode(smallFrame, VideoFrameFlags.KeyFrame, 64, 64, smallFrame));

        // Delta before keyframe fails
        Assert.False(decoder.Decode(outBuf, VideoFrameFlags.XorDelta, 16, 16, new byte[16 * 16 * 4]));

        // Valid keyframe + Reset forces another keyframe + resolution change
        byte[] frame1 = new byte[16 * 16 * 4];
        Random.Shared.NextBytes(frame1);
        var r1 = encoder.Encode(frame1, 16, 16, false, outBuf);
        Assert.True((r1.Flags & VideoFrameFlags.KeyFrame) != 0);

        byte[] dec1 = new byte[frame1.Length];
        Assert.True(decoder.Decode(outBuf.AsSpan(0, r1.BytesWritten), r1.Flags, 16, 16, dec1));
        Assert.Equal(frame1, dec1);

        // Resolution change on delta fails cleanly
        Assert.False(decoder.Decode(outBuf.AsSpan(0, r1.BytesWritten), VideoFrameFlags.XorDelta, 32, 16, new byte[32 * 16 * 4]));

        // Uncompressed keyframe & uncompressed delta paths
        byte[] rawKf = new byte[16 * 16 * 4];
        Array.Fill(rawKf, (byte)0x11);
        byte[] dstRaw = new byte[rawKf.Length];
        Assert.True(decoder.Decode(rawKf, VideoFrameFlags.KeyFrame, 16, 16, dstRaw));
        Assert.Equal(rawKf, dstRaw);

        byte[] rawDelta = new byte[16 * 16 * 4];
        Array.Fill(rawDelta, (byte)0x01);
        Assert.True(decoder.Decode(rawDelta, VideoFrameFlags.XorDelta, 16, 16, dstRaw));
        Assert.All(dstRaw, b => Assert.Equal((byte)0x10, b));

        // Truncated uncompressed & invalid flags return false
        Assert.False(decoder.Decode(rawKf.AsSpan(0, 10), VideoFrameFlags.KeyFrame, 16, 16, dstRaw));
        Assert.False(decoder.Decode(rawDelta.AsSpan(0, 10), VideoFrameFlags.XorDelta, 16, 16, dstRaw));
        Assert.False(decoder.Decode(rawKf, VideoFrameFlags.None, 16, 16, dstRaw));

        encoder.Reset();
        var r2 = encoder.Encode(frame1, 16, 16, false, outBuf);
        Assert.True((r2.Flags & VideoFrameFlags.KeyFrame) != 0);

        byte[] frameBig = new byte[32 * 16 * 4];
        byte[] outBig = new byte[encoder.GetMaxEncodedSize(32, 16)];
        var r3 = encoder.Encode(frameBig, 32, 16, false, outBig);
        Assert.True((r3.Flags & VideoFrameFlags.KeyFrame) != 0);

        decoder.Reset();
        Assert.False(decoder.Decode(rawDelta, VideoFrameFlags.XorDelta, 16, 16, dstRaw));

        // SimdXor length guards + short tail (<16 bytes)
        byte[] a = [1, 2, 3, 4, 5];
        byte[] b = [5, 4, 3, 2, 1];
        byte[] dst = new byte[5];
        SimdXor.Xor(a, b, dst);
        SimdXor.XorInPlace(dst, b);
        Assert.Equal(a, dst);
        Assert.Throws<ArgumentException>(() => SimdXor.Xor(a, new byte[2], dst));
        Assert.Throws<ArgumentException>(() => SimdXor.XorInPlace(dst, new byte[2]));

        encoder.Dispose();
        encoder.Dispose();
        decoder.Dispose();
        decoder.Dispose();
        Assert.Throws<ObjectDisposedException>(() => encoder.Encode(frame1, 16, 16, false, outBuf));
        Assert.Throws<ObjectDisposedException>(() => decoder.Decode(outBuf, VideoFrameFlags.KeyFrame, 16, 16, dec1));
    }

    [Fact]
    public async Task TcpControlChannel_HandlesFragmentedReads_ValidationAndErrors()
    {
        Assert.Throws<ArgumentNullException>(() => new TcpControlChannel((Socket)null!));
        Assert.Throws<ArgumentNullException>(() => new TcpControlChannel((Stream)null!));

        // Multi-segment fragmented stream via ChunkedReadStream
        byte[] pkt1 = new byte[16 + Unsafe.SizeOf<PingPayload>()];
        PacketCodec.WritePacket(pkt1, PacketType.Ping, 1, 100, new PingPayload { ClientTimestampTicks = 42 });
        byte[] pkt2 = new byte[16 + 5];
        PacketCodec.WriteRawPacket(pkt2, PacketType.ClipboardText, 2, 200, "hello"u8);

        byte[] combined = [.. pkt1, .. pkt2];
        await using (var ch = new TcpControlChannel(new ChunkedReadStream(combined, chunkSize: 3)))
        {
            var (_, ping) = await ch.ReceiveExactAsync<PingPayload>(PacketType.Ping);
            Assert.Equal(42, ping.ClientTimestampTicks);

            var seen = new List<string>();
            await ch.ReadLoopAsync((hdr, payload) =>
            {
                if (hdr.Type == PacketType.ClipboardText)
                {
                    seen.Add(Encoding.UTF8.GetString(payload));
                }
            });
            Assert.Equal(["hello"], seen);
        }

        // Empty stream -> EndOfStreamException
        await using (var emptyCh = new TcpControlChannel(new MemoryStream([], writable: false)))
        {
            await Assert.ThrowsAsync<EndOfStreamException>(async () =>
                await emptyCh.ReceiveExactAsync<PingPayload>(PacketType.Ping));
        }

        await using (var emptyRawCh = new TcpControlChannel(new MemoryStream([], writable: false)))
        {
            await Assert.ThrowsAsync<EndOfStreamException>(async () =>
                await emptyRawCh.ReceiveExactRawAsync(PacketType.AuthChallenge, 1, 100));
        }

        // ReceiveExactRawAsync arg validation & error paths
        await using (var ch = new TcpControlChannel(new MemoryStream()))
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await ch.ReceiveExactRawAsync(PacketType.AuthChallenge, -1, 10));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await ch.ReceiveExactRawAsync(PacketType.AuthChallenge, 20, 10));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
                await ch.SendRawAsync(PacketType.ClipboardText, new byte[65536]));
        }

        // Wrong magic and wrong packet type in ReceiveExactAsync / ReceiveExactRawAsync / ReadLoopAsync
        byte[] badMagic = new byte[32];
        await using (var badMagicCh = new TcpControlChannel(new MemoryStream(badMagic, writable: false)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await badMagicCh.ReceiveExactAsync<PingPayload>(PacketType.Ping));
        }

        await using (var badMagicRawCh = new TcpControlChannel(new MemoryStream(badMagic, writable: false)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await badMagicRawCh.ReceiveExactRawAsync(PacketType.Ping, 0, 16));
        }

        await using (var badMagicLoopCh = new TcpControlChannel(new MemoryStream(badMagic, writable: false)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await badMagicLoopCh.ReadLoopAsync((_, _) => { }));
        }

        await using (var wrongTypeCh = new TcpControlChannel(new MemoryStream(pkt2, writable: false)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await wrongTypeCh.ReceiveExactAsync<PingPayload>(PacketType.Ping));
        }

        await using (var wrongLenRawCh = new TcpControlChannel(new MemoryStream(pkt2, writable: false)))
        {
            await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await wrongLenRawCh.ReceiveExactRawAsync(PacketType.ClipboardText, 10, 20));
        }

        // leaveOpen: true preserves stream and DisposeAsync is idempotent
        using var keepStream = new MemoryStream();
        var leaveCh = new TcpControlChannel(keepStream, leaveOpen: true);
        await leaveCh.SendRawAsync(PacketType.RequestIdr, ReadOnlyMemory<byte>.Empty);
        Assert.Equal(16, keepStream.Length);
        await leaveCh.DisposeAsync();
        await leaveCh.DisposeAsync();
        Assert.True(keepStream.CanWrite);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await leaveCh.SendAsync(PacketType.Ping, new PingPayload()));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await leaveCh.SendRawAsync(PacketType.ClipboardText, ReadOnlyMemory<byte>.Empty));
    }

    [Fact]
    public void UdpSlicerAndReassembler_GuardsEvictionAeadReplayAndEmptyFrame()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpVideoSlicer(maxDatagramBytes: 50));
        Assert.Throws<ArgumentException>(() => new UdpVideoSlicer(new byte[16], new byte[4]));
        Assert.Throws<ArgumentException>(() => new UdpVideoSlicer(new byte[32], new byte[2]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpVideoSlicer(new byte[32], new byte[4], maxDatagramBytes: 60));

        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpFrameReassembler(slotCount: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UdpFrameReassembler(slotCount: 2, maxFramePayloadBytes: 0));

        using var reassembler = new UdpFrameReassembler(slotCount: 2, maxDatagramBytes: 512);
        Assert.False(reassembler.IsAeadEnabled);
        Assert.Throws<ArgumentException>(() => reassembler.ConfigureAead(new byte[16], new byte[4]));
        Assert.Throws<ArgumentException>(() => reassembler.ConfigureAead(new byte[32], new byte[2]));

        using var tinyReassembler = new UdpFrameReassembler(slotCount: 2, maxDatagramBytes: 80);
        Assert.Throws<InvalidOperationException>(() => tinyReassembler.ConfigureAead(new byte[32], new byte[4]));

        // Plaintext mode ignores too-short, bad-magic, wrong-type, TotalPackets==0, TotalPayloadBytes==0
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(new byte[10], out _));
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(new byte[40], out _));

        byte[] wrongType = new byte[40];
        PacketCodec.WriteRawPacket(wrongType, PacketType.EncryptedVideoSlice, 1, 1, new byte[20]);
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(wrongType, out _));

        // Slot eviction when 3 incomplete frames arrive into slotCount=2
        var slicer = new UdpVideoSlicer(maxDatagramBytes: 512);
        Assert.False(slicer.IsAeadEnabled);
        Assert.True(slicer.MaxSlicePayloadBytes > 400);

        byte[] twoPacketPayload = new byte[600];
        Random.Shared.NextBytes(twoPacketPayload);
        var f1Slices = new List<byte[]>();
        var f2Slices = new List<byte[]>();
        var f3Slices = new List<byte[]>();
        slicer.SliceFrame(1, twoPacketPayload, 64, 64, VideoFrameFlags.XorDelta, VideoCodecId.SimdXorLz4, 1, dg => f1Slices.Add(dg.ToArray()));
        slicer.SliceFrame(2, twoPacketPayload, 64, 64, VideoFrameFlags.XorDelta, VideoCodecId.SimdXorLz4, 2, dg => f2Slices.Add(dg.ToArray()));
        slicer.SliceFrame(3, twoPacketPayload, 64, 64, VideoFrameFlags.XorDelta, VideoCodecId.SimdXorLz4, 3, dg => f3Slices.Add(dg.ToArray()));

        Assert.Equal(ReassembleStatus.Pending, reassembler.ProcessDatagram(f1Slices[0], out _));
        Assert.Equal(ReassembleStatus.Pending, reassembler.ProcessDatagram(f2Slices[0], out _));
        // Duplicate slice is harmlessly pending
        Assert.Equal(ReassembleStatus.Pending, reassembler.ProcessDatagram(f2Slices[0], out _));
        // Frame 3 evicts Frame 1
        Assert.Equal(ReassembleStatus.Pending, reassembler.ProcessDatagram(f3Slices[0], out _));
        Assert.True(reassembler.NeedsIdrRequest);
        Assert.Equal(1u, reassembler.LastDroppedFrameId);
        reassembler.ClearIdrRequest();
        Assert.False(reassembler.NeedsIdrRequest);

        // Complete Frame 3 evicts older incomplete Frame 2
        Assert.Equal(ReassembleStatus.FrameComplete, reassembler.ProcessDatagram(f3Slices[1], out _));
        // Older Frame 1/2 slices arriving after Frame 3 completes are ignored
        Assert.Equal(ReassembleStatus.Ignored, reassembler.ProcessDatagram(f1Slices[1], out _));

        // AEAD mode: large counter jump (>256) and out-of-window rejection (>256 behind)
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] salt = RandomNumberGenerator.GetBytes(4);
        using var aeadSlicer = new UdpVideoSlicer(key, salt, maxDatagramBytes: 512);
        Assert.True(aeadSlicer.IsAeadEnabled);
        using var aeadReassembler = new UdpFrameReassembler(slotCount: 2, maxDatagramBytes: 512);
        aeadReassembler.ConfigureAead(key, salt);
        Assert.True(aeadReassembler.IsAeadEnabled);

        byte[]? firstDg = null;
        aeadSlicer.SliceFrame(1, twoPacketPayload.AsSpan(0, 100), 64, 64, VideoFrameFlags.KeyFrame, VideoCodecId.SimdXorLz4, 1, dg => firstDg = dg.ToArray());
        Assert.Equal(ReassembleStatus.FrameComplete, aeadReassembler.ProcessDatagram(firstDg, out _));

        // Advance slicer counter past 270 to exercise shift >= 256 and diff >= 256 rejection
        for (uint fid = 2; fid <= 275; fid++)
        {
            byte[]? latest = null;
            aeadSlicer.SliceFrame(fid, twoPacketPayload.AsSpan(0, 100), 64, 64, VideoFrameFlags.XorDelta, VideoCodecId.SimdXorLz4, fid, dg => latest = dg.ToArray());
            if (fid == 275)
            {
                Assert.Equal(ReassembleStatus.FrameComplete, aeadReassembler.ProcessDatagram(latest, out _));
            }
        }

        // First datagram is now >256 behind -> rejected by anti-replay
        Assert.Equal(ReassembleStatus.Ignored, aeadReassembler.ProcessDatagram(firstDg, out _));

        // Large SendFrame (>32 packets) exercises Wi-Fi micro-burst pacing over loopback UDP
        using var tx = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        using var rx = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        rx.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        byte[] bigFrame = new byte[16_000];
        Random.Shared.NextBytes(bigFrame);
        int sent = aeadSlicer.SendFrame(tx, rx.LocalEndPoint!, 300, bigFrame, 320, 180, VideoFrameFlags.KeyFrame, VideoCodecId.SimdXorLz4, 100);
        Assert.True(sent > 32);

        // Empty payload slice sends 1 packet
        int emptySent = slicer.SliceFrame(99, ReadOnlySpan<byte>.Empty, 64, 64, VideoFrameFlags.KeyFrame, VideoCodecId.SimdXorLz4, 1, _ => { });
        Assert.Equal(1, emptySent);

        // Disposal guards
        slicer.Dispose();
        slicer.Dispose();
        Assert.Throws<ObjectDisposedException>(() =>
            slicer.SliceFrame(1, bigFrame, 64, 64, VideoFrameFlags.KeyFrame, VideoCodecId.SimdXorLz4, 1, _ => { }));
        Assert.Throws<ObjectDisposedException>(() =>
            slicer.SendFrame(tx, rx.LocalEndPoint!, 1, bigFrame, 64, 64, VideoFrameFlags.KeyFrame, VideoCodecId.SimdXorLz4, 1));

        reassembler.Dispose();
        reassembler.Dispose();
        Assert.Throws<ObjectDisposedException>(() => reassembler.ProcessDatagram(firstDg, out _));
        Assert.Throws<ObjectDisposedException>(() => reassembler.ConfigureAead(key, salt));
    }

    [Fact]
    public async Task RemoteAuthCrypto_ValidationAndRejectionPaths()
    {
        // ResolvePsk branches
        string tempDir = Path.Combine(Path.GetTempPath(), $"glacier_psk_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string? origEnv = Environment.GetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable);
        try
        {
            Assert.Equal("cli-secret", RemoteAuthCrypto.ResolvePsk("  cli-secret  ", null));

            string pskFile = Path.Combine(tempDir, "host.psk");
            File.WriteAllText(pskFile, "  file-secret \n");
            Assert.Equal("file-secret", RemoteAuthCrypto.ResolvePsk(null, pskFile));

            string emptyFile = Path.Combine(tempDir, "empty.psk");
            File.WriteAllText(emptyFile, "   ");
            Assert.Throws<InvalidDataException>(() => RemoteAuthCrypto.ResolvePsk(null, emptyFile));
            Assert.Throws<FileNotFoundException>(() => RemoteAuthCrypto.ResolvePsk(null, Path.Combine(tempDir, "missing.psk")));

            Environment.SetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable, "env-secret");
            Assert.Equal("env-secret", RemoteAuthCrypto.ResolvePsk(null, null));

            // RemoteAuthOptions.Validate bounds (exercised through DerivePskRootKey)
            byte[] keyOut = new byte[32];
            Assert.Throws<ArgumentOutOfRangeException>(() => RemoteAuthCrypto.DerivePskRootKey("abc", ReadOnlySpan<byte>.Empty, keyOut, new RemoteAuthOptions { Argon2idIterations = 0 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => RemoteAuthCrypto.DerivePskRootKey("abc", ReadOnlySpan<byte>.Empty, keyOut, new RemoteAuthOptions { Argon2idParallelism = 0 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => RemoteAuthCrypto.DerivePskRootKey("abc", ReadOnlySpan<byte>.Empty, keyOut, new RemoteAuthOptions { Argon2idMemoryKb = 8 }));

            // DerivePskRootKey & RemoteHostAuthContext guards
            Assert.Throws<ArgumentException>(() => RemoteAuthCrypto.DerivePskRootKey("", ReadOnlySpan<byte>.Empty, new byte[32]));
            Assert.Throws<ArgumentException>(() => RemoteAuthCrypto.DerivePskRootKey("abc", ReadOnlySpan<byte>.Empty, new byte[8]));
            Assert.Throws<ArgumentException>(() => RemoteAuthCrypto.DerivePskRootKey("abc", new byte[4], new byte[32]));
            Assert.Throws<ArgumentException>(() => RemoteHostAuthContext.Create("   "));

            var fastOpts = new RemoteAuthOptions
            {
                Argon2idIterations = 1,
                Argon2idMemoryKb = 64,
                Argon2idParallelism = 1,
                AllowUnsafeWeakArgon2idForTesting = true
            };
            var hostCtx = RemoteHostAuthContext.Create("test-psk", fastOpts);
            hostCtx.Dispose();
            hostCtx.Dispose();

            // WriteAuthenticatedUdpPunch buffer guard
            Assert.Throws<ArgumentException>(() => RemoteAuthCrypto.WriteAuthenticatedUdpPunch(new byte[8], new byte[32], new byte[4], 1));

            // RemoteSecretStore validation guards
            Assert.Throws<ArgumentException>(() => RemoteSecretStore.EncryptWithKeyFile("secret", " "));
            Assert.Throws<ArgumentException>(() => RemoteSecretStore.DecryptWithKeyFile("GCM3:AAAA", " "));
            Assert.Throws<CryptographicException>(() => RemoteSecretStore.DecryptWithKeyFile("UNKNOWN:AAAA", tempDir));

            // PerformServerAuthAsync & PerformClientAuthAsync argument guards + server rejecting bad AuthProof version
            using X509Certificate2 cert = RemoteAuthCrypto.CreateEphemeralServerCertificate();
            byte[] certHash = RemoteAuthCrypto.ComputeCertificateSha256(cert);
            using var hostAuth = RemoteAuthCrypto.CreateHostAuthContext("test-psk", fastOpts);

            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                RemoteAuthCrypto.PerformServerAuthAsync(null!, certHash, hostAuth, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentNullException>(() =>
                RemoteAuthCrypto.PerformClientAuthAsync(null!, certHash, "test-psk", CancellationToken.None));

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            using var dummySock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var acc = listener.AcceptSocketAsync();
            await dummySock.ConnectAsync(IPAddress.Loopback, port);
            var srvSock = await acc;

            await using var cliCtrl = new TcpControlChannel(dummySock);
            await using var srvCtrl = new TcpControlChannel(srvSock);

            await Assert.ThrowsAsync<ArgumentException>(() =>
                RemoteAuthCrypto.PerformServerAuthAsync(srvCtrl, new byte[16], hostAuth, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                RemoteAuthCrypto.PerformServerAuthAsync(srvCtrl, certHash, "", CancellationToken.None, fastOpts));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                RemoteAuthCrypto.PerformClientAuthAsync(cliCtrl, certHash, "", CancellationToken.None, fastOpts));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                RemoteAuthCrypto.PerformClientAuthAsync(cliCtrl, new byte[16], "test-psk", CancellationToken.None, fastOpts));

            // Server sends AuthChallenge -> rogue client sends AuthProof with wrong Version=1 -> server sends AuthResult(rejected) and throws
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var srvRejectTask = Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                RemoteAuthCrypto.PerformServerAuthAsync(srvCtrl, certHash, hostAuth, cts.Token));

            var (_, _) = await cliCtrl.ReceiveExactRawAsync(PacketType.AuthChallenge, RemoteAuthCrypto.AuthChallengeV3Size, RemoteAuthCrypto.AuthChallengeV3Size, cts.Token);
            byte[] badProof = new byte[RemoteAuthCrypto.AuthProofV3Size];
            BinaryPrimitives.WriteUInt16LittleEndian(badProof.AsSpan(0, 2), 1); // wrong version
            await cliCtrl.SendRawAsync(PacketType.AuthProof, badProof, cancellationToken: cts.Token);
            await srvRejectTask;

            var (_, rejectRes) = await cliCtrl.ReceiveExactRawAsync(PacketType.AuthResult, RemoteAuthCrypto.AuthResultV3Size, RemoteAuthCrypto.AuthResultV3Size, cts.Token);
            Assert.Equal((byte)0, rejectRes[2]);

            // Client receives AuthChallenge with Version=2 -> PerformClientAuthAsync throws UnauthorizedAccessException
            using var cliSock2 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var acc2 = listener.AcceptSocketAsync();
            await cliSock2.ConnectAsync(IPAddress.Loopback, port);
            var srvSock2 = await acc2;
            await using var cliCtrl2 = new TcpControlChannel(cliSock2);
            await using var srvCtrl2 = new TcpControlChannel(srvSock2);

            byte[] badChal = new byte[RemoteAuthCrypto.AuthChallengeV3Size];
            BinaryPrimitives.WriteUInt16LittleEndian(badChal.AsSpan(0, 2), 2); // bad version
            await srvCtrl2.SendRawAsync(PacketType.AuthChallenge, badChal, cancellationToken: cts.Token);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                RemoteAuthCrypto.PerformClientAuthAsync(cliCtrl2, certHash, "test-psk", cts.Token, fastOpts));
        }
        finally
        {
            Environment.SetEnvironmentVariable(RemoteAuthCrypto.PskEnvironmentVariable, origEnv);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ClientAndHost_CliUsageAndMissingPskFile_HandleCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"glacier_cli_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Direct PrintUsage coverage on Host & Client
            Glacier.Remote.Host.Program.PrintUsage();
            if (OperatingSystem.IsWindowsVersionAtLeast(6, 2))
            {
                Glacier.Remote.Client.Program.PrintUsage();
            }

            Assert.Equal(0, await Glacier.Remote.Host.Program.Main(["--help"]));
            Assert.Equal(1, await Glacier.Remote.Host.Program.Main(["--psk-file", Path.Combine(tempDir, "missing.psk")]));

            string emptyPsk = Path.Combine(tempDir, "empty.psk");
            File.WriteAllText(emptyPsk, "  ");
            Assert.Equal(1, await Glacier.Remote.Host.Program.Main(["--psk-file", emptyPsk]));

            if (OperatingSystem.IsWindowsVersionAtLeast(6, 2))
            {
                Assert.Equal(0, await Glacier.Remote.Client.Program.Main(["--help"]));
                Assert.Equal(1, await Glacier.Remote.Client.Program.Main(["--psk-file", Path.Combine(tempDir, "missing.psk")]));
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
