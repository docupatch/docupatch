namespace DocuPatch.Commands;

/// <summary>
/// Reads an image's pixel size and resolution from its header to compute the size Word gives it when
/// inserted (measured in Word 16): pixels at the stored resolution for PNG (pHYs in meters), JPEG (EXIF
/// resolution, which wins over JFIF density), BMP (pixels per meter), and TIFF; GIF and WebP always at 96 DPI,
/// as are images without a usable resolution.
/// </summary>
internal static class ImageHeader
{
    private const double EmuPerInch = 914400;
    private const double DefaultDpi = 96;

    /// <summary>Native size in EMUs, or null when the header cannot be read.</summary>
    public static (int Width, int Height)? GetNativeSizeEmu(byte[] data)
    {
        var info = Read(data);
        if (info == null) return null;
        var (width, height, dpiX, dpiY) = info.Value;
        if (width <= 0 || height <= 0) return null;
        double ToEmu(int pixels, double? dpi) => pixels * EmuPerInch / (dpi is > 0 and < 1e6 ? dpi.Value : DefaultDpi);
        var emuWidth = ToEmu(width, dpiX);
        var emuHeight = ToEmu(height, dpiY);
        if (emuWidth < 1 || emuHeight < 1 || emuWidth > int.MaxValue || emuHeight > int.MaxValue) return null;
        return ((int)Math.Round(emuWidth), (int)Math.Round(emuHeight));
    }

