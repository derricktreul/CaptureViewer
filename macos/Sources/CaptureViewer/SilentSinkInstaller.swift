import CoreAudio
import Foundation

enum SilentSinkError: LocalizedError {
    case bundledDriverMissing
    case userCancelled
    case commandFailed(String)
    case deviceDidNotAppear

    var errorDescription: String? {
        switch self {
        case .bundledDriverMissing:
            return "Bundled audio driver was not found inside CaptureViewer.app."
        case .userCancelled:
            return nil
        case .commandFailed(let details):
            return details.isEmpty ? "Administrator command failed." : details
        case .deviceDidNotAppear:
            return "Driver installed, but macOS CoreAudio has not loaded the device yet. Try Refresh Devices."
        }
    }
}

/// Manages installing, uninstalling, and detecting the bundled CaptureViewerSink HAL driver.
enum SilentSinkInstaller {
    static let deviceUID = "com.derricktreul.CaptureViewer.SilentOutput.device"
    static let deviceName = "CaptureViewer Silent Output"
    static let installedDriverPath = "/Library/Audio/Plug-Ins/HAL/CaptureViewerSink.driver"

    static var bundledDriverURL: URL? {
        Bundle.main.builtInPlugInsURL?.appendingPathComponent("CaptureViewerSink.driver")
    }

    static var isBundledDriverAvailable: Bool {
        guard let url = bundledDriverURL else { return false }
        return FileManager.default.fileExists(atPath: url.path)
    }

    static var isDriverInstalledOnDisk: Bool {
        FileManager.default.fileExists(atPath: installedDriverPath)
    }

    static var isDeviceLoaded: Bool {
        AudioOutputManager.deviceID(forUID: deviceUID) != nil
    }

    static func installDriver() async throws {
        guard let sourceURL = bundledDriverURL,
              FileManager.default.fileExists(atPath: sourceURL.path)
        else {
            throw SilentSinkError.bundledDriverMissing
        }

        let src = shellSingleQuote(sourceURL.path)
        let dst = shellSingleQuote(installedDriverPath)
        let halDir = shellSingleQuote("/Library/Audio/Plug-Ins/HAL")

        let shellCommand = [
            "mkdir -p \(halDir)",
            "rm -rf \(dst)",
            "cp -R \(src) \(dst)",
            "chown -R root:wheel \(dst)",
            "chmod -R go-w \(dst)",
            "xattr -dr com.apple.quarantine \(dst) 2>/dev/null || true",
            "(launchctl kickstart -kp system/com.apple.audio.coreaudiod || killall coreaudiod || true)"
        ].joined(separator: " && ")

        try await runWithAdminPrivileges(shellCommand)

        for _ in 0..<25 {
            if isDeviceLoaded {
                return
            }
            try await Task.sleep(nanoseconds: 200_000_000)
        }

        throw SilentSinkError.deviceDidNotAppear
    }

    static func uninstallDriver() async throws {
        let dst = shellSingleQuote(installedDriverPath)
        let shellCommand = [
            "rm -rf \(dst)",
            "(launchctl kickstart -kp system/com.apple.audio.coreaudiod || killall coreaudiod || true)"
        ].joined(separator: " && ")

        try await runWithAdminPrivileges(shellCommand)

        for _ in 0..<15 {
            if !isDeviceLoaded {
                break
            }
            try await Task.sleep(nanoseconds: 200_000_000)
        }
        try await Task.sleep(nanoseconds: 400_000_000)
    }

    private static func runWithAdminPrivileges(_ shellCommand: String) async throws {
        try await Task.detached(priority: .userInitiated) {
            let escapedForAppleScript = shellCommand
                .replacingOccurrences(of: "\\", with: "\\\\")
                .replacingOccurrences(of: "\"", with: "\\\"")
            let script = "do shell script \"\(escapedForAppleScript)\" with administrator privileges"

            let process = Process()
            process.executableURL = URL(fileURLWithPath: "/usr/bin/osascript")
            process.arguments = ["-e", script]

            let stderrPipe = Pipe()
            process.standardError = stderrPipe
            process.standardOutput = Pipe()

            try process.run()
            process.waitUntilExit()

            guard process.terminationStatus == 0 else {
                let errData = stderrPipe.fileHandleForReading.readDataToEndOfFile()
                let errText = String(data: errData, encoding: .utf8)?
                    .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                if errText.contains("-128") || errText.localizedCaseInsensitiveContains("user canceled") {
                    throw SilentSinkError.userCancelled
                }
                throw SilentSinkError.commandFailed(errText)
            }
        }.value
    }

    private static func shellSingleQuote(_ value: String) -> String {
        "'" + value.replacingOccurrences(of: "'", with: "'\\''") + "'"
    }
}
