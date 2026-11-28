using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.Protocol.Transport;

/// <summary>
/// Slices an encoded video frame into MTU-safe UDP datagrams with zero per-packet heap allocations.
/// Supports optional AES-256-GCM AEAD encryption (<see cref="PacketType.EncryptedVideoSlice"/>).
/// </summary>
public sealed class UdpVideoSlicer : IDisposable
{
    private const int AeadCounterSize = 8;
    private const int AeadTagSize = 16;
    private const int NonceSaltSize = 4;

    private readonly byte[] _datagramBuffer;
    private readonly byte[]? _plaintextScratch;
    private readonly byte[]? _nonceSalt;
    private readonly AesGcm? _aesGcm;
    private readonly int _maxSlicePayloadBytes;
    private uint _sequenceNumber;
    private ulong _aeadCounter;
    private bool _disposed;

    public UdpVideoSlicer(int maxDatagramBytes = ProtocolConstants.MaxUdpDatagramBytes)
    {
        int overhead = Unsafe.SizeOf<PacketHeader>() + Unsafe.SizeOf<VideoSliceHeader>();
        if (maxDatagramBytes <= overhead + 64)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDatagramBytes));
        }

        _datagramBuffer = new byte[maxDatagramBytes];
        _maxSlicePayloadBytes = maxDatagramBytes - overhead;
    }

    public UdpVideoSlicer(
        ReadOnlySpan<byte> aesKey32,
        ReadOnlySpan<byte> nonceSalt4,
        int maxDatagramBytes = ProtocolConstants.MaxUdpDatagramBytes)
    {
        if (aesKey32.Length != 32) throw new ArgumentException("AES-256-GCM key must be 32 bytes.", nameof(aesKey32));
        if (nonceSalt4.Length != NonceSaltSize) throw new ArgumentException("Nonce salt must be 4 bytes.", nameof(nonceSalt4));

        int overhead = Unsafe.SizeOf<PacketHeader>() + AeadCounterSize + Unsafe.SizeOf<VideoSliceHeader>() + AeadTagSize;
        if (maxDatagramBytes <= overhead + 64)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDatagramBytes));
        }

        _datagramBuffer = new byte[maxDatagramBytes];
        _plaintextScratch = new byte[maxDatagramBytes];
        _nonceSalt = nonceSalt4.ToArray();
        _aesGcm = new AesGcm(aesKey32, AeadTagSize);
        _maxSlicePayloadBytes = maxDatagramBytes - overhead;
    }

    public int MaxSlicePayloadBytes => _maxSlicePayloadBytes;
    public bool IsAeadEnabled => _aesGcm is not null;

    /// <summary>
    /// Slices <paramref name="encodedPayload"/> and sends each datagram via <paramref name="socket"/>.
    /// Returns the number of UDP packets sent.
    /// </summary>
    public int SendFrame(
        Socket socket,
        EndPoint remoteEndPoint,
        uint frameId,
        ReadOnlySpan<byte> encodedPayload,
        ushort width,
        ushort height,
        VideoFrameFlags flags,
        VideoCodecId codec,
        long timestampTicks)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int totalBytes = encodedPayload.Length;
        int totalPackets = totalBytes == 0 ? 1 : (totalBytes + _maxSlicePayloadBytes - 1) / _maxSlicePayloadBytes;
        if (totalPackets > ushort.MaxValue)
        {
            throw new InvalidOperationException($"Encoded frame ({totalBytes} bytes) exceeds maximum slice count ({ushort.MaxValue}).");
        }

        // Micro-burst pacing for large frames (e.g., 1080p/1600p keyframes over Wi-Fi):
        // Prevents overflowing Wi-Fi AP/NIC ring buffers when sending >32 packets in a single frame.
        bool paceBursts = totalPackets > 32;
        long paceTicks = Stopwatch.Frequency / 4000; // ~250 microseconds per 8-packet (~11 KB) burst

        for (int i = 0; i < totalPackets; i++)
        {
            int offset = i * _maxSlicePayloadBytes;
            int chunkLen = Math.Min(_maxSlicePayloadBytes, totalBytes - offset);
            int datagramSize = BuildDatagram(
                frameId,
                (ushort)i,
                (ushort)totalPackets,
                (uint)totalBytes,
                width,
                height,
                flags,
                codec,
                timestampTicks,
                encodedPayload.Slice(offset, chunkLen));

            socket.SendTo(_datagramBuffer, 0, datagramSize, SocketFlags.None, remoteEndPoint);

            if (paceBursts && ((i + 1) & 7) == 0 && i + 1 < totalPackets)
            {
                long target = Stopwatch.GetTimestamp() + paceTicks;
                while (Stopwatch.GetTimestamp() < target)
                {
                    Thread.SpinWait(32);
                }
            }
        }

        return totalPackets;
    }

    /// <summary>
    /// Callback-based slicing helper for unit tests and custom transports (zero allocations).
    /// </summary>
    public int SliceFrame(
        uint frameId,
        ReadOnlySpan<byte> encodedPayload,
        ushort width,
        ushort height,
        VideoFrameFlags flags,
        VideoCodecId codec,
        long timestampTicks,
        Action<ReadOnlyMemory<byte>> onDatagram)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int totalBytes = encodedPayload.Length;
        int totalPackets = totalBytes == 0 ? 1 : (totalBytes + _maxSlicePayloadBytes - 1) / _maxSlicePayloadBytes;
        if (totalPackets > ushort.MaxValue)
        {
            throw new InvalidOperationException($"Encoded frame ({totalBytes} bytes) exceeds maximum slice count ({ushort.MaxValue}).");
        }

        for (int i = 0; i < totalPackets; i++)
        {
            int offset = i * _maxSlicePayloadBytes;
            int chunkLen = Math.Min(_maxSlicePayloadBytes, totalBytes - offset);
            int datagramSize = BuildDatagram(
                frameId,
                (ushort)i,
                (ushort)totalPackets,
                (uint)totalBytes,
                width,
                height,
                flags,
                codec,
                timestampTicks,
                encodedPayload.Slice(offset, chunkLen));

            onDatagram(_datagramBuffer.AsMemory(0, datagramSize));
        }

        return totalPackets;
    }

    private int BuildDatagram(
        uint frameId,
        ushort packetIndex,
        ushort totalPackets,
        uint totalPayloadBytes,
        ushort width,
        ushort height,
        VideoFrameFlags flags,
        VideoCodecId codec,
        long timestampTicks,
        ReadOnlySpan<byte> chunk)
    {
        int packetHeaderSize = Unsafe.SizeOf<PacketHeader>();
        int sliceHeaderSize = Unsafe.SizeOf<VideoSliceHeader>();
        Span<byte> buffer = _datagramBuffer;

        var sliceHeader = new VideoSliceHeader
        {
            FrameId = frameId,
            PacketIndex = packetIndex,
            TotalPackets = totalPackets,
            TotalPayloadBytes = totalPayloadBytes,
            Width = width,
            Height = height,
            Flags = flags,
            Codec = codec,
            Reserved = 0
        };

        if (_aesGcm is null)
        {
            var packetHeader = new PacketHeader
            {
                Magic = ProtocolConstants.Magic,
                Type = PacketType.VideoSlice,
                PayloadLength = (ushort)(sliceHeaderSize + chunk.Length),
                SequenceNumber = ++_sequenceNumber,
                TimestampTicks = timestampTicks
            };

            MemoryMarshal.Write(buffer, in packetHeader);
            MemoryMarshal.Write(buffer.Slice(packetHeaderSize), in sliceHeader);
            if (!chunk.IsEmpty)
            {
                chunk.CopyTo(buffer.Slice(packetHeaderSize + sliceHeaderSize));
            }
            return packetHeaderSize + sliceHeaderSize + chunk.Length;
        }

        int innerPlainLen = sliceHeaderSize + chunk.Length;
        ulong counter = ++_aeadCounter;

        var encHeader = new PacketHeader
        {
            Magic = ProtocolConstants.Magic,
            Type = PacketType.EncryptedVideoSlice,
            PayloadLength = (ushort)(AeadCounterSize + innerPlainLen + AeadTagSize),
            SequenceNumber = ++_sequenceNumber,
            TimestampTicks = timestampTicks
        };

        MemoryMarshal.Write(buffer, in encHeader);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer.Slice(packetHeaderSize, AeadCounterSize), counter);

        Span<byte> plaintext = _plaintextScratch!.AsSpan(0, innerPlainLen);
        MemoryMarshal.Write(plaintext, in sliceHeader);
        if (!chunk.IsEmpty)
        {
            chunk.CopyTo(plaintext.Slice(sliceHeaderSize));
        }

        Span<byte> nonce = stackalloc byte[NonceSaltSize + AeadCounterSize];
        _nonceSalt!.CopyTo(nonce);
        BinaryPrimitives.WriteUInt64LittleEndian(nonce.Slice(NonceSaltSize, AeadCounterSize), counter);

        Span<byte> ciphertext = buffer.Slice(packetHeaderSize + AeadCounterSize, innerPlainLen);
        Span<byte> tag = buffer.Slice(packetHeaderSize + AeadCounterSize + innerPlainLen, AeadTagSize);
        _aesGcm.Encrypt(nonce, plaintext, ciphertext, tag, buffer.Slice(0, packetHeaderSize));

        return packetHeaderSize + AeadCounterSize + innerPlainLen + AeadTagSize;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _aesGcm?.Dispose();
        if (_nonceSalt is not null) CryptographicOperations.ZeroMemory(_nonceSalt);
        if (_plaintextScratch is not null) CryptographicOperations.ZeroMemory(_plaintextScratch);
    }
}
