using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Wire;
using K4os.Compression.LZ4;

namespace Glacier.Remote.Protocol.Codecs;

/// <summary>
/// High-throughput SIMD-accelerated XOR delta + LZ4 video codec for Milestone 1.
/// On static/mostly-static desktop frames, Vector256&lt;byte&gt; XOR produces massive zero runs
/// that LZ4 compresses at multi-GB/s with &gt;100x compression ratios.
/// </summary>
public sealed class SimdXorLz4Encoder : IVideoEncoder
{
    private byte[]? _previousFrame;
    private byte[]? _xorScratch;
    private int _frameByteLength;
    private bool _hasPreviousFrame;
    private bool _disposed;

    public VideoCodecId CodecId => VideoCodecId.SimdXorLz4;

    public int GetMaxEncodedSize(int width, int height) => LZ4Codec.MaximumOutputSize(width * height * 4);

    public EncodedFrameResult Encode(
        ReadOnlySpan<byte> bgraFrame,
        int width,
        int height,
        bool forceKeyFrame,
        Span<byte> outputBuffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int expectedBytes = width * height * 4;
        if (bgraFrame.Length < expectedBytes)
        {
            throw new ArgumentException($"BGRA frame too small: expected {expectedBytes}, got {bgraFrame.Length}.", nameof(bgraFrame));
        }

        EnsureBuffers(expectedBytes);
        var current = bgraFrame.Slice(0, expectedBytes);
        var prevSpan = _previousFrame.AsSpan(0, expectedBytes);
        var scratchSpan = _xorScratch.AsSpan(0, expectedBytes);

        bool isKeyFrame = forceKeyFrame || !_hasPreviousFrame;
        VideoFrameFlags flags;
        ReadOnlySpan<byte> toCompress;

        if (isKeyFrame)
        {
            flags = VideoFrameFlags.KeyFrame | VideoFrameFlags.Lz4Compressed;
            toCompress = current;
        }
        else
        {
            SimdXor.Xor(current, prevSpan, scratchSpan);
            flags = VideoFrameFlags.XorDelta | VideoFrameFlags.Lz4Compressed;
            toCompress = scratchSpan;
        }

        // Update previous frame for next delta
        current.CopyTo(prevSpan);
        _hasPreviousFrame = true;

        int encodedBytes = LZ4Codec.Encode(toCompress, outputBuffer, LZ4Level.L00_FAST);
        if (encodedBytes < 0)
        {
            throw new InvalidOperationException($"LZ4 compression failed (output buffer {outputBuffer.Length} bytes may be too small).");
        }

        return new EncodedFrameResult(encodedBytes, flags, VideoCodecId.SimdXorLz4);
    }

    public void Reset() => _hasPreviousFrame = false;

    private void EnsureBuffers(int byteLength)
    {
        if (_frameByteLength == byteLength && _previousFrame is not null && _xorScratch is not null)
        {
            return;
        }

        ReturnBuffers();
        _previousFrame = ArrayPool<byte>.Shared.Rent(byteLength);
        _xorScratch = ArrayPool<byte>.Shared.Rent(byteLength);
        _frameByteLength = byteLength;
        _hasPreviousFrame = false;
    }

    private void ReturnBuffers()
    {
        if (_previousFrame is not null)
        {
            ArrayPool<byte>.Shared.Return(_previousFrame);
            _previousFrame = null;
        }
        if (_xorScratch is not null)
        {
            ArrayPool<byte>.Shared.Return(_xorScratch);
            _xorScratch = null;
        }
        _frameByteLength = 0;
        _hasPreviousFrame = false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReturnBuffers();
    }
}

public sealed class SimdXorLz4Decoder : IVideoDecoder
{
    private byte[]? _decodeScratch;
    private int _frameByteLength;
    private bool _hasKeyFrame;
    private bool _disposed;

    public VideoCodecId CodecId => VideoCodecId.SimdXorLz4;

