using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com;

namespace CaptureViewer.Services;

/// <summary>
/// Hardware-accelerated Direct3D 11 video processor presenting directly to a DXGI flip-model
/// swap chain (IDXGISwapChain1) attached to a Win32 child HWND.
/// </summary>
public sealed unsafe class D3D11VideoRenderer : IDisposable
{
    private readonly object _renderLock = new();

    private ID3D11Device* _d3d11Device;
    private ID3D11DeviceContext* _d3d11Context;
    private ID3D11VideoDevice* _videoDevice;
    private ID3D11VideoContext* _videoContext;
    private IMFDXGIDeviceManager* _dxgiDeviceManager;

    private IDXGISwapChain1* _swapChain;
    private ID3D11Texture2D* _backBuffer;
    private ID3D11RenderTargetView* _backBufferRtv;
    private uint _swapWidth;
    private uint _swapHeight;

    private ID3D11VideoProcessorEnumerator* _videoEnumerator;
    private ID3D11VideoProcessor* _videoProcessor;
    private ID3D11VideoProcessorOutputView* _outputView11;
    private uint _procSrcWidth;
    private uint _procSrcHeight;
    private uint _procOutWidth;
    private uint _procOutHeight;

    // Reusable CPU-to-GPU upload textures for non-DXGI MediaBuffers
    private ID3D11Texture2D* _stagingInputTex11;
    private ID3D11Texture2D* _gpuInputTex11;
    private ID3D11VideoProcessorInputView* _cachedInputView11;
    private uint _inputWidth;
    private uint _inputHeight;
    private DXGI_FORMAT _inputFormat;

    private bool _fillScreen;
    private bool _disposed;

    public string? LastError { get; private set; }

    internal bool HasWindow
    {
        get
        {
            lock (_renderLock)
            {
                return _swapChain != null;
            }
        }
    }

    public D3D11VideoRenderer()
    {
        Initialize();
    }

    internal IMFDXGIDeviceManager* DxgiDeviceManager => _dxgiDeviceManager;

    private void Initialize()
    {
        D3D_FEATURE_LEVEL[] featureLevels =
        {
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1,
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0,
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_10_1,
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_10_0
        };

        ID3D11Device* dev = null;
        ID3D11DeviceContext* ctx = null;
        D3D_FEATURE_LEVEL achieved;

        fixed (D3D_FEATURE_LEVEL* pLevels = featureLevels)
        {
            HRESULT hr = PInvoke.D3D11CreateDevice(
                null,
                D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
                HMODULE.Null,
                D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
                pLevels,
                (uint)featureLevels.Length,
                PInvoke.D3D11_SDK_VERSION,
                &dev,
                &achieved,
                &ctx);

            if (hr.Failed)
            {
                hr = PInvoke.D3D11CreateDevice(
                    null,
                    D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
                    HMODULE.Null,
                    D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    pLevels,
                    (uint)featureLevels.Length,
                    PInvoke.D3D11_SDK_VERSION,
                    &dev,
                    &achieved,
                    &ctx);
            }

            Marshal.ThrowExceptionForHR(hr.Value);
        }

        _d3d11Device = dev;
        _d3d11Context = ctx;

        ID3D11Multithread* mt = null;
        Guid mtIid = typeof(ID3D11Multithread).GUID;
        if (((IUnknown*)_d3d11Device)->QueryInterface(&mtIid, (void**)&mt).Succeeded && mt != null)
        {
            mt->SetMultithreadProtected(true);
            mt->Release();
        }

        Guid vidDevIid = typeof(ID3D11VideoDevice).GUID;
        ID3D11VideoDevice* vidDev = null;
        if (((IUnknown*)_d3d11Device)->QueryInterface(&vidDevIid, (void**)&vidDev).Succeeded)
        {
            _videoDevice = vidDev;
        }

        Guid vidCtxIid = typeof(ID3D11VideoContext).GUID;
        ID3D11VideoContext* vidCtx = null;
        if (((IUnknown*)_d3d11Context)->QueryInterface(&vidCtxIid, (void**)&vidCtx).Succeeded)
        {
            _videoContext = vidCtx;
        }

        uint resetToken = 0;
        IMFDXGIDeviceManager* mgr = null;
        if (PInvoke.MFCreateDXGIDeviceManager(&resetToken, &mgr).Succeeded && mgr != null)
        {
            mgr->ResetDevice((IUnknown*)_d3d11Device, resetToken);
            _dxgiDeviceManager = mgr;
        }
    }

