using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.CLSCTX;
using static TerraFX.Interop.Windows.MF;
using static TerraFX.Interop.Windows.MFT_MESSAGE_TYPE;
using static TerraFX.Interop.Windows.VARENUM;
using static TerraFX.Interop.Windows.Windows;

namespace Glacier.Remote.Client;

/// <summary>
/// Zero-copy D3D11VA hardware H.264 decoder using Windows Media Foundation (CLSID_CMSH264DecoderMFT)
/// sharing the SwapChain's ID3D11Device via IMFDXGIDeviceManager.
/// Decoded NV12 surfaces stay in VRAM and are handed directly to D3D11SwapChainRenderer.PresentGpuTexture().
/// </summary>
[SupportedOSPlatform("windows6.2")]
internal sealed unsafe class MfH264HardwareDecoder : IDisposable
{
    private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");

    private const uint MF_VERSION = 0x00020070;
    private const uint MFSTARTUP_FULL = 0;
    private const uint MFT_OUTPUT_STREAM_PROVIDES_SAMPLES = 0x00000100;
    private const uint MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES = 0x00000200;
    private const int MF_E_TRANSFORM_NEED_MORE_INPUT = unchecked((int)0xC00D6D72);
    private const int MF_E_TRANSFORM_STREAM_CHANGE = unchecked((int)0xC00D6D61);

    private readonly ID3D11Device* _device;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;

    private IMFDXGIDeviceManager* _dxgiManager;
    private IMFTransform* _decoder;
    private IMFSample* _fallbackOutSample;
    private bool _mftProvidesSamples;
    private bool _mfStarted;
    private long _frameIndex;
    private bool _disposed;

    public bool IsHardwareAccelerated { get; private set; }

    public MfH264HardwareDecoder(ID3D11Device* device, int width, int height, int fps = 60)
    {
        _device = device;
        _width = width & ~1;
        _height = height & ~1;
        _fps = Math.Clamp(fps, 1, 240);

        Initialize();
    }

    private void Initialize()
    {
        HRESULT hr = MFStartup(MF_VERSION, MFSTARTUP_FULL);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _mfStarted = true;

        Guid clsid = new("62CE7E72-4C71-4D20-B15D-452831A87D9D"); // CLSID_CMSH264DecoderMFT
        Guid transformGuid = typeof(IMFTransform).GUID;
        IMFTransform* dec = null;
        hr = CoCreateInstance(&clsid, null, (uint)CLSCTX_INPROC_SERVER, &transformGuid, (void**)&dec);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _decoder = dec;

        // Enable low-latency & D3D11VA hardware acceleration attributes
        IMFAttributes* attrs = null;
        if (SUCCEEDED(_decoder->GetAttributes(&attrs)) && attrs != null)
        {
            try
            {
                Guid lowLatKey = MF_LOW_LATENCY;
                attrs->SetUINT32(&lowLatKey, 1);

                Guid d3d11AwareKey = MF_SA_D3D11_AWARE;
                uint d3d11Aware = 0;
                if (SUCCEEDED(attrs->GetUINT32(&d3d11AwareKey, &d3d11Aware)) && d3d11Aware != 0)
                {
                    IsHardwareAccelerated = true;
                }
            }
            finally
            {
                attrs->Release();
            }
        }

        // Attach shared D3D11 device via IMFDXGIDeviceManager
        uint resetToken = 0;
        IMFDXGIDeviceManager* mgr = null;
        hr = MFCreateDXGIDeviceManager(&resetToken, &mgr);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        _dxgiManager = mgr;

        hr = _dxgiManager->ResetDevice((IUnknown*)_device, resetToken);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);

