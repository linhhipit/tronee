namespace Tronee.Api.Features.Billing.Domain;

internal sealed record ServicePriceVersion(
    Guid PropertyId,
    Guid ServiceTypeId,
    decimal UnitPriceVnd,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveToExclusive,
    DateTimeOffset? PublishedAt,
    ServicePricing Method);

// Billing supplies a complete, verified projection of the chargeable services for this property and month.
// An empty set represents a deliberate absence of charges. Null represents unavailable data.
internal sealed record ServicePeriodPriceSource(
    Guid PropertyId,
    DateOnly BillingMonth,
    IReadOnlyCollection<Guid>? ChargedServiceTypeIds,
    IReadOnlyList<ServicePriceVersion>? History);

internal enum ServicePeriodPriceStatus
{
    Selected,
    MissingActivePrices,
    InvalidPeriod,
    MissingConfiguration,
    InvalidConfiguration,
    ConflictingConfiguration
}

internal sealed record ServicePeriodPriceSelection(
    ServicePeriodPriceStatus Status,
    IReadOnlyList<ServicePriceVersion> Prices,
    IReadOnlyList<Guid> MissingServiceTypeIds);

internal static class ServicePeriodPrices
{
    private const decimal MaxUnitPriceVnd = 999_999_999_999.99m;
    private static readonly long VietnamOffsetTicks = TimeSpan.FromHours(7).Ticks;

    public static ServicePeriodPriceSelection Select(
        Guid propertyId, DateOnly billingMonth, ServicePeriodPriceSource? source)
    {
        if (billingMonth.Day != 1)
            return Rejected(ServicePeriodPriceStatus.InvalidPeriod);

        if (propertyId == Guid.Empty)
            return Rejected(ServicePeriodPriceStatus.InvalidConfiguration);

        if (source is null)
            return Rejected(ServicePeriodPriceStatus.MissingConfiguration);

        if (source.PropertyId != propertyId || source.BillingMonth != billingMonth)
            return Rejected(ServicePeriodPriceStatus.ConflictingConfiguration);

        if (source.ChargedServiceTypeIds is null || source.History is null)
            return Rejected(ServicePeriodPriceStatus.MissingConfiguration);

        var chargedServices = source.ChargedServiceTypeIds.ToHashSet();
        if (chargedServices.Contains(Guid.Empty))
            return Rejected(ServicePeriodPriceStatus.InvalidConfiguration);

        if (chargedServices.Count != source.ChargedServiceTypeIds.Count)
            return Rejected(ServicePeriodPriceStatus.ConflictingConfiguration);

        var history = source.History.ToArray();
        foreach (var version in history)
        {
            if (version is null || version.PublishedAt is not { } publishedAt)
                return Rejected(ServicePeriodPriceStatus.MissingConfiguration);

            if (version.PropertyId != propertyId)
                return Rejected(ServicePeriodPriceStatus.ConflictingConfiguration);

            if (!IsValidVersion(version, publishedAt))
                return Rejected(ServicePeriodPriceStatus.InvalidConfiguration);
        }

        var activePrices = new List<ServicePriceVersion>();
        foreach (var serviceHistory in history.GroupBy(version => version.ServiceTypeId).OrderBy(group => group.Key))
        {
            ServicePriceVersion? previous = null;
            foreach (var version in serviceHistory.OrderBy(version => version.EffectiveFrom))
            {
                if (previous is not null &&
                    (previous.EffectiveToExclusive is null || previous.EffectiveToExclusive > version.EffectiveFrom))
                    return Rejected(ServicePeriodPriceStatus.ConflictingConfiguration);

                if (version.EffectiveFrom <= billingMonth &&
                    (version.EffectiveToExclusive is null || version.EffectiveToExclusive > billingMonth))
                {
                    if (!chargedServices.Contains(version.ServiceTypeId))
                        return Rejected(ServicePeriodPriceStatus.ConflictingConfiguration);

                    activePrices.Add(version);
                }

                previous = version;
            }
        }

        var missingServiceTypeIds = chargedServices.Except(activePrices.Select(price => price.ServiceTypeId))
            .Order().ToList().AsReadOnly();
        var status = missingServiceTypeIds.Count == 0
            ? ServicePeriodPriceStatus.Selected
            : ServicePeriodPriceStatus.MissingActivePrices;

        return new(status, activePrices.AsReadOnly(), missingServiceTypeIds);
    }

    public static InvoiceIssueCode? ValidateUnitPrice(decimal? price)
    {
        if (price is not { } value)
            return InvoiceIssueCode.MissingRequiredData;
        if (value is < -MaxUnitPriceVnd or > MaxUnitPriceVnd)
            return InvoiceIssueCode.OutOfRange;
        if (value <= 0 || value % 0.01m != 0)
            return InvoiceIssueCode.InvalidConfiguration;

        return null;
    }

    private static bool IsValidVersion(ServicePriceVersion version, DateTimeOffset publishedAt)
    {
        var effectiveFrom = version.EffectiveFrom;
        if (version.ServiceTypeId == Guid.Empty || ValidateUnitPrice(version.UnitPriceVnd) is not null ||
            !Enum.IsDefined(version.Method) ||
            effectiveFrom.Day != 1 || effectiveFrom == DateOnly.MinValue)
            return false;

        if (version.EffectiveToExclusive is { } end && (end.Day != 1 || end <= effectiveFrom))
            return false;

        // Compare the actual publication instant against the two Vietnamese calendar boundaries.
        var localPublicationTicks = publishedAt.UtcTicks + VietnamOffsetTicks;
        var startOfNoticeMonth = effectiveFrom.AddMonths(-1).ToDateTime(TimeOnly.MinValue).Ticks;
        var startOfEffectiveMonth = effectiveFrom.ToDateTime(TimeOnly.MinValue).Ticks;
        return localPublicationTicks >= startOfNoticeMonth && localPublicationTicks < startOfEffectiveMonth;
    }

    private static ServicePeriodPriceSelection Rejected(ServicePeriodPriceStatus status) => new(status, [], []);
}
