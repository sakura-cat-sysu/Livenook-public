import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

func fail(_ message: String) -> Never {
    FileHandle.standardError.write(Data(("AppIcon: " + message + "\n").utf8))
    exit(EXIT_FAILURE)
}

guard CommandLine.arguments.count == 3 else {
    fail("用法：swift icon.swift 输入.png 输出.iconset")
}

let input = URL(fileURLWithPath: CommandLine.arguments[1])
let output = URL(fileURLWithPath: CommandLine.arguments[2], isDirectory: true)
let png = UTType.png.identifier as CFString
guard let source = CGImageSourceCreateWithURL(input as CFURL, nil),
    CGImageSourceGetType(source) == png,
    let image = CGImageSourceCreateImageAtIndex(source, 0, nil),
    image.width == image.height, image.width >= 1024,
    [.first, .last, .premultipliedFirst, .premultipliedLast].contains(image.alphaInfo)
else {
    fail("需要带透明通道、边长至少 1024 像素的正方形 PNG：\(input.path)")
}
guard let colorSpace = CGColorSpace(name: CGColorSpace.sRGB) else {
    fail("无法创建 sRGB 色彩空间。")
}

// The glass tile is slightly off-center in the 1254 px artwork. Exclude its baked-in shadow.
let sourceScale = CGFloat(image.width) / 1254
let tile = CGRect(x: 126, y: 118, width: 990, height: 990)
let crop = tile.applying(CGAffineTransform(scaleX: sourceScale, y: sourceScale))
guard let artwork = image.cropping(to: crop) else {
    fail("无法提取图标主体。")
}
let frame = CGRect(x: 88, y: 88, width: 848, height: 848)
let outline = CGPath(roundedRect: frame, cornerWidth: 242, cornerHeight: 242, transform: nil)

try FileManager.default.createDirectory(at: output, withIntermediateDirectories: true)
for size in [16, 32, 128, 256, 512] {
    for scale in 1...2 {
        let pixels = size * scale
        let suffix = scale == 2 ? "@2x" : ""
        let file = output.appendingPathComponent("icon_\(size)x\(size)\(suffix).png")
        guard
            let context = CGContext(
                data: nil, width: pixels, height: pixels, bitsPerComponent: 8, bytesPerRow: 0,
                space: colorSpace, bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)
        else {
            fail("无法创建 \(pixels) × \(pixels) 位图。")
        }

        // Source-atop preserves the rounded mask's alpha even where the glass is translucent.
        let factor = CGFloat(pixels) / 1024
        context.scaleBy(x: factor, y: factor)
        context.addPath(outline)
        context.setFillColor(red: 0.13, green: 0.17, blue: 0.28, alpha: 1)
        context.fillPath()
        context.setBlendMode(.sourceAtop)
        context.interpolationQuality = .high
        context.draw(artwork, in: frame)
        guard let resized = context.makeImage(),
            let destination = CGImageDestinationCreateWithURL(file as CFURL, png, 1, nil)
        else {
            fail("无法生成 \(file.lastPathComponent)。")
        }
        CGImageDestinationAddImage(destination, resized, nil)
        guard CGImageDestinationFinalize(destination) else {
            fail("无法写入 \(file.path)。")
        }
    }
}
