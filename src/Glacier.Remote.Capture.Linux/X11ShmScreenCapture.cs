using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Glacier.Remote.Protocol.Abstractions;

namespace Glacier.Remote.Capture.Linux;

/// <summary>
/// Zero-dependency Linux X11 MIT-SHM (XShmGetImage) screen capture using source-generated [LibraryImport].
/// Captures the root window directly via System V shared memory (no X11 socket pixel serialization)
/// and tracks live cursor position via XQueryPointer.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed unsafe partial class X11ShmScreenCapture : IScreenCapture
{
    private const int ZPixmap = 2;
    private static readonly nuint AllPlanes = nuint.MaxValue;
    private const int IPC_PRIVATE = 0;
    private const int IPC_CREAT = 0x0200;
    private const int IPC_RMID = 0;
    internal const int ShmPermissions = 0x180; // 0600 owner read/write only

    [StructLayout(LayoutKind.Sequential)]
    private struct XShmSegmentInfo
    {
        public nuint ShmSeg;
        public int ShmId;
        public byte* ShmAddr;
        public int ReadOnly;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XImage
    {
        public int Width;
        public int Height;
        public int XOffset;
        public int Format;
        public byte* Data;
        public int ByteOrder;
        public int BitmapUnit;
        public int BitmapBitOrder;
        public int BitmapPad;
        public int Depth;
        public int BytesPerLine;
        public int BitsPerPixel;
        public nuint RedMask;
        public nuint GreenMask;
        public nuint BlueMask;
        public nint ObData;
        // Function pointers follow in X11 XImage struct; we never construct it by value.
    }

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XOpenDisplay(string? displayName);

    [LibraryImport("libX11.so.6")]
    private static partial int XCloseDisplay(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial int XDefaultScreen(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial nuint XRootWindow(nint display, int screenNumber);

    [LibraryImport("libX11.so.6")]
    private static partial int XDisplayWidth(nint display, int screenNumber);

    [LibraryImport("libX11.so.6")]
    private static partial int XDisplayHeight(nint display, int screenNumber);

    [LibraryImport("libX11.so.6")]
    private static partial nint XDefaultVisual(nint display, int screenNumber);

    [LibraryImport("libX11.so.6")]
    private static partial uint XDefaultDepth(nint display, int screenNumber);

    [LibraryImport("libX11.so.6")]
    private static partial int XQueryPointer(
        nint display,
        nuint window,
        out nuint rootReturn,
        out nuint childReturn,
        out int rootX,
        out int rootY,
        out int winX,
        out int winY,
        out uint maskReturn);

    [LibraryImport("libX11.so.6")]
    private static partial int XDestroyImage(XImage* ximage);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmQueryExtension(nint display);

    [LibraryImport("libXext.so.6")]
    private static partial XImage* XShmCreateImage(
        nint display,
        nint visual,
        uint depth,
        int format,
        byte* data,
        XShmSegmentInfo* shmInfo,
        uint width,
        uint height);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmAttach(nint display, XShmSegmentInfo* shmInfo);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmDetach(nint display, XShmSegmentInfo* shmInfo);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmGetImage(
        nint display,
        nuint drawable,
        XImage* image,
        int x,
        int y,
        nuint planeMask);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int shmget(int key, nuint size, int shmflg);

    [LibraryImport("libc", SetLastError = true)]
    private static partial byte* shmat(int shmid, void* shmaddr, int shmflg);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int shmdt(void* shmaddr);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int shmctl(int shmid, int cmd, void* buf);

    private readonly int _downscaleFactor;
    private nint _display;
    private nuint _rootWindow;
    private XImage* _xImage;
    private XShmSegmentInfo* _shmInfo;
    private int _nativeWidth;
    private int _nativeHeight;
    private int _outputWidth;
    private int _outputHeight;
    private int _lastPointerX = -1;
    private int _lastPointerY = -1;
    private bool _shmAttached;
    private bool _disposed;

    public int Width => _outputWidth;
    public int Height => _outputHeight;
    public int RefreshRateHz => 60;

    public X11ShmScreenCapture(int downscaleFactor = 1, string? displayName = null)
    {
        if (downscaleFactor is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(downscaleFactor), "Supported downscale factors are 1 or 2.");
        }

        _downscaleFactor = downscaleFactor;
        Initialize(displayName);
    }

    private void Initialize(string? displayName)
    {
        _display = XOpenDisplay(displayName);
        if (_display == 0)
        {
            throw new InvalidOperationException(
                "Failed to open X11 display (check $DISPLAY or run under X11/XWayland).");
        }

        if (XShmQueryExtension(_display) == 0)
        {
            XCloseDisplay(_display);
            _display = 0;
            throw new NotSupportedException("X11 MIT-SHM extension is not available on this display server.");
        }

        int screen = XDefaultScreen(_display);
        _rootWindow = XRootWindow(_display, screen);
        _nativeWidth = XDisplayWidth(_display, screen);
        _nativeHeight = XDisplayHeight(_display, screen);
        _outputWidth = _nativeWidth / _downscaleFactor;
        _outputHeight = _nativeHeight / _downscaleFactor;

        nint visual = XDefaultVisual(_display, screen);
        uint depth = XDefaultDepth(_display, screen);

        _shmInfo = (XShmSegmentInfo*)NativeMemory.AllocZeroed((nuint)sizeof(XShmSegmentInfo));
        _xImage = XShmCreateImage(_display, visual, depth, ZPixmap, null, _shmInfo, (uint)_nativeWidth, (uint)_nativeHeight);
        if (_xImage == null)
        {
            Cleanup();
            throw new InvalidOperationException("XShmCreateImage failed.");
        }

        nuint shmSize = (nuint)_xImage->BytesPerLine * (nuint)_xImage->Height;
        _shmInfo->ShmId = shmget(IPC_PRIVATE, shmSize, IPC_CREAT | ShmPermissions);
        if (_shmInfo->ShmId < 0)
        {
            Cleanup();
            throw new IOException($"shmget({shmSize}) failed (errno={Marshal.GetLastPInvokeError()}).");
        }

        byte* addr = shmat(_shmInfo->ShmId, null, 0);
        if ((nint)addr == -1)
        {
            shmctl(_shmInfo->ShmId, IPC_RMID, null);
            Cleanup();
            throw new IOException($"shmat failed (errno={Marshal.GetLastPInvokeError()}).");
        }

        _shmInfo->ShmAddr = addr;
        _xImage->Data = addr;
        _shmInfo->ReadOnly = 0;

        if (XShmAttach(_display, _shmInfo) == 0)
        {
            shmctl(_shmInfo->ShmId, IPC_RMID, null);
            Cleanup();
            throw new InvalidOperationException("XShmAttach failed.");
        }

        _shmAttached = true;
        // Mark segment for automatic kernel removal once detached or process exits
        shmctl(_shmInfo->ShmId, IPC_RMID, null);
    }

    public CaptureStatus TryAcquireFrame(Span<byte> bgraDestination, int timeoutMs, out CaptureMetadata metadata)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int requiredBytes = _outputWidth * _outputHeight * 4;
        if (bgraDestination.Length < requiredBytes)
        {
            throw new ArgumentException($"Destination buffer too small: need {requiredBytes}, got {bgraDestination.Length}.", nameof(bgraDestination));
        }

        if (XShmGetImage(_display, _rootWindow, _xImage, 0, 0, AllPlanes) == 0)
        {
            metadata = default;
            return CaptureStatus.Timeout;
        }

        long captureTicks = Stopwatch.GetTimestamp();

        // Query live cursor coordinates
        int ptrX = _lastPointerX;
        int ptrY = _lastPointerY;
        bool ptrUpdated = false;
        if (XQueryPointer(_display, _rootWindow, out _, out _, out int rx, out int ry, out _, out _, out _) != 0)
        {
            ptrUpdated = rx != _lastPointerX || ry != _lastPointerY;
            _lastPointerX = ptrX = rx;
            _lastPointerY = ptrY = ry;
        }

        CopyImage(_xImage->Data, _xImage->BytesPerLine, bgraDestination);

        metadata = new CaptureMetadata(
            _outputWidth,
            _outputHeight,
            AccumulatedFrames: 1,
            ptrX / _downscaleFactor,
            ptrY / _downscaleFactor,
            PointerVisible: true,
            PointerUpdated: ptrUpdated,
            captureTicks);

        return CaptureStatus.FrameCaptured;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void CopyImage(byte* srcBase, int srcRowPitch, Span<byte> destination)
    {
        fixed (byte* dstBase = destination)
        {
            if (_downscaleFactor == 1)
            {
                int rowBytes = _nativeWidth * 4;
                if (srcRowPitch == rowBytes)
                {
                    Buffer.MemoryCopy(srcBase, dstBase, destination.Length, (long)rowBytes * _nativeHeight);
                }
                else
                {
                    for (int y = 0; y < _nativeHeight; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + (long)y * srcRowPitch,
                            dstBase + (long)y * rowBytes,
                            rowBytes,
                            rowBytes);
                    }
                }
            }
            else
            {
                int outW = _outputWidth;
                int outH = _outputHeight;
                uint* dstPixels = (uint*)dstBase;
                for (int y = 0; y < outH; y++)
                {
                    uint* srcRow = (uint*)(srcBase + (long)(y * 2) * srcRowPitch);
                    uint* dstRow = dstPixels + (long)y * outW;
                    for (int x = 0; x < outW; x++)
                    {
                        dstRow[x] = srcRow[x * 2];
                    }
                }
            }
        }
    }

    private void Cleanup()
    {
        if (_display != 0 && _shmAttached && _shmInfo != null)
        {
            XShmDetach(_display, _shmInfo);
            _shmAttached = false;
        }

        if (_xImage != null)
        {
            _xImage->Data = null; // Prevent XDestroyImage from freeing shared memory
            XDestroyImage(_xImage);
            _xImage = null;
        }

        if (_shmInfo != null)
        {
            if (_shmInfo->ShmAddr != null && (nint)_shmInfo->ShmAddr != -1)
            {
                shmdt(_shmInfo->ShmAddr);
            }
            NativeMemory.Free(_shmInfo);
            _shmInfo = null;
        }

        if (_display != 0)
        {
            XCloseDisplay(_display);
            _display = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Cleanup();
    }
}
