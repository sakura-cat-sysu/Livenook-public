using QRCoder;

namespace Livenook.Platform;

public sealed record QrBitmapData(int Width, int Height, byte[] BgraPixels);

/// <summary>
/// Generates crisp, integer-scaled BGRA QR bitmaps strictly locally using QRCoder (ECC Level M).
/// Never sends login URLs to any external image service.
/// </summary>
public static class QrCodeRenderer
{
    public static QrBitmapData? RenderBgra(string? text, int targetPixelSize = 200)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var matrix = data.ModuleMatrix;
        var moduleCount = matrix.Count;
        if (moduleCount <= 0)
        {
            return null;
        }

        // QRCoder ModuleMatrix already includes a 4-module quiet zone around the symbol.
        var pixelsPerModule = Math.Max(2, targetPixelSize / moduleCount);
        var side = moduleCount * pixelsPerModule;
        var buffer = new byte[side * side * 4];

        for (var my = 0; my < moduleCount; my++)
        {
            var row = matrix[my];
            for (var mx = 0; mx < moduleCount; mx++)
            {
                var dark = row[mx];
                byte channel = dark ? (byte)0x00 : (byte)0xFF;

                var startY = my * pixelsPerModule;
                var startX = mx * pixelsPerModule;
                for (var dy = 0; dy < pixelsPerModule; dy++)
                {
                    var rowOffset = ((startY + dy) * side + startX) * 4;
                    for (var dx = 0; dx < pixelsPerModule; dx++)
                    {
                        var offset = rowOffset + dx * 4;
                        buffer[offset] = channel;     // B
                        buffer[offset + 1] = channel; // G
                        buffer[offset + 2] = channel; // R
                        buffer[offset + 3] = 0xFF;    // A
                    }
                }
            }
        }

        return new QrBitmapData(side, side, buffer);
    }
}
