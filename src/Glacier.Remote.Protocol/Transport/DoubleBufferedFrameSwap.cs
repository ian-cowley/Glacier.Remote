namespace Glacier.Remote.Protocol.Transport;

/// <summary>
/// Thread-safe double-buffered BGRA frame swapper separating a producer decode loop
/// from an asynchronous UI render/blit thread without tearing or data races.
/// </summary>
public sealed class DoubleBufferedFrameSwap
{
    private readonly object _lock = new();
    private byte[] _frontBuf;
    private byte[] _backBuf;
    private int _frontByteLength;
    private int _backByteLength;
    private int _targetByteLength;
    private bool _hasUnconsumedFrame;
    private bool _blitScheduled;

    public DoubleBufferedFrameSwap(int initialFrameBytes = 0)
    {
        _targetByteLength = Math.Max(0, initialFrameBytes);
        _frontBuf = _targetByteLength > 0 ? new byte[_targetByteLength] : [];
        _backBuf = _targetByteLength > 0 ? new byte[_targetByteLength] : [];
    }

    public int ByteLength
    {
        get { lock (_lock) { return _targetByteLength; } }
    }

    public void Resize(int frameBytes)
    {
        if (frameBytes < 0) throw new ArgumentOutOfRangeException(nameof(frameBytes));
        lock (_lock)
        {
            _targetByteLength = frameBytes;
            if (_frontBuf.Length < frameBytes)
            {
                _frontBuf = new byte[frameBytes];
                _frontByteLength = 0;
            }
            else if (_frontByteLength > frameBytes)
            {
                _frontByteLength = frameBytes;
            }

            if (_backBuf.Length < frameBytes)
            {
                _backBuf = new byte[frameBytes];
                _backByteLength = 0;
                _hasUnconsumedFrame = false;
            }
        }
    }

    /// <summary>
    /// Copies a freshly decoded frame into the back buffer. Returns true if the caller
    /// should schedule a UI blit (coalesces multiple frames while a blit is pending).
    /// </summary>
    public bool PublishFrame(ReadOnlySpan<byte> frameData)
    {
        lock (_lock)
        {
            if (frameData.Length > _backBuf.Length)
            {
                _backBuf = new byte[frameData.Length];
            }

            frameData.CopyTo(_backBuf);
            _backByteLength = frameData.Length;
            _targetByteLength = frameData.Length;
            _hasUnconsumedFrame = true;

            if (!_blitScheduled)
            {
                _blitScheduled = true;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Swaps back and front buffers on the consumer/UI thread and invokes <paramref name="consumeFront"/>
    /// with the stable front buffer span if an unconsumed frame is available.
    /// </summary>
    public bool ConsumeLatest(Action<ReadOnlySpan<byte>> consumeFront)
    {
        ArgumentNullException.ThrowIfNull(consumeFront);

        int len;
        byte[] front;
        lock (_lock)
        {
            _blitScheduled = false;

            if (!_hasUnconsumedFrame)
            {
                return false;
            }

            (_frontBuf, _backBuf) = (_backBuf, _frontBuf);
            (_frontByteLength, _backByteLength) = (_backByteLength, _frontByteLength);
            _hasUnconsumedFrame = false;
            front = _frontBuf;
            len = _frontByteLength;
        }

        if (len > 0)
        {
            consumeFront(front.AsSpan(0, len));
            return true;
        }

        return false;
    }
}
