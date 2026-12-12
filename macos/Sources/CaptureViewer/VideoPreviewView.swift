@preconcurrency import AVFoundation
import AppKit
import CoreVideo
import Metal
import QuartzCore
import SwiftUI
import os

/// Zero-copy Metal video renderer consuming pixel buffers from AVCaptureVideoDataOutput
/// with non-blocking frame dropping to avoid CoreMedia presentation queue lag.
final class MetalVideoRenderer: NSObject, AVCaptureVideoDataOutputSampleBufferDelegate, @unchecked Sendable {
    var onVideoStatsUpdate: (@Sendable (String) -> Void)?

    let device: MTLDevice?
    private let commandQueue: MTLCommandQueue?
    private var textureCache: CVMetalTextureCache?

    private var pipelineBGRA: MTLRenderPipelineState?
    private var pipelineNV12: MTLRenderPipelineState?
    private var pipeline422: MTLRenderPipelineState?

    private let stateLock: UnsafeMutablePointer<os_unfair_lock>
    private let frameSemaphore = DispatchSemaphore(value: 1)

    // Protected by stateLock
    private weak var metalLayer: CAMetalLayer?
    private var fillScreen: Bool = false

    // Accessed only on videoCaptureQueue
    private var fpsWindowStart: CFAbsoluteTime = 0
    private var fpsFrameCount: Int = 0
    private var lastStatsReportTime: CFAbsoluteTime = 0

    private struct YCbCrUniforms {
        var row0: SIMD4<Float>
        var row1: SIMD4<Float>
        var row2: SIMD4<Float>
    }

    override init() {
        self.stateLock = .allocate(capacity: 1)
        self.stateLock.initialize(to: os_unfair_lock())
        self.device = MTLCreateSystemDefaultDevice()
        self.commandQueue = self.device?.makeCommandQueue()
        super.init()

        if let device {
            var cache: CVMetalTextureCache?
            CVMetalTextureCacheCreate(kCFAllocatorDefault, nil, device, nil, &cache)
            self.textureCache = cache
            buildPipelines(device: device)
        }
    }

    deinit {
        if let textureCache {
            CVMetalTextureCacheFlush(textureCache, 0)
        }
        stateLock.deinitialize(count: 1)
        stateLock.deallocate()
    }

    func attach(metalLayer: CAMetalLayer) {
        os_unfair_lock_lock(stateLock)
        self.metalLayer = metalLayer
        os_unfair_lock_unlock(stateLock)
    }

    func detach(metalLayer: CAMetalLayer) {
        os_unfair_lock_lock(stateLock)
        if self.metalLayer === metalLayer {
            self.metalLayer = nil
        }
        os_unfair_lock_unlock(stateLock)
    }

    func setFillScreen(_ fill: Bool) {
        os_unfair_lock_lock(stateLock)
        fillScreen = fill
        os_unfair_lock_unlock(stateLock)
    }

    func clear() {
        os_unfair_lock_lock(stateLock)
        let layer = metalLayer
        os_unfair_lock_unlock(stateLock)

        guard let layer,
              let commandQueue,
              frameSemaphore.wait(timeout: .now()) == .success
        else {
            return
        }

        var committed = false
        defer {
            if !committed {
                frameSemaphore.signal()
            }
        }

        guard let drawable = layer.nextDrawable(),
              let commandBuffer = commandQueue.makeCommandBuffer()
        else {
            return
        }

        let pass = MTLRenderPassDescriptor()
        pass.colorAttachments[0].texture = drawable.texture
        pass.colorAttachments[0].loadAction = .clear
        pass.colorAttachments[0].storeAction = .store
        pass.colorAttachments[0].clearColor = MTLClearColor(red: 0, green: 0, blue: 0, alpha: 1)

        if let encoder = commandBuffer.makeRenderCommandEncoder(descriptor: pass) {
            encoder.endEncoding()
        }

        commandBuffer.present(drawable)
        commandBuffer.addCompletedHandler { [weak self] _ in
            self?.frameSemaphore.signal()
        }
        committed = true
        commandBuffer.commit()
    }

    // MARK: - AVCaptureVideoDataOutputSampleBufferDelegate

