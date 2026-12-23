using System.Buffers.Binary;
using System.Text;
using Tronee.Api.Features.Files;

namespace Tronee.UnitTests.Files;

public sealed class FileFormatsTests
{
    private const string Canary = "GPS-CANARY";
    private static readonly byte[] Mark = Encoding.ASCII.GetBytes(Canary);

    [Fact]
    public void DetectsTypesFromContentOnly()
    {
        Assert.Equal(FileFormat.Jpeg, FileFormats.Detect(Jpeg()));
        Assert.Equal(FileFormat.Png, FileFormats.Detect(Png()));
        Assert.Equal(FileFormat.WebP, FileFormats.Detect(WebP()));
        Assert.Equal(FileFormat.Pdf, FileFormats.Detect("%PDF-1.7\n%%EOF"u8));
        foreach (var other in (string[])["", "<html>", "GIF89a-------", "RIFF----WAVEfmt ", "<svg xmlns=", "MZ", " %PDF-1.7", "....ftypheic"])
            Assert.Null(FileFormats.Detect(Encoding.ASCII.GetBytes(other)));
    }

    [Fact]
    public void JpegKeepsPixelsAndRotationButDropsEverythingPrivate()
    {
        var source = Jpeg(orientation: 6);
        Assert.True(FileFormats.TryRemoveMetadata(source, FileFormat.Jpeg, out var image));
        AssertClean(source, image);
        // SOI, a new 36 byte EXIF block, then the display segments in their original order.
        Assert.Equal((byte)6, image[2 + 4 + 6 + 8 + 2 + 9]);
        Assert.Equal([0xFF, 0xD8, .. image[2..38], .. DisplaySegments(), 0xFF, 0xD9], image);

        // Cleaning is stable and keeps reading the rotation it wrote.
        Assert.True(FileFormats.TryRemoveMetadata(image, FileFormat.Jpeg, out var again));
        Assert.Equal(image, again);
    }

    [Fact]
    public void JpegWithoutRotationHasNoExifAtAll()
    {
        Assert.True(FileFormats.TryRemoveMetadata(Jpeg(orientation: 1), FileFormat.Jpeg, out var image));
        Assert.Equal(-1, image.AsSpan().IndexOf("Exif"u8));
        Assert.Equal([0xFF, 0xD8, .. DisplaySegments(), 0xFF, 0xD9], image);
    }

    [Fact]
    public void PngDropsTextExifAndTrailingData()
    {
        Assert.True(FileFormats.TryRemoveMetadata(Png(), FileFormat.Png, out var image));
        AssertClean(Png(), image);
        Assert.Equal(Png(metadata: false), image);
    }

