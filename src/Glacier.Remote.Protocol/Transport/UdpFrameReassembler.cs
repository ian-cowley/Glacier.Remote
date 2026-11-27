using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.Protocol.Transport;

public enum ReassembleStatus
{
    Pending = 0,
    FrameComplete = 1,
    Ignored = 2,
}

public readonly ref struct ReassembledFrame
{
    public uint FrameId { get; init; }
    public ushort Width { get; init; }
    public ushort Height { get; init; }
    public VideoFrameFlags Flags { get; init; }
    public VideoCodecId Codec { get; init; }
    public long TimestampTicks { get; init; }
    public ReadOnlySpan<byte> Payload { get; init; }
}

/// <summary>
/// Pre-allocated ring-buffer UDP video slice reassembler with bitmask tracking and dropped-frame IDR detection.
/// Zero heap allocations on steady-state frame reassembly.
/// </summary>
public sealed class UdpFrameReassembler : IDisposable
{
    private sealed class FrameSlot
    {
        public bool Active;
        public uint FrameId;
        public ushort TotalPackets;
        public ushort ReceivedPackets;
        public uint TotalPayloadBytes;
        public ushort Width;
        public ushort Height;
        public VideoFrameFlags Flags;
        public VideoCodecId Codec;
        public long TimestampTicks;
        public byte[] Buffer = Array.Empty<byte>();
        public ulong[] ReceivedBitmask = Array.Empty<ulong>();
    }

    public const int DefaultMaxFramePayloadBytes = 16 * 1024 * 1024;

    private readonly FrameSlot[] _slots;
    private readonly int _maxSlicePayloadBytes;
    private readonly int _maxFramePayloadBytes;
    private uint _lastCompletedFrameId;
    private bool _hasCompletedFrame;
    private bool _disposed;

    public bool NeedsIdrRequest { get; private set; }
    public uint LastDroppedFrameId { get; private set; }
    public long TotalFramesCompleted { get; private set; }
    public long TotalFramesDropped { get; private set; }

    public UdpFrameReassembler(
        int slotCount = 4,
        int maxDatagramBytes = ProtocolConstants.MaxUdpDatagramBytes,
        int maxFramePayloadBytes = DefaultMaxFramePayloadBytes)
    {
        if (slotCount < 2) throw new ArgumentOutOfRangeException(nameof(slotCount));
        if (maxFramePayloadBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxFramePayloadBytes));

        int overhead = Unsafe.SizeOf<PacketHeader>() + Unsafe.SizeOf<VideoSliceHeader>();
        _maxSlicePayloadBytes = maxDatagramBytes - overhead;
        _maxFramePayloadBytes = maxFramePayloadBytes;