    func captureOutput(
        _ output: AVCaptureOutput,
        didOutput sampleBuffer: CMSampleBuffer,
        from connection: AVCaptureConnection
    ) {
        guard let pixelBuffer = CMSampleBufferGetImageBuffer(sampleBuffer),
              let textureCache,
              let commandQueue
        else {
            return
        }

        os_unfair_lock_lock(stateLock)
        let layer = metalLayer
        let shouldFill = fillScreen
        os_unfair_lock_unlock(stateLock)

        guard let layer,
              frameSemaphore.wait(timeout: .now()) == .success
        else {
            return
        }

        var committed = false
        defer {
            if !committed {
                frameSemaphore.signal()
            }
        }

        guard let drawable = layer.nextDrawable() else { return }
        let drawableWidth = drawable.texture.width
        let drawableHeight = drawable.texture.height
        guard drawableWidth > 0, drawableHeight > 0 else { return }

        let videoWidth = CVPixelBufferGetWidth(pixelBuffer)
        let videoHeight = CVPixelBufferGetHeight(pixelBuffer)
        guard videoWidth > 0, videoHeight > 0 else { return }

        let pixelFormat = CVPixelBufferGetPixelFormatType(pixelBuffer)
        var retainedTextures: [CVMetalTexture] = []

        let selectedPipeline: MTLRenderPipelineState?
        var tex0: MTLTexture?
        var tex1: MTLTexture?
        var uniforms: YCbCrUniforms?

        switch pixelFormat {
        case kCVPixelFormatType_32BGRA:
            guard let pipelineBGRA,
                  let cvTex = makeTexture(
                      cache: textureCache,
                      pixelBuffer: pixelBuffer,
                      pixelFormat: .bgra8Unorm,
                      width: videoWidth,
                      height: videoHeight,
                      planeIndex: 0
                  ),
                  let mtlTex = CVMetalTextureGetTexture(cvTex)
            else {
                return
            }
            retainedTextures.append(cvTex)
            tex0 = mtlTex
            selectedPipeline = pipelineBGRA

        case kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
             kCVPixelFormatType_420YpCbCr8BiPlanarFullRange:
            let uvWidth = CVPixelBufferGetWidthOfPlane(pixelBuffer, 1)
            let uvHeight = CVPixelBufferGetHeightOfPlane(pixelBuffer, 1)
            guard let pipelineNV12,
                  uvWidth > 0,
                  uvHeight > 0,
                  let cvY = makeTexture(
                      cache: textureCache,
                      pixelBuffer: pixelBuffer,
                      pixelFormat: .r8Unorm,
                      width: videoWidth,
                      height: videoHeight,
                      planeIndex: 0
                  ),
                  let cvUV = makeTexture(
                      cache: textureCache,
                      pixelBuffer: pixelBuffer,
                      pixelFormat: .rg8Unorm,
                      width: uvWidth,
                      height: uvHeight,
                      planeIndex: 1
                  ),
                  let mtlY = CVMetalTextureGetTexture(cvY),
                  let mtlUV = CVMetalTextureGetTexture(cvUV)
            else {
                return
            }
            retainedTextures.append(cvY)
            retainedTextures.append(cvUV)
            tex0 = mtlY
            tex1 = mtlUV
            selectedPipeline = pipelineNV12
            let isFullRange = (pixelFormat == kCVPixelFormatType_420YpCbCr8BiPlanarFullRange)
            uniforms = Self.makeYCbCrUniforms(
                pixelBuffer: pixelBuffer,
                videoHeight: videoHeight,
                fullRange: isFullRange
            )

        case kCVPixelFormatType_422YpCbCr8,
             kCVPixelFormatType_422YpCbCr8_yuvs:
            guard videoWidth >= 2, videoWidth % 2 == 0, let pipeline422 else { return }
            let mtlFormat: MTLPixelFormat = (pixelFormat == kCVPixelFormatType_422YpCbCr8) ? .bgrg422 : .gbgr422
            guard let cvTex = makeTexture(
                cache: textureCache,
                pixelBuffer: pixelBuffer,
                pixelFormat: mtlFormat,
                width: videoWidth,
                height: videoHeight,
                planeIndex: 0
            ),
                  let mtlTex = CVMetalTextureGetTexture(cvTex)
            else {
                return
            }
            retainedTextures.append(cvTex)
            tex0 = mtlTex
            selectedPipeline = pipeline422
            uniforms = Self.makeYCbCrUniforms(
                pixelBuffer: pixelBuffer,
                videoHeight: videoHeight,
                fullRange: false
            )

        default:
            return
        }

        CVMetalTextureCacheFlush(textureCache, 0)

        guard let pipeline = selectedPipeline,
              let commandBuffer = commandQueue.makeCommandBuffer()
        else {
            return
        }

        let pass = MTLRenderPassDescriptor()
        pass.colorAttachments[0].texture = drawable.texture
        pass.colorAttachments[0].loadAction = .clear
        pass.colorAttachments[0].storeAction = .store
        pass.colorAttachments[0].clearColor = MTLClearColor(red: 0, green: 0, blue: 0, alpha: 1)

        guard let encoder = commandBuffer.makeRenderCommandEncoder(descriptor: pass) else { return }
        encoder.setRenderPipelineState(pipeline)

        var scale = Self.aspectScale(
            videoWidth: videoWidth,
            videoHeight: videoHeight,
            drawableWidth: drawableWidth,
            drawableHeight: drawableHeight,
            fillScreen: shouldFill
        )
        encoder.setVertexBytes(&scale, length: MemoryLayout<SIMD2<Float>>.stride, index: 0)

        if let tex0 {
            encoder.setFragmentTexture(tex0, index: 0)
        }
        if let tex1 {
            encoder.setFragmentTexture(tex1, index: 1)
        }
        if var uniforms {
            encoder.setFragmentBytes(&uniforms, length: MemoryLayout<YCbCrUniforms>.stride, index: 0)
        }

        encoder.drawPrimitives(type: .triangleStrip, vertexStart: 0, vertexCount: 4)
        encoder.endEncoding()

        commandBuffer.present(drawable)
        let texturesToKeep = retainedTextures
        commandBuffer.addCompletedHandler { [weak self] _ in
            _ = texturesToKeep
            self?.frameSemaphore.signal()
        }

        committed = true
        commandBuffer.commit()

        recordDeliveredFrame(width: videoWidth, height: videoHeight, pixelFormat: pixelFormat)
    }

