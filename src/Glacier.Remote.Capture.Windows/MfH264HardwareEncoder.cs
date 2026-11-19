using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.D3D11_BIND_FLAG;
using static TerraFX.Interop.DirectX.D3D11_USAGE;
using static TerraFX.Interop.DirectX.D3D11_VIDEO_FRAME_FORMAT;
using static TerraFX.Interop.DirectX.D3D11_VIDEO_USAGE;
using static TerraFX.Interop.DirectX.D3D11_VPIV_DIMENSION;
using static TerraFX.Interop.DirectX.D3D11_VPOV_DIMENSION;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MFT_MESSAGE_TYPE;
using static TerraFX.Interop.Windows.VARENUM;
using static TerraFX.Interop.Windows.Windows;

namespace Glacier.Remote.Capture.Windows;

/// <summary>
/// Zero-copy GPU H.264 hardware encoder using Windows Media Foundation Hardware MFT
/// (routes automatically to NVIDIA NVENC, AMD VCN/AMF, or Intel QuickSync on the host's D3D11 device).
/// Converts DXGI BGRA -> NV12 directly in VRAM via ID3D11VideoProcessorBlt with zero PCIe pixel readback.
/// </summary>
[SupportedOSPlatform("windows6.2")]
public sealed unsafe class MfH264HardwareEncoder : IDisposable
{
    private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFT_CATEGORY_VIDEO_ENCODER = new("F79EAC7D-E545-4387-BDEE-D647D7BDE42A");
    private static readonly Guid MFT_FRIENDLY_NAME_Attribute = new("314FFBAE-5B41-4C95-9C19-4E7D586FACE3");
    private static readonly Guid MFT_ENUM_ADAPTER_LUID = new("1D39518C-E220-4DA8-A07F-BA172552D6B1");

