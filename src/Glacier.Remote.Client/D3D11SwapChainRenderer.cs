using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D_DRIVER_TYPE;
using static TerraFX.Interop.DirectX.D3D_FEATURE_LEVEL;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.D3D11_VIDEO_FRAME_FORMAT;
using static TerraFX.Interop.DirectX.D3D11_VIDEO_USAGE;
using static TerraFX.Interop.DirectX.D3D11_VPIV_DIMENSION;
using static TerraFX.Interop.DirectX.D3D11_VPOV_DIMENSION;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.DirectX.DXGI;
using static TerraFX.Interop.DirectX.DXGI_ALPHA_MODE;
using static TerraFX.Interop.DirectX.DXGI_FEATURE;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.DirectX.DXGI_SCALING;
using static TerraFX.Interop.DirectX.DXGI_SWAP_CHAIN_FLAG;
using static TerraFX.Interop.DirectX.DXGI_SWAP_EFFECT;
using static TerraFX.Interop.Windows.Windows;

namespace Glacier.Remote.Client;

/// <summary>
/// Hardware-accelerated D3D11 Flip-Model SwapChain renderer using ID3D11VideoProcessorBlt
/// and DXGI_PRESENT_ALLOW_TEARING for minimal display latency and GPU scaling.
/// Supports both BGRA32 (Milestone 1) and NV12 hardware-decoded textures (Milestone 2).
/// </summary>
[SupportedOSPlatform("windows6.2")]
internal sealed unsafe class D3D11SwapChainRenderer : IDisposable
{
    private readonly object _renderLock = new();
    private int _videoWidth;
    private int _videoHeight;
    private readonly HWND _hwnd;

    private ID3D11Device* _device;
    private ID3D11DeviceContext* _context;
    private IDXGISwapChain1* _swapChain;

    private ID3D11VideoDevice* _videoDevice;
    private ID3D11VideoContext* _videoContext;
    private ID3D11VideoProcessorEnumerator* _vpEnumerator;
    private ID3D11VideoProcessor* _videoProcessor;

    private ID3D11Texture2D* _inputTexture;
    private ID3D11VideoProcessorInputView* _inputView;
    private ID3D11Texture2D* _lastNv12Texture;
    private ID3D11VideoProcessorInputView* _lastNv12View;
    private uint _lastNv12W;
    private uint _lastNv12H;
    private DXGI_FORMAT _lastNv12Fmt;
    private ID3D11VideoProcessorOutputView* _outputView;

    // Optional GPU hardware-composited remote cursor overlay (Stream 1 on VideoProcessorBlt)
    private ID3D11Texture2D* _cursorTexture;
    private ID3D11VideoProcessorInputView* _cursorView;
    private int _cursorW;
    private int _cursorH;
    private int _cursorHotX;
    private int _cursorHotY;
    private int _cursorX;
    private int _cursorY;
    private bool _cursorVisible;
    private bool _showCursorOverlay;

    private int _clientWidth;
    private int _clientHeight;
    private bool _allowTearing;
    private bool _hasCpuInputFrame;
    private bool _hasGpuInputFrame;
    private bool _disposed;

    public bool AllowTearing => _allowTearing;
    public ID3D11Device* Device => _device;

    public D3D11SwapChainRenderer(HWND hwnd, int videoWidth, int videoHeight, int initialClientWidth, int initialClientHeight, bool showCursorOverlay = false)
    {
        _hwnd = hwnd;
        _videoWidth = videoWidth;
        _videoHeight = videoHeight;
        _clientWidth = Math.Max(1, initialClientWidth);
        _clientHeight = Math.Max(1, initialClientHeight);
        _showCursorOverlay = showCursorOverlay;

        Initialize();
    }