    // MARK: - Helpers

    private func recordDeliveredFrame(width: Int, height: Int, pixelFormat: OSType) {
        let now = CFAbsoluteTimeGetCurrent()
        if fpsWindowStart == 0 {
            fpsWindowStart = now
            lastStatsReportTime = now
            fpsFrameCount = 1
            return
        }

        fpsFrameCount += 1
        let elapsed = now - fpsWindowStart
        if elapsed >= 0.5 && now - lastStatsReportTime >= 0.5 {
            let fps = Double(fpsFrameCount) / elapsed
            fpsWindowStart = now
            lastStatsReportTime = now
            fpsFrameCount = 0

            let formatTag = Self.pixelFormatShortName(pixelFormat)
            let stats = String(format: "%d×%d · %.1f fps · %@", width, height, fps, formatTag)
            onVideoStatsUpdate?(stats)
        }
    }

    private func makeTexture(
        cache: CVMetalTextureCache,
        pixelBuffer: CVPixelBuffer,
        pixelFormat: MTLPixelFormat,
        width: Int,
        height: Int,
        planeIndex: Int
    ) -> CVMetalTexture? {
        var cvTexture: CVMetalTexture?
        let status = CVMetalTextureCacheCreateTextureFromImage(
            kCFAllocatorDefault,
            cache,
            pixelBuffer,
            nil,
            pixelFormat,
            width,
            height,
            planeIndex,
            &cvTexture
        )
        guard status == kCVReturnSuccess else { return nil }
        return cvTexture
    }

    private static func aspectScale(
        videoWidth: Int,
        videoHeight: Int,
        drawableWidth: Int,
        drawableHeight: Int,
        fillScreen: Bool
    ) -> SIMD2<Float> {
        let videoAspect = Float(videoWidth) / Float(videoHeight)
        let viewAspect = Float(drawableWidth) / Float(drawableHeight)

        if fillScreen {
            if videoAspect > viewAspect {
                return SIMD2<Float>(videoAspect / viewAspect, 1.0)
            } else {
                return SIMD2<Float>(1.0, viewAspect / videoAspect)
            }
        } else {
            if videoAspect > viewAspect {
                return SIMD2<Float>(1.0, viewAspect / videoAspect)
            } else {
                return SIMD2<Float>(videoAspect / viewAspect, 1.0)
            }
        }
    }

