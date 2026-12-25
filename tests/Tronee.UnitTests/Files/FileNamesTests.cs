using Tronee.Api.Features.Files;

namespace Tronee.UnitTests.Files;

public sealed class FileNamesTests
{
    [Theory]
    [InlineData("hoa-don.pdf", "hoa-don.pdf")]
    [InlineData("Hóa đơn tháng 12.PDF", "Hóa đơn tháng 12.PDF")]
    [InlineData("Ho\u0301a.pdf", "Hóa.pdf")]
    [InlineData("hoa-don.exe", "hoa-don.exe.pdf")]
    [InlineData("anh.pdf.jpg", "anh.pdf.jpg.pdf")]
    [InlineData("../../etc/passwd", "passwd.pdf")]
    [InlineData(@"C:\Users\mau\giay.pdf", "giay.pdf")]
    [InlineData("a\r\nSet-Cookie: x=1.pdf", "aSet-Cookie_ x=1.pdf")]
    [InlineData("hoa\u202Efdp.exe", "hoafdp.exe.pdf")]
    [InlineData("a<b>\"c\"|?*.pdf", "a_b__c____.pdf")]
    [InlineData("  .. giay . .pdf", "giay.pdf")]
    [InlineData(".pdf", "tep-dinh-kem.pdf")]
    [InlineData(" giay.pdf. ", "giay.pdf")]
    [InlineData("giay\uFFFE to.pdf", "giay to.pdf")]
    [InlineData("giay\uFFFF to.pdf", "giay to.pdf")]
    [InlineData("giay\uFDD0\uFFFD to\U0001FFFE.pdf", "giay to.pdf")]
    [InlineData("\uFFFE.pdf", "tep-dinh-kem.pdf")]
    [InlineData("", "tep-dinh-kem.pdf")]
    [InlineData("\u200B/\u0000", "tep-dinh-kem.pdf")]
    [InlineData(null, "tep-dinh-kem.pdf")]
    public void NamesAreSafeAndEndWithTheCheckedType(string? input, string expected)
    {
        Assert.Equal(expected, FileNames.Clean(input, FileFormat.Pdf));
        Assert.Equal(expected, FileNames.Clean(expected, FileFormat.Pdf));
    }

    [Theory]
    [InlineData("a.jpeg", "a.jpeg", FileFormat.Jpeg)]
    [InlineData("a", "a.jpg", FileFormat.Jpeg)]
    [InlineData("a.jpeg", "a.jpeg.png", FileFormat.Png)]
    [InlineData("a.webp", "a.webp", FileFormat.WebP)]
    public void ExtensionFollowsTheFormat(string input, string expected, object format) =>
        Assert.Equal(expected, FileNames.Clean(input, (FileFormat)format));

    [Fact]
    public void LongNamesFitTheColumnAndNeverSplitACharacter()
    {
        var name = FileNames.Clean(new string('a', 250) + "😀.pdf", FileFormat.Pdf);
        Assert.Equal(new string('a', 250) + ".pdf", name);
        Assert.Equal(FileNames.MaximumLength, FileNames.Clean(new string('ệ', 400), FileFormat.WebP).Length);
    }

    // Built from numbers, because half of a surrogate pair does not survive as test data in an attribute.
    [Theory]
    [InlineData(0xD83D)]
    [InlineData(0xDE00)]
    public void HalfOfASurrogatePairIsRemoved(int half) =>
        Assert.Equal("ab.pdf", FileNames.Clean($"a{(char)half}b.pdf", FileFormat.Pdf));
}
