@preconcurrency import AVFoundation
import CoreMedia
import Foundation

/// Represents a simplified video format option for the capture device.
struct VideoFormatOption: Identifiable, Hashable {
    static let autoID = "auto"

    let id: String
    let label: String
    let width: Int32
    let height: Int32
    let maxFPS: Double
    let minFrameDuration: CMTime?
    let pixelFormat: OSType
    let format: AVCaptureDevice.Format?

    static let auto = VideoFormatOption(
        id: autoID,
        label: "Auto (Best 60fps)",
        width: 0,
        height: 0,
        maxFPS: 0,
        minFrameDuration: nil,
        pixelFormat: 0,
        format: nil
    )

    static func == (lhs: VideoFormatOption, rhs: VideoFormatOption) -> Bool {
        lhs.id == rhs.id
    }

    func hash(into hasher: inout Hasher) {
        hasher.combine(id)
    }
}

/// Separate observable metrics object so high-frequency level/FPS updates only redraw Settings subviews.
@MainActor
final class CaptureLiveMetrics: ObservableObject {
    @Published var audioLeftLevel: Float = 0
    @Published var audioRightLevel: Float = 0
    @Published var videoStatsText: String = ""
}

private final class LockedVideoDeviceBox: @unchecked Sendable {
    var device: AVCaptureDevice?

    func unlockIfNeeded() {
        if let device {
            device.unlockForConfiguration()
            self.device = nil
        }
    }
}

/// Lightweight Sendable descriptor for an AVFoundation capture device.
struct CaptureDeviceInfo: Identifiable, Hashable, Sendable {
    let id: String
    let name: String
    let isExternal: Bool

    init(device: AVCaptureDevice) {
        self.id = device.uniqueID
        self.name = device.localizedName
        self.isExternal = device.deviceType == .external
    }
}

/// Manages AVFoundation capture session, device discovery, format selection, and audio monitoring routing.
@MainActor
final class CaptureManager: ObservableObject {
    static let noAudioInputID = "__none__"
    private static let systemDefaultOutputSentinel = "__system_default__"

    @Published private(set) var videoDevices: [CaptureDeviceInfo] = []
    @Published private(set) var audioInputDevices: [CaptureDeviceInfo] = []
    @Published private(set) var audioOutputDevices: [AudioOutputDevice] = []
    @Published private(set) var audioChannelPairs: [AudioChannelPair] = []
    @Published private(set) var formatOptions: [VideoFormatOption] = [.auto]

    @Published var selectedVideoDeviceUID: String?
    @Published var selectedAudioInputUID: String?
    @Published var selectedAudioOutputUID: String?
    @Published var selectedChannelPairID: String = "0-1"
    @Published var selectedFormatID: String = VideoFormatOption.autoID

    @Published var volume: Float
    @Published var isMuted: Bool
    @Published var fillScreen: Bool
    @Published var audioDelayMs: Double

    @Published private(set) var isRunning: Bool = false
    @Published private(set) var hasActiveVideo: Bool = false
    @Published private(set) var hasCameraPermission: Bool = false
    @Published private(set) var hasMicrophonePermission: Bool = false
    @Published private(set) var statusMessage: String = "Initializing capture..."
    @Published private(set) var errorMessage: String?
    @Published private(set) var isSilentOutputInstalled: Bool = false
    @Published private(set) var isSilentOutputBusy: Bool = false
    @Published private(set) var silentOutputMessage: String?

    let session = AVCaptureSession()
    let videoRenderer = MetalVideoRenderer()
    let liveMetrics = CaptureLiveMetrics()

    private let sessionQueue = DispatchQueue(label: "com.derricktreul.CaptureViewer.sessionQueue")
    private let videoCaptureQueue = DispatchQueue(label: "com.derricktreul.CaptureViewer.videoCapture", qos: .userInteractive)
    private let audioOutputManager = AudioOutputManager()
    private let audioPassthrough = AudioPassthroughEngine()
    private let lockedDeviceBox = LockedVideoDeviceBox()
    private var currentVideoDevice: AVCaptureDevice?
    private var observers: [NSObjectProtocol] = []
    private var hasStarted = false

