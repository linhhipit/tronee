using System.Text;
using Tronee.Api.Features.Identity;

namespace Tronee.UnitTests.Identity;

public sealed class TotpTests
{
    // RFC 6238 appendix B publishes eight digits for this secret. Six digits are the same value modulo 10^6.
    private static readonly byte[] Secret = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1111111111, "050471")]
    [InlineData(1234567890, "005924")]
    [InlineData(2000000000, "279037")]
    [InlineData(20000000000, "353130")]
    public void MatchesTheRfc6238Vectors(long seconds, string expected)
    {
        var time = DateTimeOffset.FromUnixTimeSeconds(seconds);
        Assert.Equal(expected, Totp.Code(Secret, Totp.StepAt(time)));
        Assert.Equal(Totp.StepAt(time), Totp.Match(Secret, expected, time, null));
    }

    [Theory]
    [InlineData(-2, false)]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void AcceptsAtMostOneStepOfDrift(int drift, bool accepted)
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1234567890);
        var step = Totp.StepAt(now) + drift;
        Assert.Equal(accepted ? step : null, Totp.Match(Secret, Totp.Code(Secret, step), now, null));
    }

    [Fact]
    public void RejectsTheAcceptedStepAndOlderSteps()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1234567890);
        var step = Totp.StepAt(now);
        Assert.Null(Totp.Match(Secret, Totp.Code(Secret, step), now, step));
        Assert.Null(Totp.Match(Secret, Totp.Code(Secret, step - 1), now, step));
        Assert.Equal(step + 1, Totp.Match(Secret, Totp.Code(Secret, step + 1), now, step));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("05924")]
    [InlineData("0005924")]
    [InlineData(" 05924")]
    [InlineData("٠٠٥٩٢٤")]
    public void RejectsAnythingButSixAsciiDigits(string? code) =>
        Assert.Null(Totp.Match(Secret, code, DateTimeOffset.FromUnixTimeSeconds(1234567890), null));

    [Theory]
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("foobar", "MZXW6YTBOI")]
    [InlineData("12345678901234567890", "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ")]
    public void EncodesBase32WithoutPadding(string value, string expected) =>
        Assert.Equal(expected, Totp.Base32(Encoding.ASCII.GetBytes(value)));

    [Fact]
    public void BuildsAnEscapedKeyUri() =>
        Assert.Equal("otpauth://totp/Tronee:a%2Bb%40example.invalid?secret=ABC&issuer=Tronee&algorithm=SHA1&digits=6&period=30",
            Totp.Uri("ABC", "a+b@example.invalid"));
}
