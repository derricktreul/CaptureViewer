#!/usr/bin/env swift
import AppKit
import Foundation

let scriptURL = URL(fileURLWithPath: CommandLine.arguments[0]).standardizedFileURL
let macosDir = scriptURL.deletingLastPathComponent().deletingLastPathComponent()
let resourcesDir = macosDir.appendingPathComponent("Resources", isDirectory: true)
let iconsetDir = resourcesDir.appendingPathComponent("AppIcon.iconset", isDirectory: true)
let outputICNS = resourcesDir.appendingPathComponent("AppIcon.icns")

try FileManager.default.createDirectory(at: resourcesDir, withIntermediateDirectories: true)
try? FileManager.default.removeItem(at: iconsetDir)

func renderIconPNG(pixelSize: Int) -> Data {
    let rep = NSBitmapImageRep(
        bitmapDataPlanes: nil,
        pixelsWide: pixelSize,
        pixelsHigh: pixelSize,
        bitsPerSample: 8,
        samplesPerPixel: 4,
        hasAlpha: true,
        isPlanar: false,
        colorSpaceName: .deviceRGB,
        bytesPerRow: 0,
        bitsPerPixel: 0
    )!

    NSGraphicsContext.saveGraphicsState()
    let ctx = NSGraphicsContext(bitmapImageRep: rep)!
    NSGraphicsContext.current = ctx
    let cg = ctx.cgContext

    let size = CGFloat(pixelSize)
    let s = size / 1024.0

    cg.clear(CGRect(x: 0, y: 0, width: size, height: size))

    // Outer macOS icon squircle
    let inset = 100.0 * s
    let boxRect = CGRect(x: inset, y: inset, width: size - inset * 2, height: size - inset * 2)
    let cornerRadius = 185.0 * s
    let squirclePath = CGPath(roundedRect: boxRect, cornerWidth: cornerRadius, cornerHeight: cornerRadius, transform: nil)

    cg.saveGState()
    cg.addPath(squirclePath)
    cg.clip()

    let bgColors = [
        NSColor(calibratedRed: 0.11, green: 0.13, blue: 0.20, alpha: 1.0).cgColor,
        NSColor(calibratedRed: 0.05, green: 0.07, blue: 0.11, alpha: 1.0).cgColor
    ] as CFArray
    let colorSpace = CGColorSpaceCreateDeviceRGB()
    let bgGradient = CGGradient(colorsSpace: colorSpace, colors: bgColors, locations: [0.0, 1.0])!
    cg.drawLinearGradient(
        bgGradient,
        start: CGPoint(x: boxRect.midX, y: boxRect.maxY),
        end: CGPoint(x: boxRect.midX, y: boxRect.minY),
        options: []
    )
    cg.restoreGState()

    // Subtle outer border highlight
    cg.saveGState()
    cg.addPath(squirclePath)
    cg.setStrokeColor(NSColor(calibratedWhite: 1.0, alpha: 0.16).cgColor)
    cg.setLineWidth(max(1.0, 3.0 * s))
    cg.strokePath()
    cg.restoreGState()

    // Inner display viewport
    let screenWidth = 620.0 * s
    let screenHeight = 400.0 * s
    let screenRect = CGRect(
        x: (size - screenWidth) / 2.0,
        y: (size - screenHeight) / 2.0 + 18.0 * s,
        width: screenWidth,
        height: screenHeight
    )
    let screenRadius = 46.0 * s
    let screenPath = CGPath(roundedRect: screenRect, cornerWidth: screenRadius, cornerHeight: screenRadius, transform: nil)

    cg.saveGState()
    cg.addPath(screenPath)
    cg.clip()

    let screenColors = [
        NSColor(calibratedRed: 0.05, green: 0.80, blue: 0.96, alpha: 1.0).cgColor,
        NSColor(calibratedRed: 0.20, green: 0.45, blue: 0.95, alpha: 1.0).cgColor,
        NSColor(calibratedRed: 0.36, green: 0.24, blue: 0.86, alpha: 1.0).cgColor
    ] as CFArray
    let screenGradient = CGGradient(colorsSpace: colorSpace, colors: screenColors, locations: [0.0, 0.55, 1.0])!
    cg.drawLinearGradient(
        screenGradient,
        start: CGPoint(x: screenRect.minX, y: screenRect.maxY),
        end: CGPoint(x: screenRect.maxX, y: screenRect.minY),
        options: []
    )

    // Subtle top sheen
    let sheenPath = CGMutablePath()
    sheenPath.move(to: CGPoint(x: screenRect.minX, y: screenRect.maxY))
    sheenPath.addLine(to: CGPoint(x: screenRect.maxX, y: screenRect.maxY))
    sheenPath.addLine(to: CGPoint(x: screenRect.maxX, y: screenRect.midY + 40.0 * s))
    sheenPath.addLine(to: CGPoint(x: screenRect.minX, y: screenRect.midY - 20.0 * s))
    sheenPath.closeSubpath()
    cg.addPath(sheenPath)
    cg.setFillColor(NSColor(calibratedWhite: 1.0, alpha: 0.12).cgColor)
    cg.fillPath()
    cg.restoreGState()

    // Display bezel stroke
    cg.saveGState()
    cg.addPath(screenPath)
    cg.setStrokeColor(NSColor(calibratedWhite: 1.0, alpha: 0.28).cgColor)
    cg.setLineWidth(max(1.0, 4.0 * s))
    cg.strokePath()
    cg.restoreGState()

    // Centered play / live stream glyph
    let triHeight = 148.0 * s
    let triWidth = 128.0 * s
    let cx = screenRect.midX + 12.0 * s
    let cy = screenRect.midY
    let playPath = CGMutablePath()
    playPath.move(to: CGPoint(x: cx - triWidth * 0.5, y: cy + triHeight * 0.5))
    playPath.addLine(to: CGPoint(x: cx + triWidth * 0.5, y: cy))
    playPath.addLine(to: CGPoint(x: cx - triWidth * 0.5, y: cy - triHeight * 0.5))
    playPath.closeSubpath()

    cg.saveGState()
    cg.setShadow(offset: CGSize(width: 0, height: -4.0 * s), blur: 16.0 * s, color: NSColor(calibratedWhite: 0, alpha: 0.35).cgColor)
    cg.addPath(playPath)
    cg.setFillColor(NSColor.white.cgColor)
    cg.fillPath()
    cg.restoreGState()

    // Bottom audio indicator bars
    let barY = screenRect.minY - 58.0 * s
    let barHeights: [CGFloat] = [20.0, 32.0, 24.0]
    let barWidth = 16.0 * s
    let barSpacing = 12.0 * s
    let totalBarsWidth = CGFloat(barHeights.count) * barWidth + CGFloat(barHeights.count - 1) * barSpacing
    let startBarX = (size - totalBarsWidth) / 2.0

    for (idx, h) in barHeights.enumerated() {
        let bh = h * s
        let bx = startBarX + CGFloat(idx) * (barWidth + barSpacing)
        let by = barY - bh / 2.0
        let barRect = CGRect(x: bx, y: by, width: barWidth, height: bh)
        let barPath = CGPath(roundedRect: barRect, cornerWidth: barWidth / 2.0, cornerHeight: barWidth / 2.0, transform: nil)
        cg.addPath(barPath)
        cg.setFillColor(NSColor(calibratedRed: 0.32, green: 0.88, blue: 0.65, alpha: 0.92).cgColor)
        cg.fillPath()
    }

    NSGraphicsContext.restoreGraphicsState()

    guard let pngData = rep.representation(using: .png, properties: [:]) else {
        fatalError("Failed to render PNG for \(pixelSize)x\(pixelSize)")
    }
    return pngData
}