    public bool Decode(
        ReadOnlySpan<byte> encodedData,
        VideoFrameFlags flags,
        int width,
        int height,
        Span<byte> bgraFrameBuffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int expectedBytes = width * height * 4;
        if (bgraFrameBuffer.Length < expectedBytes)
        {
            throw new ArgumentException($"Destination framebuffer too small: expected {expectedBytes}, got {bgraFrameBuffer.Length}.", nameof(bgraFrameBuffer));
        }

        bool isKeyFrame = (flags & VideoFrameFlags.KeyFrame) != 0;
        bool isXorDelta = (flags & VideoFrameFlags.XorDelta) != 0;
        bool isLz4 = (flags & VideoFrameFlags.Lz4Compressed) != 0;

        if (!isKeyFrame && !_hasKeyFrame)
        {
            // Cannot apply XOR delta until we have received an IDR keyframe.
            return false;
        }

        var dst = bgraFrameBuffer.Slice(0, expectedBytes);

        if (isKeyFrame)
        {
            EnsureScratch(expectedBytes);
            if (isLz4)
            {
                int decoded = LZ4Codec.Decode(encodedData, dst);
                if (decoded != expectedBytes) return false;
            }
            else
            {
                if (encodedData.Length < expectedBytes) return false;
                encodedData.Slice(0, expectedBytes).CopyTo(dst);
            }

            _hasKeyFrame = true;
            return true;
        }

        if (isXorDelta)
        {
            if (_frameByteLength != expectedBytes)
            {
                // Resolution changed without a keyframe.
                _hasKeyFrame = false;
                return false;
            }

            var scratch = _decodeScratch.AsSpan(0, expectedBytes);

            if (isLz4)
            {
                int decoded = LZ4Codec.Decode(encodedData, scratch);
                if (decoded != expectedBytes) return false;
            }
            else
            {
                if (encodedData.Length < expectedBytes) return false;
                encodedData.Slice(0, expectedBytes).CopyTo(scratch);
            }

            SimdXor.XorInPlace(dst, scratch);
            return true;
        }

        return false;
    }

    public void Reset() => _hasKeyFrame = false;

    private void EnsureScratch(int byteLength)
    {
        if (_frameByteLength == byteLength && _decodeScratch is not null)
        {
            return;
        }

        if (_decodeScratch is not null)
        {
            ArrayPool<byte>.Shared.Return(_decodeScratch);
        }

        _decodeScratch = ArrayPool<byte>.Shared.Rent(byteLength);
        _frameByteLength = byteLength;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_decodeScratch is not null)
        {
            ArrayPool<byte>.Shared.Return(_decodeScratch);
            _decodeScratch = null;
        }
    }
}

/// <summary>
/// Hardware-accelerated Vector256 / Vector128 XOR kernels.
/// </summary>
public static class SimdXor
{
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Xor(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, Span<byte> destination)
    {
        int len = a.Length;
        if (b.Length < len || destination.Length < len)
        {
            throw new ArgumentException("Span lengths must match.");
        }

        ref byte refA = ref MemoryMarshal.GetReference(a);
        ref byte refB = ref MemoryMarshal.GetReference(b);
        ref byte refDst = ref MemoryMarshal.GetReference(destination);

        nuint i = 0;
        nuint n = (nuint)len;

        if (Vector256.IsHardwareAccelerated && n >= 32)
        {
            nuint limit = n - 32;
            while (i <= limit)
            {
                var va = Vector256.LoadUnsafe(ref refA, i);
                var vb = Vector256.LoadUnsafe(ref refB, i);
                Vector256.StoreUnsafe(va ^ vb, ref refDst, i);
                i += 32;
            }
        }
        else if (Vector128.IsHardwareAccelerated && n >= 16)
        {
            nuint limit = n - 16;
            while (i <= limit)
            {
                var va = Vector128.LoadUnsafe(ref refA, i);
                var vb = Vector128.LoadUnsafe(ref refB, i);
                Vector128.StoreUnsafe(va ^ vb, ref refDst, i);
                i += 16;
            }
        }

        while (i < n)
        {
            Unsafe.Add(ref refDst, i) = (byte)(Unsafe.Add(ref refA, i) ^ Unsafe.Add(ref refB, i));
            i++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void XorInPlace(Span<byte> target, ReadOnlySpan<byte> delta)
    {
        int len = target.Length;
        if (delta.Length < len)
        {
            throw new ArgumentException("Delta span is shorter than target.");
        }

        ref byte refT = ref MemoryMarshal.GetReference(target);
        ref byte refD = ref MemoryMarshal.GetReference(delta);

        nuint i = 0;
        nuint n = (nuint)len;

        if (Vector256.IsHardwareAccelerated && n >= 32)
        {
            nuint limit = n - 32;
            while (i <= limit)
            {
                var vt = Vector256.LoadUnsafe(ref refT, i);
                var vd = Vector256.LoadUnsafe(ref refD, i);
                Vector256.StoreUnsafe(vt ^ vd, ref refT, i);
                i += 32;
            }
        }
        else if (Vector128.IsHardwareAccelerated && n >= 16)
        {
            nuint limit = n - 16;
            while (i <= limit)
            {
                var vt = Vector128.LoadUnsafe(ref refT, i);
                var vd = Vector128.LoadUnsafe(ref refD, i);
                Vector128.StoreUnsafe(vt ^ vd, ref refT, i);
                i += 16;
            }
        }

        while (i < n)
        {
            Unsafe.Add(ref refT, i) ^= Unsafe.Add(ref refD, i);
            i++;
        }
    }
}
