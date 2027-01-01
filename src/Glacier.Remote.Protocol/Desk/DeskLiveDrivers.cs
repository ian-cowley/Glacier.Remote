namespace Glacier.Remote.Protocol.Desk;

using System;
using Glacier.Remote.Protocol.Abstractions;

/// <summary>
/// Live BGRA32 screen capturer interface for <see cref="DeskMcpServer"/>'s read-only
/// <c>desk_live_capture</c> tool (e.g., backed by Win32 DXGI/GDI, macOS CGDisplay, or <see cref="IScreenCapture"/>).
/// </summary>
public interface IDeskLiveCapturer : IDisposable
{
    string BackendName { get; }
    int Width { get; }
    int Height { get; }

    bool CaptureBgra32(Span<byte> destination, out int width, out int height);
}

/// <summary>
/// Optional live OS input cursor/safety hook for <see cref="DeskAgentOrchestrator"/> and <see cref="DeskMcpServer"/>.
/// Defaults to <see cref="DryRun"/> = <c>true</c> and <see cref="AllowLiveOsInjection"/> = <c>false</c>.
/// </summary>
public interface IDeskLiveInputDriver : IDisposable
{
    string BackendName { get; }
    bool DryRun { get; }
    bool AllowLiveOsInjection { get; }
    bool IsLiveInjectionEnabled => !DryRun && AllowLiveOsInjection;

    (float X, float Y) GetCursorPosition();
}

/// <summary>
/// Adapts any existing <see cref="IScreenCapture"/> (DXGI, PipeWire, XShm, or test double)
/// to <see cref="IDeskLiveCapturer"/> for <c>desk_live_capture</c>.
/// </summary>
public sealed class ScreenCaptureLiveAdapter : IDeskLiveCapturer
{
    private readonly IScreenCapture _capture;
    private readonly int _timeoutMs;
    private byte[]? _lastFrame;
    private int _lastWidth;
    private int _lastHeight;

    public string BackendName { get; }
    public int Width => _lastWidth > 0 ? _lastWidth : _capture.Width;
    public int Height => _lastHeight > 0 ? _lastHeight : _capture.Height;

    public ScreenCaptureLiveAdapter(IScreenCapture capture, string? backendName = null, int timeoutMs = 50)
    {
        ArgumentNullException.ThrowIfNull(capture);
        _capture = capture;
        _timeoutMs = timeoutMs;
        BackendName = backendName ?? capture.GetType().Name;
    }

    public bool CaptureBgra32(Span<byte> destination, out int width, out int height)
    {
        width = 0;
        height = 0;
        CaptureStatus status = _capture.TryAcquireFrame(destination, _timeoutMs, out CaptureMetadata meta);
        if (status is CaptureStatus.FrameCaptured or CaptureStatus.AccessLostReinitialized &&
            meta.Width > 0 && meta.Height > 0)
        {
            width = meta.Width;
            height = meta.Height;
            _lastWidth = width;
            _lastHeight = height;
            int bytes = checked(width * height * 4);
            if (destination.Length >= bytes)
            {
                if (_lastFrame is null || _lastFrame.Length < bytes)
                    _lastFrame = new byte[bytes];
                destination.Slice(0, bytes).CopyTo(_lastFrame);
            }
            return true;
        }

        if (status is CaptureStatus.NoChange or CaptureStatus.Timeout && _lastFrame is not null && _lastWidth > 0 && _lastHeight > 0)
        {
            int bytes = checked(_lastWidth * _lastHeight * 4);
            if (destination.Length >= bytes && _lastFrame.Length >= bytes)
            {
                _lastFrame.AsSpan(0, bytes).CopyTo(destination);
                width = _lastWidth;
                height = _lastHeight;
                return true;
            }
        }

        return false;
    }

    public void Dispose() { }
}