        hr = _decoder->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, (nuint)_dxgiManager);
        if (FAILED(hr))
        {
            IsHardwareAccelerated = false;
        }

        // Set CODECAPI_AVLowLatencyMode for 0-frame reorder delay
        Guid codecApiGuid = typeof(ICodecAPI).GUID;
        ICodecAPI* api = null;
        if (SUCCEEDED(_decoder->QueryInterface(&codecApiGuid, (void**)&api)) && api != null)
        {
            try
            {
                Guid lowLatGuid = typeof(CODECAPI_AVLowLatencyMode).GUID;
                VARIANT v = default;
                v.vt = (ushort)VT_BOOL;
                v.boolVal = -1;
                api->SetValue(&lowLatGuid, &v);
            }
            finally
            {
                api->Release();
            }
        }

        // Set Input Type: H.264 Annex-B
        IMFMediaType* inType = null;
        hr = MFCreateMediaType(&inType);
        if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        try
        {
            Guid majorKey = MF_MT_MAJOR_TYPE;
            Guid subKey = MF_MT_SUBTYPE;
            Guid frameSizeKey = MF_MT_FRAME_SIZE;
            Guid frameRateKey = MF_MT_FRAME_RATE;
            Guid interlaceKey = MF_MT_INTERLACE_MODE;

            Guid majorVal = MFMediaType_Video;
            Guid subVal = MFVideoFormat_H264;

            inType->SetGUID(&majorKey, &majorVal);
            inType->SetGUID(&subKey, &subVal);
            inType->SetUINT64(&frameSizeKey, PackUInt64((uint)_width, (uint)_height));
            inType->SetUINT64(&frameRateKey, PackUInt64((uint)_fps, 1));
            inType->SetUINT32(&interlaceKey, 2); // Progressive

            hr = _decoder->SetInputType(0, inType, 0);
            if (FAILED(hr)) Marshal.ThrowExceptionForHR(hr);
        }
        finally
        {
            inType->Release();
        }

        SelectNv12OutputType();

        _decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        _decoder->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    }

    private void SelectNv12OutputType()
    {
        for (uint i = 0; i < 16; i++)
        {
            IMFMediaType* availType = null;
            HRESULT hr = _decoder->GetOutputAvailableType(0, i, &availType);
            if (FAILED(hr) || availType == null) break;

            try
            {
                Guid subKey = MF_MT_SUBTYPE;
                Guid subVal = default;
                if (SUCCEEDED(availType->GetGUID(&subKey, &subVal)) && subVal == MFVideoFormat_NV12)
                {
                    hr = _decoder->SetOutputType(0, availType, 0);
                    if (SUCCEEDED(hr))
                    {
                        UpdateOutputStreamInfo();
                        return;
                    }
                }
            }
            finally
            {
                availType->Release();
            }
        }
    }

    private void UpdateOutputStreamInfo()
    {
        MFT_OUTPUT_STREAM_INFO info;
        if (SUCCEEDED(_decoder->GetOutputStreamInfo(0, &info)))
        {
            _mftProvidesSamples = (info.dwFlags & (MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES)) != 0;
            if (!_mftProvidesSamples && _fallbackOutSample == null)
            {
                uint size = Math.Max(info.cbSize, (uint)(_width * _height * 3 / 2));
                IMFSample* sample = null;
                IMFMediaBuffer* buf = null;
                if (SUCCEEDED(MFCreateSample(&sample)) && SUCCEEDED(MFCreateMemoryBuffer(size, &buf)))
                {
                    sample->AddBuffer(buf);
                    buf->Release();
                    _fallbackOutSample = sample;
                }
            }
        }
    }

    /// <summary>
    /// Feeds an H.264 Annex-B access unit into D3D11VA and presents the decoded NV12 GPU texture directly.
    /// Returns true if a frame was decoded and presented.
    /// </summary>
    public bool DecodeAndPresent(ReadOnlySpan<byte> h264AnnexB, D3D11SwapChainRenderer renderer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (h264AnnexB.IsEmpty) return false;

        IMFMediaBuffer* inBuf = null;
        IMFSample* inSample = null;

        HRESULT hr = MFCreateMemoryBuffer((uint)h264AnnexB.Length, &inBuf);
        if (FAILED(hr)) return false;

        try
        {
            byte* dstPtr = null;
            uint maxLen = 0, curLen = 0;
            hr = inBuf->Lock(&dstPtr, &maxLen, &curLen);
            if (FAILED(hr) || dstPtr == null) return false;

            try
            {
                h264AnnexB.CopyTo(new Span<byte>(dstPtr, h264AnnexB.Length));
            }
            finally
            {
                inBuf->Unlock();
            }

            inBuf->SetCurrentLength((uint)h264AnnexB.Length);

            hr = MFCreateSample(&inSample);
            if (FAILED(hr)) return false;
            inSample->AddBuffer(inBuf);

            long frameDuration = 10_000_000L / _fps;
            inSample->SetSampleTime(_frameIndex * frameDuration);
            inSample->SetSampleDuration(frameDuration);
            _frameIndex++;

            hr = _decoder->ProcessInput(0, inSample, 0);
            if (FAILED(hr)) return false;
        }
        finally
        {
            if (inSample != null) inSample->Release();
            if (inBuf != null) inBuf->Release();
        }

        // Drain decoded output sample(s)
        bool presented = false;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var outData = new MFT_OUTPUT_DATA_BUFFER
            {
                dwStreamID = 0,
                pSample = _mftProvidesSamples ? null : _fallbackOutSample,
                dwStatus = 0,
                pEvents = null
            };

            uint status = 0;
            hr = _decoder->ProcessOutput(0, 1, &outData, &status);
            if (outData.pEvents != null) outData.pEvents->Release();

            if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
            {
                SelectNv12OutputType();
                continue;
            }

            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT || FAILED(hr) || outData.pSample == null)
            {
                break;
            }

            IMFSample* outSample = outData.pSample;
            try
            {
                IMFMediaBuffer* outBuf = null;
                if (SUCCEEDED(outSample->GetBufferByIndex(0, &outBuf)) && outBuf != null)
                {
                    try
                    {
                        IMFDXGIBuffer* dxgiBuf = null;
                        Guid dxgiBufGuid = typeof(IMFDXGIBuffer).GUID;
                        if (SUCCEEDED(outBuf->QueryInterface(&dxgiBufGuid, (void**)&dxgiBuf)) && dxgiBuf != null)
                        {
                            try
                            {
                                ID3D11Texture2D* nv12Tex = null;
                                Guid tex2dGuid = typeof(ID3D11Texture2D).GUID;
                                uint subresourceIdx = 0;
                                if (SUCCEEDED(dxgiBuf->GetResource(&tex2dGuid, (void**)&nv12Tex)) && nv12Tex != null)
                                {
                                    dxgiBuf->GetSubresourceIndex(&subresourceIdx);
                                    try
                                    {
                                        renderer.PresentGpuTexture(nv12Tex, subresourceIdx);
                                        presented = true;
                                    }
                                    finally
                                    {
                                        nv12Tex->Release();
                                    }
                                }
                            }
                            finally
                            {
                                dxgiBuf->Release();
                            }
                        }
                    }
                    finally
                    {
                        outBuf->Release();
                    }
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

        return presented;
    }

    private static ulong PackUInt64(uint high, uint low) => ((ulong)high << 32) | low;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_fallbackOutSample != null) { _fallbackOutSample->Release(); _fallbackOutSample = null; }
        if (_decoder != null) { _decoder->Release(); _decoder = null; }
        if (_dxgiManager != null) { _dxgiManager->Release(); _dxgiManager = null; }

        if (_mfStarted)
        {
            MFShutdown();
            _mfStarted = false;
        }
    }
}
