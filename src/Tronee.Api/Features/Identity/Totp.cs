using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Tronee.Api.Features.Identity;

/// <summary>RFC 6238 with HMAC-SHA-1, six digits and a 30 second step.</summary>
internal static class Totp
{
    public const int SecretBytes = 20;
    private const int StepSeconds = 30;
    private const int Digits = 6;
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static long StepAt(DateTimeOffset time) => time.ToUnixTimeSeconds() / StepSeconds;

    public static string Code(ReadOnlySpan<byte> secret, long step)
    {
        Span<byte> counter = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(secret, counter, hash);
        var value = BinaryPrimitives.ReadInt32BigEndian(hash[(hash[^1] & 0x0f)..]) & 0x7fffffff;
        return (value % 1_000_000).ToString($"D{Digits}", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Returns the matching step, at most one step from now and newer than the last accepted step.</summary>
    public static long? Match(ReadOnlySpan<byte> secret, string? code, DateTimeOffset now, long? lastAcceptedStep)
    {
        if (code is not { Length: Digits } || !code.All(char.IsAsciiDigit))
        {
            return null;
        }

        var supplied = Encoding.ASCII.GetBytes(code);
        long? match = null;
        var current = StepAt(now);
        for (var step = current - 1; step <= current + 1; step++)
        {
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, step)), supplied) &&
                (lastAcceptedStep is null || step > lastAcceptedStep))
            {
                match ??= step;
            }
        }

        return match;
    }

    public static string Base32(ReadOnlySpan<byte> value)
    {
        var text = new StringBuilder((value.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var item in value)
        {
            buffer = (buffer << 8) | item;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                text.Append(Base32Alphabet[(buffer >> bits) & 31]);
            }

            buffer &= (1 << bits) - 1;
        }

        if (bits > 0)
        {
            text.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
        }

        return text.ToString();
    }

    public static string Uri(string secret, string account) =>
        $"otpauth://totp/Tronee:{System.Uri.EscapeDataString(account)}?secret={secret}&issuer=Tronee&algorithm=SHA1&digits={Digits}&period={StepSeconds}";
}