    /// <summary>Pixel size and resolution (DPI, null when absent or not absolute).</summary>
    public static (int Width, int Height, double? DpiX, double? DpiY)? Read(byte[] data)
    {
        if (data.Length >= 24 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47) return ReadPng(data);
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8) return ReadJpeg(data);
        if (data.Length >= 26 && data[0] == 'B' && data[1] == 'M') return ReadBmp(data);
        if (data.Length >= 10 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F')
            return (U16(data, 6, little: true), U16(data, 8, little: true), null, null);
        if (data.Length >= 8 && ((data[0] == 'I' && data[1] == 'I') || (data[0] == 'M' && data[1] == 'M'))) return ReadTiff(data, 0, data.Length, requireSize: true);
        if (data.Length >= 30 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
            data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P') return ReadWebP(data);
        return null;
    }

    private static (int, int, double?, double?)? ReadPng(byte[] data)
    {
        var width = (int)U32(data, 16, little: false);
        var height = (int)U32(data, 20, little: false);
        double? dpiX = null, dpiY = null;
        // Chunks: length, type, data, CRC. pHYs precedes the image data.
        // A chunk is at least 12 bytes (length, type, CRC). Requiring them all keeps the remaining-size
        // check below from wrapping, which let a truncated chunk with a huge length loop forever.
        for (var offset = 8; offset + 12 <= data.Length;)
        {
            var length = U32(data, offset, little: false);
            var type = System.Text.Encoding.ASCII.GetString(data, offset + 4, 4);
            if (type == "IDAT" || type == "IEND" || length > (uint)(data.Length - offset - 12)) break;
            if (type == "pHYs" && length >= 9 && data[offset + 16] == 1)
            {
                // Pixels per meter.
                dpiX = U32(data, offset + 8, little: false) * 0.0254;
                dpiY = U32(data, offset + 12, little: false) * 0.0254;
            }
            offset += 12 + (int)length;
        }
        return (width, height, dpiX, dpiY);
    }

    private static (int, int, double?, double?)? ReadJpeg(byte[] data)
    {
        double? jfifX = null, jfifY = null, exifX = null, exifY = null;
        for (var i = 2; i + 4 <= data.Length;)
        {
            if (data[i] != 0xFF) { i++; continue; } // tolerate stray bytes between segments
            var marker = data[i + 1];
            if (marker == 0xFF) { i++; continue; }
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7)) { i += 2; continue; }
            var length = U16(data, i + 2, little: false);
            if (length < 2 || i + 2 + length > data.Length) return null;
            var segment = i + 4;
            var segmentLength = length - 2;

            if (marker == 0xE0 && segmentLength >= 12 && Ascii(data, segment, 5) == "JFIF\0")
            {
                var units = data[segment + 7];
                var x = U16(data, segment + 8, little: false);
                var y = U16(data, segment + 10, little: false);
                if (units is 1 or 2 && x > 0 && y > 0)
                {
                    var factor = units == 2 ? 2.54 : 1;
                    (jfifX, jfifY) = (x * factor, y * factor);
                }
            }
            else if (marker == 0xE1 && segmentLength >= 14 && Ascii(data, segment, 6) == "Exif\0\0")
            {
                var exif = ReadTiff(data, segment + 6, segmentLength - 6, requireSize: false);
                if (exif?.DpiX != null && exif.Value.DpiY != null) (exifX, exifY) = (exif.Value.DpiX, exif.Value.DpiY);
            }
            else if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC) && segmentLength >= 5)
            {
                var height = U16(data, segment + 1, little: false);
                var width = U16(data, segment + 3, little: false);
                // Word uses the EXIF resolution when present, otherwise the JFIF density.
                return (width, height, exifX ?? jfifX, exifY ?? jfifY);
            }
            if (marker == 0xDA) return null; // start of scan before any frame header
            i += 2 + length;
        }
        return null;
    }

    private static (int, int, double?, double?)? ReadBmp(byte[] data)
    {
        var headerSize = U32(data, 14, little: true);
        if (headerSize == 12)
            return (U16(data, 18, little: true), U16(data, 20, little: true), null, null);
        if (headerSize < 40 || data.Length < 46) return null;
        var width = (int)U32(data, 18, little: true);
        var height = Math.Abs((int)U32(data, 22, little: true)); // negative height = top-down rows
        var ppmX = (int)U32(data, 38, little: true);
        var ppmY = (int)U32(data, 42, little: true);
        return (width, height, ppmX > 0 ? ppmX * 0.0254 : null, ppmY > 0 ? ppmY * 0.0254 : null);
    }

    /// <summary>
    /// Reads IFD0 of a TIFF structure (a TIFF file, or the TIFF block inside a JPEG EXIF segment):
    /// ImageWidth/ImageLength and XResolution/YResolution with ResolutionUnit (2 = inch, the default; 3 = cm).
    /// </summary>
    private static (int Width, int Height, double? DpiX, double? DpiY)? ReadTiff(byte[] data, int start, int length, bool requireSize)
    {
        if (length < 8 || start + length > data.Length) return null;
        bool little;
        if (data[start] == 'I' && data[start + 1] == 'I') little = true;
        else if (data[start] == 'M' && data[start + 1] == 'M') little = false;
        else return null;
        if (U16(data, start + 2, little) != 42) return null;
        var ifd = U32(data, start + 4, little);
        if (ifd + 2 > (uint)length) return null;
        var entries = U16(data, start + (int)ifd, little);
        int width = 0, height = 0, unit = 2;
        double? xRes = null, yRes = null;
        for (var n = 0; n < entries; n++)
        {
            var entry = start + (int)ifd + 2 + n * 12;
            if (entry + 12 > start + length) return null;
            var tag = U16(data, entry, little);
            var type = U16(data, entry + 2, little);
            int Integer() => type == 3 ? U16(data, entry + 8, little) : (int)U32(data, entry + 8, little);
            double? Rational()
            {
                if (type != 5) return null;
                var offset = U32(data, entry + 8, little);
                if (offset + 8 > (uint)length) return null;
                var numerator = U32(data, start + (int)offset, little);
                var denominator = U32(data, start + (int)offset + 4, little);
                return denominator == 0 ? null : (double)numerator / denominator;
            }
            switch (tag)
            {
                case 256: width = Integer(); break;
                case 257: height = Integer(); break;
                case 282: xRes = Rational(); break;
                case 283: yRes = Rational(); break;
                case 296: unit = Integer(); break;
            }
        }
        if (requireSize && (width <= 0 || height <= 0)) return null;
        var factor = unit switch { 2 => 1.0, 3 => 2.54, _ => 0 };
        return factor == 0
            ? (width, height, null, null)
            : (width, height, xRes * factor, yRes * factor);
    }

    private static (int, int, double?, double?)? ReadWebP(byte[] data)
    {
        var chunk = Ascii(data, 12, 4);
        switch (chunk)
        {
            case "VP8X":
                return ((int)(U24(data, 24) + 1), (int)(U24(data, 27) + 1), null, null);
            case "VP8L":
                if (data[20] != 0x2F) return null;
                var bits = U32(data, 21, little: true);
                return ((int)(bits & 0x3FFF) + 1, (int)((bits >> 14) & 0x3FFF) + 1, null, null);
            case "VP8 ":
                if (data[23] != 0x9D || data[24] != 0x01 || data[25] != 0x2A) return null;
                return (U16(data, 26, little: true) & 0x3FFF, U16(data, 28, little: true) & 0x3FFF, null, null);
            default:
                return null;
        }
    }

    private static string Ascii(byte[] data, int offset, int count) =>
        offset + count <= data.Length ? System.Text.Encoding.ASCII.GetString(data, offset, count) : "";

    private static int U16(byte[] data, int offset, bool little) =>
        offset + 2 > data.Length ? 0 : little ? data[offset] | (data[offset + 1] << 8) : (data[offset] << 8) | data[offset + 1];

    private static uint U24(byte[] data, int offset) =>
        offset + 3 > data.Length ? 0 : (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16));

    private static uint U32(byte[] data, int offset, bool little) =>
        offset + 4 > data.Length ? 0 : little
            ? (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24))
            : (uint)((data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3]);
}
