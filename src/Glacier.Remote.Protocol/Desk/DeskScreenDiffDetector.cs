namespace Glacier.Remote.Protocol.Desk;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;

/// <summary>
/// Bounding rectangle (in pixels) for a dirty region detected between consecutive BGRA32 screen frames.
/// </summary>
public readonly record struct DeskDirtyRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public long Area => (long)Width * Height;
}

/// <summary>
/// Dirty-tile comparison result mirroring <c>Glacier.Vision.Motion.ScreenDiffResult</c>.
/// </summary>
public sealed record DeskScreenDiffResult(
    int Width,
    int Height,
    int TileSize,
    int TotalTiles,
    int DirtyTiles,
    IReadOnlyList<DeskDirtyRect> DirtyRects,
    double ElapsedMs)
{
    public bool HasChanged => DirtyTiles > 0;
    public double SkipRatio => TotalTiles > 0 ? 1.0 - (DirtyTiles / (double)TotalTiles) : 1.0;

    public DeskDirtyRect? UnionBounds
    {
        get
        {
            if (DirtyRects.Count == 0) return null;
            int minX = int.MaxValue, minY = int.MaxValue;
            int maxX = 0, maxY = 0;
            for (int i = 0; i < DirtyRects.Count; i++)
            {
                DeskDirtyRect r = DirtyRects[i];
                if (r.X < minX) minX = r.X;
                if (r.Y < minY) minY = r.Y;
                if (r.Right > maxX) maxX = r.Right;
                if (r.Bottom > maxY) maxY = r.Bottom;
            }
            return new DeskDirtyRect(minX, minY, maxX - minX, maxY - minY);
        }
    }
}

/// <summary>
/// Thread-safe dirty-tile skip telemetry accumulator for the Glacier.Desk perception loop.
/// </summary>
public sealed class DeskDiffTelemetry
{
    private long _framesCompared;
    private long _unchangedFramesSkipped;
    private long _totalTilesEvaluated;
    private long _dirtyTilesDetected;
    private long _totalElapsedTicks;
    private long _lastElapsedTicks;

    public long FramesCompared => Volatile.Read(ref _framesCompared);
    public long UnchangedFramesSkipped => Volatile.Read(ref _unchangedFramesSkipped);
    public long TotalTilesEvaluated => Volatile.Read(ref _totalTilesEvaluated);
    public long DirtyTilesDetected => Volatile.Read(ref _dirtyTilesDetected);
    public double LastDiffElapsedMs => Volatile.Read(ref _lastElapsedTicks) * 1000.0 / Stopwatch.Frequency;

    public double AverageDiffElapsedMs
    {
        get
        {
            long frames = Volatile.Read(ref _framesCompared);
            return frames > 0 ? Volatile.Read(ref _totalElapsedTicks) * 1000.0 / (Stopwatch.Frequency * frames) : 0.0;
        }
    }

    public double FrameSkipRatio
    {
        get
        {
            long frames = Volatile.Read(ref _framesCompared);
            return frames > 0 ? Volatile.Read(ref _unchangedFramesSkipped) / (double)frames : 0.0;
        }
    }

    public double TileSkipRatio
    {
        get
        {
            long total = Volatile.Read(ref _totalTilesEvaluated);
            return total > 0 ? 1.0 - (Volatile.Read(ref _dirtyTilesDetected) / (double)total) : 1.0;
        }
    }

    public void Record(DeskScreenDiffResult result, long elapsedTicks)
    {
        ArgumentNullException.ThrowIfNull(result);
        Interlocked.Increment(ref _framesCompared);
        if (!result.HasChanged)
            Interlocked.Increment(ref _unchangedFramesSkipped);
        Interlocked.Add(ref _totalTilesEvaluated, result.TotalTiles);
        Interlocked.Add(ref _dirtyTilesDetected, result.DirtyTiles);
        Interlocked.Add(ref _totalElapsedTicks, Math.Max(0, elapsedTicks));
        Volatile.Write(ref _lastElapsedTicks, Math.Max(0, elapsedTicks));
    }