    private static func makeYCbCrUniforms(
        pixelBuffer: CVPixelBuffer,
        videoHeight: Int,
        fullRange: Bool
    ) -> YCbCrUniforms {
        var useBT601 = videoHeight < 720
        if let attachment = CVBufferCopyAttachment(pixelBuffer, kCVImageBufferYCbCrMatrixKey, nil) {
            let matrixKey = attachment as! CFString
            if CFStringCompare(matrixKey, kCVImageBufferYCbCrMatrix_ITU_R_709_2, []) == .compareEqualTo {
                useBT601 = false
            } else if CFStringCompare(matrixKey, kCVImageBufferYCbCrMatrix_ITU_R_601_4, []) == .compareEqualTo {
                useBT601 = true
            }
        }

        let yOffset: Float = fullRange ? 0.0 : (16.0 / 255.0)
        let yScale: Float = fullRange ? 1.0 : (255.0 / 219.0)
        let uvScale: Float = fullRange ? 1.0 : (255.0 / 224.0)
        let uvMid: Float = 128.0 / 255.0

        let krToR: Float = useBT601 ? 1.402 : 1.5748
        let kbToG: Float = useBT601 ? -0.344136 : -0.187324
        let krToG: Float = useBT601 ? -0.714136 : -0.468124
        let kbToB: Float = useBT601 ? 1.772 : 1.8556

        let rCr = krToR * uvScale
        let gCb = kbToG * uvScale
        let gCr = krToG * uvScale
        let bCb = kbToB * uvScale

        let row0 = SIMD4<Float>(yScale, 0, rCr, -yScale * yOffset - rCr * uvMid)
        let row1 = SIMD4<Float>(yScale, gCb, gCr, -yScale * yOffset - (gCb + gCr) * uvMid)
        let row2 = SIMD4<Float>(yScale, bCb, 0, -yScale * yOffset - bCb * uvMid)

        return YCbCrUniforms(row0: row0, row1: row1, row2: row2)
    }

    static func pixelFormatShortName(_ subType: OSType) -> String {
        switch subType {
        case kCVPixelFormatType_422YpCbCr8:
            return "UYVY"
        case kCVPixelFormatType_422YpCbCr8_yuvs:
            return "YUY2"
        case kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
             kCVPixelFormatType_420YpCbCr8BiPlanarFullRange:
            return "NV12"
        case kCVPixelFormatType_32BGRA:
            return "BGRA"
        case kCVPixelFormatType_32ARGB:
            return "ARGB"
        case kCMVideoCodecType_JPEG_OpenDML:
            return "MJPEG"
        default:
            let bytes: [UInt8] = [
                UInt8((subType >> 24) & 0xff),
                UInt8((subType >> 16) & 0xff),
                UInt8((subType >> 8) & 0xff),
                UInt8(subType & 0xff),
            ]
            if bytes.allSatisfy({ $0 >= 32 && $0 <= 126 }),
               let str = String(bytes: bytes, encoding: .ascii)
            {
                return str.trimmingCharacters(in: .whitespaces)
            }
            return "RAW"
        }
    }

    private func buildPipelines(device: MTLDevice) {
        let source = """
        #include <metal_stdlib>
        using namespace metal;

        struct VertexOut {
            float4 position [[position]];
            float2 uv;
        };

        struct YCbCrUniforms {
            float4 row0;
            float4 row1;
            float4 row2;
        };

        vertex VertexOut videoVertex(uint vertexID [[vertex_id]],
                                     constant float2 &scale [[buffer(0)]]) {
            const float2 positions[4] = {
                float2(-1.0, -1.0),
                float2( 1.0, -1.0),
                float2(-1.0,  1.0),
                float2( 1.0,  1.0)
            };
            const float2 uvs[4] = {
                float2(0.0, 1.0),
                float2(1.0, 1.0),
                float2(0.0, 0.0),
                float2(1.0, 0.0)
            };
            VertexOut out;
            out.position = float4(positions[vertexID] * scale, 0.0, 1.0);
            out.uv = uvs[vertexID];
            return out;
        }

        fragment float4 fragmentBGRA(VertexOut in [[stage_in]],
                                     texture2d<float> tex [[texture(0)]]) {
            constexpr sampler s(address::clamp_to_edge, filter::linear);
            return tex.sample(s, in.uv);
        }

        fragment float4 fragmentNV12(VertexOut in [[stage_in]],
                                     texture2d<float> yTex [[texture(0)]],
                                     texture2d<float> uvTex [[texture(1)]],
                                     constant YCbCrUniforms &u [[buffer(0)]]) {
            constexpr sampler s(address::clamp_to_edge, filter::linear);
            float y = yTex.sample(s, in.uv).r;
            float2 cbcr = uvTex.sample(s, in.uv).rg;
            float3 yuv = float3(y, cbcr.r, cbcr.g);
            float3 rgb = saturate(float3(
                dot(yuv, u.row0.xyz) + u.row0.w,
                dot(yuv, u.row1.xyz) + u.row1.w,
                dot(yuv, u.row2.xyz) + u.row2.w
            ));
            return float4(rgb, 1.0);
        }

        fragment float4 fragment422(VertexOut in [[stage_in]],
                                    texture2d<float> tex [[texture(0)]],
                                    constant YCbCrUniforms &u [[buffer(0)]]) {
            constexpr sampler s(address::clamp_to_edge, filter::linear);
            float4 sample = tex.sample(s, in.uv);
            // Metal 422 textures decode to (Cr, Y, Cb, 1.0)
            float3 yuv = float3(sample.g, sample.b, sample.r);
            float3 rgb = saturate(float3(
                dot(yuv, u.row0.xyz) + u.row0.w,
                dot(yuv, u.row1.xyz) + u.row1.w,
                dot(yuv, u.row2.xyz) + u.row2.w
            ));
            return float4(rgb, 1.0);
        }
        """

        guard let library = try? device.makeLibrary(source: source, options: nil),
              let vertexFunc = library.makeFunction(name: "videoVertex")
        else {
            return
        }

        pipelineBGRA = makePipeline(device: device, vertex: vertexFunc, fragment: library.makeFunction(name: "fragmentBGRA"))
        pipelineNV12 = makePipeline(device: device, vertex: vertexFunc, fragment: library.makeFunction(name: "fragmentNV12"))
        pipeline422 = makePipeline(device: device, vertex: vertexFunc, fragment: library.makeFunction(name: "fragment422"))
    }

