using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Direct3D9;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com;

namespace CaptureViewer.Services;

/// <summary>
/// Hardware-accelerated Direct3D 11 video processor and D3D9Ex shared-surface bridge for WPF D3DImage.
/// Converts native NV12 / YUY2 / BGRA frames directly on the GPU without CPU color conversion.
/// </summary>
public sealed unsafe class D3D11VideoRenderer : IDisposable
{
    private readonly object _renderLock = new();

    private ID3D11Device* _d3d11Device;
    private ID3D11DeviceContext* _d3d11Context;
    private ID3D11VideoDevice* _videoDevice;
    private ID3D11VideoContext* _videoContext;
    private IMFDXGIDeviceManager* _dxgiDeviceManager;

    private IDirect3D9Ex* _d3d9Ex;
    private IDirect3DDevice9Ex* _d3d9Device;

    // Output shared texture & D3D9Ex surface bridge
    private ID3D11Texture2D* _sharedOutputTex11;
    private ID3D11VideoProcessorEnumerator* _videoEnumerator;
    private ID3D11VideoProcessor* _videoProcessor;
    private ID3D11VideoProcessorOutputView* _outputView11;
    private IDirect3DTexture9* _sharedTex9;
    private IDirect3DSurface9* _sharedSurface9;
    private uint _outputWidth;
    private uint _outputHeight;

    // Reusable CPU-to-GPU upload textures for non-DXGI MediaBuffers
    private ID3D11Texture2D* _stagingInputTex11;
    private ID3D11Texture2D* _gpuInputTex11;
    private ID3D11VideoProcessorInputView* _cachedInputView11;
    private uint _inputWidth;
    private uint _inputHeight;
    private DXGI_FORMAT _inputFormat;

    private IntPtr _boundSurfacePtr;
    private bool _disposed;

    public string? LastError { get; private set; }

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

        // Enable multithread protection for capture + UI coordination
        ID3D11Multithread* mt = null;
        Guid mtIid = typeof(ID3D11Multithread).GUID;
        if (((IUnknown*)_d3d11Device)->QueryInterface(&mtIid, (void**)&mt).Succeeded && mt != null)
        {
            mt->SetMultithreadProtected(true);
            mt->Release();
        }

        // Acquire D3D11 VideoDevice + VideoContext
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

        // Bind D3D11 device into a DXGI device manager for Media Foundation zero-copy transforms
        uint resetToken = 0;
        IMFDXGIDeviceManager* mgr = null;
        if (PInvoke.MFCreateDXGIDeviceManager(&resetToken, &mgr).Succeeded && mgr != null)
        {
            mgr->ResetDevice((IUnknown*)_d3d11Device, resetToken);
            _dxgiDeviceManager = mgr;
        }

        // Initialize D3D9Ex bridge for WPF D3DImage
        IDirect3D9Ex* d3d9 = null;
        Marshal.ThrowExceptionForHR(PInvoke.Direct3DCreate9Ex(PInvoke.D3D_SDK_VERSION, &d3d9).Value);
        _d3d9Ex = d3d9;

        var presentParams = new D3DPRESENT_PARAMETERS
        {
            Windowed = true,
            SwapEffect = D3DSWAPEFFECT.D3DSWAPEFFECT_DISCARD,
            hDeviceWindow = PInvoke.GetDesktopWindow(),
            PresentationInterval = 0x80000000u, // D3DPRESENT_INTERVAL_IMMEDIATE
            BackBufferWidth = 1,
            BackBufferHeight = 1,
            BackBufferFormat = D3DFORMAT.D3DFMT_UNKNOWN
        };

        IDirect3DDevice9Ex* d3d9Dev = null;
        HRESULT hr9 = _d3d9Ex->CreateDeviceEx(
            0,
            D3DDEVTYPE.D3DDEVTYPE_HAL,
            presentParams.hDeviceWindow,
            PInvoke.D3DCREATE_HARDWARE_VERTEXPROCESSING | PInvoke.D3DCREATE_MULTITHREADED | PInvoke.D3DCREATE_FPU_PRESERVE,
            &presentParams,
            null,
            &d3d9Dev);