    public void Reset()
    {
        Interlocked.Exchange(ref _framesCompared, 0);
        Interlocked.Exchange(ref _unchangedFramesSkipped, 0);
        Interlocked.Exchange(ref _totalTilesEvaluated, 0);
        Interlocked.Exchange(ref _dirtyTilesDetected, 0);
        Interlocked.Exchange(ref _totalElapsedTicks, 0);
        Volatile.Write(ref _lastElapsedTicks, 0);
    }
}

/// <summary>
/// SIMD-accelerated BGRA32 dirty-tile diff engine for zero-allocation lookahead perception loops.
/// </summary>
public static class DeskScreenDiffDetector
{
    public static DeskScreenDiffResult CompareBgra32(
        ReadOnlySpan<byte> previous,
        ReadOnlySpan<byte> current,
        int width,
        int height,
        List<DeskDirtyRect> destination,
        int tileSize = 64,
        int strideBytes = 0,
        bool mergeHorizontalRuns = true,
        byte channelTolerance = 0)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (tileSize <= 0) throw new ArgumentOutOfRangeException(nameof(tileSize));

        int minStride = checked(width * 4);
        int stride = strideBytes == 0 ? minStride : strideBytes;
        if (stride < minStride)
            throw new ArgumentOutOfRangeException(nameof(strideBytes), "Stride must be at least width * 4 bytes.");

        long requiredBytes = (long)(height - 1) * stride + minStride;
        if (previous.Length < requiredBytes || current.Length < requiredBytes)
            throw new ArgumentException("Frame buffers are smaller than required for the specified dimensions and stride.");

        long startTicks = Stopwatch.GetTimestamp();
        destination.Clear();

        int tilesX = (width + tileSize - 1) / tileSize;
        int tilesY = (height + tileSize - 1) / tileSize;
        int totalTiles = checked(tilesX * tilesY);
        int dirtyCount = 0;

        byte[]? pooledMask = tilesX > 256 ? System.Buffers.ArrayPool<byte>.Shared.Rent(tilesX) : null;
        Span<byte> rowDirtyMask = pooledMask is not null ? pooledMask.AsSpan(0, tilesX) : stackalloc byte[tilesX];

        try
        {
            for (int ty = 0; ty < tilesY; ty++)
            {
                int y0 = ty * tileSize;
                int tileH = Math.Min(tileSize, height - y0);
                rowDirtyMask.Clear();
                int dirtyInBand = 0;

                for (int dy = 0; dy < tileH && dirtyInBand < tilesX; dy++)
                {
                    int rowOffset = (y0 + dy) * stride;
                    ReadOnlySpan<byte> pFull = previous.Slice(rowOffset, minStride);
                    ReadOnlySpan<byte> cFull = current.Slice(rowOffset, minStride);

                    if (channelTolerance == 0)
                    {
                        if (pFull.SequenceEqual(cFull))
                            continue;
                    }
                    else if (!IsRowDirtyWithTolerance(pFull, cFull, channelTolerance))
                    {
                        continue;
                    }

                    for (int tx = 0; tx < tilesX; tx++)
                    {
                        if (rowDirtyMask[tx] != 0)
                            continue;
                        int x0 = tx * tileSize;
                        int tileW = Math.Min(tileSize, width - x0);
                        int xOff = x0 * 4;
                        int segBytes = tileW * 4;
                        bool segDirty = channelTolerance == 0
                            ? !pFull.Slice(xOff, segBytes).SequenceEqual(cFull.Slice(xOff, segBytes))
                            : IsRowDirtyWithTolerance(pFull.Slice(xOff, segBytes), cFull.Slice(xOff, segBytes), channelTolerance);
                        if (segDirty)
                        {
                            rowDirtyMask[tx] = 1;
                            dirtyInBand++;
                        }
                    }
                }

                if (dirtyInBand == 0)
                    continue;

                dirtyCount += dirtyInBand;
                int runStartX = -1;
                int runEndX = -1;
                for (int tx = 0; tx < tilesX; tx++)
                {
                    int x0 = tx * tileSize;
                    int tileW = Math.Min(tileSize, width - x0);
                    if (rowDirtyMask[tx] != 0)
                    {
                        if (mergeHorizontalRuns)
                        {
                            if (runStartX < 0)
                                runStartX = x0;
                            runEndX = x0 + tileW;
                        }
                        else
                        {
                            destination.Add(new DeskDirtyRect(x0, y0, tileW, tileH));
                        }
                    }
                    else if (mergeHorizontalRuns && runStartX >= 0)
                    {
                        destination.Add(new DeskDirtyRect(runStartX, y0, runEndX - runStartX, tileH));
                        runStartX = -1;
                    }
                }

                if (mergeHorizontalRuns && runStartX >= 0)
                    destination.Add(new DeskDirtyRect(runStartX, y0, runEndX - runStartX, tileH));
            }
        }
        finally
        {
            if (pooledMask is not null)
                System.Buffers.ArrayPool<byte>.Shared.Return(pooledMask);
        }