    private func makePipeline(
        device: MTLDevice,
        vertex: MTLFunction,
        fragment: MTLFunction?
    ) -> MTLRenderPipelineState? {
        guard let fragment else { return nil }
        let descriptor = MTLRenderPipelineDescriptor()
        descriptor.vertexFunction = vertex
        descriptor.fragmentFunction = fragment
        descriptor.colorAttachments[0].pixelFormat = .bgra8Unorm
        return try? device.makeRenderPipelineState(descriptor: descriptor)
    }
}

/// Hosts a CAMetalLayer inside an AppKit NSView configured for minimal display latency.
final class MetalVideoNSView: NSView {
    private let renderer: MetalVideoRenderer
    private let metalLayer = CAMetalLayer()
    var onDoubleClick: (() -> Void)?

    init(renderer: MetalVideoRenderer, fillScreen: Bool, onDoubleClick: (() -> Void)?) {
        self.renderer = renderer
        self.onDoubleClick = onDoubleClick
        super.init(frame: .zero)

        wantsLayer = true
        metalLayer.device = renderer.device
        metalLayer.pixelFormat = .bgra8Unorm
        metalLayer.framebufferOnly = true
        metalLayer.maximumDrawableCount = 2
        metalLayer.presentsWithTransaction = false
        metalLayer.displaySyncEnabled = false
        metalLayer.backgroundColor = NSColor.black.cgColor
        metalLayer.autoresizingMask = [.layerWidthSizable, .layerHeightSizable]

        renderer.setFillScreen(fillScreen)
        renderer.attach(metalLayer: metalLayer)
    }

    deinit {
        renderer.detach(metalLayer: metalLayer)
    }

    override func makeBackingLayer() -> CALayer {
        metalLayer
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    override func layout() {
        super.layout()
        syncDrawableSize()
    }

    override func viewDidChangeBackingProperties() {
        super.viewDidChangeBackingProperties()
        syncDrawableSize()
    }

    private func syncDrawableSize() {
        let scale = window?.backingScaleFactor ?? NSScreen.main?.backingScaleFactor ?? 2.0
        metalLayer.contentsScale = scale
        let newSize = CGSize(
            width: max(1, (bounds.width * scale).rounded()),
            height: max(1, (bounds.height * scale).rounded())
        )
        if metalLayer.drawableSize != newSize {
            metalLayer.drawableSize = newSize
        }
    }

    override func mouseDown(with event: NSEvent) {
        if event.clickCount == 2 {
            onDoubleClick?()
        } else {
            super.mouseDown(with: event)
        }
    }
}

/// SwiftUI bridge for MetalVideoNSView.
struct VideoPreviewView: NSViewRepresentable {
    let renderer: MetalVideoRenderer
    let fillScreen: Bool
    let onDoubleClick: () -> Void

    func makeNSView(context: Context) -> MetalVideoNSView {
        MetalVideoNSView(
            renderer: renderer,
            fillScreen: fillScreen,
            onDoubleClick: onDoubleClick
        )
    }

    func updateNSView(_ nsView: MetalVideoNSView, context: Context) {
        nsView.onDoubleClick = onDoubleClick
        renderer.setFillScreen(fillScreen)
    }
}
