using Glacier.Remote.Protocol.Wire;

namespace Glacier.Remote.Protocol.Abstractions;

public enum CaptureStatus
{
    FrameCaptured = 0,
    Timeout = 1,
    NoChange = 2,
    AccessLostReinitialized = 3,
}

public readonly record struct CaptureMetadata(
    int Width,
    int Height,
    int AccumulatedFrames,
    int PointerX,
    int PointerY,
    bool PointerVisible,
    bool PointerUpdated,
    long CaptureTimestampTicks);

/// <summary>
/// Platform-agnostic desktop capture abstraction (DXGI on Windows, PipeWire/XShm on Linux).
/// </summary>
public interface IScreenCapture : IDisposable
{
    int Width { get; }
    int Height { get; }
    int RefreshRateHz { get; }

    /// <summary>
    /// Acquires the next BGRA32 frame into <paramref name="bgraDestination"/>.
    /// Returns <see cref="CaptureStatus.NoChange"/> when the desktop is idle so encoding can be skipped.
    /// </summary>
    CaptureStatus TryAcquireFrame(Span<byte> bgraDestination, int timeoutMs, out CaptureMetadata metadata);
}

/// <summary>
/// Platform-agnostic host input injector (Win32 SendInput on Windows, /dev/uinput on Linux).
/// </summary>
public interface IInputInjector : IDisposable
{
    void InjectMouseMove(in MouseMovePayload payload);
    void InjectMouseButton(in MouseButtonPayload payload);
    void InjectMouseWheel(in MouseWheelPayload payload);
    void InjectKey(in KeyEventPayload payload);
}

public readonly record struct EncodedFrameResult(
    int BytesWritten,
    VideoFrameFlags Flags,
    VideoCodecId Codec);

/// <summary>
/// Encodes raw BGRA32 frames into wire bytes (Milestone 1: SIMD XOR+LZ4; Milestone 2: NVENC/MediaFoundation H.264/HEVC).
/// </summary>
public interface IVideoEncoder : IDisposable
{
    VideoCodecId CodecId { get; }
    int GetMaxEncodedSize(int width, int height);
    EncodedFrameResult Encode(ReadOnlySpan<byte> bgraFrame, int width, int height, bool forceKeyFrame, Span<byte> outputBuffer);
}

/// <summary>
/// Decodes wire bytes back into a persistent BGRA32 framebuffer.
/// </summary>
public interface IVideoDecoder : IDisposable
{
    VideoCodecId CodecId { get; }
    bool Decode(ReadOnlySpan<byte> encodedData, VideoFrameFlags flags, int width, int height, Span<byte> bgraFrameBuffer);
}

/// <summary>
/// Platform-agnostic clipboard text provider (Win32 CF_UNICODETEXT on Windows, wl-copy/wl-paste or xclip on Linux).
/// </summary>
public interface IClipboardProvider
{
    /// <summary>Returns current clipboard UTF-16 text if changed (or null if unchanged/non-text).</summary>
    string? TryReadTextIfChanged();

    /// <summary>Writes UTF-16 text to the local OS clipboard.</summary>
    void WriteText(string text);
}
