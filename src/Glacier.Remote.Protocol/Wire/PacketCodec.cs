using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Glacier.Remote.Protocol.Wire;

/// <summary>
/// Zero-allocation Span&lt;byte&gt; / MemoryMarshal wire serializer &amp; deserializer.
/// </summary>
public static class PacketCodec
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int WritePacket<TPayload>(
        Span<byte> destination,
        PacketType type,
        uint sequenceNumber,
        long timestampTicks,
        in TPayload payload)
        where TPayload : unmanaged
    {
        int headerSize = Unsafe.SizeOf<PacketHeader>();
        int payloadSize = Unsafe.SizeOf<TPayload>();
        int totalSize = headerSize + payloadSize;

        if (destination.Length < totalSize)
        {
            throw new ArgumentException($"Destination buffer too small: need {totalSize} bytes, got {destination.Length}.", nameof(destination));
        }

        var header = new PacketHeader
        {
            Magic = ProtocolConstants.Magic,
            Type = type,
            PayloadLength = (ushort)payloadSize,
            SequenceNumber = sequenceNumber,
            TimestampTicks = timestampTicks
        };

        MemoryMarshal.Write(destination, in header);
        MemoryMarshal.Write(destination.Slice(headerSize), in payload);
        return totalSize;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int WriteRawPacket(
        Span<byte> destination,
        PacketType type,
        uint sequenceNumber,
        long timestampTicks,
        ReadOnlySpan<byte> payload)
    {
        int headerSize = Unsafe.SizeOf<PacketHeader>();
        int totalSize = headerSize + payload.Length;

        if (destination.Length < totalSize)
        {
            throw new ArgumentException($"Destination buffer too small: need {totalSize} bytes, got {destination.Length}.", nameof(destination));
        }

        var header = new PacketHeader
        {
            Magic = ProtocolConstants.Magic,
            Type = type,
            PayloadLength = (ushort)payload.Length,
            SequenceNumber = sequenceNumber,
            TimestampTicks = timestampTicks
        };

        MemoryMarshal.Write(destination, in header);
        if (!payload.IsEmpty)
        {
            payload.CopyTo(destination.Slice(headerSize));
        }

        return totalSize;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryReadHeader(ReadOnlySpan<byte> source, out PacketHeader header)
    {
        int headerSize = Unsafe.SizeOf<PacketHeader>();
        if (source.Length < headerSize)
        {
            header = default;
            return false;
        }

        header = MemoryMarshal.Read<PacketHeader>(source);
        return header.Magic == ProtocolConstants.Magic;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryReadPayload<TPayload>(ReadOnlySpan<byte> payloadSpan, out TPayload payload)
        where TPayload : unmanaged
    {
        int size = Unsafe.SizeOf<TPayload>();
        if (payloadSpan.Length < size)
        {
            payload = default;
            return false;
        }

        payload = MemoryMarshal.Read<TPayload>(payloadSpan);
        return true;
    }
}