        _slots = new FrameSlot[slotCount];
        for (int i = 0; i < slotCount; i++)
        {
            _slots[i] = new FrameSlot();
        }
    }

    public void ClearIdrRequest() => NeedsIdrRequest = false;

    public ReassembleStatus ProcessDatagram(ReadOnlySpan<byte> datagram, out ReassembledFrame completedFrame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        completedFrame = default;

        int packetHeaderSize = Unsafe.SizeOf<PacketHeader>();
        int sliceHeaderSize = Unsafe.SizeOf<VideoSliceHeader>();
        if (datagram.Length < packetHeaderSize + sliceHeaderSize)
        {
            return ReassembleStatus.Ignored;
        }

        if (!PacketCodec.TryReadHeader(datagram, out var header) || header.Type != PacketType.VideoSlice)
        {
            return ReassembleStatus.Ignored;
        }

        var sliceHeader = MemoryMarshal.Read<VideoSliceHeader>(datagram.Slice(packetHeaderSize));
        if (sliceHeader.TotalPackets == 0 || sliceHeader.PacketIndex >= sliceHeader.TotalPackets)
        {
            return ReassembleStatus.Ignored;
        }

        // Drop packets belonging to frames older than or equal to the last completed frame
        if (_hasCompletedFrame && IsOlderOrEqual(sliceHeader.FrameId, _lastCompletedFrameId))
        {
            return ReassembleStatus.Ignored;
        }

        if (sliceHeader.TotalPayloadBytes == 0 || sliceHeader.TotalPayloadBytes > (uint)_maxFramePayloadBytes)
        {
            return ReassembleStatus.Ignored;
        }

        int payloadOffset = packetHeaderSize + sliceHeaderSize;
        int chunkLen = datagram.Length - payloadOffset;
        long destOffsetLong = (long)sliceHeader.PacketIndex * _maxSlicePayloadBytes;
        if (destOffsetLong < 0 || destOffsetLong + chunkLen > sliceHeader.TotalPayloadBytes)
        {
            return ReassembleStatus.Ignored;
        }
        int destOffset = (int)destOffsetLong;

        FrameSlot slot = FindOrAllocateSlot(in sliceHeader, header.TimestampTicks);

        // Check bitmask for duplicate packet
        int wordIdx = sliceHeader.PacketIndex >> 6;
        ulong bit = 1UL << (sliceHeader.PacketIndex & 63);
        if ((slot.ReceivedBitmask[wordIdx] & bit) == 0)
        {
            slot.ReceivedBitmask[wordIdx] |= bit;
            slot.ReceivedPackets++;

            if (chunkLen > 0)
            {
                datagram.Slice(payloadOffset, chunkLen).CopyTo(slot.Buffer.AsSpan(destOffset, chunkLen));
            }
        }

        if (slot.ReceivedPackets == slot.TotalPackets)
        {
            // Check if we skipped any frame between _lastCompletedFrameId and slot.FrameId (wraparound-safe)
            bool isKeyFrame = (slot.Flags & VideoFrameFlags.KeyFrame) != 0;
            uint expectedNextId = unchecked(_lastCompletedFrameId + 1);
            if (_hasCompletedFrame && IsOlder(expectedNextId, slot.FrameId) && !isKeyFrame)
            {
                TotalFramesDropped += unchecked(slot.FrameId - _lastCompletedFrameId - 1);
                LastDroppedFrameId = unchecked(slot.FrameId - 1);
                NeedsIdrRequest = true;
            }

            // Evict any older incomplete slots
            for (int i = 0; i < _slots.Length; i++)
            {
                var other = _slots[i];
                if (other.Active && other != slot && IsOlderOrEqual(other.FrameId, slot.FrameId))
                {
                    other.Active = false;
                    TotalFramesDropped++;
                    if (!isKeyFrame)
                    {
                        LastDroppedFrameId = other.FrameId;
                        NeedsIdrRequest = true;
                    }
                }
            }

            slot.Active = false;
            _lastCompletedFrameId = slot.FrameId;
            _hasCompletedFrame = true;
            TotalFramesCompleted++;

            if (isKeyFrame)
            {
                NeedsIdrRequest = false;
            }

            completedFrame = new ReassembledFrame
            {
                FrameId = slot.FrameId,
                Width = slot.Width,
                Height = slot.Height,
                Flags = slot.Flags,
                Codec = slot.Codec,
                TimestampTicks = slot.TimestampTicks,
                Payload = slot.Buffer.AsSpan(0, (int)slot.TotalPayloadBytes)
            };

            return ReassembleStatus.FrameComplete;
        }

        return ReassembleStatus.Pending;
    }

    private FrameSlot FindOrAllocateSlot(in VideoSliceHeader slice, long timestampTicks)
    {
        FrameSlot? freeSlot = null;
        FrameSlot? oldestSlot = null;

        for (int i = 0; i < _slots.Length; i++)
        {
            var s = _slots[i];
            if (s.Active && s.FrameId == slice.FrameId)
            {
                return s;
            }

            if (!s.Active && freeSlot is null)
            {
                freeSlot = s;
            }

            if (s.Active && (oldestSlot is null || IsOlder(s.FrameId, oldestSlot.FrameId)))
            {
                oldestSlot = s;
            }
        }

        FrameSlot chosen;
        if (freeSlot is not null)
        {
            chosen = freeSlot;
        }
        else
        {
            chosen = oldestSlot!;
            // Evicting an incomplete frame means packets were lost
            TotalFramesDropped++;
            LastDroppedFrameId = chosen.FrameId;
            NeedsIdrRequest = true;
        }

        InitializeSlot(chosen, in slice, timestampTicks);
        return chosen;
    }

    private static void InitializeSlot(FrameSlot slot, in VideoSliceHeader slice, long timestampTicks)
    {
        int requiredBytes = Math.Max(1, (int)slice.TotalPayloadBytes);
        if (slot.Buffer.Length < requiredBytes)
        {
            if (slot.Buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(slot.Buffer);
            }
            slot.Buffer = ArrayPool<byte>.Shared.Rent(requiredBytes);
        }

        int requiredWords = (slice.TotalPackets + 63) >> 6;
        if (slot.ReceivedBitmask.Length < requiredWords)
        {
            slot.ReceivedBitmask = new ulong[requiredWords];
        }
        else
        {
            Array.Clear(slot.ReceivedBitmask, 0, requiredWords);
        }

        slot.Active = true;
        slot.FrameId = slice.FrameId;
        slot.TotalPackets = slice.TotalPackets;
        slot.ReceivedPackets = 0;
        slot.TotalPayloadBytes = slice.TotalPayloadBytes;
        slot.Width = slice.Width;
        slot.Height = slice.Height;
        slot.Flags = slice.Flags;
        slot.Codec = slice.Codec;
        slot.TimestampTicks = timestampTicks;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsOlder(uint a, uint b) => unchecked((int)(a - b)) < 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsOlderOrEqual(uint a, uint b) => unchecked((int)(a - b)) <= 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i].Buffer.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(_slots[i].Buffer);
                _slots[i].Buffer = Array.Empty<byte>();
            }
            _slots[i].Active = false;
        }
    }
}
