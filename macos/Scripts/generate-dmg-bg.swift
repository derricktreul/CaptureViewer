#!/usr/bin/env swift
import AppKit
import Foundation

let scriptURL = URL(fileURLWithPath: CommandLine.arguments[0]).standardizedFileURL
let macosDir = scriptURL.deletingLastPathComponent().deletingLastPathComponent()
let resourcesDir = macosDir.appendingPathComponent("Resources", isDirectory: true)
let outputPNG = resourcesDir.appendingPathComponent("dmg-background.png")

try FileManager.default.createDirectory(at: resourcesDir, withIntermediateDirectories: true)

let pixelWidth = 1240
let pixelHeight = 744

let rep = NSBitmapImageRep(
    bitmapDataPlanes: nil,
    pixelsWide: pixelWidth,
    pixelsHigh: pixelHeight,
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

let w = CGFloat(pixelWidth)
let h = CGFloat(pixelHeight)
let scale: CGFloat = 2.0

// Soft light-gray background gradient (readable with Finder's dark icon labels)
let colorSpace = CGColorSpaceCreateDeviceRGB()
let bgColors = [
    NSColor(calibratedRed: 0.965, green: 0.969, blue: 0.976, alpha: 1.0).cgColor,
    NSColor(calibratedRed: 0.914, green: 0.925, blue: 0.945, alpha: 1.0).cgColor
] as CFArray
let gradient = CGGradient(colorsSpace: colorSpace, colors: bgColors, locations: [0.0, 1.0])!
cg.drawLinearGradient(
    gradient,
    start: CGPoint(x: w / 2.0, y: h),
    end: CGPoint(x: w / 2.0, y: 0),
    options: []
)

// Right-pointing arrow centered between x=272..348 pt at y=187 pt from bottom (matching y=185 from top in 620x372)
let arrowY = (372.0 - 185.0) * scale
let shaftStartX = 274.0 * scale
let shaftEndX = 344.0 * scale
let headSize = 15.0 * scale

let arrowColor = NSColor(calibratedRed: 0.34, green: 0.39, blue: 0.48, alpha: 0.85).cgColor
cg.setStrokeColor(arrowColor)
cg.setLineWidth(5.0 * scale)
cg.setLineCap(.round)
cg.setLineJoin(.round)

let arrowPath = CGMutablePath()
arrowPath.move(to: CGPoint(x: shaftStartX, y: arrowY))
arrowPath.addLine(to: CGPoint(x: shaftEndX, y: arrowY))
arrowPath.move(to: CGPoint(x: shaftEndX - headSize, y: arrowY + headSize))
arrowPath.addLine(to: CGPoint(x: shaftEndX, y: arrowY))
arrowPath.addLine(to: CGPoint(x: shaftEndX - headSize, y: arrowY - headSize))

cg.addPath(arrowPath)
cg.strokePath()

// Subtle instruction caption near bottom
let caption = "Drag CaptureViewer to Applications"
let font = NSFont.systemFont(ofSize: 13.0 * scale, weight: .medium)
let textColor = NSColor(calibratedRed: 0.39, green: 0.44, blue: 0.52, alpha: 0.90)
let attrs: [NSAttributedString.Key: Any] = [
    .font: font,
    .foregroundColor: textColor
]
let attrString = NSAttributedString(string: caption, attributes: attrs)
let textSize = attrString.size()
let textPoint = NSPoint(
    x: (w - textSize.width) / 2.0,
    y: 44.0 * scale
)
attrString.draw(at: textPoint)

NSGraphicsContext.restoreGraphicsState()

// Set point size to 620x372 so macOS encodes 144 DPI in PNG pHYs metadata
rep.size = NSSize(width: 620, height: 372)

guard let pngData = rep.representation(using: .png, properties: [:]) else {
    fatalError("Failed to encode dmg-background.png")
}

try pngData.write(to: outputPNG)
print("Generated \(outputPNG.path) (\(pngData.count) bytes)")