    private const uint METransformNeedInput = 601;   // METransformUnknown = 600
    private const uint METransformHaveOutput = 602;
    private const uint MFT_ENUM_FLAG_SYNCMFT = 0x00000001;
    private const uint MFT_ENUM_FLAG_ASYNCMFT = 0x00000002;
    private const uint MFT_ENUM_FLAG_HARDWARE = 0x00000004;
    private const uint MFT_ENUM_FLAG_SORTANDFILTER = 0x00000040;
    private const uint MF_VERSION = 0x00020070;
    private const uint MFSTARTUP_FULL = 0;
    private const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x00000100;
    private const uint MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x00000200;
    private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);

    private readonly ID3D11Device* _device;
    private readonly ID3D11DeviceContext* _context;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly int _bitrateBps;

    private ID3D11VideoDevice* _videoDevice;
    private ID3D11VideoContext* _videoContext;
    private ID3D11VideoProcessorEnumerator* _vpEnumerator;
    private ID3D11VideoProcessor* _videoProcessor;
    private ID3D11Texture2D* _bgraInputTexture;
    private ID3D11VideoProcessorInputView* _bgraInputView;
    private ID3D11Texture2D* _nv12Texture;
    private ID3D11VideoProcessorOutputView* _nv12OutputView;

    private IMFDXGIDeviceManager* _dxgiManager;
    private IMFTransform* _encoder;
    private IMFMediaEventGenerator* _eventGen;
    private ICodecAPI* _codecApi;
    private IMFSample* _reusableOutputSample;

    private bool _isAsyncMft;
    private bool _mftProvidesSamples;
    private bool _mfStarted;
    private long _frameIndex;
    private bool _pendingNeedInput;
    private bool _disposed;

    public int Width => _width;
    public int Height => _height;
    public string EncoderName { get; private set; } = "H.264 MFT";
    public bool IsHardware { get; private set; }

    public MfH264HardwareEncoder(ID3D11Device* device, ID3D11DeviceContext* context, int width, int height, int fps = 60, int bitrateBps = 16_000_000)
    {
        _device = device;
        _context = context;
        _width = width & ~1;   // H.264 NV12 requires even dimensions
        _height = height & ~1;
        _fps = Math.Clamp(fps, 1, 240);
        _bitrateBps = Math.Clamp(bitrateBps, 1_000_000, 100_000_000);

        Initialize();
    }

    private void Initialize()
    {
        HRESULT hr = MFStartup(MF_VERSION, MFSTARTUP_FULL);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _mfStarted = true;

        InitializeGpuColorConverter();
        InitializeEncoderMft();
    }

    private void InitializeGpuColorConverter()
    {
        Guid videoDeviceGuid = typeof(ID3D11VideoDevice).GUID;
        ID3D11VideoDevice* vd = null;
        HRESULT hr = _device->QueryInterface(&videoDeviceGuid, (void**)&vd);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _videoDevice = vd;

        Guid videoContextGuid = typeof(ID3D11VideoContext).GUID;
        ID3D11VideoContext* vc = null;
        hr = _context->QueryInterface(&videoContextGuid, (void**)&vc);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _videoContext = vc;

        var contentDesc = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
        {
            InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
            InputFrameRate = new DXGI_RATIONAL { Numerator = (uint)_fps, Denominator = 1 },
            InputWidth = (uint)_width,
            InputHeight = (uint)_height,
            OutputFrameRate = new DXGI_RATIONAL { Numerator = (uint)_fps, Denominator = 1 },
            OutputWidth = (uint)_width,
            OutputHeight = (uint)_height,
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

        // Persistent VRAM-only BGRA input texture (BindFlags = 0 is universally accepted by CreateVideoProcessorInputView)
        var bgraDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = 0,
            CPUAccessFlags = 0,
            MiscFlags = 0
        };

        ID3D11Texture2D* bgraTex = null;
        hr = _device->CreateTexture2D(&bgraDesc, null, &bgraTex);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _bgraInputTexture = bgraTex;

        var inViewDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
        {
            FourCC = 0,
            ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D,
            Anonymous = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC._Anonymous_e__Union
            {
                Texture2D = new D3D11_TEX2D_VPIV { MipSlice = 0, ArraySlice = 0 }
            }
        };

        ID3D11VideoProcessorInputView* inView = null;
        hr = _videoDevice->CreateVideoProcessorInputView((ID3D11Resource*)_bgraInputTexture, _vpEnumerator, &inViewDesc, &inView);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _bgraInputView = inView;

        var nv12Desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT_NV12,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE),
            CPUAccessFlags = 0,
            MiscFlags = 0
        };

        ID3D11Texture2D* nv12Tex = null;
        hr = _device->CreateTexture2D(&nv12Desc, null, &nv12Tex);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _nv12Texture = nv12Tex;

        var outViewDesc = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC
        {
            ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D,
            Anonymous = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC._Anonymous_e__Union
            {
                Texture2D = new D3D11_TEX2D_VPOV { MipSlice = 0 }
            }
        };

        ID3D11VideoProcessorOutputView* outView = null;
        hr = _videoDevice->CreateVideoProcessorOutputView((ID3D11Resource*)_nv12Texture, _vpEnumerator, &outViewDesc, &outView);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _nv12OutputView = outView;

        var rect = new RECT { left = 0, top = 0, right = _width, bottom = _height };
        _videoContext->VideoProcessorSetStreamSourceRect(_videoProcessor, 0, TRUE, &rect);
        _videoContext->VideoProcessorSetStreamDestRect(_videoProcessor, 0, TRUE, &rect);
        _videoContext->VideoProcessorSetOutputTargetRect(_videoProcessor, TRUE, &rect);
    }

    private void InitializeEncoderMft()
    {
        uint resetToken = 0;
        IMFDXGIDeviceManager* mgr = null;
        HRESULT hr = MFCreateDXGIDeviceManager(&resetToken, &mgr);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _dxgiManager = mgr;

        hr = _dxgiManager->ResetDevice((IUnknown*)_device, resetToken);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

        ulong deviceLuid = GetDeviceAdapterLuid();

        var inputReg = new MFT_REGISTER_TYPE_INFO
        {
            guidMajorType = MFMediaType_Video,
            guidSubtype = MFVideoFormat_NV12
        };
        var outputReg = new MFT_REGISTER_TYPE_INFO
        {
            guidMajorType = MFMediaType_Video,
            guidSubtype = MFVideoFormat_H264
        };

        // Enumerate ALL hardware & software H.264 MFTs and prefer the hardware MFT matching our D3D11 adapter LUID
        // (critical on dual-GPU laptops like Radeon 890M + RTX 4060 where MFT[0] may belong to the other GPU!).
        bool initialized = TryActivateFromEnum(
            MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            &inputReg,
            &outputReg,
            deviceLuid,
            isHardwarePass: true);

        if (!initialized)
        {
            initialized = TryActivateFromEnum(
                MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER,
                &inputReg,
                &outputReg,
                deviceLuid,
                isHardwarePass: false);
        }

        if (!initialized || _encoder == null)
        {
            throw new InvalidOperationException("No compatible H.264 Media Foundation encoder MFT found for this D3D11 device.");
        }

        MFT_OUTPUT_STREAM_INFO outInfo;
        hr = _encoder->GetOutputStreamInfo(0, &outInfo);
        if (SUCCEEDED(hr))
        {
            _mftProvidesSamples = (outInfo.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
            if (!_mftProvidesSamples)
            {
                uint bufSize = Math.Max(outInfo.cbSize, (uint)(_width * _height));
                IMFSample* outSample = null;
                IMFMediaBuffer* outBuf = null;
                if (SUCCEEDED(MFCreateSample(&outSample)) && SUCCEEDED(MFCreateMemoryBuffer(bufSize, &outBuf)))
                {
                    outSample->AddBuffer(outBuf);
                    outBuf->Release();
                    _reusableOutputSample = outSample;
                }
            }
        }

        HRESULT hrBegin = _encoder->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        HRESULT hrStart = _encoder->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        if (FAILED(hrBegin) || FAILED(hrStart))
        {
            Console.WriteLine($"[H.264] Start messages: BEGIN=0x{(uint)hrBegin:X8}, START=0x{(uint)hrStart:X8}");
        }
    }

    private ulong GetDeviceAdapterLuid()
    {
        IDXGIDevice* dxgiDevice = null;
        IDXGIAdapter* adapter = null;
        try
        {
            Guid dxgiDevGuid = typeof(IDXGIDevice).GUID;
            if (FAILED(_device->QueryInterface(&dxgiDevGuid, (void**)&dxgiDevice)) || dxgiDevice == null) return 0;
            if (FAILED(dxgiDevice->GetAdapter(&adapter)) || adapter == null) return 0;

            DXGI_ADAPTER_DESC desc;
            if (FAILED(adapter->GetDesc(&desc))) return 0;

            return ((ulong)(uint)desc.AdapterLuid.HighPart << 32) | desc.AdapterLuid.LowPart;
        }
        finally
        {
            if (adapter != null) adapter->Release();
            if (dxgiDevice != null) dxgiDevice->Release();
        }
    }

    private bool TryActivateFromEnum(
        uint enumFlags,
        MFT_REGISTER_TYPE_INFO* inputReg,
        MFT_REGISTER_TYPE_INFO* outputReg,
        ulong deviceLuid,
        bool isHardwarePass)
    {
        IMFActivate** activates = null;
        uint count = 0;

        HRESULT hr = MFTEnumEx(
            MFT_CATEGORY_VIDEO_ENCODER,
            enumFlags,
            inputReg,
            outputReg,
            &activates,
            &count);

        if (FAILED(hr) || count == 0 || activates == null)
        {
            if (activates != null) CoTaskMemFree(activates);
            return false;
        }

        try
        {
            // Order candidates: exact LUID match first, then remaining MFTs
            var order = new List<uint>((int)count);
            for (uint i = 0; i < count; i++)
            {
                Guid luidKey = MFT_ENUM_ADAPTER_LUID;
                ulong mftLuid = 0;
                if (deviceLuid != 0 && SUCCEEDED(activates[i]->GetUINT64(&luidKey, &mftLuid)) && mftLuid == deviceLuid)
                {
                    order.Insert(0, i);
                }
                else
                {
                    order.Add(i);
                }
            }

            foreach (uint idx in order)
            {
                if (TryConfigureCandidate(activates[idx], isHardwarePass))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            for (uint i = 0; i < count; i++)
            {
                if (activates[i] != null) activates[i]->Release();
            }
            CoTaskMemFree(activates);
        }
    }

    private bool TryConfigureCandidate(IMFActivate* activate, bool isHardwarePass)
    {
        string candidateName = "H.264 MFT";
        uint nameLen = 0;
        Guid friendlyKey = MFT_FRIENDLY_NAME_Attribute;
        if (SUCCEEDED(activate->GetStringLength(&friendlyKey, &nameLen)) && nameLen > 0 && nameLen < 256)
        {
            char* nameBuf = stackalloc char[(int)nameLen + 1];
            if (SUCCEEDED(activate->GetString(&friendlyKey, nameBuf, nameLen + 1, null)))
            {
                candidateName = new string(nameBuf);
            }
        }

        Guid transformGuid = typeof(IMFTransform).GUID;
        IMFTransform* mft = null;
        if (FAILED(activate->ActivateObject(&transformGuid, (void**)&mft)) || mft == null)
        {
            return false;
        }

        IMFMediaEventGenerator* evGen = null;
        ICodecAPI* api = null;
        bool isAsync = false;

        try
        {
            IMFAttributes* attrs = null;
            if (SUCCEEDED(mft->GetAttributes(&attrs)) && attrs != null)
            {
                try
                {
                    Guid asyncKey = MF_TRANSFORM_ASYNC;
                    uint asyncVal = 0;
                    if (SUCCEEDED(attrs->GetUINT32(&asyncKey, &asyncVal)) && asyncVal != 0)
                    {
                        isAsync = true;
                        Guid unlockKey = MF_TRANSFORM_ASYNC_UNLOCK;
                        attrs->SetUINT32(&unlockKey, 1);
                    }

                    Guid lowLatKey = MF_LOW_LATENCY;
                    attrs->SetUINT32(&lowLatKey, 1);
                }
                finally
                {
                    attrs->Release();
                }
            }

            if (isAsync)
            {
                Guid evGenGuid = typeof(IMFMediaEventGenerator).GUID;
                if (FAILED(mft->QueryInterface(&evGenGuid, (void**)&evGen)))
                {
                    throw new COMException("Async MFT missing IMFMediaEventGenerator.");
                }
            }

            // Attach D3D11 DXGI Device Manager (for hardware MFTs, this must succeed on the same GPU)
            HRESULT hrD3d = mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, (nuint)_dxgiManager);
            if (isHardwarePass && FAILED(hrD3d))
            {
                throw new COMException($"MFT '{candidateName}' rejected D3D11 device.", hrD3d);
            }

            Guid codecApiGuid = typeof(ICodecAPI).GUID;
            if (SUCCEEDED(mft->QueryInterface(&codecApiGuid, (void**)&api)) && api != null)
            {
                _codecApi = api;
                SetCodecApiBool(typeof(CODECAPI_AVLowLatencyMode).GUID, true);
                SetCodecApiUInt32(typeof(CODECAPI_AVEncCommonRateControlMode).GUID, 0); // CBR
                SetCodecApiUInt32(typeof(CODECAPI_AVEncCommonMeanBitRate).GUID, (uint)_bitrateBps);
                SetCodecApiUInt32(typeof(CODECAPI_AVEncMPVDefaultBPictureCount).GUID, 0);
                SetCodecApiUInt32(typeof(CODECAPI_AVEncCommonQualityVsSpeed).GUID, 0);
            }

            // Configure Output Type (H.264) FIRST
            IMFMediaType* outType = null;
            HRESULT hr = MFCreateMediaType(&outType);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
            try
            {
                Guid majorKey = MF_MT_MAJOR_TYPE;
                Guid subKey = MF_MT_SUBTYPE;
                Guid bitRateKey = MF_MT_AVG_BITRATE;
                Guid interlaceKey = MF_MT_INTERLACE_MODE;
                Guid frameSizeKey = MF_MT_FRAME_SIZE;
                Guid frameRateKey = MF_MT_FRAME_RATE;
                Guid pixelAspectKey = MF_MT_PIXEL_ASPECT_RATIO;
                Guid profileKey = MF_MT_MPEG2_PROFILE;

                Guid majorVal = MFMediaType_Video;
                Guid subVal = MFVideoFormat_H264;

                outType->SetGUID(&majorKey, &majorVal);
                outType->SetGUID(&subKey, &subVal);
                outType->SetUINT32(&bitRateKey, (uint)_bitrateBps);
                outType->SetUINT32(&interlaceKey, 2); // MFVideoInterlace_Progressive
                outType->SetUINT64(&frameSizeKey, PackUInt64((uint)_width, (uint)_height));
                outType->SetUINT64(&frameRateKey, PackUInt64((uint)_fps, 1));
                outType->SetUINT64(&pixelAspectKey, PackUInt64(1, 1));
                outType->SetUINT32(&profileKey, 77); // eAVEncH264VProfile_Main

                hr = mft->SetOutputType(0, outType, 0);
                if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
            }
            finally
            {
                outType->Release();
            }

            // Configure Input Type (NV12) SECOND
            IMFMediaType* inType = null;
            hr = MFCreateMediaType(&inType);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
            try
            {
                Guid majorKey = MF_MT_MAJOR_TYPE;
                Guid subKey = MF_MT_SUBTYPE;
                Guid interlaceKey = MF_MT_INTERLACE_MODE;
                Guid frameSizeKey = MF_MT_FRAME_SIZE;
                Guid frameRateKey = MF_MT_FRAME_RATE;
                Guid pixelAspectKey = MF_MT_PIXEL_ASPECT_RATIO;

                Guid majorVal = MFMediaType_Video;
                Guid subVal = MFVideoFormat_NV12;

                inType->SetGUID(&majorKey, &majorVal);
                inType->SetGUID(&subKey, &subVal);
                inType->SetUINT32(&interlaceKey, 2);
                inType->SetUINT64(&frameSizeKey, PackUInt64((uint)_width, (uint)_height));
                inType->SetUINT64(&frameRateKey, PackUInt64((uint)_fps, 1));
                inType->SetUINT64(&pixelAspectKey, PackUInt64(1, 1));

                hr = mft->SetInputType(0, inType, 0);
                if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
            }
            finally
            {
                inType->Release();
            }

            // Success! Keep references.
            _encoder = mft;
            _eventGen = evGen;
            _codecApi = api;
            _isAsyncMft = isAsync;
            IsHardware = isHardwarePass;
            EncoderName = candidateName;
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[H.264] Skipping MFT '{candidateName}': {ex.Message}");
            _codecApi = null;
            if (api != null) api->Release();
            if (evGen != null) evGen->Release();
            mft->Release();
            return false;
        }
    }

    /// <summary>
    /// Converts <paramref name="bgraTexture"/> to NV12 on the GPU and encodes it to Annex-B H.264 NAL units.
    /// Returns bytes written into <paramref name="outputBuffer"/> (0 if encoder is warming up).
    /// </summary>
    public int EncodeGpuTexture(ID3D11Texture2D* bgraTexture, bool forceKeyFrame, Span<byte> outputBuffer, out bool isKeyFrame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        isKeyFrame = false;

        // 1. GPU BGRA -> NV12 color conversion in VRAM
        ConvertBgraToNv12OnGpu(bgraTexture);

        // 2. Request IDR keyframe on demand
        if (forceKeyFrame && _codecApi != null)
        {
            SetCodecApiUInt32(typeof(CODECAPI_AVEncVideoForceKeyFrame).GUID, 1);
        }

        // 3. Wrap GPU NV12 texture in an IMFSample (zero CPU pixel copy!)
        IMFMediaBuffer* dxgiBuf = null;
        Guid tex2dGuid = typeof(ID3D11Texture2D).GUID;
        HRESULT hr = MFCreateDXGISurfaceBuffer(&tex2dGuid, (IUnknown*)_nv12Texture, 0, FALSE, &dxgiBuf);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

        IMFSample* sample = null;
        try
        {
            hr = MFCreateSample(&sample);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

            // Set buffer length so software fallback MFTs also know valid byte size
            IMF2DBuffer* buf2d = null;
            Guid buf2dGuid = typeof(IMF2DBuffer).GUID;
            if (SUCCEEDED(dxgiBuf->QueryInterface(&buf2dGuid, (void**)&buf2d)) && buf2d != null)
            {
                uint contiguousLen = 0;
                if (SUCCEEDED(buf2d->GetContiguousLength(&contiguousLen)))
                {
                    dxgiBuf->SetCurrentLength(contiguousLen);
                }
                buf2d->Release();
            }

            sample->AddBuffer(dxgiBuf);
            long frameDuration = 10_000_000L / _fps;
            sample->SetSampleTime(_frameIndex * frameDuration);
            sample->SetSampleDuration(frameDuration);
            _frameIndex++;

            return _isAsyncMft
                ? ProcessAsync(sample, outputBuffer, out isKeyFrame)
                : ProcessSync(sample, outputBuffer, out isKeyFrame);
        }
        finally
        {
            if (sample != null) sample->Release();
            if (dxgiBuf != null) dxgiBuf->Release();
        }
    }

    private void ConvertBgraToNv12OnGpu(ID3D11Texture2D* bgraTexture)
    {
        // Fast VRAM-to-VRAM copy into BindFlags=0 input surface, then GPU color convert BGRA -> NV12
        _context->CopyResource((ID3D11Resource*)_bgraInputTexture, (ID3D11Resource*)bgraTexture);

        var stream = new D3D11_VIDEO_PROCESSOR_STREAM
        {
            Enable = TRUE,
            OutputIndex = 0,
            InputFrameOrField = 0,
            pInputSurface = _bgraInputView
        };

        HRESULT hr = _videoContext->VideoProcessorBlt(_videoProcessor, _nv12OutputView, 0, 1, &stream);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _context->Flush();
    }

    private const uint MF_EVENT_FLAG_NO_WAIT = 1;
    private const int MF_E_NO_EVENTS_AVAILABLE = unchecked((int)0xC00D3E80);

    private int ProcessAsync(IMFSample* inputSample, Span<byte> outputBuffer, out bool isKeyFrame)
    {
        isKeyFrame = false;
        bool inputSubmitted = false;

        if (_pendingNeedInput)
        {
            _pendingNeedInput = false;
            HRESULT hrIn = _encoder->ProcessInput(0, inputSample, 0);
            if (FAILED(hrIn)) Marshal.ThrowExceptionForHR(hrIn);
            inputSubmitted = true;
        }

        long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency / 2; // 500ms safety timeout

        while (System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
        {
            IMFMediaEvent* ev = null;
            HRESULT hr = _eventGen->GetEvent(MF_EVENT_FLAG_NO_WAIT, &ev);
            if (hr == MF_E_NO_EVENTS_AVAILABLE)
            {
                Thread.SpinWait(200);
                continue;
            }
            if (FAILED(hr) || ev == null) return 0;

            uint eventType = 0;
            HRESULT eventStatus = 0;
            ev->GetType(&eventType);
            ev->GetStatus(&eventStatus);
            ev->Release();

            if (FAILED(eventStatus))
            {
                Console.WriteLine($"[H.264] Async event {eventType} error: 0x{(uint)eventStatus:X8}");
                return 0;
            }

            if (eventType == METransformNeedInput)
            {
                if (!inputSubmitted)
                {
                    HRESULT hrIn = _encoder->ProcessInput(0, inputSample, 0);
                    if (FAILED(hrIn)) Marshal.ThrowExceptionForHR(hrIn);
                    inputSubmitted = true;
                }
                else
                {
                    // Encoder wants another input frame before producing output (warmup frame)
                    _pendingNeedInput = true;
                    return 0;
                }
            }
            else if (eventType == METransformHaveOutput)
            {
                int bytes = PullOutputSample(outputBuffer, out isKeyFrame);
                if (bytes > 0) return bytes;
            }
        }

        Console.WriteLine($"[H.264] Timed out waiting for MFT event (inputSubmitted={inputSubmitted})");
        return 0;
    }

    private int ProcessSync(IMFSample* inputSample, Span<byte> outputBuffer, out bool isKeyFrame)
    {
        isKeyFrame = false;
        HRESULT hr = _encoder->ProcessInput(0, inputSample, 0);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

        return PullOutputSample(outputBuffer, out isKeyFrame);
    }

    private int PullOutputSample(Span<byte> outputBuffer, out bool isKeyFrame)
    {
        isKeyFrame = false;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var outData = new MFT_OUTPUT_DATA_BUFFER
            {
                dwStreamID = 0,
                pSample = _mftProvidesSamples ? null : _reusableOutputSample,
                dwStatus = 0,
                pEvents = null
            };

            uint status = 0;
            HRESULT hr = _encoder->ProcessOutput(0, 1, &outData, &status);

            if (outData.pEvents != null) outData.pEvents->Release();

            if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
            {
                IMFMediaType* newOutType = null;
                if (SUCCEEDED(_encoder->GetOutputAvailableType(0, 0, &newOutType)) && newOutType != null)
                {
                    _encoder->SetOutputType(0, newOutType, 0);
                    newOutType->Release();
                }
                continue;
            }

            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT || FAILED(hr) || outData.pSample == null)
            {
                return 0;
            }

            IMFSample* outSample = outData.pSample;
            try
            {
                Guid cleanPointKey = MFSampleExtension_CleanPoint;
                uint cleanPoint = 0;
                if (SUCCEEDED(outSample->GetUINT32(&cleanPointKey, &cleanPoint)))
                {
                    isKeyFrame = cleanPoint != 0;
                }

                IMFMediaBuffer* contiguous = null;
                hr = outSample->ConvertToContiguousBuffer(&contiguous);
                if (FAILED(hr) || contiguous == null) return 0;

                try
                {
                    byte* ptr = null;
                    uint maxLen = 0, curLen = 0;
                    hr = contiguous->Lock(&ptr, &maxLen, &curLen);
                    if (FAILED(hr) || ptr == null || curLen == 0) return 0;

                    try
                    {
                        if ((int)curLen > outputBuffer.Length)
                        {
                            return 0;
                        }

                        new ReadOnlySpan<byte>(ptr, (int)curLen).CopyTo(outputBuffer);
                        return (int)curLen;
                    }
                    finally
                    {
                        contiguous->Unlock();
                    }
                }
                finally
                {
                    contiguous->Release();
                }
            }
            finally
            {
                if (_mftProvidesSamples)
                {
                    outSample->Release();
                }
            }
        }

        return 0;
    }

    private void SetCodecApiBool(Guid key, bool value)
    {
        if (_codecApi == null) return;
        VARIANT v = default;
        v.vt = (ushort)VT_BOOL;
        v.boolVal = value ? (short)-1 : (short)0;
        _codecApi->SetValue(&key, &v);
    }

    private void SetCodecApiUInt32(Guid key, uint value)
    {
        if (_codecApi == null) return;
        VARIANT v = default;
        v.vt = (ushort)VT_UI4;
        v.ulVal = value;
        _codecApi->SetValue(&key, &v);
    }

    private static ulong PackUInt64(uint high, uint low) => ((ulong)high << 32) | low;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_reusableOutputSample != null) { _reusableOutputSample->Release(); _reusableOutputSample = null; }
        if (_codecApi != null) { _codecApi->Release(); _codecApi = null; }
        if (_eventGen != null) { _eventGen->Release(); _eventGen = null; }
        if (_encoder != null) { _encoder->Release(); _encoder = null; }
        if (_dxgiManager != null) { _dxgiManager->Release(); _dxgiManager = null; }
        if (_nv12OutputView != null) { _nv12OutputView->Release(); _nv12OutputView = null; }
        if (_nv12Texture != null) { _nv12Texture->Release(); _nv12Texture = null; }
        if (_bgraInputView != null) { _bgraInputView->Release(); _bgraInputView = null; }
        if (_bgraInputTexture != null) { _bgraInputTexture->Release(); _bgraInputTexture = null; }
        if (_videoProcessor != null) { _videoProcessor->Release(); _videoProcessor = null; }
        if (_vpEnumerator != null) { _vpEnumerator->Release(); _vpEnumerator = null; }
        if (_videoContext != null) { _videoContext->Release(); _videoContext = null; }
        if (_videoDevice != null) { _videoDevice->Release(); _videoDevice = null; }

        if (_mfStarted)
        {
            MFShutdown();
            _mfStarted = false;
        }
    }
}