    public void AttachWindow(IntPtr hwnd, uint width, uint height)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        uint w = Math.Max(1u, width);
        uint h = Math.Max(1u, height);

        lock (_renderLock)
        {
            if (_disposed || _d3d11Device == null)
            {
                return;
            }

            ReleaseSwapChain();

            IDXGIDevice* dxgiDevice = null;
            Guid dxgiDevIid = typeof(IDXGIDevice).GUID;
            HRESULT hr = ((IUnknown*)_d3d11Device)->QueryInterface(&dxgiDevIid, (void**)&dxgiDevice);
            if (hr.Failed || dxgiDevice == null)
            {
                LastError = $"QueryInterface(IDXGIDevice) failed (0x{hr.Value:X8}).";
                return;
            }

            IDXGIAdapter* adapter = null;
            IDXGIFactory2* factory = null;
            try
            {
                hr = dxgiDevice->GetAdapter(&adapter);
                if (hr.Failed || adapter == null)
                {
                    LastError = $"IDXGIDevice.GetAdapter failed (0x{hr.Value:X8}).";
                    return;
                }

                Guid factoryIid = typeof(IDXGIFactory2).GUID;
                hr = adapter->GetParent(&factoryIid, (void**)&factory);
                if (hr.Failed || factory == null)
                {
                    LastError = $"IDXGIAdapter.GetParent(IDXGIFactory2) failed (0x{hr.Value:X8}).";
                    return;
                }

                var desc = new DXGI_SWAP_CHAIN_DESC1
                {
                    Width = w,
                    Height = h,
                    Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                    Stereo = false,
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    BufferUsage = DXGI_USAGE.DXGI_USAGE_RENDER_TARGET_OUTPUT,
                    BufferCount = 2,
                    Scaling = DXGI_SCALING.DXGI_SCALING_STRETCH,
                    SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_DISCARD,
                    AlphaMode = DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_IGNORE,
                    Flags = 0
                };

                IDXGISwapChain1* sc = null;
                hr = factory->CreateSwapChainForHwnd((IUnknown*)_d3d11Device, new HWND(hwnd), &desc, null, null, &sc);
                if (hr.Failed || sc == null)
                {
                    desc.SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_DISCARD;
                    desc.BufferCount = 1;
                    hr = factory->CreateSwapChainForHwnd((IUnknown*)_d3d11Device, new HWND(hwnd), &desc, null, null, &sc);
                }

                if (hr.Failed || sc == null)
                {
                    LastError = $"CreateSwapChainForHwnd failed (0x{hr.Value:X8}).";
                    return;
                }

                _swapChain = sc;
                _swapWidth = w;
                _swapHeight = h;

                if (AcquireBackBufferAndRtv())
                {
                    ClearFrameInternal();
                    LastError = null;
                }
            }
            finally
            {
                if (factory != null) factory->Release();
                if (adapter != null) adapter->Release();
                dxgiDevice->Release();
            }
        }
    }

    public void Resize(uint width, uint height)
    {
        uint w = Math.Max(1u, width);
        uint h = Math.Max(1u, height);

        lock (_renderLock)
        {
            if (_disposed || _swapChain == null || (_swapWidth == w && _swapHeight == h))
            {
                return;
            }

            ReleaseVideoProcessor();
            ReleaseBackBuffer();

            HRESULT hr = _swapChain->ResizeBuffers(0, w, h, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, 0);
            if (hr.Failed)
            {
                LastError = $"IDXGISwapChain1.ResizeBuffers failed (0x{hr.Value:X8}).";
                return;
            }

            _swapWidth = w;
            _swapHeight = h;
            AcquireBackBufferAndRtv();
        }
    }

    public void SetFillScreen(bool fillScreen)
    {
        lock (_renderLock)
        {
            _fillScreen = fillScreen;
        }
    }

    public void ClearFrame()
    {
        lock (_renderLock)
        {
            ClearFrameInternal();
        }
    }

    internal bool RenderSample(IMFSample* sample, uint srcWidth, uint srcHeight, DXGI_FORMAT sourceFormat)
    {
        if (_disposed || sample == null || srcWidth == 0 || srcHeight == 0)
        {
            return false;
        }

        lock (_renderLock)
        {
            if (_disposed ||
                _d3d11Device == null ||
                _d3d11Context == null ||
                _swapChain == null ||
                _backBuffer == null ||
                _backBufferRtv == null ||
                _swapWidth == 0 ||
                _swapHeight == 0)
            {
                return false;
            }

            if (!EnsureVideoProcessor(srcWidth, srcHeight))
            {
                return false;
            }

            IMFMediaBuffer* mediaBuffer = null;
            HRESULT hrBuf = sample->GetBufferByIndex(0, &mediaBuffer);
            if (hrBuf.Failed || mediaBuffer == null)
            {
                LastError = $"IMFSample.GetBufferByIndex failed (0x{hrBuf.Value:X8}).";
                return false;
            }

            try
            {
                ID3D11VideoProcessorInputView* inputView = null;
                bool releaseTransientView = false;

                // Fast Path A: Media Foundation delivered a GPU D3D11 texture directly
                Guid dxgiBufIid = typeof(IMFDXGIBuffer).GUID;
                IMFDXGIBuffer* dxgiBuf = null;
                if (((IUnknown*)mediaBuffer)->QueryInterface(&dxgiBufIid, (void**)&dxgiBuf).Succeeded && dxgiBuf != null)
                {
                    try
                    {
                        Guid tex2DIid = typeof(ID3D11Texture2D).GUID;
                        ID3D11Texture2D* srcTex = null;
                        if (dxgiBuf->GetResource(&tex2DIid, (void**)&srcTex).Succeeded && srcTex != null)
                        {
                            try
                            {
                                uint subIndex = 0;
                                dxgiBuf->GetSubresourceIndex(&subIndex);

                                var inViewDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
                                {
                                    FourCC = 0,
                                    ViewDimension = D3D11_VPIV_DIMENSION.D3D11_VPIV_DIMENSION_TEXTURE2D
                                };
                                inViewDesc.Anonymous.Texture2D.ArraySlice = subIndex;

                                HRESULT hrIn = _videoDevice->CreateVideoProcessorInputView((ID3D11Resource*)srcTex, _videoEnumerator, &inViewDesc, &inputView);
                                if (hrIn.Succeeded && inputView != null)
                                {
                                    releaseTransientView = true;
                                }
                                else
                                {
                                    LastError = $"CreateVideoProcessorInputView (DXGI) failed (0x{hrIn.Value:X8}).";
                                }
                            }
                            finally
                            {
                                srcTex->Release();
                            }
                        }
                    }
                    finally
                    {
                        dxgiBuf->Release();
                    }
                }

                // Path B: upload compact native planes from CPU buffer once into cached GPU texture
                if (inputView == null)
                {
                    if (!UploadBufferToGpuInput(mediaBuffer, srcWidth, srcHeight, sourceFormat))
                    {
                        return false;
                    }

                    inputView = _cachedInputView11;
                }

                if (inputView == null)
                {
                    return false;
                }

                try
                {
                    float* clearColor = stackalloc float[4];
                    clearColor[0] = 0f;
                    clearColor[1] = 0f;
                    clearColor[2] = 0f;
                    clearColor[3] = 1f;
                    _d3d11Context->ClearRenderTargetView(_backBufferRtv, clearColor);

                    ApplyAspectRects(srcWidth, srcHeight, _swapWidth, _swapHeight, _fillScreen);

                    var stream = new D3D11_VIDEO_PROCESSOR_STREAM
                    {
                        Enable = true,
                        pInputSurface = inputView
                    };

                    HRESULT hrBlt = _videoContext->VideoProcessorBlt(_videoProcessor, _outputView11, 0, 1, &stream);
                    if (hrBlt.Failed)
                    {
                        LastError = $"VideoProcessorBlt failed (0x{hrBlt.Value:X8}).";
                        return false;
                    }

                    HRESULT hrPresent = _swapChain->Present(0, default);
                    if (hrPresent.Failed)
                    {
                        LastError = $"IDXGISwapChain1.Present failed (0x{hrPresent.Value:X8}).";
                        return false;
                    }

                    LastError = null;
                    return true;
                }
                finally
                {
                    if (releaseTransientView && inputView != null)
                    {
                        inputView->Release();
                    }
                }
            }
            finally
            {
                mediaBuffer->Release();
            }
        }
    }

    private bool AcquireBackBufferAndRtv()
    {
        if (_swapChain == null || _d3d11Device == null)
        {
            return false;
        }

        Guid tex2DIid = typeof(ID3D11Texture2D).GUID;
        ID3D11Texture2D* backBuf = null;
        HRESULT hr = _swapChain->GetBuffer(0, &tex2DIid, (void**)&backBuf);
        if (hr.Failed || backBuf == null)
        {
            LastError = $"IDXGISwapChain1.GetBuffer failed (0x{hr.Value:X8}).";
            return false;
        }
        _backBuffer = backBuf;

        ID3D11RenderTargetView* rtv = null;
        hr = _d3d11Device->CreateRenderTargetView((ID3D11Resource*)_backBuffer, (D3D11_RENDER_TARGET_VIEW_DESC*)null, &rtv);
        if (hr.Failed || rtv == null)
        {
            LastError = $"CreateRenderTargetView failed (0x{hr.Value:X8}).";
            ReleaseBackBuffer();
            return false;
        }
        _backBufferRtv = rtv;
        return true;
    }

    private void ClearFrameInternal()
    {
        if (_d3d11Context == null || _backBufferRtv == null || _swapChain == null)
        {
            return;
        }

        float* black = stackalloc float[4];
        black[0] = 0f;
        black[1] = 0f;
        black[2] = 0f;
        black[3] = 1f;
        _d3d11Context->ClearRenderTargetView(_backBufferRtv, black);
        _swapChain->Present(0, default);
    }

    private bool EnsureVideoProcessor(uint srcWidth, uint srcHeight)
    {
        if (_videoDevice == null || _videoContext == null)
        {
            LastError = "D3D11 VideoProcessor is unavailable on this GPU.";
            return false;
        }

        if (_procSrcWidth == srcWidth &&
            _procSrcHeight == srcHeight &&
            _procOutWidth == _swapWidth &&
            _procOutHeight == _swapHeight &&
            _videoEnumerator != null &&
            _videoProcessor != null &&
            _outputView11 != null)
        {
            return true;
        }

        ReleaseVideoProcessor();

        var contentDesc = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
        {
            InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
            InputFrameRate = new DXGI_RATIONAL { Numerator = 60, Denominator = 1 },
            InputWidth = srcWidth,
            InputHeight = srcHeight,
            OutputFrameRate = new DXGI_RATIONAL { Numerator = 60, Denominator = 1 },
            OutputWidth = _swapWidth,
            OutputHeight = _swapHeight,
            Usage = D3D11_VIDEO_USAGE.D3D11_VIDEO_USAGE_PLAYBACK_NORMAL
        };

        ID3D11VideoProcessorEnumerator* enumerator = null;
        HRESULT hrEnum = _videoDevice->CreateVideoProcessorEnumerator(&contentDesc, &enumerator);
        if (hrEnum.Failed || enumerator == null)
        {
            LastError = $"CreateVideoProcessorEnumerator failed (0x{hrEnum.Value:X8}).";
            return false;
        }
        _videoEnumerator = enumerator;

        ID3D11VideoProcessor* processor = null;
        HRESULT hrProc = _videoDevice->CreateVideoProcessor(_videoEnumerator, 0, &processor);
        if (hrProc.Failed || processor == null)
        {
            LastError = $"CreateVideoProcessor failed (0x{hrProc.Value:X8}).";
            ReleaseVideoProcessor();
            return false;
        }
        _videoProcessor = processor;

        _videoContext->VideoProcessorSetOutputAlphaFillMode(
            _videoProcessor,
            D3D11_VIDEO_PROCESSOR_ALPHA_FILL_MODE.D3D11_VIDEO_PROCESSOR_ALPHA_FILL_MODE_OPAQUE,
            0);

        var outViewDesc = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC
        {
            ViewDimension = D3D11_VPOV_DIMENSION.D3D11_VPOV_DIMENSION_TEXTURE2D
        };

        ID3D11VideoProcessorOutputView* outView = null;
        HRESULT hrOut = _videoDevice->CreateVideoProcessorOutputView((ID3D11Resource*)_backBuffer, _videoEnumerator, &outViewDesc, &outView);
        if (hrOut.Failed || outView == null)
        {
            LastError = $"CreateVideoProcessorOutputView failed (0x{hrOut.Value:X8}).";
            ReleaseVideoProcessor();
            return false;
        }
        _outputView11 = outView;

        _procSrcWidth = srcWidth;
        _procSrcHeight = srcHeight;
        _procOutWidth = _swapWidth;
        _procOutHeight = _swapHeight;
        return true;
    }

    private void ApplyAspectRects(uint srcW, uint srcH, uint outW, uint outH, bool fill)
    {
        if (_videoContext == null || _videoProcessor == null || srcW == 0 || srcH == 0 || outW == 0 || outH == 0)
        {
            return;
        }

        RECT srcRect;
        RECT dstRect;
        var targetRect = new RECT { left = 0, top = 0, right = (int)outW, bottom = (int)outH };

        double srcAspect = (double)srcW / srcH;
        double dstAspect = (double)outW / outH;

        if (!fill)
        {
            // Fit: preserve full source frame, letterbox/pillarbox inside target
            srcRect = new RECT { left = 0, top = 0, right = (int)srcW, bottom = (int)srcH };
            if (dstAspect > srcAspect)
            {
                int fitW = Math.Max(1, (int)Math.Round(outH * srcAspect));
                int x = ((int)outW - fitW) / 2;
                dstRect = new RECT { left = x, top = 0, right = x + fitW, bottom = (int)outH };
            }
            else
            {
                int fitH = Math.Max(1, (int)Math.Round(outW / srcAspect));
                int y = ((int)outH - fitH) / 2;
                dstRect = new RECT { left = 0, top = y, right = (int)outW, bottom = y + fitH };
            }
        }
        else
        {
            // Fill: center-crop source aspect to fill entire target
            dstRect = targetRect;
            if (dstAspect > srcAspect)
            {
                int cropH = Math.Max(1, (int)Math.Round(srcW / dstAspect));
                int y = Math.Max(0, ((int)srcH - cropH) / 2);
                srcRect = new RECT { left = 0, top = y, right = (int)srcW, bottom = y + cropH };
            }
            else
            {
                int cropW = Math.Max(1, (int)Math.Round(srcH * dstAspect));
                int x = Math.Max(0, ((int)srcW - cropW) / 2);
                srcRect = new RECT { left = x, top = 0, right = x + cropW, bottom = (int)srcH };
            }
        }

        _videoContext->VideoProcessorSetStreamSourceRect(_videoProcessor, 0, true, &srcRect);
        _videoContext->VideoProcessorSetStreamDestRect(_videoProcessor, 0, true, &dstRect);
        _videoContext->VideoProcessorSetOutputTargetRect(_videoProcessor, true, &targetRect);
    }

    private bool EnsureInputTextures(uint width, uint height, DXGI_FORMAT format)
    {
        if (_inputWidth == width &&
            _inputHeight == height &&
            _inputFormat == format &&
            _stagingInputTex11 != null &&
            _gpuInputTex11 != null &&
            _cachedInputView11 != null)
        {
            return true;
        }

        ReleaseInputTextures();

        var stagingDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            BindFlags = default,
            CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            MiscFlags = default
        };

        ID3D11Texture2D* staging = null;
        HRESULT hrStaging = _d3d11Device->CreateTexture2D(&stagingDesc, null, &staging);
        if (hrStaging.Failed || staging == null)
        {
            LastError = $"CreateTexture2D staging ({format}) failed (0x{hrStaging.Value:X8}).";
            return false;
        }
        _stagingInputTex11 = staging;

        var gpuDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = default,
            CPUAccessFlags = default,
            MiscFlags = default
        };

        ID3D11Texture2D* gpuTex = null;
        HRESULT hrGpu = _d3d11Device->CreateTexture2D(&gpuDesc, null, &gpuTex);
        if (hrGpu.Failed || gpuTex == null)
        {
            gpuDesc.BindFlags = D3D11_BIND_FLAG.D3D11_BIND_DECODER;
            hrGpu = _d3d11Device->CreateTexture2D(&gpuDesc, null, &gpuTex);
            if (hrGpu.Failed || gpuTex == null)
            {
                gpuDesc.BindFlags = D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
                hrGpu = _d3d11Device->CreateTexture2D(&gpuDesc, null, &gpuTex);
                if (hrGpu.Failed || gpuTex == null)
                {
                    LastError = $"CreateTexture2D GPU input ({format}) failed (0x{hrGpu.Value:X8}).";
                    ReleaseInputTextures();
                    return false;
                }
            }
        }
        _gpuInputTex11 = gpuTex;

        if (_videoDevice != null && _videoEnumerator != null)
        {
            var inViewDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
            {
                FourCC = 0,
                ViewDimension = D3D11_VPIV_DIMENSION.D3D11_VPIV_DIMENSION_TEXTURE2D
            };

            ID3D11VideoProcessorInputView* inView = null;
            HRESULT hrInView = _videoDevice->CreateVideoProcessorInputView((ID3D11Resource*)_gpuInputTex11, _videoEnumerator, &inViewDesc, &inView);
            if (hrInView.Failed || inView == null)
            {
                LastError = $"CreateVideoProcessorInputView ({format}) failed (0x{hrInView.Value:X8}).";
                ReleaseInputTextures();
                return false;
            }
            _cachedInputView11 = inView;
        }

        _inputWidth = width;
        _inputHeight = height;
        _inputFormat = format;
        return true;
    }

    private bool UploadBufferToGpuInput(IMFMediaBuffer* mediaBuffer, uint width, uint height, DXGI_FORMAT format)
    {
        if (!EnsureInputTextures(width, height, format))
        {
            return false;
        }

        byte* srcPtr = null;
        int srcPitch = 0;
        bool locked2D = false;
        IMF2DBuffer* buf2D = null;

        Guid buf2DIid = typeof(IMF2DBuffer).GUID;
        if (((IUnknown*)mediaBuffer)->QueryInterface(&buf2DIid, (void**)&buf2D).Succeeded && buf2D != null)
        {
            if (buf2D->Lock2D(&srcPtr, &srcPitch).Succeeded && srcPtr != null)
            {
                locked2D = true;
            }
            else
            {
                buf2D->Release();
                buf2D = null;
            }
        }

        uint maxLen = 0;
        uint curLen = 0;
        if (!locked2D)
        {
            HRESULT hrLock = mediaBuffer->Lock(&srcPtr, &maxLen, &curLen);
            if (hrLock.Failed || srcPtr == null)
            {
                LastError = $"IMFMediaBuffer.Lock failed (0x{hrLock.Value:X8}).";
                return false;
            }

            srcPitch = format switch
            {
                DXGI_FORMAT.DXGI_FORMAT_NV12 => (int)width,
                DXGI_FORMAT.DXGI_FORMAT_YUY2 => (int)(width * 2),
                _ => (int)(width * 4)
            };
        }

        try
        {
            D3D11_MAPPED_SUBRESOURCE mapped = default;
            HRESULT hrMap = _d3d11Context->Map((ID3D11Resource*)_stagingInputTex11, 0, D3D11_MAP.D3D11_MAP_WRITE, 0, &mapped);
            if (hrMap.Failed)
            {
                LastError = $"ID3D11DeviceContext.Map failed (0x{hrMap.Value:X8}).";
                return false;
            }

            try
            {
                byte* dstBase = (byte*)mapped.pData;
                int dstPitch = (int)mapped.RowPitch;

                if (format == DXGI_FORMAT.DXGI_FORMAT_NV12)
                {
                    CopyPlane(srcPtr, srcPitch, dstBase, dstPitch, (int)width, (int)height);
                    byte* srcUv = srcPtr + ((long)srcPitch * height);
                    byte* dstUv = dstBase + ((long)dstPitch * height);
                    CopyPlane(srcUv, srcPitch, dstUv, dstPitch, (int)width, (int)(height / 2));
                }
                else
                {
                    int rowBytes = format == DXGI_FORMAT.DXGI_FORMAT_YUY2
                        ? (int)(width * 2)
                        : (int)(width * 4);
                    CopyPlane(srcPtr, srcPitch, dstBase, dstPitch, rowBytes, (int)height);
                }
            }
            finally
            {
                _d3d11Context->Unmap((ID3D11Resource*)_stagingInputTex11, 0);
            }

            _d3d11Context->CopyResource((ID3D11Resource*)_gpuInputTex11, (ID3D11Resource*)_stagingInputTex11);
            return true;
        }
        finally
        {
            if (locked2D && buf2D != null)
            {
                buf2D->Unlock2D();
                buf2D->Release();
            }
            else
            {
                mediaBuffer->Unlock();
            }
        }
    }

    private static void CopyPlane(byte* src, int srcPitch, byte* dst, int dstPitch, int rowBytes, int rows)
    {
        if (srcPitch == dstPitch && srcPitch >= rowBytes)
        {
            Buffer.MemoryCopy(src, dst, (long)dstPitch * rows, (long)srcPitch * rows);
            return;
        }

        for (int y = 0; y < rows; y++)
        {
            Buffer.MemoryCopy(src + ((long)y * srcPitch), dst + ((long)y * dstPitch), dstPitch, rowBytes);
        }
    }

    private void ReleaseInputTextures()
    {
        if (_cachedInputView11 != null)
        {
            _cachedInputView11->Release();
            _cachedInputView11 = null;
        }

        if (_gpuInputTex11 != null)
        {
            _gpuInputTex11->Release();
            _gpuInputTex11 = null;
        }

        if (_stagingInputTex11 != null)
        {
            _stagingInputTex11->Release();
            _stagingInputTex11 = null;
        }

        _inputWidth = 0;
        _inputHeight = 0;
        _inputFormat = default;
    }

    private void ReleaseVideoProcessor()
    {
        ReleaseInputTextures();

        if (_outputView11 != null)
        {
            _outputView11->Release();
            _outputView11 = null;
        }

        if (_videoProcessor != null)
        {
            _videoProcessor->Release();
            _videoProcessor = null;
        }

        if (_videoEnumerator != null)
        {
            _videoEnumerator->Release();
            _videoEnumerator = null;
        }

        _procSrcWidth = 0;
        _procSrcHeight = 0;
        _procOutWidth = 0;
        _procOutHeight = 0;
    }

    private void ReleaseBackBuffer()
    {
        if (_backBufferRtv != null)
        {
            _backBufferRtv->Release();
            _backBufferRtv = null;
        }

        if (_backBuffer != null)
        {
            _backBuffer->Release();
            _backBuffer = null;
        }
    }

    private void ReleaseSwapChain()
    {
        ReleaseVideoProcessor();
        ReleaseBackBuffer();

        if (_swapChain != null)
        {
            _swapChain->Release();
            _swapChain = null;
        }

        _swapWidth = 0;
        _swapHeight = 0;
    }

    public void Dispose()
    {
        lock (_renderLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseSwapChain();

            if (_dxgiDeviceManager != null)
            {
                _dxgiDeviceManager->Release();
                _dxgiDeviceManager = null;
            }

            if (_videoContext != null)
            {
                _videoContext->Release();
                _videoContext = null;
            }

            if (_videoDevice != null)
            {
                _videoDevice->Release();
                _videoDevice = null;
            }

            if (_d3d11Context != null)
            {
                _d3d11Context->Release();
                _d3d11Context = null;
            }

            if (_d3d11Device != null)
            {
                _d3d11Device->Release();
                _d3d11Device = null;
            }
        }
    }
}
