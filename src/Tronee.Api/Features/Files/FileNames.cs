using System.Globalization;
using System.Text;

namespace Tronee.Api.Features.Files;

/// <summary>Makes a name from another person safe to show and to save. A bad name never blocks the file itself.</summary>
internal static class FileNames
{
    public const int MaximumLength = 255;

    /// <summary>The same input always gives the same name. The extension follows the checked format, not the input.</summary>
    public static string Clean(string? name, FileFormat format)
    {
        var last = name is null ? "" : name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        var text = new StringBuilder(last.Length);
        // Hidden format characters can reverse the text and disguise the extension.
        foreach (var rune in last.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator || IsInvalid(rune))
                continue;
            text.Append(rune.Value is '<' or '>' or ':' or '"' or '|' or '?' or '*' ? "_" : rune.ToString());
        }

        // The extension is read before leading dots go, so ".pdf" has an extension and no name.
        var clean = text.ToString().Normalize().TrimEnd().TrimEnd('.', ' ');
        var extension = Path.GetExtension(clean);
        if (IsExtension(extension, format))
            clean = clean[..^extension.Length];
        else
            extension = DefaultExtension(format);

        clean = Trim(clean);
        var length = Math.Min(clean.Length, MaximumLength - extension.Length);
        if (length < clean.Length && char.IsHighSurrogate(clean[length - 1]))
            length--;
        clean = Trim(clean[..length]);
        return (clean.Length == 0 ? "tep-dinh-kem" : clean) + extension;
    }

    /// <summary>
    /// Unicode noncharacters, some of which Normalize refuses, and U+FFFD, which stands here for half of a surrogate pair.
    /// </summary>
    private static bool IsInvalid(Rune rune) =>
        rune.Value is 0xFFFD or (>= 0xFDD0 and <= 0xFDEF) || (rune.Value & 0xFFFE) == 0xFFFE;

    private static string Trim(string text) => text.Trim().Trim('.', ' ');

    private static bool IsExtension(string extension, FileFormat format) =>
        extension.Equals(DefaultExtension(format), StringComparison.OrdinalIgnoreCase) ||
        format == FileFormat.Jpeg && extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);

    private static string DefaultExtension(FileFormat format) => format switch
    {
        FileFormat.Jpeg => ".jpg",
        FileFormat.Png => ".png",
        FileFormat.WebP => ".webp",
        FileFormat.Pdf => ".pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };
}
