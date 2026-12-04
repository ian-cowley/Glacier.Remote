using System.Buffers;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.Protocol.Transport;

/// <summary>
/// Reliable, ordered, TCP NoDelay control &amp; input channel backed by System.IO.Pipelines.
/// </summary>
public sealed class TcpControlChannel : IAsyncDisposable
{
    private readonly Socket? _socket;
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly PipeReader _reader;
    private readonly PipeWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private uint _sequenceNumber;
    private bool _disposed;

    public Socket? Socket => _socket;

    public TcpControlChannel(Socket connectedSocket)
        : this(
            new NetworkStream(connectedSocket ?? throw new ArgumentNullException(nameof(connectedSocket)), ownsSocket: true),
            connectedSocket,
            leaveOpen: false)
    {
    }

    public TcpControlChannel(Stream stream, Socket? socket = null, bool leaveOpen = false)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        _socket = socket;
        _leaveOpen = leaveOpen;
        if (_socket is not null)
        {
            _socket.NoDelay = true;
        }
        _reader = PipeReader.Create(_stream, new StreamPipeReaderOptions(leaveOpen: true));
        _writer = PipeWriter.Create(_stream, new StreamPipeWriterOptions(leaveOpen: true));
    }

    public async ValueTask SendAsync<TPayload>(
        PacketType type,
        TPayload payload,
        long? timestampTicks = null,
        CancellationToken cancellationToken = default)
        where TPayload : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        long ts = timestampTicks ?? Stopwatch.GetTimestamp();
        uint seq = Interlocked.Increment(ref _sequenceNumber);
        int totalSize = Unsafe.SizeOf<PacketHeader>() + Unsafe.SizeOf<TPayload>();

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Span<byte> span = _writer.GetSpan(totalSize);
            PacketCodec.WritePacket(span, type, seq, ts, in payload);
            _writer.Advance(totalSize);
            await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask SendRawAsync(
        PacketType type,
        ReadOnlyMemory<byte> payload,
        long? timestampTicks = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (payload.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(payload), "Control packet payload exceeds 65535 bytes.");
        }

        long ts = timestampTicks ?? Stopwatch.GetTimestamp();
        uint seq = Interlocked.Increment(ref _sequenceNumber);
        int totalSize = Unsafe.SizeOf<PacketHeader>() + payload.Length;

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Span<byte> span = _writer.GetSpan(totalSize);
            PacketCodec.WriteRawPacket(span, type, seq, ts, payload.Span);
            _writer.Advance(totalSize);
            await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Reads packets continuously from the TCP stream until the remote peer closes or cancellation is requested.
    /// The callback receives the parsed <see cref="PacketHeader"/> and a contiguous payload span (stack-copied only when fragmented across pipe segments).
    /// </summary>
    public async Task ReadLoopAsync(
        Action<PacketHeader, ReadOnlySpan<byte>> onPacket,
        CancellationToken cancellationToken = default)
    {
        int headerSize = Unsafe.SizeOf<PacketHeader>();
        byte[]? scratch = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ReadResult result = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                ReadOnlySequence<byte> buffer = result.Buffer;

                while (buffer.Length >= headerSize)
                {
                    PacketHeader header = ReadHeader(buffer, headerSize);
                    if (header.Magic != ProtocolConstants.Magic)
                    {
                        throw new InvalidDataException($"Invalid Glacier.Remote packet magic: 0x{header.Magic:X2}");
                    }

                    int frameSize = headerSize + header.PayloadLength;
                    if (buffer.Length < frameSize)
                    {
                        break;
                    }

                    ReadOnlySequence<byte> payloadSeq = buffer.Slice(headerSize, header.PayloadLength);
                    if (payloadSeq.IsSingleSegment)
                    {
                        onPacket(header, payloadSeq.FirstSpan);
                    }
                    else
                    {
                        if (scratch is null || scratch.Length < header.PayloadLength)
                        {
                            if (scratch is not null) ArrayPool<byte>.Shared.Return(scratch);
                            scratch = ArrayPool<byte>.Shared.Rent(header.PayloadLength);
                        }
                        payloadSeq.CopyTo(scratch);
                        onPacket(header, scratch.AsSpan(0, header.PayloadLength));
                    }

                    buffer = buffer.Slice(frameSize);
                }

                _reader.AdvanceTo(buffer.Start, buffer.End);

                if (result.IsCompleted)
                {
                    break;
                }
            }
        }
        finally
        {
            if (scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    /// <summary>
    /// Reads a single packet with an exact unmanaged payload type (useful for handshake).
    /// </summary>
    public async ValueTask<(PacketHeader Header, TPayload Payload)> ReceiveExactAsync<TPayload>(
        PacketType expectedType,
        CancellationToken cancellationToken = default)
        where TPayload : unmanaged
    {
        int headerSize = Unsafe.SizeOf<PacketHeader>();
        int expectedPayloadSize = Unsafe.SizeOf<TPayload>();

        while (true)
        {
            ReadResult result = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;

            if (buffer.Length >= headerSize)
            {
                PacketHeader header = ReadHeader(buffer, headerSize);
                if (header.Magic != ProtocolConstants.Magic)
                {
                    throw new InvalidDataException($"Invalid packet magic 0x{header.Magic:X2}.");
                }

                int frameSize = headerSize + header.PayloadLength;
                if (buffer.Length >= frameSize)
                {
                    if (header.Type != expectedType || header.PayloadLength < expectedPayloadSize)
                    {
                        throw new InvalidDataException($"Expected {expectedType} ({expectedPayloadSize}B), got {header.Type} ({header.PayloadLength}B).");
                    }

                    Span<byte> tmp = stackalloc byte[expectedPayloadSize];
                    buffer.Slice(headerSize, expectedPayloadSize).CopyTo(tmp);
                    TPayload payload = MemoryMarshal.Read<TPayload>(tmp);

                    _reader.AdvanceTo(buffer.GetPosition(frameSize));
                    return (header, payload);
                }
            }

            _reader.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted)
            {
                throw new EndOfStreamException("Control channel closed before expected packet arrived.");
            }
        }
    }

    /// <summary>
    /// Reads a variable-length control packet with pre-allocation header validation.
    /// Rejects invalid magic, unexpected type, or out-of-range <c>PayloadLength</c> immediately once
    /// the 16-byte <see cref="PacketHeader"/> arrives (before waiting for or allocating the payload body).
    /// </summary>
    public async ValueTask<(PacketHeader Header, byte[] Payload)> ReceiveExactRawAsync(
        PacketType expectedType,
        int minPayloadBytes,
        int maxPayloadBytes,
        CancellationToken cancellationToken = default)
    {
        if (minPayloadBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(minPayloadBytes));
        if (maxPayloadBytes < minPayloadBytes || maxPayloadBytes > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(maxPayloadBytes));

        int headerSize = Unsafe.SizeOf<PacketHeader>();

        while (true)
        {
            ReadResult result = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            ReadOnlySequence<byte> buffer = result.Buffer;

            if (buffer.Length >= headerSize)
            {
                PacketHeader header = ReadHeader(buffer, headerSize);
                if (header.Magic != ProtocolConstants.Magic)
                {
                    _reader.AdvanceTo(buffer.Start);
                    throw new InvalidDataException($"Invalid packet magic 0x{header.Magic:X2}.");
                }

                if (header.Type != expectedType || header.PayloadLength < minPayloadBytes || header.PayloadLength > maxPayloadBytes)
                {
                    _reader.AdvanceTo(buffer.Start);
                    throw new InvalidDataException(
                        $"Expected {expectedType} ([{minPayloadBytes}..{maxPayloadBytes}] B), got {header.Type} ({header.PayloadLength} B).");
                }

                int frameSize = headerSize + header.PayloadLength;
                if (buffer.Length >= frameSize)
                {
                    byte[] payload = new byte[header.PayloadLength];
                    if (header.PayloadLength > 0)
                    {
                        buffer.Slice(headerSize, header.PayloadLength).CopyTo(payload);
                    }

                    _reader.AdvanceTo(buffer.GetPosition(frameSize));
                    return (header, payload);
                }
            }

            if (result.IsCompleted)
            {
                _reader.AdvanceTo(buffer.End);
                throw new EndOfStreamException("Control channel closed before expected packet arrived.");
            }

            _reader.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    private static PacketHeader ReadHeader(in ReadOnlySequence<byte> buffer, int headerSize)
    {
        if (buffer.FirstSpan.Length >= headerSize)
        {
            return MemoryMarshal.Read<PacketHeader>(buffer.FirstSpan);
        }

        Span<byte> tmp = stackalloc byte[headerSize];
        buffer.Slice(0, headerSize).CopyTo(tmp);
        return MemoryMarshal.Read<PacketHeader>(tmp);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try { await _reader.CompleteAsync().ConfigureAwait(false); }
        catch (Exception ex) { Trace.WriteLine($"[TcpControlChannel] Reader complete ignored: {ex.Message}"); }

        try { await _writer.CompleteAsync().ConfigureAwait(false); }
        catch (Exception ex) { Trace.WriteLine($"[TcpControlChannel] Writer complete ignored: {ex.Message}"); }

        if (!_leaveOpen)
        {
            try { _stream.Dispose(); }
            catch (Exception ex) { Trace.WriteLine($"[TcpControlChannel] Stream dispose ignored: {ex.Message}"); }
        }

        _writeLock.Dispose();
    }
}
