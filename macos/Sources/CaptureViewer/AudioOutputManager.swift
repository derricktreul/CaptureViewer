import CoreAudio
import Foundation

/// Represents a CoreAudio output device available for audio monitoring playback.
struct AudioOutputDevice: Identifiable, Hashable, Sendable {
    let id: AudioDeviceID
    let uid: String
    let name: String
}

/// Represents a selectable stereo pair (or mono fallback) of input channels on an audio device.
struct AudioChannelPair: Identifiable, Hashable, Sendable {
    let id: String
    let leftChannel: Int
    let rightChannel: Int
    let label: String
}

/// Enumerates CoreAudio devices, input channel pairs, and listens for hardware/default-output changes.
final class AudioOutputManager {
    typealias DevicesChangedHandler = ([AudioOutputDevice]) -> Void
    typealias DefaultOutputChangedHandler = () -> Void

    private let listenerQueue = DispatchQueue(label: "com.derricktreul.CaptureViewer.audioOutputDevices")
    private var devicesListenerBlock: AudioObjectPropertyListenerBlock?
    private var defaultOutputListenerBlock: AudioObjectPropertyListenerBlock?
    private var onChange: DevicesChangedHandler?
    private var onDefaultOutputChanged: DefaultOutputChangedHandler?

    deinit {
        stopListening()
    }

    /// Starts observing CoreAudio hardware device and default-output changes and immediately emits outputs.
    func startListening(
        onChange: @escaping DevicesChangedHandler,
        onDefaultOutputChanged: DefaultOutputChangedHandler? = nil
    ) {
        stopListening()
        self.onChange = onChange
        self.onDefaultOutputChanged = onDefaultOutputChanged

        var devicesAddress = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDevices,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )

