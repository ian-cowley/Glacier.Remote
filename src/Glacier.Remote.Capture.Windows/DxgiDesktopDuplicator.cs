using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Glacier.Remote.Protocol.Abstractions;
using Glacier.Remote.Protocol.Wire;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D_DRIVER_TYPE;
using static TerraFX.Interop.DirectX.D3D_FEATURE_LEVEL;
using static TerraFX.Interop.DirectX.D3D11_CPU_ACCESS_FLAG;
using static TerraFX.Interop.DirectX.D3D11_MAP;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.DirectX.DXGI;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.Windows;

namespace Glacier.Remote.Capture.Windows;

/// <summary>
/// Hardware-accelerated Windows Desktop Duplication (DXGI 1.2 + D3D11) screen capture
/// using zero-overhead TerraFX.Interop.Windows COM bindings.
/// </summary>
[SupportedOSPlatform("windows6.2")]
public sealed unsafe class DxgiDesktopDuplicator : IScreenCapture
{
    private readonly record struct OutputEntry(uint AdapterIndex, uint OutputIndex, int Left, int Top, int Width, int Height);

    private int _outputIndex;
    private readonly int _downscaleFactor;
    private readonly List<OutputEntry> _outputs = [];
    private int _monitorCount = 1;
    private int _activeLeft;
    private int _activeTop;
    private int _virtLeft;
    private int _virtTop;
    private int _virtWidth = 1;
    private int _virtHeight = 1;

    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;
    private IDXGIOutputDuplication* _duplication;
    private ID3D11Texture2D* _stagingTexture;
    private ID3D11Texture2D* _lastGpuTexture;
    private bool _hasLastGpuFrame;
    private DXGI_FORMAT _stagingFormat = DXGI_FORMAT_B8G8R8A8_UNORM;

    private int _nativeWidth;
    private int _nativeHeight;
    private int _outputWidth;
    private int _outputHeight;
    private int _refreshRateHz = 60;
    private byte[] _pointerShapeBuffer = new byte[16 * 1024];
    private byte[]? _lastCursorShapePacket;
    private bool _disposed;

    /// <summary>Latest captured cursor shape packet (CursorShapeHeader + pixels), if any.</summary>
    public byte[]? LastCursorShapePacket => Volatile.Read(ref _lastCursorShapePacket);

    /// <summary>
    /// Invoked whenever DXGI reports a new hardware cursor shape (arrow, I-beam, hand, etc.).
    /// The byte payload is a complete CursorShapeHeader + raw DXGI pixel/mask buffer ready for TCP control transport.
    /// </summary>
    public event Action<byte[]>? CursorShapeChanged;

    public int Width => _outputWidth;
    public int Height => _outputHeight;
    public int NativeWidth => _nativeWidth;
    public int NativeHeight => _nativeHeight;
    public int DownscaleFactor => _downscaleFactor;
    public int RefreshRateHz => _refreshRateHz;
    public int MonitorCount => _monitorCount;
    public int ActiveMonitorIndex => _outputIndex;
    public (int Left, int Top, int Width, int Height) ActiveDesktopRect => (_activeLeft, _activeTop, _nativeWidth, _nativeHeight);
    public (int Left, int Top, int Width, int Height) VirtualDesktopRect => (_virtLeft, _virtTop, _virtWidth, _virtHeight);

    public bool SwitchMonitor(int newOutputIndex)
    {
        if (newOutputIndex < 0 || newOutputIndex >= _monitorCount || newOutputIndex == _outputIndex) return false;
        _outputIndex = newOutputIndex;
        Initialize();
        return true;
    }

    /// <summary>Raw D3D11 device pointer for zero-copy GPU encoders sharing this device.</summary>
    public ID3D11Device* Device => _device;
    /// <summary>Raw D3D11 device context pointer.</summary>
    public ID3D11DeviceContext* Context => _context;

    public DxgiDesktopDuplicator(int outputIndex = 0, int downscaleFactor = 1)
    {
        if (downscaleFactor is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(downscaleFactor), "Supported downscale factors are 1 (native) or 2 (half resolution).");
        }