    private void Initialize()
    {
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

        HRESULT hr = D3D11CreateDevice(
            null,
            D3D_DRIVER_TYPE_HARDWARE,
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

        // Enable D3D11 multithread protection so Media Foundation D3D11VA can share this GPU device
        ID3D10Multithread* mt = null;
        Guid mtGuid = typeof(ID3D10Multithread).GUID;
        if (SUCCEEDED(_device->QueryInterface(&mtGuid, (void**)&mt)))
        {
            mt->SetMultithreadProtected(TRUE);
            mt->Release();
        }

        IDXGIDevice* dxgiDevice = null;
        IDXGIAdapter* dxgiAdapter = null;
        IDXGIFactory2* dxgiFactory2 = null;
        IDXGIFactory5* dxgiFactory5 = null;

        try
        {
            Guid dxgiDeviceGuid = typeof(IDXGIDevice).GUID;
            hr = _device->QueryInterface(&dxgiDeviceGuid, (void**)&dxgiDevice);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

            hr = dxgiDevice->GetAdapter(&dxgiAdapter);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

            Guid factory2Guid = typeof(IDXGIFactory2).GUID;
            hr = dxgiAdapter->GetParent(&factory2Guid, (void**)&dxgiFactory2);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

            // Check DXGI_FEATURE_PRESENT_ALLOW_TEARING support
            Guid factory5Guid = typeof(IDXGIFactory5).GUID;
            if (SUCCEEDED(dxgiFactory2->QueryInterface(&factory5Guid, (void**)&dxgiFactory5)))
            {
                BOOL tearingSupported = FALSE;
                if (SUCCEEDED(dxgiFactory5->CheckFeatureSupport(
                    DXGI_FEATURE_PRESENT_ALLOW_TEARING,
                    &tearingSupported,
                    (uint)sizeof(BOOL))))
                {
                    _allowTearing = tearingSupported != FALSE;
                }
            }

            var swapDesc = new DXGI_SWAP_CHAIN_DESC1
            {
                Width = (uint)_clientWidth,
                Height = (uint)_clientHeight,
                Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                Stereo = FALSE,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = 2,
                Scaling = DXGI_SCALING_STRETCH,
                SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD,
                AlphaMode = DXGI_ALPHA_MODE_IGNORE,
                Flags = _allowTearing ? (uint)DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING : 0u
            };

            IDXGISwapChain1* swapChain = null;
            hr = dxgiFactory2->CreateSwapChainForHwnd(
                (IUnknown*)_device,
                _hwnd,
                &swapDesc,
                null,
                null,
                &swapChain);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
            _swapChain = swapChain;

            // Disable Alt+Enter fullscreen hijack
            dxgiFactory2->MakeWindowAssociation(_hwnd, DXGI_MWA_NO_ALT_ENTER);
        }
        finally
        {
            if (dxgiFactory5 != null) dxgiFactory5->Release();
            if (dxgiFactory2 != null) dxgiFactory2->Release();
            if (dxgiAdapter != null) dxgiAdapter->Release();
            if (dxgiDevice != null) dxgiDevice->Release();
        }

        // Initialize D3D11 Video Processor (hardware scaling + future NV12->BGRA conversion)
        Guid videoDeviceGuid = typeof(ID3D11VideoDevice).GUID;
        ID3D11VideoDevice* videoDevice = null;
        hr = _device->QueryInterface(&videoDeviceGuid, (void**)&videoDevice);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _videoDevice = videoDevice;

        Guid videoContextGuid = typeof(ID3D11VideoContext).GUID;
        ID3D11VideoContext* videoContext = null;
        hr = _context->QueryInterface(&videoContextGuid, (void**)&videoContext);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _videoContext = videoContext;

        var contentDesc = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
        {
            InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
            InputFrameRate = new DXGI_RATIONAL { Numerator = 60, Denominator = 1 },
            InputWidth = (uint)_videoWidth,
            InputHeight = (uint)_videoHeight,
            OutputFrameRate = new DXGI_RATIONAL { Numerator = 60, Denominator = 1 },
            OutputWidth = (uint)_clientWidth,
            OutputHeight = (uint)_clientHeight,
            Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL
        };

        ID3D11VideoProcessorEnumerator* vpEnum = null;
        hr = _videoDevice->CreateVideoProcessorEnumerator(&contentDesc, &vpEnum);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _vpEnumerator = vpEnum;

        ID3D11VideoProcessor* vp = null;
        hr = _videoDevice->CreateVideoProcessor(_vpEnumerator, 0, &vp);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _videoProcessor = vp;

        // Create GPU input texture for BGRA32 upload
        var texDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)_videoWidth,
            Height = (uint)_videoHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = 0,
            CPUAccessFlags = 0,
            MiscFlags = 0
        };

