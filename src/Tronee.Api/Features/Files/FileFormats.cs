using System.Buffers.Binary;
using System.Text;

namespace Tronee.Api.Features.Files;

internal enum FileFormat { Jpeg, Png, WebP, Pdf }

/// <summary>
/// Recognizes supported files from their bytes and rebuilds listing images without private metadata. Only container
/// segments are copied or dropped, so pixels are never decoded or recompressed.
/// </summary>
internal static class FileFormats
{
    private const int MaximumSide = 16_384;
    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    public static string ContentType(FileFormat format) => format switch
    {
        FileFormat.Jpeg => "image/jpeg",
        FileFormat.Png => "image/png",
        FileFormat.WebP => "image/webp",
        FileFormat.Pdf => "application/pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    public static FileFormat? FromContentType(string? contentType)
    {
        foreach (var format in Enum.GetValues<FileFormat>())
        {
            if (ContentType(format) == contentType)
                return format;
        }

        return null;
    }

    public static FileFormat? Detect(ReadOnlySpan<byte> file)
    {
        if (file.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]))
            return FileFormat.Jpeg;
        if (file.StartsWith(PngSignature))
            return FileFormat.Png;
        if (file.Length >= 12 && file.StartsWith("RIFF"u8) && file[8..12].SequenceEqual("WEBP"u8))
            return FileFormat.WebP;
        return file.StartsWith("%PDF-"u8) ? FileFormat.Pdf : null;
    }

    /// <summary>Checks that the container is complete, not only that it starts with a known signature.</summary>
    public static bool IsComplete(ReadOnlySpan<byte> file, FileFormat format) => format == FileFormat.Pdf
        ? file[Math.Max(0, file.Length - 1024)..].IndexOf("%%EOF"u8) >= 0
        : TryRemoveMetadata(file, format, out _);

    /// <summary>
    /// Copies only the segments needed to display the image. EXIF, GPS, XMP, IPTC, comments, thumbnails and data after
    /// the end of the image are left out. JPEG keeps its rotation in a new EXIF block that holds only that value.
    /// </summary>
    public static bool TryRemoveMetadata(ReadOnlySpan<byte> file, FileFormat format, out byte[] image)
    {
        using var output = new MemoryStream(file.Length + 64);
        var complete = Detect(file) == format && format switch
        {
            FileFormat.Jpeg => CopyJpeg(file, output),
            FileFormat.Png => CopyPng(file, output),
            FileFormat.WebP => CopyWebP(file, output),
            _ => false
        };
        image = complete ? output.ToArray() : [];
        return complete;
    }

    private static bool CopyJpeg(ReadOnlySpan<byte> file, MemoryStream output)
    {
        using var segments = new MemoryStream(file.Length);
        byte orientation = 1;
        var hasFrame = false;
        var hasScan = false;
        var position = 2;
        while (position + 2 <= file.Length)
        {
            if (file[position] != 0xFF)
                return false;
            var marker = file[position + 1];
            if (marker == 0xFF)
            {
                position++;
                continue;
            }
            if (marker == 0xD9)
            {
                output.Write([0xFF, 0xD8]);
                if (orientation > 1)
                    WriteOrientation(output, orientation);
                segments.WriteTo(output);
                output.Write([0xFF, 0xD9]);
                return hasFrame && hasScan;
            }
            if (marker is 0x00 or 0x01 or >= 0xD0 and <= 0xD8 || position + 4 > file.Length)
                return false;

            var length = BinaryPrimitives.ReadUInt16BigEndian(file[(position + 2)..]);
            var end = position + 2 + length;
            if (length < 2 || end > file.Length)
                return false;
            var payload = file[(position + 4)..end];

            // SOF markers carry the frame size. DHT, JPG and DAC share their numeric range.
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (hasFrame || payload.Length < 6 || !IsSize(BinaryPrimitives.ReadUInt16BigEndian(payload[3..]),
                    BinaryPrimitives.ReadUInt16BigEndian(payload[1..])))
                    return false;
                hasFrame = true;
            }
            if (marker == 0xE1 && orientation == 1 && payload.StartsWith("Exif\0\0"u8))
                orientation = ReadOrientation(payload[6..]);

            // A scan includes the entropy-coded bytes up to the next marker that is not stuffing or a restart.
            if (marker == 0xDA)
            {
                hasScan = true;
                while (end + 1 < file.Length && (file[end] != 0xFF || file[end + 1] is 0x00 or >= 0xD0 and <= 0xD7))
                    end++;
            }
            if (IsDisplaySegment(marker, payload))
                segments.Write(file[position..end]);
            position = end;
        }

        return false;
    }

    // JFIF, the ICC color profile and the Adobe color transform affect how the pixels are displayed.
    private static bool IsDisplaySegment(byte marker, ReadOnlySpan<byte> payload) => marker switch
    {
        0xE0 => payload.StartsWith("JFIF\0"u8) && payload.Length == 14,
        0xE2 => payload.StartsWith("ICC_PROFILE\0"u8),
        0xEE => payload.StartsWith("Adobe"u8) && payload.Length == 12,
        >= 0xC0 and <= 0xCF or >= 0xDA and <= 0xDD => true,
        _ => false
    };

    private static byte ReadOrientation(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8)
            return 1;
        var little = tiff.StartsWith("II*\0"u8);
        if (!little && !tiff.StartsWith("MM\0*"u8))
            return 1;

        var directory = little ? BinaryPrimitives.ReadUInt32LittleEndian(tiff[4..]) : BinaryPrimitives.ReadUInt32BigEndian(tiff[4..]);
        if (directory > tiff.Length - 2)
            return 1;
        var entries = tiff[(int)directory..];
        var count = Read16(entries, little);
        for (var index = 0; index < count && entries.Length >= 14 + index * 12; index++)
        {
            var entry = entries[(2 + index * 12)..];
            if (Read16(entry, little) == 0x0112)
                return Read16(entry[8..], little) is >= 1 and <= 8 and var value ? (byte)value : (byte)1;
        }

        return 1;
    }

    private static ushort Read16(ReadOnlySpan<byte> value, bool little) =>
        little ? BinaryPrimitives.ReadUInt16LittleEndian(value) : BinaryPrimitives.ReadUInt16BigEndian(value);

    private static void WriteOrientation(MemoryStream output, byte orientation)
    {
        output.Write([0xFF, 0xE1, 0x00, 0x22]);
        output.Write("Exif\0\0MM\0*"u8);
        output.Write([0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, orientation, 0, 0, 0, 0, 0, 0]);
    }

    private static bool CopyPng(ReadOnlySpan<byte> file, MemoryStream output)
    {
        output.Write(PngSignature);
        var position = PngSignature.Length;
        var hasData = false;
        while (file.Length - position >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file[position..]);
            if (length > file.Length - position - 12)
                return false;
            var chunk = file.Slice(position, (int)length + 12);
            var type = chunk[4..8];
            var isHeader = type.SequenceEqual("IHDR"u8);
            if (isHeader != (position == PngSignature.Length) || isHeader && (length != 13 ||
                !IsSize(BinaryPrimitives.ReadUInt32BigEndian(chunk[8..]), BinaryPrimitives.ReadUInt32BigEndian(chunk[12..]))))
                return false;

            hasData |= type.SequenceEqual("IDAT"u8);
            if (Encoding.ASCII.GetString(type) is "IHDR" or "PLTE" or "tRNS" or "IDAT" or "IEND" or "gAMA" or "cHRM" or "sRGB"
                or "iCCP" or "cICP" or "sBIT" or "pHYs")
                output.Write(chunk);
            if (type.SequenceEqual("IEND"u8))
                return hasData;
            position += chunk.Length;
        }

        return false;
    }

    private static bool CopyWebP(ReadOnlySpan<byte> file, MemoryStream output)
    {
        var declared = BinaryPrimitives.ReadUInt32LittleEndian(file[4..]);
        if (declared < 4 || declared > file.Length - 8)
            return false;
        file = file[..((int)declared + 8)];
        output.Write(file[..12]);
        var position = 12;
        var hasImage = false;
        while (file.Length - position >= 8)
        {
            var type = file.Slice(position, 4);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(file[(position + 4)..]);
            var padded = (long)length + (length & 1);
            if (padded > file.Length - position - 8)
                return false;
            var chunk = file.Slice(position, (int)padded + 8);
            var payload = chunk.Slice(8, (int)length);
            position += chunk.Length;

            if (type.SequenceEqual("VP8X"u8))
            {
                // Animated files hold nested frames and are not ordinary listing images.
                if (payload.Length != 10 || output.Length != 12 || (payload[0] & 0x02) != 0 ||
                    !IsSize(Read24(payload[4..]) + 1, Read24(payload[7..]) + 1))
                    return false;
                var header = chunk.ToArray();
                header[8] &= unchecked((byte)~0x0C); // Clear the EXIF and XMP flags.
                output.Write(header);
            }
            else if (type.SequenceEqual("VP8 "u8) || type.SequenceEqual("VP8L"u8))
            {
                if (hasImage || !HasWebPSize(payload, lossless: type[3] == (byte)'L'))
                    return false;
                hasImage = true;
                output.Write(chunk);
            }
            else if (type.SequenceEqual("ICCP"u8) || type.SequenceEqual("ALPH"u8))
            {
                output.Write(chunk);
            }
        }

        if (!hasImage || position != file.Length)
            return false;
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)output.Length - 8);
        output.Position = 4;
        output.Write(size);
        return true;
    }

    private static bool HasWebPSize(ReadOnlySpan<byte> payload, bool lossless)
    {
        if (lossless)
        {
            if (payload.Length < 5 || payload[0] != 0x2F)
                return false;
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(payload[1..]);
            return IsSize((bits & 0x3FFF) + 1, (bits >> 14 & 0x3FFF) + 1);
        }

        return payload.Length >= 10 && payload[3..6].SequenceEqual((ReadOnlySpan<byte>)[0x9D, 0x01, 0x2A]) &&
            IsSize((uint)Read16(payload[6..], little: true) & 0x3FFF, (uint)Read16(payload[8..], little: true) & 0x3FFF);
    }

    private static uint Read24(ReadOnlySpan<byte> value) => (uint)(value[0] | value[1] << 8 | value[2] << 16);

    private static bool IsSize(uint width, uint height) => width is >= 1 and <= MaximumSide && height is >= 1 and <= MaximumSide;
}
