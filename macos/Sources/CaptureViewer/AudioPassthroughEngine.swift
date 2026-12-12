@preconcurrency import AVFoundation
import AudioToolbox
import CoreAudio
import Foundation
import os

/// Real-time-safe stereo Float32 ring buffer with configurable delay, startup priming, and drift/underrun protection.
final class StereoAudioRingBuffer: @unchecked Sendable {
    private let capacity: Int
    private let lockPtr: UnsafeMutablePointer<os_unfair_lock>
    private let leftBuffer: UnsafeMutablePointer<Float>
    private let rightBuffer: UnsafeMutablePointer<Float>

    private var readIndex: Int = 0
    private var writeIndex: Int = 0
    private var availableFrames: Int = 0
    private var isPrimed: Bool = false
    private var currentSampleRate: Double = 48_000
    private var delayMs: Double = 0
    private var primeFrames: Int = 1200
    private var maxBufferedFrames: Int = 3840
    private var fadeInRemaining: Int = 0

    init(capacity: Int = 32_768) {
        self.capacity = capacity
        self.lockPtr = .allocate(capacity: 1)
        self.lockPtr.initialize(to: os_unfair_lock())
        self.leftBuffer = .allocate(capacity: capacity)
        self.rightBuffer = .allocate(capacity: capacity)
        self.leftBuffer.initialize(repeating: 0, count: capacity)
        self.rightBuffer.initialize(repeating: 0, count: capacity)
    }

    deinit {
        leftBuffer.deinitialize(count: capacity)
        leftBuffer.deallocate()
        rightBuffer.deinitialize(count: capacity)
        rightBuffer.deallocate()
        lockPtr.deinitialize(count: 1)
        lockPtr.deallocate()
    }

    func configure(sampleRate: Double, delayMs: Double) {
        let safeRate = max(8_000, sampleRate)
        os_unfair_lock_lock(lockPtr)
        currentSampleRate = safeRate
        self.delayMs = min(max(delayMs, 0), 250)
        readIndex = 0
        writeIndex = 0
        availableFrames = 0
        isPrimed = false
        fadeInRemaining = 0
        recalculateThresholds()
        os_unfair_lock_unlock(lockPtr)
    }

    func setDelayMs(_ newDelayMs: Double) {
        os_unfair_lock_lock(lockPtr)
        delayMs = min(max(newDelayMs, 0), 250)
        recalculateThresholds()
        if availableFrames > maxBufferedFrames {
            let framesToDrop = availableFrames - primeFrames
            if framesToDrop > 0 {
                readIndex = (readIndex + framesToDrop) % capacity
                availableFrames -= framesToDrop
                fadeInRemaining = 64
            }
        }
        os_unfair_lock_unlock(lockPtr)
    }

    private func recalculateThresholds() {
        let targetMs = 25.0 + delayMs
        primeFrames = max(256, min(capacity - 4096, Int((currentSampleRate * (targetMs / 1000.0)).rounded())))
        maxBufferedFrames = max(
            primeFrames + Int((currentSampleRate * 0.055).rounded()),
            min(capacity - 1024, primeFrames + 2400)
        )
    }

    func reset() {
        os_unfair_lock_lock(lockPtr)
        readIndex = 0
        writeIndex = 0
        availableFrames = 0
        isPrimed = false
        fadeInRemaining = 0
        os_unfair_lock_unlock(lockPtr)
    }

