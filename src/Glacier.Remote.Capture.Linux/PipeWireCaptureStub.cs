using Glacier.Remote.Protocol.Abstractions;

namespace Glacier.Remote.Capture.Linux;

/// <summary>
/// Milestone 2 Linux screen capture scaffold (PipeWire + DMA-BUF for Wayland / XShm fallback for X11).
/// </summary>
public sealed class LinuxScreenCapture : IScreenCapture
{
    public int Width => 0;
    public int Height => 0;
    public int RefreshRateHz => 60;

    public CaptureStatus TryAcquireFrame(Span<byte> bgraDestination, int timeoutMs, out CaptureMetadata metadata)
    {
        throw new PlatformNotSupportedException(
            "Linux PipeWire/XShm screen capture is scheduled for Milestone 2. " +
            "UInputInjector is already available for Linux input injection.");
    }

    public void Dispose()
    {
    }
}