    private enum DefaultsKey {
        static let videoDeviceUID = "videoDeviceUID"
        static let audioInputUID = "audioInputUID"
        static let audioOutputUID = "audioOutputUID"
        static let channelPairsByDevice = "audioChannelPairsByDevice"
        static let formatID = "formatID"
        static let volume = "volume"
        static let isMuted = "isMuted"
        static let fillScreen = "fillScreen"
        static let audioDelayMs = "audioDelayMs"
    }

    init() {
        let defaults = UserDefaults.standard
        let savedVolume = defaults.object(forKey: DefaultsKey.volume) as? Float
        self.volume = savedVolume ?? 1.0
        self.isMuted = defaults.bool(forKey: DefaultsKey.isMuted)
        self.fillScreen = defaults.bool(forKey: DefaultsKey.fillScreen)
        self.audioDelayMs = defaults.double(forKey: DefaultsKey.audioDelayMs)
        self.selectedVideoDeviceUID = defaults.string(forKey: DefaultsKey.videoDeviceUID)
        self.selectedAudioInputUID = defaults.string(forKey: DefaultsKey.audioInputUID)
        let savedOutput = defaults.string(forKey: DefaultsKey.audioOutputUID)
        if savedOutput == Self.systemDefaultOutputSentinel {
            self.selectedAudioOutputUID = nil
        } else if let savedOutput, !savedOutput.isEmpty {
            self.selectedAudioOutputUID = savedOutput
        } else if SilentSinkInstaller.isDeviceLoaded {
            self.selectedAudioOutputUID = SilentSinkInstaller.deviceUID
        } else {
            self.selectedAudioOutputUID = nil
        }
        self.isSilentOutputInstalled = SilentSinkInstaller.isDeviceLoaded || SilentSinkInstaller.isDriverInstalledOnDisk
        self.selectedFormatID = defaults.string(forKey: DefaultsKey.formatID) ?? VideoFormatOption.autoID

        videoRenderer.setFillScreen(fillScreen)
        setupNotifications()
    }

    deinit {
        for observer in observers {
            NotificationCenter.default.removeObserver(observer)
        }
        audioOutputManager.stopListening()
    }

    /// Requests camera/microphone permissions and starts device discovery and capture.
    func start() {
        guard !hasStarted else { return }
        hasStarted = true

        audioPassthrough.onLevelsUpdate = { [weak self] left, right in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.liveMetrics.audioLeftLevel = left
                self.liveMetrics.audioRightLevel = right
            }
        }

        videoRenderer.onVideoStatsUpdate = { [weak self] stats in
            Task { @MainActor [weak self] in
                self?.liveMetrics.videoStatsText = stats
            }
        }

        audioPassthrough.onError = { [weak self] message in
            Task { @MainActor [weak self] in
                guard let self else { return }
                if let message {
                    self.errorMessage = message
                } else if self.hasMicrophonePermission {
                    self.errorMessage = nil
                }
            }
        }

        startOutputDeviceMonitoring()