        _outputIndex = outputIndex;
        _downscaleFactor = downscaleFactor;
        Initialize();
    }

    private void Initialize()
    {
        // Ensure true physical display resolution (avoids DPI-virtualized DesktopCoordinates mismatching DXGI texture size)
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
        {
            SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }

        ReleaseResources();
        EnumerateAllOutputs();

        if (_outputs.Count == 0)
        {
            throw new InvalidOperationException("No active DXGI display outputs found.");
        }

        if (_outputIndex < 0 || _outputIndex >= _outputs.Count)
        {
            _outputIndex = 0;
        }

        var chosenOut = _outputs[_outputIndex];
        _activeLeft = chosenOut.Left;
        _activeTop = chosenOut.Top;

        // Create D3D11 device on the exact adapter owning the chosen monitor (handles 4-screen hybrid iGPU + dGPU laptops!)
        IDXGIFactory1* factory = null;
        IDXGIAdapter1* targetAdapter = null;
        IDXGIOutput* dxgiOutput = null;
        IDXGIOutput1* dxgiOutput1 = null;

        try
        {
            Guid factory1Guid = typeof(IDXGIFactory1).GUID;
            HRESULT hr = CreateDXGIFactory1(&factory1Guid, (void**)&factory);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

            hr = factory->EnumAdapters1(chosenOut.AdapterIndex, &targetAdapter);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

            D3D_FEATURE_LEVEL* featureLevels = stackalloc D3D_FEATURE_LEVEL[]
            {
                D3D_FEATURE_LEVEL_11_1,
                D3D_FEATURE_LEVEL_11_0,
                D3D_FEATURE_LEVEL_10_1,
                D3D_FEATURE_LEVEL_10_0
            };
            D3D_FEATURE_LEVEL chosenLevel = default;

            ID3D11Device* device = null;
            ID3D11DeviceContext* context = null;

            hr = D3D11CreateDevice(
                (IDXGIAdapter*)targetAdapter,
                D3D_DRIVER_TYPE_UNKNOWN,
                HMODULE.NULL,
                (uint)D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                featureLevels,
                4,
                D3D11.D3D11_SDK_VERSION,
                &device,
                &chosenLevel,
                &context);

            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

            _device = device;
            _context = context;

            // Enable D3D11 multithread protection (required for Media Foundation IMFDXGIDeviceManager zero-copy encoding)
            ID3D10Multithread* mt = null;
            Guid mtGuid = typeof(ID3D10Multithread).GUID;
            if (SUCCEEDED(_device->QueryInterface(&mtGuid, (void**)&mt)))
            {
                mt->SetMultithreadProtected(TRUE);
                mt->Release();
            }

            hr = targetAdapter->EnumOutputs(chosenOut.OutputIndex, &dxgiOutput);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

            Guid output1Guid = typeof(IDXGIOutput1).GUID;
            hr = dxgiOutput->QueryInterface(&output1Guid, (void**)&dxgiOutput1);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

            IDXGIOutputDuplication* duplication = null;
            hr = dxgiOutput1->DuplicateOutput((IUnknown*)_device, &duplication);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
            _duplication = duplication;

            // Read true physical surface dimensions & format directly from IDXGIOutputDuplication
            DXGI_OUTDUPL_DESC duplDesc;
            _duplication->GetDesc(&duplDesc);
            _nativeWidth = (int)duplDesc.ModeDesc.Width;
            _nativeHeight = (int)duplDesc.ModeDesc.Height;
            if (duplDesc.ModeDesc.RefreshRate.Denominator > 0)
            {
                _refreshRateHz = (int)Math.Round(
                    (double)duplDesc.ModeDesc.RefreshRate.Numerator / duplDesc.ModeDesc.RefreshRate.Denominator);
            }

            if (_nativeWidth <= 0 || _nativeHeight <= 0)
            {
                _nativeWidth = chosenOut.Width;
                _nativeHeight = chosenOut.Height;
            }

            _outputWidth = _nativeWidth / _downscaleFactor;
            _outputHeight = _nativeHeight / _downscaleFactor;
            _stagingFormat = duplDesc.ModeDesc.Format != DXGI_FORMAT_UNKNOWN
                ? duplDesc.ModeDesc.Format
                : DXGI_FORMAT_B8G8R8A8_UNORM;

            CreateStagingTexture(_nativeWidth, _nativeHeight, _stagingFormat);
        }
        finally
        {
            if (dxgiOutput1 != null) dxgiOutput1->Release();
            if (dxgiOutput != null) dxgiOutput->Release();
            if (targetAdapter != null) targetAdapter->Release();
            if (factory != null) factory->Release();
        }
    }

    private void EnumerateAllOutputs()
    {
        _outputs.Clear();
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;

        IDXGIFactory1* factory = null;
        Guid factory1Guid = typeof(IDXGIFactory1).GUID;
        if (FAILED(CreateDXGIFactory1(&factory1Guid, (void**)&factory)) || factory == null)
        {
            return;
        }

        try
        {
            for (uint aIdx = 0; aIdx < 8; aIdx++)
            {
                IDXGIAdapter1* adapter = null;
                if (FAILED(factory->EnumAdapters1(aIdx, &adapter)) || adapter == null) break;

                try
                {
                    for (uint oIdx = 0; oIdx < 16; oIdx++)
                    {
                        IDXGIOutput* output = null;
                        if (FAILED(adapter->EnumOutputs(oIdx, &output)) || output == null) break;

                        try
                        {
                            DXGI_OUTPUT_DESC desc;
                            if (SUCCEEDED(output->GetDesc(&desc)) && desc.AttachedToDesktop != FALSE)
                            {
                                int l = desc.DesktopCoordinates.left;
                                int t = desc.DesktopCoordinates.top;
                                int r = desc.DesktopCoordinates.right;
                                int b = desc.DesktopCoordinates.bottom;
                                if (r > l && b > t)
                                {
                                    _outputs.Add(new OutputEntry(aIdx, oIdx, l, t, r - l, b - t));
                                    minX = Math.Min(minX, l);
                                    minY = Math.Min(minY, t);
                                    maxX = Math.Max(maxX, r);
                                    maxY = Math.Max(maxY, b);
                                }
                            }
                        }
                        finally
                        {
                            output->Release();
                        }
                    }
                }
                finally
                {
                    adapter->Release();
                }
            }
        }
        finally
        {
            factory->Release();
        }

        _monitorCount = Math.Max(1, _outputs.Count);
        if (_outputs.Count > 0)
        {
            _virtLeft = minX;
            _virtTop = minY;
            _virtWidth = Math.Max(1, maxX - minX);
            _virtHeight = Math.Max(1, maxY - minY);
        }
    }

    /// <summary>
    /// Zero-copy GPU frame acquisition: invokes <paramref name="onGpuTexture"/> with the raw DXGI
    /// <see cref="ID3D11Texture2D"/> in VRAM without any CPU staging readback.
    /// </summary>
    public CaptureStatus TryAcquireGpuFrame(int timeoutMs, Action<nint> onGpuTexture, out CaptureMetadata metadata)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        metadata = default;

        if (_duplication == null)
        {
            Initialize();
        }

        DXGI_OUTDUPL_FRAME_INFO frameInfo;
        IDXGIResource* desktopResource = null;

        HRESULT hr = _duplication->AcquireNextFrame((uint)timeoutMs, &frameInfo, &desktopResource);

        if (hr == DXGI_ERROR_WAIT_TIMEOUT)
        {
            return CaptureStatus.Timeout;
        }

        if (hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL)
        {
            Initialize();
            return CaptureStatus.AccessLostReinitialized;
        }

        if (FAILED(hr))
        {
            Marshal.ThrowExceptionForHR(hr);
        }

        long captureTicks = Stopwatch.GetTimestamp();
        bool pointerUpdated = frameInfo.LastMouseUpdateTime != 0;
        metadata = new CaptureMetadata(
            _nativeWidth,
            _nativeHeight,
            (int)frameInfo.AccumulatedFrames,
            frameInfo.PointerPosition.Position.x,
            frameInfo.PointerPosition.Position.y,
            frameInfo.PointerPosition.Visible != 0,
            pointerUpdated,
            captureTicks);

        try
        {
            if (frameInfo.PointerShapeBufferSize > 0)
            {
                CapturePointerShape(frameInfo.PointerShapeBufferSize);
            }

            if (frameInfo.AccumulatedFrames == 0)
            {
                return CaptureStatus.NoChange;
            }

            ID3D11Texture2D* desktopTexture = null;
            Guid tex2dGuid = typeof(ID3D11Texture2D).GUID;
            hr = desktopResource->QueryInterface(&tex2dGuid, (void**)&desktopTexture);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

            try
            {
                CacheLastGpuTexture(desktopTexture);
                onGpuTexture((nint)desktopTexture);
            }
            finally
            {
                desktopTexture->Release();
            }

            return CaptureStatus.FrameCaptured;
        }
        finally
        {
            if (desktopResource != null)
            {
                desktopResource->Release();
            }

            _duplication->ReleaseFrame();
        }
    }

    /// <summary>
    /// Replays the last captured VRAM desktop texture without requiring a new DXGI desktop change.
    /// Critical for serving immediate IDR keyframes on static Windows desktops (reconnects, packet loss, Refresh).
    /// </summary>
    public bool TryReplayLastGpuFrame(Action<nint> onGpuTexture)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_hasLastGpuFrame || _lastGpuTexture == null) return false;
        onGpuTexture((nint)_lastGpuTexture);
        return true;
    }

    private void CacheLastGpuTexture(ID3D11Texture2D* desktopTexture)
    {
        D3D11_TEXTURE2D_DESC srcDesc;
        desktopTexture->GetDesc(&srcDesc);

        if (_lastGpuTexture == null)
        {
            var cacheDesc = new D3D11_TEXTURE2D_DESC
            {
                Width = srcDesc.Width,
                Height = srcDesc.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = srcDesc.Format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3D11_USAGE_DEFAULT,
                BindFlags = 0,
                CPUAccessFlags = 0,
                MiscFlags = 0
            };

            ID3D11Texture2D* cached = null;
            if (SUCCEEDED(_device->CreateTexture2D(&cacheDesc, null, &cached)) && cached != null)
            {
                _lastGpuTexture = cached;
            }
        }

        if (_lastGpuTexture != null)
        {
            _context->CopyResource((ID3D11Resource*)_lastGpuTexture, (ID3D11Resource*)desktopTexture);
            _hasLastGpuFrame = true;
        }
    }

    public CaptureStatus TryAcquireFrame(Span<byte> bgraDestination, int timeoutMs, out CaptureMetadata metadata)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        metadata = default;

        if (_duplication == null)
        {
            Initialize();
        }

        int requiredBytes = _outputWidth * _outputHeight * 4;
        if (bgraDestination.Length < requiredBytes)
        {
            throw new ArgumentException($"Destination buffer too small: need {requiredBytes}, got {bgraDestination.Length}.", nameof(bgraDestination));
        }

        DXGI_OUTDUPL_FRAME_INFO frameInfo;
        IDXGIResource* desktopResource = null;

        HRESULT hr = _duplication->AcquireNextFrame((uint)timeoutMs, &frameInfo, &desktopResource);

        if (hr == DXGI_ERROR_WAIT_TIMEOUT)
        {
            return CaptureStatus.Timeout;
        }

        if (hr == DXGI_ERROR_ACCESS_LOST || hr == DXGI_ERROR_INVALID_CALL)
        {
            // Desktop switch (UAC, lock screen, resolution change) — cleanly reinitialize duplicator.
            Initialize();
            return CaptureStatus.AccessLostReinitialized;
        }

        if (FAILED(hr))
        {
            Marshal.ThrowExceptionForHR(hr);
        }

        long captureTicks = Stopwatch.GetTimestamp();
        bool pointerUpdated = frameInfo.LastMouseUpdateTime != 0;
        metadata = new CaptureMetadata(
            _outputWidth,
            _outputHeight,
            (int)frameInfo.AccumulatedFrames,
            frameInfo.PointerPosition.Position.x,
            frameInfo.PointerPosition.Position.y,
            frameInfo.PointerPosition.Visible != 0,
            pointerUpdated,
            captureTicks);

        try
        {
            if (frameInfo.PointerShapeBufferSize > 0)
            {
                CapturePointerShape(frameInfo.PointerShapeBufferSize);
            }

            // Skip GPU->CPU copy & encoding entirely when desktop pixels did not change (e.g., cursor-only update).
            if (frameInfo.AccumulatedFrames == 0)
            {
                return CaptureStatus.NoChange;
            }

            ID3D11Texture2D* desktopTexture = null;
            Guid tex2dGuid = typeof(ID3D11Texture2D).GUID;
            hr = desktopResource->QueryInterface(&tex2dGuid, (void**)&desktopTexture);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

            try
            {
                // Verify desktop texture desc matches our staging texture so CopyResource never silently no-ops
                D3D11_TEXTURE2D_DESC srcDesc;
                desktopTexture->GetDesc(&srcDesc);
                if ((int)srcDesc.Width != _nativeWidth ||
                    (int)srcDesc.Height != _nativeHeight ||
                    srcDesc.Format != _stagingFormat)
                {
                    _nativeWidth = (int)srcDesc.Width;
                    _nativeHeight = (int)srcDesc.Height;
                    _outputWidth = _nativeWidth / _downscaleFactor;
                    _outputHeight = _nativeHeight / _downscaleFactor;
                    _stagingFormat = srcDesc.Format;
                    CreateStagingTexture(_nativeWidth, _nativeHeight, _stagingFormat);
                    if (bgraDestination.Length < _outputWidth * _outputHeight * 4)
                    {
                        return CaptureStatus.AccessLostReinitialized;
                    }
                }

                _context->CopyResource((ID3D11Resource*)_stagingTexture, (ID3D11Resource*)desktopTexture);

                D3D11_MAPPED_SUBRESOURCE mapped;
                hr = _context->Map((ID3D11Resource*)_stagingTexture, 0, D3D11_MAP_READ, 0, &mapped);
                if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

                try
                {
                    CopyMappedFrame((byte*)mapped.pData, (int)mapped.RowPitch, bgraDestination);
                }
                finally
                {
                    _context->Unmap((ID3D11Resource*)_stagingTexture, 0);
                }
            }
            finally
            {
                desktopTexture->Release();
            }

            return CaptureStatus.FrameCaptured;
        }
        finally
        {
            if (desktopResource != null)
            {
                desktopResource->Release();
            }

            _duplication->ReleaseFrame();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void CopyMappedFrame(byte* srcBase, int srcRowPitch, Span<byte> destination)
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
                // Fast 2x nearest-pixel downscale (quarter bandwidth for 4K displays in Milestone 1)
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

    private void CapturePointerShape(uint bufferSize)
    {
        if (bufferSize == 0 || bufferSize > 60_000) return;

        if (_pointerShapeBuffer.Length < bufferSize)
        {
            _pointerShapeBuffer = new byte[bufferSize];
        }

        uint requiredSize = 0;
        DXGI_OUTDUPL_POINTER_SHAPE_INFO shapeInfo;
        HRESULT hr;

        fixed (byte* pBuf = _pointerShapeBuffer)
        {
            hr = _duplication->GetFramePointerShape(bufferSize, pBuf, &requiredSize, &shapeInfo);
        }

        if (FAILED(hr) || requiredSize == 0) return;

        var header = new CursorShapeHeader
        {
            ShapeType = (CursorShapeType)shapeInfo.Type,
            Reserved = 0,
            Width = (ushort)shapeInfo.Width,
            Height = (ushort)shapeInfo.Height,
            Pitch = (ushort)shapeInfo.Pitch,
            HotSpotX = (short)shapeInfo.HotSpot.x,
            HotSpotY = (short)shapeInfo.HotSpot.y
        };

        int headerSize = Unsafe.SizeOf<CursorShapeHeader>();
        byte[] packet = new byte[headerSize + (int)requiredSize];
        MemoryMarshal.Write(packet, in header);
        Buffer.BlockCopy(_pointerShapeBuffer, 0, packet, headerSize, (int)requiredSize);

        Volatile.Write(ref _lastCursorShapePacket, packet);
        CursorShapeChanged?.Invoke(packet);
    }

    private void CreateStagingTexture(int width, int height, DXGI_FORMAT format)
    {
        if (_stagingTexture != null)
        {
            _stagingTexture->Release();
            _stagingTexture = null;
        }

        var stagingDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_READ,
            MiscFlags = 0
        };

        ID3D11Texture2D* staging = null;
        HRESULT hr = _device->CreateTexture2D(&stagingDesc, null, &staging);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _stagingTexture = staging;
    }

    private void ReleaseResources()
    {
        _hasLastGpuFrame = false;
        if (_lastGpuTexture != null) { _lastGpuTexture->Release(); _lastGpuTexture = null; }
        if (_stagingTexture != null) { _stagingTexture->Release(); _stagingTexture = null; }
        if (_duplication != null) { _duplication->Release(); _duplication = null; }
        if (_context != null) { _context->Release(); _context = null; }
        if (_device != null) { _device->Release(); _device = null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseResources();
    }
}
