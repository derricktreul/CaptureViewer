// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "CaptureViewer",
    platforms: [
        .macOS(.v14)
    ],
    products: [
        .executable(name: "CaptureViewer", targets: ["CaptureViewer"])
    ],
    targets: [
        .executableTarget(
            name: "CaptureViewer",
            path: "Sources/CaptureViewer"
        )
    ]
)