    [Fact]
    public void WebPDropsExifXmpAndFixesFlagsAndSize()
    {
        Assert.True(FileFormats.TryRemoveMetadata(WebP(), FileFormat.WebP, out var image));
        AssertClean(WebP(), image);
        Assert.Equal(WebP(metadata: false), image);
        Assert.Equal(image.Length - 8, BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(4)));
    }

    [Fact]
    public void AnimatedWebPIsNotAnOrdinaryImage() =>
        Assert.False(FileFormats.TryRemoveMetadata(WebP(flags: 0x02), FileFormat.WebP, out _));

    [Fact]
    public void EveryTruncationIsRejectedWithoutAnException()
    {
        foreach (var (file, format) in new[]
        {
            (Jpeg(trailer: false), FileFormat.Jpeg), (Png(trailer: false), FileFormat.Png), (WebP(trailer: false), FileFormat.WebP)
        })
        {
            Assert.True(FileFormats.IsComplete(file, format));
            for (var length = 0; length < file.Length; length++)
                Assert.False(FileFormats.IsComplete(file.AsSpan(0, length), format), $"{format} at {length}");
        }
        Assert.False(FileFormats.IsComplete("%PDF-1.7\n"u8, FileFormat.Pdf));
        Assert.True(FileFormats.IsComplete("%PDF-1.7\n%%EOF\n"u8, FileFormat.Pdf));
    }

    [Fact]
    public void ChangedBytesNeverThrow()
    {
        var random = new Random(20261223);
        foreach (var source in (byte[][])[Jpeg(6), Png(), WebP()])
        {
            for (var round = 0; round < 5_000; round++)
            {
                var file = source.ToArray();
                for (var change = 0; change < 3; change++)
                    file[random.Next(file.Length)] = (byte)random.Next(256);
                if (FileFormats.Detect(file) is { } format)
                    FileFormats.TryRemoveMetadata(file, format, out _);
            }
        }
    }

    private static void AssertClean(byte[] source, byte[] image)
    {
        Assert.True(source.AsSpan().IndexOf(Mark) >= 0);
        Assert.Equal(-1, image.AsSpan().IndexOf(Mark));
    }

    private static byte[] Jpeg(byte orientation = 1, bool trailer = true)
    {
        var display = DisplaySegments();
        byte[] exif = [.. "Exif\0\0II*\0"u8, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, orientation, 0, 0, 0, 0, 0, 0, 0, .. Mark];
        // The second image after the first end marker is how phones store previews with their own EXIF.
        return [0xFF, 0xD8, .. Segment(0xE1, exif), .. Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8, .. Mark]),
            .. Segment(0xE2, [.. "MPF\0"u8, .. Mark]), .. Segment(0xED, Mark), .. Segment(0xFE, Mark), .. display, 0xFF, 0xD9,
            .. trailer ? (byte[])[0xFF, 0xD8, .. Mark, 0xFF, 0xD9] : []];
    }

    private static byte[] DisplaySegments() =>
    [
        .. Segment(0xE0, [.. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 0, 0]), .. Segment(0xE2, [.. "ICC_PROFILE\0"u8, 1, 1, 7]),
        .. Segment(0xDB, new byte[65]), .. Segment(0xC2, [8, 0, 16, 0, 16, 1, 1, 0x11, 0]), .. Segment(0xC4, new byte[18]),
        .. Segment(0xDA, [1, 1, 0, 0, 0, 0]), 0x12, 0xFF, 0x00, 0x34, 0xFF, 0xD0, 0x56,
        .. Segment(0xC4, new byte[18]), .. Segment(0xDA, [1, 1, 0, 1, 63, 0]), 0x78
    ];

    private static byte[] Segment(byte marker, byte[] payload) =>
        [0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2), .. payload];

    private static byte[] Png(bool metadata = true, bool trailer = true) =>
    [
        0x89, .. "PNG\r\n"u8, 0x1A, 0x0A, .. Chunk("IHDR", [0, 0, 0, 4, 0, 0, 0, 4, 8, 2, 0, 0, 0]),
        .. metadata ? (byte[])[.. Chunk("eXIf", Mark), .. Chunk("tEXt", Mark), .. Chunk("iTXt", Mark)] : [],
        .. Chunk("IDAT", [1, 2, 3]), .. Chunk("IEND", []), .. metadata && trailer ? Mark : []
    ];

    private static byte[] Chunk(string type, byte[] data) =>
        [0, 0, 0, (byte)data.Length, .. Encoding.ASCII.GetBytes(type), .. data, 9, 9, 9, 9];

    private static byte[] WebP(bool metadata = true, bool trailer = true, byte flags = 0)
    {
        byte[] body =
        [
            .. "WEBP"u8, .. Riff("VP8X", [(byte)(flags | (metadata ? 0x0C : 0)), 0, 0, 0, 3, 0, 0, 3, 0, 0]),
            .. Riff("VP8 ", [0, 0, 0, 0x9D, 0x01, 0x2A, 4, 0, 4, 0, 5]),
            .. metadata ? (byte[])[.. Riff("EXIF", Mark), .. Riff("XMP ", Mark)] : []
        ];
        return [.. "RIFF"u8, (byte)body.Length, 0, 0, 0, .. body, .. metadata && trailer ? Mark : []];
    }

    private static byte[] Riff(string type, byte[] data) =>
        [.. Encoding.ASCII.GetBytes(type), (byte)data.Length, 0, 0, 0, .. data, .. data.Length % 2 == 1 ? (byte[])[0] : []];
}