    func write(left: UnsafePointer<Float>, right: UnsafePointer<Float>, frameCount: Int) {
        guard frameCount > 0 else { return }

        os_unfair_lock_lock(lockPtr)
        defer { os_unfair_lock_unlock(lockPtr) }

        var srcOffset = 0
        var framesToWrite = frameCount
        if framesToWrite >= capacity {
            srcOffset = framesToWrite - (capacity - 1)
            framesToWrite = capacity - 1
        }

        if availableFrames + framesToWrite > maxBufferedFrames {
            let targetAfterWrite = max(primeFrames, framesToWrite)
            let desiredOldFrames = max(0, targetAfterWrite - framesToWrite)
            let framesToDrop = max(0, availableFrames - desiredOldFrames)
            if framesToDrop > 0 {
                readIndex = (readIndex + framesToDrop) % capacity
                availableFrames -= framesToDrop
                fadeInRemaining = 64
            }
        }

        if availableFrames + framesToWrite > capacity {
            let overflow = (availableFrames + framesToWrite) - capacity
            readIndex = (readIndex + overflow) % capacity
            availableFrames -= overflow
            fadeInRemaining = 64
        }

        let firstChunk = min(framesToWrite, capacity - writeIndex)
        leftBuffer.advanced(by: writeIndex).update(from: left.advanced(by: srcOffset), count: firstChunk)
        rightBuffer.advanced(by: writeIndex).update(from: right.advanced(by: srcOffset), count: firstChunk)

        let remaining = framesToWrite - firstChunk
        if remaining > 0 {
            leftBuffer.update(from: left.advanced(by: srcOffset + firstChunk), count: remaining)
            rightBuffer.update(from: right.advanced(by: srcOffset + firstChunk), count: remaining)
        }

        writeIndex = (writeIndex + framesToWrite) % capacity
        availableFrames += framesToWrite

        if !isPrimed && availableFrames >= primeFrames {
            isPrimed = true
            fadeInRemaining = 64
        }
    }

    func read(left: UnsafeMutablePointer<Float>, right: UnsafeMutablePointer<Float>, frameCount: Int) {
        guard frameCount > 0 else { return }

        os_unfair_lock_lock(lockPtr)
        defer { os_unfair_lock_unlock(lockPtr) }

        guard isPrimed else {
            left.initialize(repeating: 0, count: frameCount)
            right.initialize(repeating: 0, count: frameCount)
            return
        }

        if availableFrames < frameCount {
            let available = availableFrames
            if available > 0 {
                copyOut(left: left, right: right, count: available)
            }
            if frameCount > available {
                left.advanced(by: available).initialize(repeating: 0, count: frameCount - available)
                right.advanced(by: available).initialize(repeating: 0, count: frameCount - available)
            }
            availableFrames = 0
            readIndex = writeIndex
            isPrimed = false
            fadeInRemaining = 0
            return
        }

        copyOut(left: left, right: right, count: frameCount)
        availableFrames -= frameCount

        if fadeInRemaining > 0 {
            let fadeCount = min(frameCount, fadeInRemaining)
            let totalFade = 64
            let startStep = totalFade - fadeInRemaining
            for i in 0..<fadeCount {
                let gain = Float(startStep + i + 1) / Float(totalFade)
                left[i] *= gain
                right[i] *= gain
            }
            fadeInRemaining -= fadeCount
        }
    }

    private func copyOut(left: UnsafeMutablePointer<Float>, right: UnsafeMutablePointer<Float>, count: Int) {
        let firstChunk = min(count, capacity - readIndex)
        left.update(from: leftBuffer.advanced(by: readIndex), count: firstChunk)
        right.update(from: rightBuffer.advanced(by: readIndex), count: firstChunk)

        let remaining = count - firstChunk
        if remaining > 0 {
            left.advanced(by: firstChunk).update(from: leftBuffer, count: remaining)
            right.advanced(by: firstChunk).update(from: rightBuffer, count: remaining)
        }

        readIndex = (readIndex + count) % capacity
    }
}

/// Captures all native channels from a CoreAudio input device via AUHAL, isolates the
/// chosen stereo channel pair, and plays it through an output-only AVAudioEngine.
final class AudioPassthroughEngine: @unchecked Sendable {
    var onLevelsUpdate: (@Sendable (Float, Float) -> Void)?
    var onError: (@Sendable (String?) -> Void)?

    private let ringBuffer = StereoAudioRingBuffer()
    private let stateLock: UnsafeMutablePointer<os_unfair_lock>
    private let engineQueue = DispatchQueue(label: "com.derricktreul.CaptureViewer.audioPassthroughEngine")

