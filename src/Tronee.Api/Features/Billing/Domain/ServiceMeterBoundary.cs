namespace Tronee.Api.Features.Billing.Domain;

internal readonly record struct MeterBoundaryScope(
    Guid PropertyId, Guid RentalUnitId, Guid ServiceTypeId, DateOnly BoundaryDate);

// The caller verifies persisted reading identity and historical provenance before constructing this fact.
internal sealed record MeterBoundaryEvidence(
    MeterBoundaryScope Scope,
    Guid ReadingId,
    string RawReading,
    Guid? EvidenceAssetId = null,
    bool IsVerifiedHistorical = false);

internal enum MeterBoundaryStatus
{
    Matched,
    InvalidPeriod,
    MissingEvidence,
    ConflictingEvidence,
    InvalidReading
}

internal sealed record MeterBoundaryMatch(
    MeterBoundaryStatus Status, MeterBoundaryEvidence? Evidence = null, MeterReading? BillingReading = null);

internal static class ServiceMeterBoundary
{
    public static MeterBoundaryMatch Match(
        MeterBoundaryScope scope, DateOnly priorMonth, MeterBoundaryEvidence? priorClose, MeterBoundaryEvidence? nextOpen)
    {
        var boundary = scope.BoundaryDate;
        if (boundary.Day != 1 || boundary == DateOnly.MinValue || priorMonth != boundary.AddMonths(-1))
            return new(MeterBoundaryStatus.InvalidPeriod);

        if (scope.PropertyId == Guid.Empty || scope.RentalUnitId == Guid.Empty || scope.ServiceTypeId == Guid.Empty)
            return new(MeterBoundaryStatus.ConflictingEvidence);

        if (priorClose is null || nextOpen is null || priorClose.ReadingId == Guid.Empty ||
            nextOpen.ReadingId == Guid.Empty || priorClose.EvidenceAssetId == Guid.Empty ||
            nextOpen.EvidenceAssetId == Guid.Empty)
            return new(MeterBoundaryStatus.MissingEvidence);

        if (priorClose.Scope != scope || priorClose != nextOpen)
            return new(MeterBoundaryStatus.ConflictingEvidence);

        var reading = new MeterReading(priorClose.RawReading, priorClose.IsVerifiedHistorical);
        if (!reading.TryGetDigits(out _, out _))
            return new(MeterBoundaryStatus.InvalidReading);

        return new(MeterBoundaryStatus.Matched, priorClose, reading);
    }
}