func appendUInt32BigEndian(_ data: inout Data, _ value: UInt32) {
    var big = value.bigEndian
    withUnsafeBytes(of: &big) { data.append(contentsOf: $0) }
}

let sizes = [16, 32, 64, 128, 256, 512, 1024]
var pngBySize: [Int: Data] = [:]
for px in sizes {
    pngBySize[px] = renderIconPNG(pixelSize: px)
}

let chunks: [(String, Int)] = [
    ("icp4", 16),
    ("icp5", 32),
    ("icp6", 64),
    ("ic07", 128),
    ("ic08", 256),
    ("ic09", 512),
    ("ic10", 1024),
    ("ic11", 32),
    ("ic12", 64),
    ("ic13", 256),
    ("ic14", 512),
]

var icnsData = Data("icns".utf8)
appendUInt32BigEndian(&icnsData, 0) // placeholder for total size

for (fourCC, px) in chunks {
    guard let png = pngBySize[px] else { continue }
    icnsData.append(contentsOf: fourCC.utf8)
    appendUInt32BigEndian(&icnsData, UInt32(8 + png.count))
    icnsData.append(png)
}

var totalSizeBE = UInt32(icnsData.count).bigEndian
withUnsafeBytes(of: &totalSizeBE) { bytes in
    icnsData.replaceSubrange(4..<8, with: bytes)
}

try icnsData.write(to: outputICNS)
print("Generated \(outputICNS.path) (\(icnsData.count) bytes)")
