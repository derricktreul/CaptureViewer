import AppKit
import SwiftUI

/// Shared UI state between menu bar commands and ContentView.
@MainActor
final class ViewerUIState: ObservableObject {
    @Published var isControlsPinned = false
    @Published var isFullscreen = false
    @Published var isSettingsOpen = false
}

/// Main live capture window with pure black canvas and auto-hiding floating controls.
struct ContentView: View {
    @ObservedObject var captureManager: CaptureManager
    @ObservedObject var uiState: ViewerUIState

    @State private var isOverlayVisible = true
    @State private var isHoveringControls = false
    @State private var isDraggingVolume = false
    @State private var isMouseInsideWindow = false
    @State private var lastHoverLocation: CGPoint?
    @State private var isAudioOutputHelpOpen = false
    @State private var hideWorkItem: DispatchWorkItem?

    private var shouldShowControls: Bool {
        !captureManager.hasActiveVideo
            || uiState.isControlsPinned
            || uiState.isSettingsOpen
            || isHoveringControls
            || isDraggingVolume
            || isOverlayVisible
    }

    var body: some View {
        ZStack {
            Color.black
                .ignoresSafeArea()

            if captureManager.hasActiveVideo {
                VideoPreviewView(
                    renderer: captureManager.videoRenderer,
                    fillScreen: captureManager.fillScreen,
                    onDoubleClick: toggleFullscreen
                )
                .ignoresSafeArea()
            } else {
                emptyStateView
            }

            VStack {
                Spacer()
                if shouldShowControls {
                    floatingControlBar
                        .transition(.opacity.combined(with: .move(edge: .bottom)))
                        .padding(.bottom, 24)
                }
            }
            .animation(.easeInOut(duration: 0.2), value: shouldShowControls)
        }
        .frame(minWidth: 640, minHeight: 360)
        .background(Color.black)
        .onContinuousHover { phase in
            switch phase {
            case .active(let location):
                isMouseInsideWindow = true
                if let prev = lastHoverLocation,
                   abs(location.x - prev.x) < 0.5 && abs(location.y - prev.y) < 0.5
                {
                    return
                }
                lastHoverLocation = location
                NSCursor.setHiddenUntilMouseMoves(false)
                revealOverlayTemporarily()
            case .ended:
                isMouseInsideWindow = false
                lastHoverLocation = nil
                NSCursor.setHiddenUntilMouseMoves(false)
                scheduleOverlayHide(delay: 0.6)
            }
        }
        .onAppear {
            revealOverlayTemporarily()
            updateFullscreenState()
        }
        .onDisappear {
            hideWorkItem?.cancel()
            NSCursor.setHiddenUntilMouseMoves(false)
        }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didResignActiveNotification)) { _ in
            NSCursor.setHiddenUntilMouseMoves(false)
        }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.didEnterFullScreenNotification)) { _ in
            uiState.isFullscreen = true
        }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.didExitFullScreenNotification)) { _ in
            uiState.isFullscreen = false
        }
        .onChange(of: uiState.isSettingsOpen) { _, open in
            if open {
                hideWorkItem?.cancel()
                isOverlayVisible = true
                NSCursor.setHiddenUntilMouseMoves(false)
            } else {
                isAudioOutputHelpOpen = false
                revealOverlayTemporarily()
            }
        }
        .onChange(of: uiState.isControlsPinned) { _, pinned in
            if pinned {
                hideWorkItem?.cancel()
                isOverlayVisible = true
                NSCursor.setHiddenUntilMouseMoves(false)
            } else {
                hideWorkItem?.cancel()
                isOverlayVisible = false
            }
        }
        .onChange(of: captureManager.hasActiveVideo) { _, active in
            if !active {
                NSCursor.setHiddenUntilMouseMoves(false)
            }
        }
    }

    // MARK: - Subviews

    private var emptyStateView: some View {
        VStack(spacing: 14) {
            Image(systemName: captureManager.hasCameraPermission ? "tv.slash" : "video.slash.fill")
                .font(.system(size: 44, weight: .light))
                .foregroundStyle(.secondary)

            Text(captureManager.statusMessage)
                .font(.headline)
                .foregroundStyle(.primary)
                .multilineTextAlignment(.center)

            if let error = captureManager.errorMessage {
                Text(error)
                    .font(.subheadline)
                    .foregroundStyle(.orange)
                    .multilineTextAlignment(.center)
                    .frame(maxWidth: 460)
            }

            HStack(spacing: 12) {
                if !captureManager.hasCameraPermission {
                    Button("Open Camera Privacy Settings") {
                        openPrivacySettings(anchor: "Privacy_Camera")
                    }
                    .buttonStyle(.borderedProminent)
                } else {
                    Button {
                        captureManager.refreshDevices()
                    } label: {
                        Label("Refresh Devices", systemImage: "arrow.clockwise")
                    }
                    .buttonStyle(.borderedProminent)
                }

                Button {
                    uiState.isSettingsOpen.toggle()
                } label: {
                    Label("Settings", systemImage: "gearshape")
                }
                .buttonStyle(.bordered)
            }
            .padding(.top, 4)
        }
        .padding(32)
    }

    private var floatingControlBar: some View {
        HStack(spacing: 14) {
            Button {
                captureManager.toggleMute()
            } label: {
                Image(systemName: muteIconName)
                    .font(.system(size: 15, weight: .medium))
                    .frame(width: 24, height: 24)
            }
            .buttonStyle(.plain)
            .foregroundStyle(captureManager.isMuted ? .red : .primary)
            .help(captureManager.isMuted ? "Unmute Audio (⌘M)" : "Mute Audio (⌘M)")

            Slider(
                value: Binding(
                    get: { Double(captureManager.isMuted ? 0 : captureManager.volume) },
                    set: { captureManager.setVolume(Float($0)) }
                ),
                in: 0...1,
                onEditingChanged: { editing in
                    isDraggingVolume = editing
                    if !editing {
                        revealOverlayTemporarily()
                    }
                }
            )
            .frame(width: 110)
            .help("Monitoring Volume")

            Divider()
                .frame(height: 18)

            Button {
                captureManager.toggleFillScreen()
            } label: {
                HStack(spacing: 5) {
                    Image(systemName: captureManager.fillScreen ? "rectangle.arrowtriangle.2.inward" : "aspectratio")
                        .font(.system(size: 14, weight: .medium))
                    Text(captureManager.fillScreen ? "Fill" : "Fit")
                        .font(.system(size: 12, weight: .medium))
                }
                .padding(.horizontal, 6)
                .padding(.vertical, 4)
            }
            .buttonStyle(.plain)
            .help(captureManager.fillScreen ? "Switch to Aspect Fit" : "Switch to Aspect Fill")

            Button(action: toggleFullscreen) {
                Image(systemName: uiState.isFullscreen
                    ? "arrow.down.right.and.arrow.up.left"
                    : "arrow.up.left.and.arrow.down.right")
                    .font(.system(size: 14, weight: .medium))
                    .frame(width: 24, height: 24)
            }
            .buttonStyle(.plain)
            .help(uiState.isFullscreen ? "Exit Fullscreen (⌘F)" : "Enter Fullscreen (⌘F)")

            Button {
                uiState.isControlsPinned.toggle()
            } label: {
                Image(systemName: uiState.isControlsPinned ? "pin.fill" : "pin")
                    .font(.system(size: 13, weight: .medium))
                    .frame(width: 24, height: 24)
            }
            .buttonStyle(.plain)
            .foregroundStyle(uiState.isControlsPinned ? Color.accentColor : .secondary)
            .help("Pin/Hide Controls (H)")

            Button {
                uiState.isSettingsOpen.toggle()
            } label: {
                Image(systemName: "gearshape.fill")
                    .font(.system(size: 14, weight: .medium))
                    .frame(width: 24, height: 24)
            }
            .buttonStyle(.plain)
            .help("Capture & Audio Settings")
            .popover(isPresented: $uiState.isSettingsOpen, arrowEdge: .top) {
                settingsPopover
            }
        }
        .padding(.horizontal, 16)
        .padding(.vertical, 10)
        .background(.ultraThinMaterial, in: Capsule())
        .overlay(
            Capsule()
                .strokeBorder(.white.opacity(0.14), lineWidth: 1)
        )
        .shadow(color: .black.opacity(0.45), radius: 14, y: 6)
        .onHover { hovering in
            isHoveringControls = hovering
            if hovering {
                hideWorkItem?.cancel()
                NSCursor.setHiddenUntilMouseMoves(false)
            } else {
                revealOverlayTemporarily()
            }
        }
    }

    private var settingsPopover: some View {
        VStack(alignment: .leading, spacing: 14) {
            HStack {
                Text("Capture Settings")
                    .font(.headline)
                Spacer()
                Button {
                    captureManager.refreshDevices()
                } label: {
                    Label("Refresh", systemImage: "arrow.clockwise")
                        .font(.caption)
                }
                .buttonStyle(.bordered)
                .controlSize(.small)
                .help("Refresh Devices (⌘R)")
            }

            Divider()

            VStack(alignment: .leading, spacing: 10) {
                pickerRow(title: "Video Source") {
                    Picker("Video Source", selection: videoDeviceBinding) {
                        if captureManager.videoDevices.isEmpty {
                            Text("No Video Devices Found").tag("")
                        } else {
                            ForEach(captureManager.videoDevices) { device in
                                Text(device.name).tag(device.id)
                            }
                        }
                    }
                    .labelsHidden()
                    .disabled(captureManager.videoDevices.isEmpty)
                }

                pickerRow(title: "Resolution & FPS") {
                    VStack(alignment: .leading, spacing: 4) {
                        Picker("Resolution & FPS", selection: formatBinding) {
                            ForEach(captureManager.formatOptions) { option in
                                Text(option.label).tag(option.id)
                            }
                        }
                        .labelsHidden()
                        .disabled(captureManager.videoDevices.isEmpty)

                        VideoStatsView(
                            metrics: captureManager.liveMetrics,
                            isActive: captureManager.hasActiveVideo
                        )
                    }
                }

                pickerRow(title: "Audio Input") {
                    Picker("Audio Input", selection: audioInputBinding) {
                        Text("None (Video Only)").tag(CaptureManager.noAudioInputID)
                        ForEach(captureManager.audioInputDevices) { device in
                            Text(device.name).tag(device.id)
                        }
                    }
                    .labelsHidden()
                    .disabled(!captureManager.hasMicrophonePermission)
                }

                pickerRow(title: "Audio Channels") {
                    VStack(alignment: .leading, spacing: 6) {
                        Picker("Audio Channels", selection: channelPairBinding) {
                            if captureManager.audioChannelPairs.isEmpty {
                                Text("Unavailable").tag("0-1")
                            } else {
                                ForEach(captureManager.audioChannelPairs) { pair in
                                    Text(pair.label).tag(pair.id)
                                }
                            }
                        }
                        .labelsHidden()
                        .disabled(!captureManager.hasMicrophonePermission || captureManager.audioChannelPairs.isEmpty)

                        AudioLevelMeterView(
                            metrics: captureManager.liveMetrics,
                            isActive: captureManager.hasMicrophonePermission && !captureManager.audioChannelPairs.isEmpty
                        )
                    }
                }

                VStack(alignment: .leading, spacing: 4) {
                    HStack(spacing: 5) {
                        Text("Audio Output")
                            .font(.caption)
                            .foregroundStyle(.secondary)

                        Button {
                            isAudioOutputHelpOpen.toggle()
                        } label: {
                            Image(systemName: "questionmark.circle")
                                .font(.caption)
                                .foregroundStyle(.secondary)
                        }
                        .buttonStyle(.plain)
                        .help("Discord streaming instructions")
                        .popover(isPresented: $isAudioOutputHelpOpen, arrowEdge: .trailing) {
                            audioOutputHelpPopover
                        }
                    }

                    Picker("Audio Output", selection: audioOutputBinding) {
                        Text("System Default").tag("")
                        if !captureManager.audioOutputDevices.isEmpty {
                            Divider()
                            ForEach(captureManager.audioOutputDevices) { device in
                                Text(outputLabel(for: device)).tag(device.uid)
                            }
                        }
                    }
                    .labelsHidden()
                    .frame(maxWidth: .infinity, alignment: .leading)
                }

                silentOutputSection

                pickerRow(title: "Audio Delay (\(Int(captureManager.audioDelayMs)) ms)") {
                    Slider(
                        value: Binding(
                            get: { captureManager.audioDelayMs },
                            set: { captureManager.setAudioDelayMs($0) }
                        ),
                        in: 0...250,
                        step: 5
                    )
                    .disabled(!captureManager.hasMicrophonePermission || captureManager.audioChannelPairs.isEmpty)
                }
            }

            if !captureManager.hasMicrophonePermission {
                HStack(spacing: 8) {
                    Image(systemName: "mic.slash.fill")
                        .foregroundStyle(.orange)
                    Text("Microphone access is off.")
                        .font(.caption)
                        .foregroundStyle(.secondary)
                    Spacer()
                    Button("Allow") {
                        openPrivacySettings(anchor: "Privacy_Microphone")
                    }
                    .font(.caption)
                    .buttonStyle(.link)
                }
                .padding(8)
                .background(.orange.opacity(0.12), in: RoundedRectangle(cornerRadius: 8))
            } else if let error = captureManager.errorMessage {
                Text(error)
                    .font(.caption)
                    .foregroundStyle(.orange)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        .padding(16)
        .frame(width: 350)
    }

    private var audioOutputHelpPopover: some View {
        VStack(alignment: .leading, spacing: 8) {
            Text("Audio Output")
                .font(.headline)

            Text("Select your speakers or headphones to listen locally through CaptureViewer.")
                .font(.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)

            Text("To send audio to your Discord stream without hearing it locally, choose **CaptureViewer Silent Output** (click **Install Silent Output** first) and keep the volume up and unmuted.")
                .font(.caption)
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(14)
        .frame(width: 280)
    }

    @ViewBuilder
    private var silentOutputSection: some View {
        if captureManager.isSilentOutputInstalled || SilentSinkInstaller.isBundledDriverAvailable {
            VStack(alignment: .leading, spacing: 6) {
                if captureManager.isSilentOutputInstalled {
                    HStack(spacing: 8) {
                        Image(systemName: "checkmark.circle.fill")
                            .foregroundStyle(.green)
                            .font(.caption)
                        Text("Silent Output ready")
                            .font(.caption)
                            .foregroundStyle(.secondary)
                        Spacer()
                        if captureManager.isSilentOutputBusy {
                            ProgressView()
                                .controlSize(.small)
                        } else {
                            Button("Uninstall") {
                                captureManager.uninstallSilentOutput()
                            }
                            .buttonStyle(.link)
                            .font(.caption)
                        }
                    }
                } else {
                    HStack(spacing: 8) {
                        Button {
                            captureManager.installSilentOutput()
                        } label: {
                            Label("Install Silent Output", systemImage: "speaker.wave.2.circle")
                        }
                        .buttonStyle(.bordered)
                        .controlSize(.small)
                        .disabled(captureManager.isSilentOutputBusy)

                        if captureManager.isSilentOutputBusy {
                            ProgressView()
                                .controlSize(.small)
                        }
                    }
                    Text("Adds a silent audio output device for streaming audio to Discord without local playback.")
                        .font(.caption2)
                        .foregroundStyle(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }

                if let msg = captureManager.silentOutputMessage {
                    Text(msg)
                        .font(.caption2)
                        .foregroundStyle(.orange)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .padding(.top, 2)
        }
    }

    private func pickerRow<Content: View>(title: String, @ViewBuilder content: () -> Content) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            Text(title)
                .font(.caption)
                .foregroundStyle(.secondary)
            content()
                .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    // MARK: - Bindings & Helpers

    private var videoDeviceBinding: Binding<String> {
        Binding(
            get: { captureManager.selectedVideoDeviceUID ?? "" },
            set: { newValue in
                captureManager.selectVideoDevice(uid: newValue.isEmpty ? nil : newValue)
            }
        )
    }

    private var formatBinding: Binding<String> {
        Binding(
            get: { captureManager.selectedFormatID },
            set: { captureManager.selectFormat(id: $0) }
        )
    }

    private var audioInputBinding: Binding<String> {
        Binding(
            get: { captureManager.selectedAudioInputUID ?? CaptureManager.noAudioInputID },
            set: { newValue in
                captureManager.selectAudioInput(uid: newValue)
            }
        )
    }

    private var channelPairBinding: Binding<String> {
        Binding(
            get: { captureManager.selectedChannelPairID },
            set: { captureManager.selectChannelPair(id: $0) }
        )
    }

    private var audioOutputBinding: Binding<String> {
        Binding(
            get: { captureManager.selectedAudioOutputUID ?? "" },
            set: { newValue in
                captureManager.selectAudioOutput(uid: newValue.isEmpty ? nil : newValue)
            }
        )
    }

    private var muteIconName: String {
        if captureManager.isMuted || captureManager.volume <= 0.001 {
            return "speaker.slash.fill"
        } else if captureManager.volume < 0.34 {
            return "speaker.wave.1.fill"
        } else if captureManager.volume < 0.67 {
            return "speaker.wave.2.fill"
        }
        return "speaker.wave.3.fill"
    }

    private func outputLabel(for device: AudioOutputDevice) -> String {
        if device.uid == SilentSinkInstaller.deviceUID || device.name == SilentSinkInstaller.deviceName {
            return "\(device.name) (Built-in)"
        }
        return device.name
    }

    private func revealOverlayTemporarily() {
        isOverlayVisible = true
        scheduleOverlayHide(delay: 2.5)
    }

    private func scheduleOverlayHide(delay: TimeInterval) {
        hideWorkItem?.cancel()
        guard !uiState.isControlsPinned,
              !uiState.isSettingsOpen,
              !isHoveringControls,
              !isDraggingVolume
        else {
            return
        }

        let item = DispatchWorkItem { [self] in
            if !uiState.isControlsPinned,
               !uiState.isSettingsOpen,
               !isHoveringControls,
               !isDraggingVolume
            {
                isOverlayVisible = false
                if captureManager.hasActiveVideo,
                   isMouseInsideWindow,
                   NSApp.isActive
                {
                    NSCursor.setHiddenUntilMouseMoves(true)
                }
            }
        }
        hideWorkItem = item
        DispatchQueue.main.asyncAfter(deadline: .now() + delay, execute: item)
    }

    private func toggleFullscreen() {
        let window = NSApp.keyWindow ?? NSApp.windows.first(where: { $0.isVisible })
        window?.toggleFullScreen(nil)
    }

    private func updateFullscreenState() {
        let window = NSApp.keyWindow ?? NSApp.windows.first(where: { $0.isVisible })
        uiState.isFullscreen = window?.styleMask.contains(.fullScreen) ?? false
    }

    private func openPrivacySettings(anchor: String) {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?\(anchor)") {
            NSWorkspace.shared.open(url)
        }
    }
}

/// Compact live video resolution, FPS, and pixel format readout.
private struct VideoStatsView: View {
    @ObservedObject var metrics: CaptureLiveMetrics
    let isActive: Bool

    var body: some View {
        if isActive && !metrics.videoStatsText.isEmpty {
            Text(metrics.videoStatsText)
                .font(.system(size: 11, design: .monospaced))
                .foregroundStyle(.secondary)
        }
    }
}

/// Compact stereo L/R audio level meter for verifying active input channels.
private struct AudioLevelMeterView: View {
    @ObservedObject var metrics: CaptureLiveMetrics
    let isActive: Bool

    var body: some View {
        VStack(spacing: 3) {
            channelBar(label: "L", level: isActive ? metrics.audioLeftLevel : 0)
            channelBar(label: "R", level: isActive ? metrics.audioRightLevel : 0)
        }
        .opacity(isActive ? 1.0 : 0.45)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("Audio input levels")
    }

    private func channelBar(label: String, level: Float) -> some View {
        HStack(spacing: 6) {
            Text(label)
                .font(.system(size: 10, weight: .semibold, design: .monospaced))
                .foregroundStyle(.secondary)
                .frame(width: 10, alignment: .leading)

            GeometryReader { proxy in
                let clamped = CGFloat(min(max(level, 0), 1))
                let fillWidth = max(0, proxy.size.width * clamped)
                ZStack(alignment: .leading) {
                    RoundedRectangle(cornerRadius: 2)
                        .fill(.white.opacity(0.10))

                    RoundedRectangle(cornerRadius: 2)
                        .fill(
                            LinearGradient(
                                colors: [.green, .yellow, .red],
                                startPoint: .leading,
                                endPoint: .trailing
                            )
                        )
                        .frame(width: fillWidth)
                        .animation(.linear(duration: 0.06), value: fillWidth)
                }
            }
            .frame(height: 5)
        }
    }
}