        Marshal.ThrowExceptionForHR(hr9.Value);
        _d3d9Device = d3d9Dev;
    }

    internal bool RenderSample(IMFSample* sample, uint width, uint height, DXGI_FORMAT sourceFormat)
    {
        if (_disposed || sample == null || width == 0 || height == 0)
        {
            return false;
        }

        lock (_renderLock)
        {
            if (_disposed || _d3d11Device == null || _d3d11Context == null || _d3d9Device == null)
            {
                return false;
            }

            if (!EnsureOutputTarget(width, height))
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
                // Fast Path A: buffer already lives on a D3D11 texture (zero CPU copy)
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
                                return BlitTextureToSharedOutput(srcTex, subIndex, width, height, sourceFormat);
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

                // Path B: lock 2D/linear buffer once and upload compact native planes to GPU
                if (!UploadBufferToGpuInput(mediaBuffer, width, height, sourceFormat))
                {
                    return false;
                }

                if (sourceFormat == DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM)
                {
                    if (_videoContext != null && _videoProcessor != null && _outputView11 != null && _cachedInputView11 != null)
                    {
                        return BlitCachedInputViewToSharedOutput();
                    }

                    _d3d11Context->CopyResource((ID3D11Resource*)_sharedOutputTex11, (ID3D11Resource*)_gpuInputTex11);
                    _d3d11Context->Flush();
                    LastError = null;
                    return true;
                }

                return BlitCachedInputViewToSharedOutput();
            }
            finally
            {
                mediaBuffer->Release();
            }
        }
    }

    public void TryUpdateD3DImage(D3DImage target)
    {
        lock (_renderLock)
        {
            if (_disposed || _sharedSurface9 == null || _outputWidth == 0 || _outputHeight == 0)
            {
                return;
            }

            IntPtr surfacePtr = (IntPtr)_sharedSurface9;
            int width = (int)_outputWidth;
            int height = (int)_outputHeight;

            target.Lock();
            try
            {
                if (_boundSurfacePtr != surfacePtr || !target.IsFrontBufferAvailable)
                {
                    target.SetBackBuffer(D3DResourceType.IDirect3DSurface9, surfacePtr, enableSoftwareFallback: true);
                    _boundSurfacePtr = surfacePtr;
                }

                if (target.PixelWidth > 0 && target.PixelHeight > 0)
                {
                    int dirtyW = Math.Min(width, target.PixelWidth);
                    int dirtyH = Math.Min(height, target.PixelHeight);
                    if (dirtyW > 0 && dirtyH > 0)
                    {
                        target.AddDirtyRect(new Int32Rect(0, 0, dirtyW, dirtyH));
                    }
                }
            }
            finally
            {
                target.Unlock();
            }
        }
    }

    private bool EnsureOutputTarget(uint width, uint height)
    {
        if (_outputWidth == width &&
            _outputHeight == height &&
            _sharedOutputTex11 != null &&
            _sharedSurface9 != null &&
            _videoProcessor != null &&
            _outputView11 != null)
        {
            return true;
        }

        ReleaseOutputTarget();

        var texDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = default,
            MiscFlags = D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_SHARED
        };

        ID3D11Texture2D* outTex = null;
        HRESULT hrTex = _d3d11Device->CreateTexture2D(&texDesc, null, &outTex);
        if (hrTex.Failed || outTex == null)
        {
            LastError = $"CreateTexture2D output failed (0x{hrTex.Value:X8}).";
            return false;
        }
        _sharedOutputTex11 = outTex;

        // Open shared handle in D3D9Ex for zero-copy WPF D3DImage interop
        Guid dxgiResIid = typeof(IDXGIResource).GUID;
        IDXGIResource* dxgiRes = null;
        HRESULT hrQi = ((IUnknown*)_sharedOutputTex11)->QueryInterface(&dxgiResIid, (void**)&dxgiRes);
        if (hrQi.Failed || dxgiRes == null)
        {
            LastError = $"QueryInterface(IDXGIResource) failed (0x{hrQi.Value:X8}).";
            ReleaseOutputTarget();
            return false;
        }

        HANDLE sharedHandle = HANDLE.Null;
        try
        {
            HRESULT hrHandle = dxgiRes->GetSharedHandle(&sharedHandle);
            if (hrHandle.Failed || sharedHandle == HANDLE.Null)
            {
                LastError = $"IDXGIResource.GetSharedHandle failed (0x{hrHandle.Value:X8}).";
                ReleaseOutputTarget();
                return false;
            }
        }
        finally
        {
            dxgiRes->Release();
        }

        IDirect3DTexture9* tex9 = null;
        HRESULT hrTex9 = _d3d9Device->CreateTexture(
                width,
                height,
                1,
                PInvoke.D3DUSAGE_RENDERTARGET,
                D3DFORMAT.D3DFMT_A8R8G8B8,
                D3DPOOL.D3DPOOL_DEFAULT,
                &tex9,
                &sharedHandle);
        if (hrTex9.Failed || tex9 == null)
        {
            LastError = $"IDirect3DDevice9Ex.CreateTexture failed (0x{hrTex9.Value:X8}).";
            ReleaseOutputTarget();
            return false;
        }
        _sharedTex9 = tex9;

        IDirect3DSurface9* surf9 = null;
        HRESULT hrSurf9 = _sharedTex9->GetSurfaceLevel(0, &surf9);
        if (hrSurf9.Failed || surf9 == null)
        {
            LastError = $"IDirect3DTexture9.GetSurfaceLevel failed (0x{hrSurf9.Value:X8}).";
            ReleaseOutputTarget();
            return false;
        }
        _sharedSurface9 = surf9;

        if (_videoDevice != null)
        {
            var contentDesc = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
            {
                InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
                InputFrameRate = new DXGI_RATIONAL { Numerator = 60, Denominator = 1 },
                InputWidth = width,
                InputHeight = height,
                OutputFrameRate = new DXGI_RATIONAL { Numerator = 60, Denominator = 1 },
                OutputWidth = width,
                OutputHeight = height,
                Usage = D3D11_VIDEO_USAGE.D3D11_VIDEO_USAGE_PLAYBACK_NORMAL
            };

            ID3D11VideoProcessorEnumerator* enumerator = null;
            HRESULT hrEnum = _videoDevice->CreateVideoProcessorEnumerator(&contentDesc, &enumerator);
            if (hrEnum.Succeeded && enumerator != null)
            {
                _videoEnumerator = enumerator;

                ID3D11VideoProcessor* processor = null;
                HRESULT hrProc = _videoDevice->CreateVideoProcessor(_videoEnumerator, 0, &processor);
                if (hrProc.Succeeded && processor != null)
                {
                    _videoProcessor = processor;

                    // Force opaque alpha (0xFF) so WPF D3DImage never treats video frames as transparent
                    if (_videoContext != null)
                    {
                        _videoContext->VideoProcessorSetOutputAlphaFillMode(
                            _videoProcessor,
                            D3D11_VIDEO_PROCESSOR_ALPHA_FILL_MODE.D3D11_VIDEO_PROCESSOR_ALPHA_FILL_MODE_OPAQUE,
                            0);
                    }

                    var outViewDesc = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC
                    {
                        ViewDimension = D3D11_VPOV_DIMENSION.D3D11_VPOV_DIMENSION_TEXTURE2D
                    };

                    ID3D11VideoProcessorOutputView* outView = null;
                    HRESULT hrOutView = _videoDevice->CreateVideoProcessorOutputView((ID3D11Resource*)_sharedOutputTex11, _videoEnumerator, &outViewDesc, &outView);
                    if (hrOutView.Succeeded && outView != null)
                    {
                        _outputView11 = outView;
                    }
                    else
                    {
                        LastError = $"CreateVideoProcessorOutputView failed (0x{hrOutView.Value:X8}).";
                    }
                }
                else
                {
                    LastError = $"CreateVideoProcessor failed (0x{hrProc.Value:X8}).";
                }
            }
            else
            {
                LastError = $"CreateVideoProcessorEnumerator failed (0x{hrEnum.Value:X8}).";
            }
        }

        _outputWidth = width;
        _outputHeight = height;
        _boundSurfacePtr = IntPtr.Zero;
        return _sharedSurface9 != null;
    }

    private bool EnsureInputTextures(uint width, uint height, DXGI_FORMAT format)
    {
        if (_inputWidth == width &&
            _inputHeight == height &&
            _inputFormat == format &&
            _stagingInputTex11 != null &&
            _gpuInputTex11 != null &&
            (format == DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM || _cachedInputView11 != null))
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
            CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE | D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            MiscFlags = default
        };

        ID3D11Texture2D* staging = null;
        HRESULT hrStaging = _d3d11Device->CreateTexture2D(&stagingDesc, null, &staging);
        if (hrStaging.Failed || staging == null)
        {
            stagingDesc.CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE;
            hrStaging = _d3d11Device->CreateTexture2D(&stagingDesc, null, &staging);
            if (hrStaging.Failed || staging == null)
            {
                LastError = $"CreateTexture2D staging ({format}) failed (0x{hrStaging.Value:X8}).";
                return false;
            }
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
            BindFlags = format == DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM
                ? D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE
                : default,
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
            if (hrInView.Succeeded && inView != null)
            {
                _cachedInputView11 = inView;
            }
            else if (format != DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM)
            {
                LastError = $"CreateVideoProcessorInputView ({format}) failed (0x{hrInView.Value:X8}).";
                ReleaseInputTextures();
                return false;
            }
        }
        else if (format != DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM)
        {
            LastError = LastError ?? "D3D11 VideoProcessor is unavailable on this GPU.";
            ReleaseInputTextures();
            return false;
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
                else if (format == DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM)
                {
                    CopyBgraOpaqueAlpha(srcPtr, srcPitch, dstBase, dstPitch, (int)width, (int)height);
                }
                else
                {
                    CopyPlane(srcPtr, srcPitch, dstBase, dstPitch, (int)(width * 2), (int)height);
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

    private bool BlitCachedInputViewToSharedOutput()
    {
        if (_videoContext == null || _videoProcessor == null || _outputView11 == null || _cachedInputView11 == null)
        {
            return false;
        }

        var stream = new D3D11_VIDEO_PROCESSOR_STREAM
        {
            Enable = true,
            pInputSurface = _cachedInputView11
        };

        HRESULT hr = _videoContext->VideoProcessorBlt(_videoProcessor, _outputView11, 0, 1, &stream);
        if (hr.Failed)
        {
            LastError = $"VideoProcessorBlt failed (0x{hr.Value:X8}).";
            return false;
        }

        _d3d11Context->Flush();
        LastError = null;
        return true;
    }

    private bool BlitTextureToSharedOutput(ID3D11Texture2D* srcTex, uint subresourceIndex, uint width, uint height, DXGI_FORMAT sourceFormat)
    {
        D3D11_TEXTURE2D_DESC desc;
        srcTex->GetDesc(&desc);

        if (_videoDevice != null && _videoContext != null && _videoEnumerator != null && _videoProcessor != null && _outputView11 != null)
        {
            var inViewDesc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC
            {
                FourCC = 0,
                ViewDimension = D3D11_VPIV_DIMENSION.D3D11_VPIV_DIMENSION_TEXTURE2D
            };
            inViewDesc.Anonymous.Texture2D.ArraySlice = subresourceIndex;

            ID3D11VideoProcessorInputView* inView = null;
            HRESULT hrView = _videoDevice->CreateVideoProcessorInputView((ID3D11Resource*)srcTex, _videoEnumerator, &inViewDesc, &inView);
            if (hrView.Succeeded && inView != null)
            {
                try
                {
                    var stream = new D3D11_VIDEO_PROCESSOR_STREAM
                    {
                        Enable = true,
                        pInputSurface = inView
                    };

                    HRESULT hr = _videoContext->VideoProcessorBlt(_videoProcessor, _outputView11, 0, 1, &stream);
                    if (hr.Succeeded)
                    {
                        _d3d11Context->Flush();
                        LastError = null;
                        return true;
                    }

                    LastError = $"VideoProcessorBlt (DXGI texture) failed (0x{hr.Value:X8}).";
                }
                finally
                {
                    inView->Release();
                }
            }
            else
            {
                LastError = $"CreateVideoProcessorInputView (DXGI texture) failed (0x{hrView.Value:X8}).";
            }
        }

        if (desc.Format == DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM &&
            desc.Width == width &&
            desc.Height == height &&
            desc.ArraySize == 1)
        {
            _d3d11Context->CopyResource((ID3D11Resource*)_sharedOutputTex11, (ID3D11Resource*)srcTex);
            _d3d11Context->Flush();
            LastError = null;
            return true;
        }

        return false;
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

    private static void CopyBgraOpaqueAlpha(byte* src, int srcPitch, byte* dst, int dstPitch, int width, int height)
    {
        for (int y = 0; y < height; y++)
        {
            uint* s = (uint*)(src + ((long)y * srcPitch));
            uint* d = (uint*)(dst + ((long)y * dstPitch));
            for (int x = 0; x < width; x++)
            {
                d[x] = s[x] | 0xFF000000u;
            }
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

    private void ReleaseOutputTarget()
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

        if (_sharedSurface9 != null)
        {
            _sharedSurface9->Release();
            _sharedSurface9 = null;
        }

        if (_sharedTex9 != null)
        {
            _sharedTex9->Release();
            _sharedTex9 = null;
        }

        if (_sharedOutputTex11 != null)
        {
            _sharedOutputTex11->Release();
            _sharedOutputTex11 = null;
        }

        _outputWidth = 0;
        _outputHeight = 0;
        _boundSurfacePtr = IntPtr.Zero;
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
            ReleaseOutputTarget();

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

            if (_d3d9Device != null)
            {
                _d3d9Device->Release();
                _d3d9Device = null;
            }

            if (_d3d9Ex != null)
            {
                _d3d9Ex->Release();
                _d3d9Ex = null;
            }
        }
    }
}