    // Protected by stateLock
    private var leftChannelIndex: Int = 0
    private var rightChannelIndex: Int = 1

    // Accessed only on AUHAL input callback thread
    private var inputChannelCount: Int = 0
    private var inputABLStorage: UnsafeMutableRawPointer?
    private var inputABLStorageSize: Int = 0
    private var inputChannelStorage: [UnsafeMutablePointer<Float>] = []
    private var inputChannelCapacity: Int = 0
    private var lastLevelReportTime: CFAbsoluteTime = 0
    private var pendingPeakL: Float = 0
    private var pendingPeakR: Float = 0

    // Accessed only on engineQueue
    private var inputAudioUnit: AudioUnit?
    private var outputEngine: AVAudioEngine?
    private var inputDeviceUID: String?
    private var outputDeviceUID: String?
    private var volume: Float = 1.0
    private var isMuted: Bool = false
    private var delayMs: Double = 0
    private var engineSampleRate: Double = 0
    private var isActive: Bool = false

    init() {
        self.stateLock = .allocate(capacity: 1)
        self.stateLock.initialize(to: os_unfair_lock())
    }

    deinit {
        teardownInputUnit()
        if let inputABLStorage {
            inputABLStorage.deallocate()
        }
        for ptr in inputChannelStorage {
            ptr.deallocate()
        }
        stateLock.deinitialize(count: 1)
        stateLock.deallocate()
    }

    func setChannelPair(left: Int, right: Int) {
        os_unfair_lock_lock(stateLock)
        leftChannelIndex = max(0, left)
        rightChannelIndex = max(0, right)
        os_unfair_lock_unlock(stateLock)
    }

    func setDelayMs(_ newDelayMs: Double) {
        let clamped = min(max(newDelayMs, 0), 250)
        ringBuffer.setDelayMs(clamped)
        engineQueue.async { [weak self] in
            self?.delayMs = clamped
        }
    }

    func setOutputDevice(uid: String?) {
        engineQueue.async { [weak self] in
            guard let self else { return }
            guard self.outputDeviceUID != uid else { return }
            self.outputDeviceUID = uid
            if self.isActive, self.engineSampleRate > 0 {
                self.rebuildOutputEngine(sampleRate: self.engineSampleRate)
            }
        }
    }

    func setVolume(_ volume: Float, muted: Bool) {
        let clamped = min(max(volume, 0), 1)
        engineQueue.async { [weak self] in
            guard let self else { return }
            self.volume = clamped
            self.isMuted = muted
            self.outputEngine?.mainMixerNode.outputVolume = muted ? 0.0 : clamped
        }
    }

    func handleDefaultOutputChanged() {
        engineQueue.async { [weak self] in
            guard let self else { return }
            if self.isActive, self.outputDeviceUID == nil, self.engineSampleRate > 0 {
                self.rebuildOutputEngine(sampleRate: self.engineSampleRate)
            }
        }
    }

    func start(
        inputDeviceUID: String,
        outputDeviceUID: String?,
        volume: Float,
        muted: Bool,
        delayMs: Double
    ) {
        let clampedVol = min(max(volume, 0), 1)
        let clampedDelay = min(max(delayMs, 0), 250)
        engineQueue.async { [weak self] in
            guard let self else { return }
            self.inputDeviceUID = inputDeviceUID
            self.outputDeviceUID = outputDeviceUID
            self.volume = clampedVol
            self.isMuted = muted
            self.delayMs = clampedDelay
            self.isActive = true
            self.startInputAndOutput()
        }
    }

    func stop() {
        engineQueue.async { [weak self] in
            guard let self else { return }
            self.isActive = false
            self.engineSampleRate = 0
            self.teardownInputUnit()
            self.teardownOutputEngine()
            self.ringBuffer.reset()
        }
        onLevelsUpdate?(0, 0)
    }

    // MARK: - AUHAL Input Setup (engineQueue)

    private func teardownInputUnit() {
        if let unit = inputAudioUnit {
            AudioOutputUnitStop(unit)
            AudioUnitUninitialize(unit)
            AudioComponentInstanceDispose(unit)
            inputAudioUnit = nil
        }
    }