        Task {
            await requestPermissionsAndStart()
        }
    }

    private func startOutputDeviceMonitoring() {
        audioOutputManager.startListening(
            onChange: { [weak self] devices in
                Task { @MainActor [weak self] in
                    guard let self else { return }
                    self.audioOutputDevices = devices
                    let hasSilentDevice = devices.contains(where: { $0.uid == SilentSinkInstaller.deviceUID })
                    self.isSilentOutputInstalled = hasSilentDevice || SilentSinkInstaller.isDriverInstalledOnDisk

                    if let selectedUID = self.selectedAudioOutputUID,
                       !devices.contains(where: { $0.uid == selectedUID })
                    {
                        self.selectedAudioOutputUID = nil
                        UserDefaults.standard.removeObject(forKey: DefaultsKey.audioOutputUID)
                        self.audioPassthrough.setOutputDevice(uid: nil)
                    } else if UserDefaults.standard.string(forKey: DefaultsKey.audioOutputUID) == nil,
                              self.selectedAudioOutputUID == nil,
                              hasSilentDevice
                    {
                        self.selectedAudioOutputUID = SilentSinkInstaller.deviceUID
                        self.audioPassthrough.setOutputDevice(uid: SilentSinkInstaller.deviceUID)
                    }
                }
            },
            onDefaultOutputChanged: { [weak self] in
                Task { @MainActor [weak self] in
                    self?.audioPassthrough.handleDefaultOutputChanged()
                }
            }
        )
    }

    /// Stops the capture session cleanly on app exit.
    func stop() {
        audioPassthrough.stop()
        liveMetrics.audioLeftLevel = 0
        liveMetrics.audioRightLevel = 0
        liveMetrics.videoStatsText = ""

        let captureSession = session
        let deviceBox = lockedDeviceBox
        let renderer = videoRenderer
        sessionQueue.async {
            if captureSession.isRunning {
                captureSession.stopRunning()
            }
            deviceBox.unlockIfNeeded()
            renderer.clear()
        }
        isRunning = false
    }

    /// Re-scans available video, audio input, and CoreAudio output devices.
    func refreshDevices() {
        let outputs = AudioOutputManager.fetchOutputDevices()
        audioOutputDevices = outputs
        isSilentOutputInstalled = outputs.contains(where: { $0.uid == SilentSinkInstaller.deviceUID }) || SilentSinkInstaller.isDriverInstalledOnDisk
        discoverDevicesAndReconfigure(forceReconfigure: true)
    }

    func selectVideoDevice(uid: String?) {
        guard selectedVideoDeviceUID != uid else { return }
        selectedVideoDeviceUID = uid
        if let uid {
            UserDefaults.standard.set(uid, forKey: DefaultsKey.videoDeviceUID)
        } else {
            UserDefaults.standard.removeObject(forKey: DefaultsKey.videoDeviceUID)
        }

        updateFormatOptionsForSelectedDevice()
        if !formatOptions.contains(where: { $0.id == selectedFormatID }) {
            selectedFormatID = VideoFormatOption.autoID
            UserDefaults.standard.set(selectedFormatID, forKey: DefaultsKey.formatID)
        }
        reconfigureSession()
    }

    func selectFormat(id: String) {
        guard selectedFormatID != id else { return }
        selectedFormatID = id
        UserDefaults.standard.set(id, forKey: DefaultsKey.formatID)
        reconfigureSession()
    }

    func selectAudioInput(uid: String?) {
        guard selectedAudioInputUID != uid else { return }
        selectedAudioInputUID = uid
        if let uid {
            UserDefaults.standard.set(uid, forKey: DefaultsKey.audioInputUID)
        } else {
            UserDefaults.standard.removeObject(forKey: DefaultsKey.audioInputUID)
        }
        updateChannelPairsForSelectedAudioInput()
        configureAudioPassthrough()
    }

    func selectChannelPair(id: String) {
        guard let pair = audioChannelPairs.first(where: { $0.id == id }) else { return }
        selectedChannelPairID = pair.id
        if let uid = selectedAudioInputUID, uid != Self.noAudioInputID {
            var map = UserDefaults.standard.dictionary(forKey: DefaultsKey.channelPairsByDevice) as? [String: String] ?? [:]
            map[uid] = pair.id
            UserDefaults.standard.set(map, forKey: DefaultsKey.channelPairsByDevice)
        }
        audioPassthrough.setChannelPair(left: pair.leftChannel, right: pair.rightChannel)
    }

    func selectAudioOutput(uid: String?) {
        guard selectedAudioOutputUID != uid else { return }
        selectedAudioOutputUID = uid
        UserDefaults.standard.set(uid ?? Self.systemDefaultOutputSentinel, forKey: DefaultsKey.audioOutputUID)
        audioPassthrough.setOutputDevice(uid: uid)
    }

    func installSilentOutput() {
        guard !isSilentOutputBusy else { return }
        isSilentOutputBusy = true
        silentOutputMessage = nil

        Task {
            do {
                try await SilentSinkInstaller.installDriver()
                startOutputDeviceMonitoring()
                isSilentOutputInstalled = true
                selectAudioOutput(uid: SilentSinkInstaller.deviceUID)
                configureAudioPassthrough()
            } catch SilentSinkError.userCancelled {
                silentOutputMessage = nil
            } catch {
                silentOutputMessage = error.localizedDescription
                startOutputDeviceMonitoring()
                configureAudioPassthrough()
            }
            isSilentOutputBusy = false
        }
    }

    func uninstallSilentOutput() {
        guard !isSilentOutputBusy else { return }
        isSilentOutputBusy = true
        silentOutputMessage = nil

        Task {
            do {
                try await SilentSinkInstaller.uninstallDriver()
                startOutputDeviceMonitoring()
                isSilentOutputInstalled = SilentSinkInstaller.isDeviceLoaded || SilentSinkInstaller.isDriverInstalledOnDisk
                if selectedAudioOutputUID == SilentSinkInstaller.deviceUID {
                    selectAudioOutput(uid: nil)
                }
                configureAudioPassthrough()
            } catch SilentSinkError.userCancelled {
                silentOutputMessage = nil
            } catch {
                silentOutputMessage = error.localizedDescription
                startOutputDeviceMonitoring()
                configureAudioPassthrough()
            }
            isSilentOutputBusy = false
        }
    }

    func setVolume(_ newVolume: Float) {
        let clamped = min(max(newVolume, 0), 1)
        volume = clamped
        if clamped > 0, isMuted {
            isMuted = false
            UserDefaults.standard.set(false, forKey: DefaultsKey.isMuted)
        }
        UserDefaults.standard.set(clamped, forKey: DefaultsKey.volume)
        audioPassthrough.setVolume(clamped, muted: isMuted)
    }

    func toggleMute() {
        isMuted.toggle()
        UserDefaults.standard.set(isMuted, forKey: DefaultsKey.isMuted)
        audioPassthrough.setVolume(volume, muted: isMuted)
    }

    func setAudioDelayMs(_ newDelayMs: Double) {
        let clamped = min(max(newDelayMs, 0), 250)
        audioDelayMs = clamped
        UserDefaults.standard.set(clamped, forKey: DefaultsKey.audioDelayMs)
        audioPassthrough.setDelayMs(clamped)
    }

    func toggleFillScreen() {
        fillScreen.toggle()
        UserDefaults.standard.set(fillScreen, forKey: DefaultsKey.fillScreen)
        videoRenderer.setFillScreen(fillScreen)
    }

    // MARK: - Private Setup & Discovery

    private func setupNotifications() {
        let center = NotificationCenter.default

        observers.append(
            center.addObserver(
                forName: AVCaptureDevice.wasConnectedNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                Task { @MainActor [weak self] in
                    self?.discoverDevicesAndReconfigure(forceReconfigure: false)
                }
            }
        )

        observers.append(
            center.addObserver(
                forName: AVCaptureDevice.wasDisconnectedNotification,
                object: nil,
                queue: .main
            ) { [weak self] _ in
                Task { @MainActor [weak self] in
                    self?.discoverDevicesAndReconfigure(forceReconfigure: false)
                }
            }
        )

        observers.append(
            center.addObserver(
                forName: AVCaptureSession.runtimeErrorNotification,
                object: session,
                queue: .main
            ) { [weak self] notification in
                let error = notification.userInfo?[AVCaptureSessionErrorKey] as? NSError
                Task { @MainActor [weak self] in
                    self?.errorMessage = error?.localizedDescription ?? "Capture session encountered a runtime error."
                    self?.isRunning = self?.session.isRunning ?? false
                }
            }
        )
    }

    private func requestPermissionsAndStart() async {
        let cameraGranted = await requestMediaAccess(for: .video)
        let micGranted = await requestMediaAccess(for: .audio)

        hasCameraPermission = cameraGranted
        hasMicrophonePermission = micGranted

        if !cameraGranted {
            statusMessage = "Camera permission is required to display your capture feed."
            errorMessage = "Grant Camera access in System Settings → Privacy & Security → Camera."
            return
        }

        if !micGranted {
            errorMessage = "Microphone permission was denied; audio passthrough is disabled until granted in System Settings."
        } else {
            errorMessage = nil
        }

        discoverDevicesAndReconfigure(forceReconfigure: true)
    }

    private func requestMediaAccess(for mediaType: AVMediaType) async -> Bool {
        switch AVCaptureDevice.authorizationStatus(for: mediaType) {
        case .authorized:
            return true
        case .notDetermined:
            return await AVCaptureDevice.requestAccess(for: mediaType)
        case .denied, .restricted:
            return false
        @unknown default:
            return false
        }
    }

    private func discoverDevicesAndReconfigure(forceReconfigure: Bool) {
        guard hasCameraPermission else { return }

        let discoveredVideo = Self.discoverVideoDevices()
        let discoveredAudio = hasMicrophonePermission ? Self.discoverAudioDevices() : []

        videoDevices = discoveredVideo.map(CaptureDeviceInfo.init)
        audioInputDevices = discoveredAudio.map(CaptureDeviceInfo.init)

        var needsReconfigure = forceReconfigure

        if let currentUID = selectedVideoDeviceUID,
           discoveredVideo.contains(where: { $0.uniqueID == currentUID })
        {
            // Keep existing selection.
        } else {
            let fallbackUID = discoveredVideo.first?.uniqueID
            if selectedVideoDeviceUID != fallbackUID {
                selectedVideoDeviceUID = fallbackUID
                needsReconfigure = true
            }
        }

        if selectedAudioInputUID == Self.noAudioInputID {
            // Keep explicit "None" selection.
        } else if let currentAudioUID = selectedAudioInputUID,
                  discoveredAudio.contains(where: { $0.uniqueID == currentAudioUID })
        {
            // Keep existing selection.
        } else {
            let fallbackAudioUID = discoveredAudio.first?.uniqueID
            if selectedAudioInputUID != fallbackAudioUID {
                selectedAudioInputUID = fallbackAudioUID
                needsReconfigure = true
            }
        }

        updateFormatOptionsForSelectedDevice()
        if !formatOptions.contains(where: { $0.id == selectedFormatID }) {
            selectedFormatID = VideoFormatOption.autoID
            needsReconfigure = true
        }

        updateChannelPairsForSelectedAudioInput()

        if needsReconfigure || !session.isRunning {
            reconfigureSession()
        }
    }

    private func updateChannelPairsForSelectedAudioInput() {
        guard hasMicrophonePermission,
              let uid = selectedAudioInputUID,
              uid != Self.noAudioInputID
        else {
            audioChannelPairs = []
            selectedChannelPairID = "0-1"
            liveMetrics.audioLeftLevel = 0
            liveMetrics.audioRightLevel = 0
            return
        }

        let pairs = AudioOutputManager.inputChannelPairs(forUID: uid)
        audioChannelPairs = pairs

        let savedMap = UserDefaults.standard.dictionary(forKey: DefaultsKey.channelPairsByDevice) as? [String: String]
        let savedID = savedMap?[uid]
        if let savedID, let matched = pairs.first(where: { $0.id == savedID }) {
            selectedChannelPairID = matched.id
            audioPassthrough.setChannelPair(left: matched.leftChannel, right: matched.rightChannel)
        } else if let first = pairs.first {
            selectedChannelPairID = first.id
            audioPassthrough.setChannelPair(left: first.leftChannel, right: first.rightChannel)
        }
    }

    nonisolated private static func discoverVideoDevices() -> [AVCaptureDevice] {
        let discovery = AVCaptureDevice.DiscoverySession(
            deviceTypes: [.external, .builtInWideAngleCamera, .continuityCamera],
            mediaType: .video,
            position: .unspecified
        )
        return sortDevices(discovery.devices)
    }

    nonisolated private static func discoverAudioDevices() -> [AVCaptureDevice] {
        let discovery = AVCaptureDevice.DiscoverySession(
            deviceTypes: [.microphone, .external],
            mediaType: .audio,
            position: .unspecified
        )
        return sortDevices(discovery.devices)
    }

    nonisolated private static func sortDevices(_ devices: [AVCaptureDevice]) -> [AVCaptureDevice] {
        devices.sorted { lhs, rhs in
            if (lhs.deviceType == .external) != (rhs.deviceType == .external) {
                return lhs.deviceType == .external
            }
            return lhs.localizedName.localizedCaseInsensitiveCompare(rhs.localizedName) == .orderedAscending
        }
    }

    private func updateFormatOptionsForSelectedDevice() {
        guard let uid = selectedVideoDeviceUID,
              let device = Self.discoverVideoDevices().first(where: { $0.uniqueID == uid })
        else {
            formatOptions = [.auto]
            return
        }

        formatOptions = Self.buildFormatOptions(for: device)
    }

    private static func buildFormatOptions(for device: AVCaptureDevice) -> [VideoFormatOption] {
        struct Candidate {
            let option: VideoFormatOption
            let subTypePriority: Int
        }

        var bestByKey: [String: Candidate] = [:]

        for format in device.formats {
            let description = format.formatDescription
            guard CMFormatDescriptionGetMediaType(description) == kCMMediaType_Video else { continue }
            let dimensions = CMVideoFormatDescriptionGetDimensions(description)
            guard dimensions.width > 0, dimensions.height > 0 else { continue }

            guard let bestRange = format.videoSupportedFrameRateRanges.max(by: { $0.maxFrameRate < $1.maxFrameRate }),
                  bestRange.maxFrameRate > 0
            else {
                continue
            }

            let fps = bestRange.maxFrameRate
            let fpsLabel = formatFPS(fps)
            let subType = CMFormatDescriptionGetMediaSubType(description)
            let formatTag = MetalVideoRenderer.pixelFormatShortName(subType)
            let id = "\(dimensions.width)x\(dimensions.height)@\(fpsLabel)"
            let label = "\(dimensions.width) × \(dimensions.height) @ \(fpsLabel) fps (\(formatTag))"

            let option = VideoFormatOption(
                id: id,
                label: label,
                width: dimensions.width,
                height: dimensions.height,
                maxFPS: fps,
                minFrameDuration: bestRange.minFrameDuration,
                pixelFormat: subType,
                format: format
            )

            let priority = pixelFormatPriority(subType)

            if let existing = bestByKey[id] {
                if priority > existing.subTypePriority {
                    bestByKey[id] = Candidate(option: option, subTypePriority: priority)
                }
            } else {
                bestByKey[id] = Candidate(option: option, subTypePriority: priority)
            }
        }

        let sorted = bestByKey.values
            .map(\.option)
            .sorted { lhs, rhs in
                let lhsPixels = Int64(lhs.width) * Int64(lhs.height)
                let rhsPixels = Int64(rhs.width) * Int64(rhs.height)
                if lhsPixels != rhsPixels {
                    return lhsPixels > rhsPixels
                }
                if lhs.width != rhs.width {
                    return lhs.width > rhs.width
                }
                return lhs.maxFPS > rhs.maxFPS
            }

        return [.auto] + sorted
    }

    nonisolated private static func bestAutoFormat(from options: [VideoFormatOption]) -> VideoFormatOption? {
        let concrete = options.filter { $0.format != nil }
        guard !concrete.isEmpty else { return nil }

        let uncompressedHighFPS = concrete.filter {
            $0.maxFPS >= 59.0 && $0.pixelFormat != kCMVideoCodecType_JPEG_OpenDML
        }
        if let best = bestRankedFormat(in: uncompressedHighFPS) {
            return best
        }

        let anyHighFPS = concrete.filter { $0.maxFPS >= 59.0 }
        if let best = bestRankedFormat(in: anyHighFPS) {
            return best
        }

        return concrete.max { lhs, rhs in
            if abs(lhs.maxFPS - rhs.maxFPS) > 0.5 {
                return lhs.maxFPS < rhs.maxFPS
            }
            let lhsPixels = Int64(lhs.width) * Int64(lhs.height)
            let rhsPixels = Int64(rhs.width) * Int64(rhs.height)
            if lhsPixels != rhsPixels {
                return lhsPixels < rhsPixels
            }
            return pixelFormatPriority(lhs.pixelFormat) < pixelFormatPriority(rhs.pixelFormat)
        }
    }

    nonisolated private static func bestRankedFormat(in candidates: [VideoFormatOption]) -> VideoFormatOption? {
        candidates.max { lhs, rhs in
            let lhsPixels = Int64(lhs.width) * Int64(lhs.height)
            let rhsPixels = Int64(rhs.width) * Int64(rhs.height)
            if lhsPixels != rhsPixels {
                return lhsPixels < rhsPixels
            }
            if abs(lhs.maxFPS - rhs.maxFPS) > 0.5 {
                return lhs.maxFPS < rhs.maxFPS
            }
            return pixelFormatPriority(lhs.pixelFormat) < pixelFormatPriority(rhs.pixelFormat)
        }
    }

    private static func formatFPS(_ fps: Double) -> String {
        let rounded = fps.rounded()
        if abs(fps - rounded) < 0.05 {
            return "\(Int(rounded))"
        }
        return String(format: "%.2f", fps)
    }

    nonisolated private static func pixelFormatPriority(_ subType: FourCharCode) -> Int {
        switch subType {
        case kCVPixelFormatType_422YpCbCr8, kCVPixelFormatType_422YpCbCr8_yuvs:
            return 5
        case kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange, kCVPixelFormatType_420YpCbCr8BiPlanarFullRange:
            return 4
        case kCVPixelFormatType_32BGRA, kCVPixelFormatType_32ARGB:
            return 3
        case kCMVideoCodecType_JPEG_OpenDML:
            return 1
        default:
            return 2
        }
    }

    // MARK: - Session Configuration

    private func configureAudioPassthrough() {
        guard hasMicrophonePermission,
              let audioUID = selectedAudioInputUID,
              audioUID != Self.noAudioInputID
        else {
            audioPassthrough.stop()
            liveMetrics.audioLeftLevel = 0
            liveMetrics.audioRightLevel = 0
            return
        }

        if let pair = audioChannelPairs.first(where: { $0.id == selectedChannelPairID }) {
            audioPassthrough.setChannelPair(left: pair.leftChannel, right: pair.rightChannel)
        }
        audioPassthrough.start(
            inputDeviceUID: audioUID,
            outputDeviceUID: selectedAudioOutputUID,
            volume: volume,
            muted: isMuted,
            delayMs: audioDelayMs
        )
    }

    private func reconfigureSession() {
        guard hasCameraPermission else { return }

        let targetVideoUID = selectedVideoDeviceUID
        let explicitOption = formatOptions.first(where: { $0.id == selectedFormatID })
        let allOptions = formatOptions
        let captureSession = session
        let renderer = videoRenderer
        let captureQueue = videoCaptureQueue
        let deviceBox = lockedDeviceBox

        statusMessage = "Starting capture..."
        configureAudioPassthrough()

        sessionQueue.async { [weak self] in
            if captureSession.isRunning {
                captureSession.stopRunning()
            }
            deviceBox.unlockIfNeeded()

            let videoDevice = targetVideoUID.flatMap { uid in
                Self.discoverVideoDevices().first(where: { $0.uniqueID == uid })
            }

            let chosenOption: VideoFormatOption?
            if let explicitOption, explicitOption.format != nil {
                chosenOption = explicitOption
            } else {
                chosenOption = Self.bestAutoFormat(from: allOptions)
            }

            var configErrors: [String] = []
            var videoAdded = false

            captureSession.beginConfiguration()

            for input in captureSession.inputs {
                captureSession.removeInput(input)
            }
            for output in captureSession.outputs {
                captureSession.removeOutput(output)
            }

            if let videoDevice {
                do {
                    if chosenOption?.format == nil,
                       captureSession.canSetSessionPreset(.high)
                    {
                        captureSession.sessionPreset = .high
                    }

                    let videoInput = try AVCaptureDeviceInput(device: videoDevice)
                    if captureSession.canAddInput(videoInput) {
                        captureSession.addInput(videoInput)

                        let videoOutput = AVCaptureVideoDataOutput()
                        videoOutput.alwaysDiscardsLateVideoFrames = true

                        let supportedTypes = Set(videoOutput.availableVideoPixelFormatTypes)
                        let zeroCopyFormats: [OSType] = [
                            kCVPixelFormatType_422YpCbCr8,
                            kCVPixelFormatType_422YpCbCr8_yuvs,
                            kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
                            kCVPixelFormatType_420YpCbCr8BiPlanarFullRange,
                            kCVPixelFormatType_32BGRA,
                        ]

                        let chosenPixelFormat: OSType?
                        if let nativeSubType = chosenOption?.pixelFormat,
                           zeroCopyFormats.contains(nativeSubType),
                           supportedTypes.contains(nativeSubType)
                        {
                            chosenPixelFormat = nativeSubType
                        } else {
                            let fallbackOrder: [OSType] = [
                                kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
                                kCVPixelFormatType_420YpCbCr8BiPlanarFullRange,
                                kCVPixelFormatType_32BGRA,
                            ]
                            chosenPixelFormat = fallbackOrder.first { supportedTypes.contains($0) }
                        }

                        if let chosenPixelFormat {
                            videoOutput.videoSettings = [
                                kCVPixelBufferPixelFormatTypeKey as String: chosenPixelFormat
                            ]
                        }
                        videoOutput.setSampleBufferDelegate(renderer, queue: captureQueue)

                        if captureSession.canAddOutput(videoOutput) {
                            captureSession.addOutput(videoOutput)
                            videoAdded = true

                            if let chosenFormat = chosenOption?.format {
                                try videoDevice.lockForConfiguration()
                                videoDevice.activeFormat = chosenFormat
                                if let minDuration = chosenOption?.minFrameDuration,
                                   CMTIME_IS_NUMERIC(minDuration)
                                {
                                    videoDevice.activeVideoMinFrameDuration = minDuration
                                    videoDevice.activeVideoMaxFrameDuration = minDuration
                                }
                                deviceBox.device = videoDevice
                            }
                        } else {
                            configErrors.append("Could not attach video output for \(videoDevice.localizedName).")
                        }
                    } else {
                        configErrors.append("Could not attach video input for \(videoDevice.localizedName).")
                    }
                } catch {
                    deviceBox.unlockIfNeeded()
                    configErrors.append("Video setup failed: \(error.localizedDescription)")
                }
            }

            captureSession.commitConfiguration()

            if videoAdded {
                captureSession.startRunning()
                if !captureSession.isRunning {
                    deviceBox.unlockIfNeeded()
                }
            } else {
                deviceBox.unlockIfNeeded()
                renderer.clear()
            }

            let sessionRunning = captureSession.isRunning
            let statusText: String
            if videoAdded {
                statusText = "Capturing \(videoDevice?.localizedName ?? "Video")"
            } else {
                statusText = "No video capture device detected. Connect a capture card or select a camera."
            }

            let errorText = configErrors.isEmpty ? nil : configErrors.joined(separator: " ")

            Task { @MainActor [weak self] in
                guard let self else { return }
                self.currentVideoDevice = videoDevice
                self.hasActiveVideo = videoAdded
                self.isRunning = sessionRunning
                self.statusMessage = statusText
                if !videoAdded {
                    self.liveMetrics.videoStatsText = ""
                }
                if let errorText {
                    self.errorMessage = errorText
                } else if self.hasMicrophonePermission {
                    self.errorMessage = nil
                }
            }
        }
    }
}
