import AppKit

// Finder uses points. A two-resolution TIFF keeps text and the arrow sharp on Retina displays.
let size = NSSize(width: 600, height: 340)
let canvas = NSRect(origin: .zero, size: size)
let image = NSImage(size: size)
let ink = NSColor(srgbRed: 0.14, green: 0.18, blue: 0.34, alpha: 1)
let accent = NSColor(srgbRed: 0.33, green: 0.38, blue: 0.60, alpha: 1)

func centered(_ text: String, top: CGFloat, font: NSFont, color: NSColor) {
    let title = NSAttributedString(string: text, attributes: [.font: font, .foregroundColor: color])
    title.draw(
        at: NSPoint(x: round((size.width - title.size().width) / 2), y: size.height - top - title.size().height))
}

for scale in 1...2 {
    guard
        let bitmap = NSBitmapImageRep(
            bitmapDataPlanes: nil, pixelsWide: Int(size.width) * scale, pixelsHigh: Int(size.height) * scale,
            bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
            colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)
    else { fatalError("无法创建背景画布") }
    bitmap.size = size
    guard let graphics = NSGraphicsContext(bitmapImageRep: bitmap),
        let sky = NSGradient(
            starting: NSColor(srgbRed: 0.97, green: 0.98, blue: 1, alpha: 1),
            ending: NSColor(srgbRed: 0.80, green: 0.84, blue: 0.98, alpha: 1))
    else { fatalError("无法创建绘图环境") }
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = graphics
    sky.draw(in: canvas, angle: -90)

    for offset in [0, 24] {
        let wave = NSBezierPath()
        let y = CGFloat(offset)
        wave.move(to: .zero)
        wave.line(to: NSPoint(x: 0, y: 45 + y))
        wave.curve(
            to: NSPoint(x: 600, y: 48 - y), controlPoint1: NSPoint(x: 210, y: -48 + y),
            controlPoint2: NSPoint(x: 410, y: 102 - y))
        wave.line(to: NSPoint(x: 600, y: 0))
        wave.close()
        NSColor.white.withAlphaComponent(0.32).setFill()
        wave.fill()
    }
    centered("安装 Livenook", top: 42, font: .systemFont(ofSize: 27, weight: .semibold), color: ink)
    centered("将左侧的 Livenook 拖到右侧的「应用程序」", top: 87, font: .systemFont(ofSize: 14), color: accent)

    let arrow = NSBezierPath()
    let y = size.height - 186
    arrow.lineWidth = 5
    arrow.lineCapStyle = .round
    arrow.lineJoinStyle = .round
    arrow.move(to: NSPoint(x: 267, y: y))
    arrow.line(to: NSPoint(x: 333, y: y))
    arrow.move(to: NSPoint(x: 316, y: y + 17))
    arrow.line(to: NSPoint(x: 333, y: y))
    arrow.line(to: NSPoint(x: 316, y: y - 17))
    accent.setStroke()
    arrow.stroke()
    NSGraphicsContext.restoreGraphicsState()
    image.addRepresentation(bitmap)
}

guard let tiff = image.tiffRepresentation(using: .lzw, factor: 1),
    let result = NSImage(data: tiff), result.size == size,
    Set(result.representations.map(\.pixelsWide)) == [600, 1200]
else { fatalError("磁盘映像背景的尺寸错误") }
try tiff.write(to: URL(fileURLWithPath: CommandLine.arguments[1]))