        double elapsedMs = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
        return new DeskScreenDiffResult(width, height, tileSize, totalTiles, dirtyCount, destination, elapsedMs);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsRowDirtyWithTolerance(
        ReadOnlySpan<byte> pRow,
        ReadOnlySpan<byte> cRow,
        byte tolerance)
    {
        int len = pRow.Length;
        bool useSimd = Vector.IsHardwareAccelerated && len >= Vector<byte>.Count;
        Vector<byte> tolVec = useSimd ? new Vector<byte>(tolerance) : default;
        int vecLen = Vector<byte>.Count;
        int i = 0;

        if (useSimd)
        {
            int vecEnd = len - vecLen;
            while (i <= vecEnd)
            {
                Vector<byte> va = new(pRow.Slice(i, vecLen));
                Vector<byte> vb = new(cRow.Slice(i, vecLen));
                Vector<byte> diff = Vector.Max(va, vb) - Vector.Min(va, vb);
                if (Vector.GreaterThanAny(diff, tolVec))
                    return true;
                i += vecLen;
            }
        }

        for (; i < len; i++)
        {
            int d = pRow[i] - cRow[i];
            if (d < 0) d = -d;
            if (d > tolerance)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Fast deterministic 64-bit FNV-1a digest over a BGRA32 region (matching <c>Glacier.Vision</c>).
    /// </summary>
    public static ulong ComputeRegionHashBgra32(
        ReadOnlySpan<byte> frame,
        int width,
        int height,
        DeskDirtyRect rect,
        int strideBytes = 0)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        int minStride = checked(width * 4);
        int stride = strideBytes == 0 ? minStride : strideBytes;
        if (stride < minStride)
            throw new ArgumentOutOfRangeException(nameof(strideBytes), "Stride must be at least width * 4 bytes.");

        int x0 = Math.Clamp(rect.X, 0, width);
        int y0 = Math.Clamp(rect.Y, 0, height);
        int x1 = Math.Clamp(rect.Right, 0, width);
        int y1 = Math.Clamp(rect.Bottom, 0, height);
        int rowBytes = Math.Max(0, (x1 - x0) * 4);
        int xOffset = x0 * 4;

        const ulong fnvOffsetBasis = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        ulong hash = fnvOffsetBasis;

        for (int y = y0; y < y1; y++)
        {
            ReadOnlySpan<byte> row = frame.Slice(y * stride + xOffset, rowBytes);
            int i = 0;
            while (i + 8 <= row.Length)
            {
                hash ^= BitConverter.ToUInt64(row.Slice(i, 8));
                hash *= fnvPrime;
                i += 8;
            }
            for (; i < row.Length; i++)
            {
                hash ^= row[i];
                hash *= fnvPrime;
            }
        }
        return hash;
    }
}