    private func startInputAndOutput() {
        teardownInputUnit()
        teardownOutputEngine()

        guard let inputUID = inputDeviceUID,
              let inputDeviceID = AudioOutputManager.deviceID(forUID: inputUID)
        else {
            onError?("Selected audio input device is unavailable.")
            return
        }

        var desc = AudioComponentDescription(
            componentType: kAudioUnitType_Output,
            componentSubType: kAudioUnitSubType_HALOutput,
            componentManufacturer: kAudioUnitManufacturer_Apple,
            componentFlags: 0,
            componentFlagsMask: 0
        )

        guard let component = AudioComponentFindNext(nil, &desc) else {
            onError?("Could not find CoreAudio HAL component.")
            return
        }

        var unit: AudioUnit?
        let newStatus = AudioComponentInstanceNew(component, &unit)
        guard newStatus == noErr, let unit else {
            onError?("Could not create CoreAudio input unit (OSStatus \(newStatus)).")
            return
        }

        var enableInput: UInt32 = 1
        var disableOutput: UInt32 = 0
        AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_EnableIO,
            kAudioUnitScope_Input,
            1,
            &enableInput,
            UInt32(MemoryLayout<UInt32>.size)
        )
        AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_EnableIO,
            kAudioUnitScope_Output,
            0,
            &disableOutput,
            UInt32(MemoryLayout<UInt32>.size)
        )

        var deviceID = inputDeviceID
        let devStatus = AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_CurrentDevice,
            kAudioUnitScope_Global,
            0,
            &deviceID,
            UInt32(MemoryLayout<AudioDeviceID>.size)
        )
        guard devStatus == noErr else {
            AudioComponentInstanceDispose(unit)
            onError?("Could not bind audio input device (OSStatus \(devStatus)).")
            return
        }

        var deviceFormat = AudioStreamBasicDescription()
        var formatSize = UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
        let getFmtStatus = AudioUnitGetProperty(
            unit,
            kAudioUnitProperty_StreamFormat,
            kAudioUnitScope_Input,
            1,
            &deviceFormat,
            &formatSize
        )
        guard getFmtStatus == noErr, deviceFormat.mChannelsPerFrame > 0 else {
            AudioComponentInstanceDispose(unit)
            onError?("Could not read audio input format (OSStatus \(getFmtStatus)).")
            return
        }

        let sampleRate = deviceFormat.mSampleRate > 0 ? deviceFormat.mSampleRate : 48_000
        let channels = Int(deviceFormat.mChannelsPerFrame)

        var clientFormat = AudioStreamBasicDescription(
            mSampleRate: sampleRate,
            mFormatID: kAudioFormatLinearPCM,
            mFormatFlags: kAudioFormatFlagIsFloat | kAudioFormatFlagIsPacked | kAudioFormatFlagIsNonInterleaved,
            mBytesPerPacket: 4,
            mFramesPerPacket: 1,
            mBytesPerFrame: 4,
            mChannelsPerFrame: UInt32(channels),
            mBitsPerChannel: 32,
            mReserved: 0
        )

        let setFmtStatus = AudioUnitSetProperty(
            unit,
            kAudioUnitProperty_StreamFormat,
            kAudioUnitScope_Output,
            1,
            &clientFormat,
            UInt32(MemoryLayout<AudioStreamBasicDescription>.size)
        )
        guard setFmtStatus == noErr else {
            AudioComponentInstanceDispose(unit)
            onError?("Could not configure Float32 audio stream (OSStatus \(setFmtStatus)).")
            return
        }

        prepareInputBuffers(channelCount: channels, maxFrames: 4096)
        ringBuffer.configure(sampleRate: sampleRate, delayMs: delayMs)
        engineSampleRate = sampleRate

        var callbackStruct = AURenderCallbackStruct(
            inputProc: Self.inputRenderCallback,
            inputProcRefCon: Unmanaged.passUnretained(self).toOpaque()
        )
        let cbStatus = AudioUnitSetProperty(
            unit,
            kAudioOutputUnitProperty_SetInputCallback,
            kAudioUnitScope_Global,
            0,
            &callbackStruct,
            UInt32(MemoryLayout<AURenderCallbackStruct>.size)
        )
        guard cbStatus == noErr else {
            AudioComponentInstanceDispose(unit)
            onError?("Could not set audio input callback (OSStatus \(cbStatus)).")
            return
        }

        let initStatus = AudioUnitInitialize(unit)
        guard initStatus == noErr else {
            AudioComponentInstanceDispose(unit)
            onError?("Could not initialize audio input unit (OSStatus \(initStatus)).")
            return
        }

        inputAudioUnit = unit
        rebuildOutputEngine(sampleRate: sampleRate)

        let startStatus = AudioOutputUnitStart(unit)
        if startStatus != noErr {
            teardownInputUnit()
            onError?("Could not start audio input unit (OSStatus \(startStatus)).")
        }
    }

    private func prepareInputBuffers(channelCount: Int, maxFrames: Int) {
        if let inputABLStorage {
            inputABLStorage.deallocate()
            self.inputABLStorage = nil
        }
        for ptr in inputChannelStorage {
            ptr.deallocate()
        }
        inputChannelStorage.removeAll()

        inputChannelCount = channelCount
        inputChannelCapacity = maxFrames

        let ablBytes = MemoryLayout<AudioBufferList>.size + max(0, channelCount - 1) * MemoryLayout<AudioBuffer>.size
        inputABLStorage = UnsafeMutableRawPointer.allocate(
            byteCount: ablBytes,
            alignment: MemoryLayout<AudioBufferList>.alignment
        )

        for _ in 0..<channelCount {
            let ptr = UnsafeMutablePointer<Float>.allocate(capacity: maxFrames)
            ptr.initialize(repeating: 0, count: maxFrames)
            inputChannelStorage.append(ptr)
        }
    }

    private static let inputRenderCallback: AURenderCallback = {
        inRefCon, ioActionFlags, inTimeStamp, inBusNumber, inNumberFrames, _ -> OSStatus in
        let engine = Unmanaged<AudioPassthroughEngine>.fromOpaque(inRefCon).takeUnretainedValue()
        return engine.handleInputRender(
            ioActionFlags: ioActionFlags,
            inTimeStamp: inTimeStamp,
            inBusNumber: inBusNumber,
            inNumberFrames: inNumberFrames
        )
    }

    private func handleInputRender(
        ioActionFlags: UnsafeMutablePointer<AudioUnitRenderActionFlags>,
        inTimeStamp: UnsafePointer<AudioTimeStamp>,
        inBusNumber: UInt32,
        inNumberFrames: UInt32
    ) -> OSStatus {
        guard let unit = inputAudioUnit,
              let ablRaw = inputABLStorage,
              inputChannelCount > 0
        else {
            return noErr
        }

        let frames = Int(inNumberFrames)
        if frames > inputChannelCapacity {
            prepareInputBuffers(channelCount: inputChannelCount, maxFrames: frames)
        }

        let ablPtr = ablRaw.assumingMemoryBound(to: AudioBufferList.self)
        let abl = UnsafeMutableAudioBufferListPointer(ablPtr)
        ablPtr.pointee.mNumberBuffers = UInt32(inputChannelCount)

        let byteSize = UInt32(frames * MemoryLayout<Float>.size)
        for ch in 0..<inputChannelCount {
            abl[ch] = AudioBuffer(
                mNumberChannels: 1,
                mDataByteSize: byteSize,
                mData: UnsafeMutableRawPointer(inputChannelStorage[ch])
            )
        }

        let status = AudioUnitRender(unit, ioActionFlags, inTimeStamp, inBusNumber, inNumberFrames, ablPtr)
        guard status == noErr else { return status }

        os_unfair_lock_lock(stateLock)
        let reqLeft = leftChannelIndex
        let reqRight = rightChannelIndex
        os_unfair_lock_unlock(stateLock)

        let leftIdx = min(max(0, reqLeft), inputChannelCount - 1)
        let rightIdx = min(max(0, reqRight), inputChannelCount - 1)

        let leftSrc = inputChannelStorage[leftIdx]
        let rightSrc = inputChannelStorage[rightIdx]

        ringBuffer.write(left: leftSrc, right: rightSrc, frameCount: frames)

        var peakL: Float = 0
        var peakR: Float = 0
        for i in 0..<frames {
            let l = abs(leftSrc[i])
            let r = abs(rightSrc[i])
            if l > peakL { peakL = l }
            if r > peakR { peakR = r }
        }

        pendingPeakL = max(pendingPeakL, peakL)
        pendingPeakR = max(pendingPeakR, peakR)

        let now = CFAbsoluteTimeGetCurrent()
        if now - lastLevelReportTime >= 0.05 {
            lastLevelReportTime = now
            let reportL = min(max(pendingPeakL, 0), 1)
            let reportR = min(max(pendingPeakR, 0), 1)
            pendingPeakL = 0
            pendingPeakR = 0
            onLevelsUpdate?(reportL, reportR)
        }

        return noErr
    }

    // MARK: - Output Engine Management (engineQueue)

    private func teardownOutputEngine() {
        if let engine = outputEngine {
            engine.stop()
            engine.reset()
            outputEngine = nil
        }
    }

    private func rebuildOutputEngine(sampleRate: Double) {
        teardownOutputEngine()

        let resolvedDeviceID: AudioDeviceID?
        if let uid = outputDeviceUID {
            resolvedDeviceID = AudioOutputManager.deviceID(forUID: uid) ?? AudioOutputManager.defaultOutputDeviceID()
        } else {
            resolvedDeviceID = AudioOutputManager.defaultOutputDeviceID()
        }

        guard let targetDeviceID = resolvedDeviceID else {
            onError?("No CoreAudio output device available.")
            return
        }

        let engine = AVAudioEngine()
        guard let outputAudioUnit = engine.outputNode.audioUnit else {
            onError?("Failed to access output audio unit.")
            return
        }

        var deviceID = targetDeviceID
        let propStatus = AudioUnitSetProperty(
            outputAudioUnit,
            kAudioOutputUnitProperty_CurrentDevice,
            kAudioUnitScope_Global,
            0,
            &deviceID,
            UInt32(MemoryLayout<AudioDeviceID>.size)
        )

        if propStatus != noErr {
            onError?("Could not set audio output device (OSStatus \(propStatus)).")
            return
        }

        guard let sourceFormat = AVAudioFormat(standardFormatWithSampleRate: sampleRate, channels: 2) else {
            onError?("Unsupported audio sample rate (\(sampleRate) Hz).")
            return
        }

        let buffer = ringBuffer
        let sourceNode = AVAudioSourceNode(format: sourceFormat) { _, _, frameCount, audioBufferList -> OSStatus in
            let abl = UnsafeMutableAudioBufferListPointer(audioBufferList)
            let count = Int(frameCount)
            guard abl.count >= 2,
                  let leftData = abl[0].mData?.assumingMemoryBound(to: Float.self),
                  let rightData = abl[1].mData?.assumingMemoryBound(to: Float.self)
            else {
                for audioBuf in abl {
                    if let data = audioBuf.mData {
                        memset(data, 0, Int(audioBuf.mDataByteSize))
                    }
                }
                return noErr
            }

            buffer.read(left: leftData, right: rightData, frameCount: count)
            return noErr
        }

        engine.attach(sourceNode)
        engine.connect(sourceNode, to: engine.mainMixerNode, format: sourceFormat)
        engine.mainMixerNode.outputVolume = isMuted ? 0.0 : volume
        engine.prepare()

        do {
            try engine.start()
            outputEngine = engine
            engineSampleRate = sampleRate
            onError?(nil)
        } catch {
            engine.stop()
            onError?("Audio output start failed: \(error.localizedDescription)")
        }
    }
}
