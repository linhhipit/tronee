using System.Globalization;
using System.Numerics;

namespace Tronee.Api.Features.Billing.Domain;

internal readonly record struct ExactNumber : IComparable<ExactNumber>
{
    private readonly BigInteger denominator;

    public ExactNumber(BigInteger numerator, BigInteger denominator)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(denominator, BigInteger.Zero);

        var divisor = BigInteger.GreatestCommonDivisor(numerator, denominator);
        Numerator = numerator / divisor;
        this.denominator = Numerator.IsZero ? BigInteger.Zero : denominator / divisor;
    }

    public BigInteger Numerator { get; }
    public BigInteger Denominator => Numerator.IsZero ? BigInteger.One : denominator;

    public static bool TryParseReading(MeterReading reading, out ExactNumber value)
    {
        value = default;
        if (!reading.TryGetDigits(out var whole, out var fraction))
            return false;

        var integer = BigInteger.Parse(whole, NumberStyles.None, CultureInfo.InvariantCulture);
        if (fraction.IsEmpty)
        {
            value = new(integer, BigInteger.One);
            return true;
        }

        var scale = BigInteger.Pow(10, fraction.Length);
        var fractionalDigits = BigInteger.Parse(fraction, NumberStyles.None, CultureInfo.InvariantCulture);
        value = new(integer * scale + fractionalDigits, scale);
        return true;
    }

    public static ExactNumber operator +(ExactNumber left, ExactNumber right) => new(
        left.Numerator * right.Denominator + right.Numerator * left.Denominator,
        left.Denominator * right.Denominator);

    public static ExactNumber operator -(ExactNumber left, ExactNumber right) => new(
        left.Numerator * right.Denominator - right.Numerator * left.Denominator,
        left.Denominator * right.Denominator);

    public static ExactNumber operator *(ExactNumber value, long multiplier) =>
        new(value.Numerator * multiplier, value.Denominator);

    public int CompareTo(ExactNumber other) =>
        (Numerator * other.Denominator).CompareTo(other.Numerator * Denominator);

    public BigInteger Floor(out ExactNumber fraction)
    {
        var whole = BigInteger.DivRem(Numerator, Denominator, out var remainder);
        if (remainder.Sign < 0)
        {
            whole--;
            remainder += Denominator;
        }

        fraction = new(remainder, Denominator);
        return whole;
    }

    public BigInteger RoundToWholeVnd()
    {
        var whole = BigInteger.DivRem(BigInteger.Abs(Numerator), Denominator, out var remainder);
        if (remainder * 2 >= Denominator)
            whole++;

        return whole * Numerator.Sign;
    }
}