        ID3D11Texture2D* inputTex = null;
        hr = _device->CreateTexture2D(&texDesc, null, &inputTex);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _inputTexture = inputTex;

        var inputViewDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
        {
            FourCC = 0,
            ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D,
            Anonymous = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC._Anonymous_e__Union
            {
                Texture2D = new D3D11_TEX2D_VPIV { MipSlice = 0, ArraySlice = 0 }
            }
        };

        ID3D11VideoProcessorInputView* inputView = null;
        hr = _videoDevice->CreateVideoProcessorInputView(
            (ID3D11Resource*)_inputTexture,
            _vpEnumerator,
            &inputViewDesc,
            &inputView);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _inputView = inputView;

        CreateOutputView();
        ClearBackBufferDark();
    }

    private void ClearBackBufferDark()
    {
        if (_swapChain == null || _device == null || _context == null) return;
        ID3D11Texture2D* backBuffer = null;
        ID3D11RenderTargetView* rtv = null;
        Guid tex2dGuid = typeof(ID3D11Texture2D).GUID;
        if (SUCCEEDED(_swapChain->GetBuffer(0, &tex2dGuid, (void**)&backBuffer)) && backBuffer != null)
        {
            try
            {
                if (SUCCEEDED(_device->CreateRenderTargetView((ID3D11Resource*)backBuffer, null, &rtv)) && rtv != null)
                {
                    float* clearColor = stackalloc float[4] { 15f / 255f, 23f / 255f, 42f / 255f, 1f }; // #0F172A
                    _context->ClearRenderTargetView(rtv, clearColor);
                    rtv->Release();
                    uint presentFlags = _allowTearing ? (uint)DXGI_PRESENT_ALLOW_TEARING : 0u;
                    _swapChain->Present(0, presentFlags);
                }
            }
            finally
            {
                backBuffer->Release();
            }
        }
    }

    private void CreateOutputView()
    {
        if (_outputView != null)
        {
            _outputView->Release();
            _outputView = null;
        }

        ID3D11Texture2D* backBuffer = null;
        Guid tex2dGuid = typeof(ID3D11Texture2D).GUID;
        HRESULT hr = _swapChain->GetBuffer(0, &tex2dGuid, (void**)&backBuffer);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

        try
        {
            var outputViewDesc = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC
            {
                ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D,
                Anonymous = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC._Anonymous_e__Union
                {
                    Texture2D = new D3D11_TEX2D_VPOV { MipSlice = 0 }
                }
            };

            ID3D11VideoProcessorOutputView* outputView = null;
            hr = _videoDevice->CreateVideoProcessorOutputView(
                (ID3D11Resource*)backBuffer,
                _vpEnumerator,
                &outputViewDesc,
                &outputView);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
            _outputView = outputView;
        }
        finally
        {
            backBuffer->Release();
        }

        UpdateProcessorRects();
    }

    private void UpdateProcessorRects()
    {
        var srcRect = new RECT { left = 0, top = 0, right = _videoWidth, bottom = _videoHeight };
        var dstRect = new RECT { left = 0, top = 0, right = _clientWidth, bottom = _clientHeight };

        _videoContext->VideoProcessorSetStreamSourceRect(_videoProcessor, 0, TRUE, &srcRect);
        _videoContext->VideoProcessorSetStreamDestRect(_videoProcessor, 0, TRUE, &dstRect);
        _videoContext->VideoProcessorSetOutputTargetRect(_videoProcessor, TRUE, &dstRect);
    }

    public void UpdateCursorOverlayShape(int width, int height, int hotX, int hotY, ReadOnlySpan<byte> bgraPixels)
    {
        if (width <= 0 || height <= 0 || bgraPixels.Length < width * height * 4) return;

        lock (_renderLock)
        {
            if (_disposed || _device == null || _videoDevice == null) return;

            if (_cursorTexture == null || _cursorW != width || _cursorH != height)
            {
                if (_cursorView != null) { _cursorView->Release(); _cursorView = null; }
                if (_cursorTexture != null) { _cursorTexture->Release(); _cursorTexture = null; }

                var desc = new D3D11_TEXTURE2D_DESC
                {
                    Width = (uint)width,
                    Height = (uint)height,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    Usage = D3D11_USAGE_DEFAULT,
                    BindFlags = 0
                };

                ID3D11Texture2D* tex = null;
                if (FAILED(_device->CreateTexture2D(&desc, null, &tex)) || tex == null) return;
                _cursorTexture = tex;

                var viewDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
                {
                    FourCC = 0,
                    ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D,
                    Anonymous = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC._Anonymous_e__Union
                    {
                        Texture2D = new D3D11_TEX2D_VPIV { MipSlice = 0, ArraySlice = 0 }
                    }
                };

                ID3D11VideoProcessorInputView* view = null;
                if (FAILED(_videoDevice->CreateVideoProcessorInputView((ID3D11Resource*)_cursorTexture, _vpEnumerator, &viewDesc, &view)) || view == null)
                {
                    _cursorTexture->Release();
                    _cursorTexture = null;
                    return;
                }
                _cursorView = view;
                _cursorW = width;
                _cursorH = height;
            }

            _cursorHotX = hotX;
            _cursorHotY = hotY;

            uint rowPitch = (uint)(width * 4);
            fixed (byte* pData = bgraPixels)
            {
                _context->UpdateSubresource((ID3D11Resource*)_cursorTexture, 0, null, pData, rowPitch, rowPitch * (uint)height);
            }
        }
    }

    public void UpdateCursorOverlayPosition(int x, int y, bool visible)
    {
        lock (_renderLock)
        {
            _cursorX = x;
            _cursorY = y;
            _cursorVisible = visible;
        }
    }

    /// <summary>
    /// Zero-copy GPU presentation for hardware-decoded NV12 (or BGRA) textures from D3D11VA.
    /// Copies the decoded subresource into a persistent VRAM texture so Resize/WM_PAINT can always
    /// re-present cleanly even when the remote desktop is static, then blits NV12 -> BGRA onto the SwapChain.
    /// </summary>
    public void PresentGpuTexture(ID3D11Texture2D* gpuTexture, uint arraySlice)
    {
        lock (_renderLock)
        {
            if (_disposed || _swapChain == null || _outputView == null || gpuTexture == null) return;

            D3D11_TEXTURE2D_DESC srcDesc;
            gpuTexture->GetDesc(&srcDesc);

            // Cache a persistent single-slice VRAM copy of the decoded texture so Resize() and WM_PAINT
            // can re-blit cleanly when the remote screen is static (no new frames arriving).
            if (_lastNv12Texture == null || _lastNv12W != srcDesc.Width || _lastNv12H != srcDesc.Height || _lastNv12Fmt != srcDesc.Format)
            {
                if (_lastNv12View != null) { _lastNv12View->Release(); _lastNv12View = null; }
                if (_lastNv12Texture != null) { _lastNv12Texture->Release(); _lastNv12Texture = null; }

                var copyDesc = new D3D11_TEXTURE2D_DESC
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

                ID3D11Texture2D* copyTex = null;
                HRESULT hrCreate = _device->CreateTexture2D(&copyDesc, null, &copyTex);
                if (SUCCEEDED(hrCreate) && copyTex != null)
                {
                    var viewDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
                    {
                        FourCC = 0,
                        ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D,
                        Anonymous = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC._Anonymous_e__Union
                        {
                            Texture2D = new D3D11_TEX2D_VPIV { MipSlice = 0, ArraySlice = 0 }
                        }
                    };
                    ID3D11VideoProcessorInputView* copyView = null;
                    HRESULT hrView = _videoDevice->CreateVideoProcessorInputView((ID3D11Resource*)copyTex, _vpEnumerator, &viewDesc, &copyView);
                    if (SUCCEEDED(hrView) && copyView != null)
                    {
                        _lastNv12Texture = copyTex;
                        _lastNv12View = copyView;
                        _lastNv12W = srcDesc.Width;
                        _lastNv12H = srcDesc.Height;
                        _lastNv12Fmt = srcDesc.Format;
                    }
                    else
                    {
                        Console.WriteLine($"[D3D11] CreateVideoProcessorInputView (copy {srcDesc.Width}x{srcDesc.Height} fmt={srcDesc.Format}) failed: 0x{(uint)hrView:X8}");
                        copyTex->Release();
                    }
                }
                else
                {
                    Console.WriteLine($"[D3D11] CreateTexture2D (copy {srcDesc.Width}x{srcDesc.Height} fmt={srcDesc.Format}) failed: 0x{(uint)hrCreate:X8}");
                }
            }

            if (_lastNv12Texture != null && _lastNv12View != null)
            {
                _context->CopySubresourceRegion(
                    (ID3D11Resource*)_lastNv12Texture, 0, 0, 0, 0,
                    (ID3D11Resource*)gpuTexture, arraySlice, null);
                _hasGpuInputFrame = true;
                BlitInputViewAndPresent(_lastNv12View);
                return;
            }

            var inputViewDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
            {
                FourCC = 0,
                ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D,
                Anonymous = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC._Anonymous_e__Union
                {
                    Texture2D = new D3D11_TEX2D_VPIV { MipSlice = 0, ArraySlice = arraySlice }
                }
            };

            ID3D11VideoProcessorInputView* tmpView = null;
            HRESULT hr = _videoDevice->CreateVideoProcessorInputView(
                (ID3D11Resource*)gpuTexture,
                _vpEnumerator,
                &inputViewDesc,
                &tmpView);

            if (FAILED(hr) || tmpView == null)
            {
                Console.WriteLine($"[D3D11] CreateVideoProcessorInputView (direct slice={arraySlice}) failed: 0x{(uint)hr:X8}");
                return;
            }

            try
            {
                BlitInputViewAndPresent(tmpView);
            }
            finally
            {
                tmpView->Release();
            }
        }
    }

    /// <summary>
    /// Uploads a decoded BGRA32 frame to GPU VRAM, hardware-scales to the SwapChain back buffer,
    /// and presents immediately with DXGI_PRESENT_ALLOW_TEARING (0-copy UI thread bypass).
    /// </summary>
    public void PresentBgraFrame(ReadOnlySpan<byte> bgraFrame)
    {
        lock (_renderLock)
        {
            if (_disposed || _swapChain == null || _outputView == null) return;

            uint rowPitch = (uint)(_videoWidth * 4);
            fixed (byte* pData = bgraFrame)
            {
                _context->UpdateSubresource(
                    (ID3D11Resource*)_inputTexture,
                    0,
                    null,
                    pData,
                    rowPitch,
                    rowPitch * (uint)_videoHeight);
            }

            BlitAndPresent();
            _hasCpuInputFrame = true;
        }
    }

    /// <summary>
    /// Re-presents the last uploaded GPU texture (used on WM_SIZE / WM_PAINT).
    /// </summary>
    public void RedrawLastFrame()
    {
        lock (_renderLock)
        {
            if (_disposed || _swapChain == null || _outputView == null) return;
            if (_hasGpuInputFrame && _lastNv12View != null)
            {
                BlitInputViewAndPresent(_lastNv12View);
            }
            else if (_hasCpuInputFrame)
            {
                BlitAndPresent();
            }
        }
    }

    public void UpdateVideoSize(int newVideoWidth, int newVideoHeight)
    {
        if (newVideoWidth <= 0 || newVideoHeight <= 0) return;
        lock (_renderLock)
        {
            if (_disposed || (_videoWidth == newVideoWidth && _videoHeight == newVideoHeight)) return;
            _videoWidth = newVideoWidth;
            _videoHeight = newVideoHeight;
            UpdateProcessorRects();
        }
    }

    public void Resize(int newWidth, int newHeight)
    {
        if (newWidth <= 0 || newHeight <= 0) return;

        lock (_renderLock)
        {
            if (_disposed || _swapChain == null) return;
            if (newWidth == _clientWidth && newHeight == _clientHeight) return;

            _clientWidth = newWidth;
            _clientHeight = newHeight;

            if (_outputView != null)
            {
                _outputView->Release();
                _outputView = null;
            }

            _context->Flush();

            uint flags = _allowTearing ? (uint)DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING : 0u;
            HRESULT hr = _swapChain->ResizeBuffers(
                2,
                (uint)_clientWidth,
                (uint)_clientHeight,
                DXGI_FORMAT_B8G8R8A8_UNORM,
                flags);

            if (SUCCEEDED(hr))
            {
                CreateOutputView();
                if (_hasGpuInputFrame && _lastNv12View != null)
                {
                    BlitInputViewAndPresent(_lastNv12View);
                }
                else if (_hasCpuInputFrame)
                {
                    BlitAndPresent();
                }
                else
                {
                    ClearBackBufferDark();
                }
            }
        }
    }

    private void BlitAndPresent() => BlitInputViewAndPresent(_inputView);

    private void BlitInputViewAndPresent(ID3D11VideoProcessorInputView* mainView)
    {
        D3D11_VIDEO_PROCESSOR_STREAM* streams = stackalloc D3D11_VIDEO_PROCESSOR_STREAM[2];
        streams[0] = new D3D11_VIDEO_PROCESSOR_STREAM
        {
            Enable = TRUE,
            OutputIndex = 0,
            InputFrameOrField = 0,
            pInputSurface = mainView
        };

        uint streamCount = 1;

        if (_showCursorOverlay && _cursorVisible && _cursorView != null && _cursorW > 0 && _cursorH > 0)
        {
            double scaleX = (double)_clientWidth / _videoWidth;
            double scaleY = (double)_clientHeight / _videoHeight;
            int dstX = (int)Math.Round((_cursorX - _cursorHotX) * scaleX);
            int dstY = (int)Math.Round((_cursorY - _cursorHotY) * scaleY);
            int dstW = Math.Max(8, (int)Math.Round(_cursorW * scaleX));
            int dstH = Math.Max(8, (int)Math.Round(_cursorH * scaleY));

            var cSrc = new RECT { left = 0, top = 0, right = _cursorW, bottom = _cursorH };
            var cDst = new RECT { left = dstX, top = dstY, right = dstX + dstW, bottom = dstY + dstH };

            _videoContext->VideoProcessorSetStreamSourceRect(_videoProcessor, 1, TRUE, &cSrc);
            _videoContext->VideoProcessorSetStreamDestRect(_videoProcessor, 1, TRUE, &cDst);
            _videoContext->VideoProcessorSetStreamAlpha(_videoProcessor, 1, TRUE, 1.0f);

            streams[1] = new D3D11_VIDEO_PROCESSOR_STREAM
            {
                Enable = TRUE,
                OutputIndex = 0,
                InputFrameOrField = 0,
                pInputSurface = _cursorView
            };
            streamCount = 2;
        }

        HRESULT hr = _videoContext->VideoProcessorBlt(_videoProcessor, _outputView, 0, streamCount, streams);
        if (FAILED(hr) && streamCount == 2)
        {
            // Fallback to single-stream blit if GPU doesn't support 2-stream alpha compositing
            hr = _videoContext->VideoProcessorBlt(_videoProcessor, _outputView, 0, 1, streams);
        }
        if (FAILED(hr))
        {
            Console.WriteLine($"[D3D11] VideoProcessorBlt failed: 0x{(uint)hr:X8}");
            return;
        }

        uint presentFlags = _allowTearing ? (uint)DXGI_PRESENT_ALLOW_TEARING : 0u;
        _swapChain->Present(0, presentFlags);
    }

    public void Dispose()
    {
        lock (_renderLock)
        {
            if (_disposed) return;
            _disposed = true;

            if (_cursorView != null) { _cursorView->Release(); _cursorView = null; }
            if (_cursorTexture != null) { _cursorTexture->Release(); _cursorTexture = null; }

            if (_lastNv12View != null) { _lastNv12View->Release(); _lastNv12View = null; }
            if (_lastNv12Texture != null) { _lastNv12Texture->Release(); _lastNv12Texture = null; }

            if (_outputView != null) { _outputView->Release(); _outputView = null; }
            if (_inputView != null) { _inputView->Release(); _inputView = null; }
            if (_inputTexture != null) { _inputTexture->Release(); _inputTexture = null; }
            if (_videoProcessor != null) { _videoProcessor->Release(); _videoProcessor = null; }
            if (_vpEnumerator != null) { _vpEnumerator->Release(); _vpEnumerator = null; }
            if (_videoContext != null) { _videoContext->Release(); _videoContext = null; }
            if (_videoDevice != null) { _videoDevice->Release(); _videoDevice = null; }
            if (_swapChain != null) { _swapChain->Release(); _swapChain = null; }
            if (_context != null) { _context->Release(); _context = null; }
            if (_device != null) { _device->Release(); _device = null; }
        }
    }
}
