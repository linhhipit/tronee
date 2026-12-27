namespace Tronee.Api.Features.Payments.Persistence;

internal static class PaymentInstant
{
    internal static (DateTimeOffset MicrosecondUtc, short TickRemainder) Split(DateTimeOffset value)
    {
        var utcTicks = value.UtcTicks;
        // Npgsql maps the entire first microsecond to -infinity after truncation.
        if (utcTicks < TimeSpan.TicksPerMicrosecond)
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }

        var remainder = (short)(utcTicks % TimeSpan.TicksPerMicrosecond);
        return (new DateTimeOffset(utcTicks - remainder, TimeSpan.Zero), remainder);
    }

    internal static DateTimeOffset? Restore(DateTimeOffset microsecondUtc, short? tickRemainder)
    {
        if (microsecondUtc.Offset != TimeSpan.Zero || microsecondUtc == DateTimeOffset.MinValue ||
            microsecondUtc.UtcTicks % TimeSpan.TicksPerMicrosecond != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(microsecondUtc));
        }

        if (tickRemainder is < 0 or > 9)
        {
            throw new ArgumentOutOfRangeException(nameof(tickRemainder));
        }

        // A missing remainder cannot establish an exact instant.
        return tickRemainder is short ticks ? microsecondUtc.AddTicks(ticks) : null;
    }
}
