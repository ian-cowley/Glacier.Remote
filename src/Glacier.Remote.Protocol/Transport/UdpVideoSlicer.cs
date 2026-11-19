using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.Protocol.Transport;

/// <summary>
/// Slices an encoded video frame into MTU-safe UDP datagrams with zero per-packet heap allocations.
/// </summary>
public sealed class UdpVideoSlicer
{
    private readonly byte[] _datagramBuffer;
    private readonly int _maxSlicePayloadBytes;
    private uint _sequenceNumber;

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

    public int MaxSlicePayloadBytes => _maxSlicePayloadBytes;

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
        int totalBytes = encodedPayload.Length;
        int totalPackets = totalBytes == 0 ? 1 : (totalBytes + _maxSlicePayloadBytes - 1) / _maxSlicePayloadBytes;
        if (totalPackets > ushort.MaxValue)
        {
            throw new InvalidOperationException($"Encoded frame ({totalBytes} bytes) exceeds maximum slice count ({ushort.MaxValue}).");
        }

        int packetHeaderSize = Unsafe.SizeOf<PacketHeader>();
        int sliceHeaderSize = Unsafe.SizeOf<VideoSliceHeader>();
        Span<byte> buffer = _datagramBuffer;

        // Micro-burst pacing for large frames (e.g., 1080p/1600p keyframes over Wi-Fi):
        // Prevents overflowing Wi-Fi AP/NIC ring buffers when sending >32 packets in a single frame.
        bool paceBursts = totalPackets > 32;
        long paceTicks = Stopwatch.Frequency / 4000; // ~250 microseconds per 8-packet (~11 KB) burst

        for (int i = 0; i < totalPackets; i++)
        {
            int offset = i * _maxSlicePayloadBytes;
            int chunkLen = Math.Min(_maxSlicePayloadBytes, totalBytes - offset);

            var packetHeader = new PacketHeader
            {
                Magic = ProtocolConstants.Magic,
                Type = PacketType.VideoSlice,
                PayloadLength = (ushort)(sliceHeaderSize + chunkLen),
                SequenceNumber = ++_sequenceNumber,
                TimestampTicks = timestampTicks
            };

            var sliceHeader = new VideoSliceHeader
            {
                FrameId = frameId,
                PacketIndex = (ushort)i,
                TotalPackets = (ushort)totalPackets,
                TotalPayloadBytes = (uint)totalBytes,
                Width = width,
                Height = height,
                Flags = flags,
                Codec = codec,
                Reserved = 0
            };

            MemoryMarshal.Write(buffer, in packetHeader);
            MemoryMarshal.Write(buffer.Slice(packetHeaderSize), in sliceHeader);

            if (chunkLen > 0)
            {
                encodedPayload.Slice(offset, chunkLen).CopyTo(buffer.Slice(packetHeaderSize + sliceHeaderSize));
            }

            int datagramSize = packetHeaderSize + sliceHeaderSize + chunkLen;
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
        int totalBytes = encodedPayload.Length;
        int totalPackets = totalBytes == 0 ? 1 : (totalBytes + _maxSlicePayloadBytes - 1) / _maxSlicePayloadBytes;
        if (totalPackets > ushort.MaxValue)
        {
            throw new InvalidOperationException($"Encoded frame ({totalBytes} bytes) exceeds maximum slice count ({ushort.MaxValue}).");
        }

        int packetHeaderSize = Unsafe.SizeOf<PacketHeader>();
        int sliceHeaderSize = Unsafe.SizeOf<VideoSliceHeader>();
        Span<byte> buffer = _datagramBuffer;

        for (int i = 0; i < totalPackets; i++)
        {
            int offset = i * _maxSlicePayloadBytes;
            int chunkLen = Math.Min(_maxSlicePayloadBytes, totalBytes - offset);

            var packetHeader = new PacketHeader
            {
                Magic = ProtocolConstants.Magic,
                Type = PacketType.VideoSlice,
                PayloadLength = (ushort)(sliceHeaderSize + chunkLen),
                SequenceNumber = ++_sequenceNumber,
                TimestampTicks = timestampTicks
            };

            var sliceHeader = new VideoSliceHeader
            {
                FrameId = frameId,
                PacketIndex = (ushort)i,
                TotalPackets = (ushort)totalPackets,
                TotalPayloadBytes = (uint)totalBytes,
                Width = width,
                Height = height,
                Flags = flags,
                Codec = codec,
                Reserved = 0
            };

            MemoryMarshal.Write(buffer, in packetHeader);
            MemoryMarshal.Write(buffer.Slice(packetHeaderSize), in sliceHeader);

            if (chunkLen > 0)
            {
                encodedPayload.Slice(offset, chunkLen).CopyTo(buffer.Slice(packetHeaderSize + sliceHeaderSize));
            }

            int datagramSize = packetHeaderSize + sliceHeaderSize + chunkLen;
            onDatagram(_datagramBuffer.AsMemory(0, datagramSize));
        }

        return totalPackets;
    }
}