        let devicesBlock: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            guard let self else { return }
            self.onChange?(Self.fetchOutputDevices())
        }

        if AudioObjectAddPropertyListenerBlock(
            AudioObjectID(kAudioObjectSystemObject),
            &devicesAddress,
            listenerQueue,
            devicesBlock
        ) == noErr {
            devicesListenerBlock = devicesBlock
        }

        var defaultOutputAddress = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )

        let defaultBlock: AudioObjectPropertyListenerBlock = { [weak self] _, _ in
            self?.onDefaultOutputChanged?()
        }

        if AudioObjectAddPropertyListenerBlock(
            AudioObjectID(kAudioObjectSystemObject),
            &defaultOutputAddress,
            listenerQueue,
            defaultBlock
        ) == noErr {
            defaultOutputListenerBlock = defaultBlock
        }

        onChange(Self.fetchOutputDevices())
    }

    /// Stops observing CoreAudio hardware device list and default-output changes.
    func stopListening() {
        if let block = devicesListenerBlock {
            var address = AudioObjectPropertyAddress(
                mSelector: kAudioHardwarePropertyDevices,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            AudioObjectRemovePropertyListenerBlock(
                AudioObjectID(kAudioObjectSystemObject),
                &address,
                listenerQueue,
                block
            )
            devicesListenerBlock = nil
        }

        if let block = defaultOutputListenerBlock {
            var address = AudioObjectPropertyAddress(
                mSelector: kAudioHardwarePropertyDefaultOutputDevice,
                mScope: kAudioObjectPropertyScopeGlobal,
                mElement: kAudioObjectPropertyElementMain
            )
            AudioObjectRemovePropertyListenerBlock(
                AudioObjectID(kAudioObjectSystemObject),
                &address,
                listenerQueue,
                block
            )
            defaultOutputListenerBlock = nil
        }

        onChange = nil
        onDefaultOutputChanged = nil
    }

    /// Queries CoreAudio for all devices with at least one output channel.
    static func fetchOutputDevices() -> [AudioOutputDevice] {
        fetchAllDeviceIDs().compactMap { deviceID in
            guard channelCount(for: deviceID, scope: kAudioObjectPropertyScopeOutput) > 0,
                  let uid = stringProperty(deviceID: deviceID, selector: kAudioDevicePropertyDeviceUID),
                  let name = stringProperty(deviceID: deviceID, selector: kAudioObjectPropertyName)
            else {
                return nil
            }
            return AudioOutputDevice(id: deviceID, uid: uid, name: name)
        }
        .sorted { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending }
    }

    /// Looks up the CoreAudio AudioDeviceID matching a device UID.
    static func deviceID(forUID uid: String) -> AudioDeviceID? {
        fetchAllDeviceIDs().first {
            stringProperty(deviceID: $0, selector: kAudioDevicePropertyDeviceUID) == uid
        }
    }

    /// Returns the current macOS system default output AudioDeviceID.
    static func defaultOutputDeviceID() -> AudioDeviceID? {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDefaultOutputDevice,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )
        var deviceID = AudioDeviceID(0)
        var dataSize = UInt32(MemoryLayout<AudioDeviceID>.size)
        let status = AudioObjectGetPropertyData(
            AudioObjectID(kAudioObjectSystemObject),
            &address,
            0,
            nil,
            &dataSize,
            &deviceID
        )
        guard status == noErr, deviceID != kAudioObjectUnknown else { return nil }
        return deviceID
    }

    /// Returns the total number of input channels reported by CoreAudio for the given device UID.
    static func inputChannelCount(forUID uid: String) -> Int {
        guard let deviceID = deviceID(forUID: uid) else { return 0 }
        return channelCount(for: deviceID, scope: kAudioObjectPropertyScopeInput)
    }

    /// Builds selectable stereo channel pairs (or mono fallback) for the given input device UID.
    static func inputChannelPairs(forUID uid: String) -> [AudioChannelPair] {
        guard let deviceID = deviceID(forUID: uid) else {
            return [AudioChannelPair(id: "0-1", leftChannel: 0, rightChannel: 1, label: "Ch 1–2")]
        }

        let count = channelCount(for: deviceID, scope: kAudioObjectPropertyScopeInput)
        guard count > 0 else {
            return [AudioChannelPair(id: "0-1", leftChannel: 0, rightChannel: 1, label: "Ch 1–2")]
        }

        if count == 1 {
            let name = customChannelName(deviceID: deviceID, channel: 0)
            let label = name.map { "Ch 1 (Mono – \($0))" } ?? "Ch 1 (Mono)"
            return [AudioChannelPair(id: "0-0", leftChannel: 0, rightChannel: 0, label: label)]
        }

        var pairs: [AudioChannelPair] = []
        var channel = 0
        while channel < count {
            if channel + 1 < count {
                let left = channel
                let right = channel + 1
                let leftName = customChannelName(deviceID: deviceID, channel: left)
                let rightName = customChannelName(deviceID: deviceID, channel: right)
                let base = "Ch \(left + 1)–\(right + 1)"
                let label: String
                if let leftName, let rightName {
                    label = "\(base) (\(leftName) / \(rightName))"
                } else if let leftName {
                    label = "\(base) (\(leftName))"
                } else if let rightName {
                    label = "\(base) (\(rightName))"
                } else {
                    label = base
                }
                pairs.append(
                    AudioChannelPair(
                        id: "\(left)-\(right)",
                        leftChannel: left,
                        rightChannel: right,
                        label: label
                    )
                )
                channel += 2
            } else {
                let mono = channel
                let name = customChannelName(deviceID: deviceID, channel: mono)
                let label = name.map { "Ch \(mono + 1) (Mono – \($0))" } ?? "Ch \(mono + 1) (Mono)"
                pairs.append(
                    AudioChannelPair(
                        id: "\(mono)-\(mono)",
                        leftChannel: mono,
                        rightChannel: mono,
                        label: label
                    )
                )
                channel += 1
            }
        }

        return pairs
    }

    private static func fetchAllDeviceIDs() -> [AudioDeviceID] {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioHardwarePropertyDevices,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )

        var dataSize: UInt32 = 0
        let systemObject = AudioObjectID(kAudioObjectSystemObject)
        guard AudioObjectGetPropertyDataSize(systemObject, &address, 0, nil, &dataSize) == noErr,
              dataSize > 0
        else {
            return []
        }

        let deviceCount = Int(dataSize) / MemoryLayout<AudioDeviceID>.size
        var deviceIDs = [AudioDeviceID](repeating: 0, count: deviceCount)
        guard AudioObjectGetPropertyData(systemObject, &address, 0, nil, &dataSize, &deviceIDs) == noErr else {
            return []
        }
        return deviceIDs
    }

    private static func channelCount(for deviceID: AudioDeviceID, scope: AudioObjectPropertyScope) -> Int {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioDevicePropertyStreamConfiguration,
            mScope: scope,
            mElement: kAudioObjectPropertyElementMain
        )

        var dataSize: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(deviceID, &address, 0, nil, &dataSize) == noErr,
              dataSize > 0
        else {
            return 0
        }

        let rawBuffer = UnsafeMutableRawPointer.allocate(
            byteCount: Int(dataSize),
            alignment: MemoryLayout<AudioBufferList>.alignment
        )
        defer { rawBuffer.deallocate() }

        guard AudioObjectGetPropertyData(deviceID, &address, 0, nil, &dataSize, rawBuffer) == noErr else {
            return 0
        }

        let bufferList = UnsafeMutableAudioBufferListPointer(
            rawBuffer.assumingMemoryBound(to: AudioBufferList.self)
        )
        return bufferList.reduce(0) { $0 + Int($1.mNumberChannels) }
    }

    private static func customChannelName(deviceID: AudioDeviceID, channel: Int) -> String? {
        var address = AudioObjectPropertyAddress(
            mSelector: kAudioObjectPropertyElementName,
            mScope: kAudioObjectPropertyScopeInput,
            mElement: AudioObjectPropertyElement(channel + 1)
        )

        guard AudioObjectHasProperty(deviceID, &address) else { return nil }

        var cfString: Unmanaged<CFString>?
        var dataSize = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        let status = AudioObjectGetPropertyData(deviceID, &address, 0, nil, &dataSize, &cfString)
        guard status == noErr, let cfString else { return nil }

        let raw = (cfString.takeRetainedValue() as String).trimmingCharacters(in: .whitespacesAndNewlines)
        guard !raw.isEmpty else { return nil }

        let oneBased = "\(channel + 1)"
        if raw == oneBased
            || raw.caseInsensitiveCompare("Channel \(oneBased)") == .orderedSame
            || raw.caseInsensitiveCompare("Input \(oneBased)") == .orderedSame
        {
            return nil
        }
        return raw
    }

    private static func stringProperty(
        deviceID: AudioDeviceID,
        selector: AudioObjectPropertySelector
    ) -> String? {
        var address = AudioObjectPropertyAddress(
            mSelector: selector,
            mScope: kAudioObjectPropertyScopeGlobal,
            mElement: kAudioObjectPropertyElementMain
        )

        var cfString: Unmanaged<CFString>?
        var dataSize = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        let status = AudioObjectGetPropertyData(deviceID, &address, 0, nil, &dataSize, &cfString)
        guard status == noErr, let cfString else { return nil }
        return cfString.takeRetainedValue() as String
    }
}
