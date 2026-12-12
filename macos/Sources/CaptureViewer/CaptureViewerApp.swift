import AppKit
import SwiftUI

/// Handles macOS application lifecycle, activation policy, and display sleep prevention during live capture.
@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    private var displaySleepActivity: NSObjectProtocol?
    weak var captureManager: CaptureManager?

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.regular)
        NSApp.activate(ignoringOtherApps: true)
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        true
    }

    func applicationWillTerminate(_ notification: Notification) {
        setDisplaySleepDisabled(false)
        captureManager?.stop()
    }

    func setDisplaySleepDisabled(_ disabled: Bool) {
        if disabled {
            if displaySleepActivity == nil {
                displaySleepActivity = ProcessInfo.processInfo.beginActivity(
                    options: [.idleDisplaySleepDisabled, .userInitiatedAllowingIdleSystemSleep],
                    reason: "Displaying live capture feed"
                )
            }
        } else if let activity = displaySleepActivity {
            ProcessInfo.processInfo.endActivity(activity)
            displaySleepActivity = nil
        }
    }
}

@main
struct CaptureViewerApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate
    @StateObject private var captureManager = CaptureManager()
    @StateObject private var uiState = ViewerUIState()

    var body: some Scene {
        Window("CaptureViewer", id: "main") {
            ContentView(captureManager: captureManager, uiState: uiState)
                .preferredColorScheme(.dark)
                .onAppear {
                    appDelegate.captureManager = captureManager
                    captureManager.start()
                }
                .onChange(of: captureManager.isRunning) { _, running in
                    appDelegate.setDisplaySleepDisabled(running)
                }
        }
        .defaultSize(width: 1280, height: 720)
        .commands {
            CommandMenu("Capture") {
                Button(uiState.isFullscreen ? "Exit Fullscreen" : "Enter Fullscreen") {
                    let window = NSApp.keyWindow ?? NSApp.windows.first(where: { $0.isVisible })
                    window?.toggleFullScreen(nil)
                }
                .keyboardShortcut("f", modifiers: .command)

                Button(captureManager.isMuted ? "Unmute Audio" : "Mute Audio") {
                    captureManager.toggleMute()
                }
                .keyboardShortcut("m", modifiers: .command)

                Button(uiState.isControlsPinned ? "Unpin Controls" : "Pin Controls") {
                    uiState.isControlsPinned.toggle()
                }
                .keyboardShortcut("h", modifiers: [])

                Divider()

                Button("Toggle Aspect Fit / Fill") {
                    captureManager.toggleFillScreen()
                }

                Button("Refresh Devices") {
                    captureManager.refreshDevices()
                }
                .keyboardShortcut("r", modifiers: .command)
            }
        }
    }
}
