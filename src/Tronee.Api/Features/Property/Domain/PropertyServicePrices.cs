using Tronee.Api.Features.Billing.Domain;

namespace Tronee.Api.Features.Property.Domain;

internal sealed record BillingServiceType(Guid Id, bool IsActive, string? MeterUnit);

internal sealed record PublishServicePrice(
    Guid ServiceTypeId,
    ServicePricing PricingUnit,
    decimal UnitPriceVnd,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveToExclusive,
    bool ClosePreviousPrice = false);

/// <summary>New terms for the upcoming price that starts on EffectiveFrom. The start itself never moves.</summary>
internal sealed record ReviseServicePrice(
    Guid ServiceTypeId,
    DateOnly EffectiveFrom,
    ServicePricing PricingUnit,
    decimal UnitPriceVnd,
    DateOnly? EffectiveToExclusive);

/// <summary>
/// ResumePreviousPrice is the choice between charging the price that ends on EffectiveFrom again (true) and charging
/// nothing from that day (false). Null means that the caller has not chosen.
/// </summary>
internal sealed record WithdrawServicePrice(Guid ServiceTypeId, DateOnly EffectiveFrom, bool? ResumePreviousPrice);

internal enum PropertyServicePriceStatus
{
    Applied,
    ResourceUnavailable,
    PropertyIneligible,
    InvalidServiceType,
    InvalidPricingUnit,
    InvalidUnitPrice,
    InvalidEffectivePeriod,
    OverlappingPeriod,
    NoPriceToEnd,
    PriceNotFound,
    AlreadyEffective,
    PreviousPriceChoiceRequired,
    NoPriceToResume
}

internal readonly record struct PropertyServicePriceChange(
    PropertyServicePriceStatus Status,
    ServicePriceVersion? Added = null,
    ServicePriceVersion? Closed = null,
    ServicePriceVersion? Revised = null,
    ServicePriceVersion? Withdrawn = null,
    ServicePriceVersion? Resumed = null);

internal sealed record PropertyServicePriceState(
    RoomingProperty? Property, BillingServiceType? ServiceType, IReadOnlyList<ServicePriceVersion> History);

internal interface IPropertyServicePriceRepository
{
    // Serialize by property and service even when there are no prices yet. Evaluate with authoritative
    // property, catalog and service history inside the transaction. Commit the publication and all
    // changes together only when Applied.
    Task<PropertyServicePriceChange> UpdateAsync(
        Guid propertyId, Guid serviceTypeId, Func<PropertyServicePriceState, PropertyServicePriceChange> evaluate,
        CancellationToken cancellationToken);

    // Return complete committed history for the property. Null means unavailable, empty means verified absence.
    Task<IReadOnlyList<ServicePriceVersion>?> ReadHistoryAsync(Guid propertyId, CancellationToken cancellationToken);
}

internal sealed class PropertyServicePrices(IPropertyServicePriceRepository repository, TimeProvider clock)
{
    private static readonly long VietnamOffsetTicks = TimeSpan.FromHours(7).Ticks;

    public Task<PropertyServicePriceChange> PublishAsync(
        PropertyActor actor, Guid propertyId, PublishServicePrice input, CancellationToken cancellationToken) =>
        repository.UpdateAsync(propertyId, input.ServiceTypeId, state => Publish(actor, propertyId, input, state),
            cancellationToken);

    public Task<PropertyServicePriceChange> EndAsync(
        PropertyActor actor, Guid propertyId, Guid serviceTypeId, DateOnly effectiveToExclusive,
        CancellationToken cancellationToken) =>
        repository.UpdateAsync(propertyId, serviceTypeId, state => End(actor, propertyId, serviceTypeId,
            effectiveToExclusive, state), cancellationToken);

    public Task<PropertyServicePriceChange> ReviseAsync(
        PropertyActor actor, Guid propertyId, ReviseServicePrice input, CancellationToken cancellationToken) =>
        repository.UpdateAsync(propertyId, input.ServiceTypeId, state => Revise(actor, propertyId, input, state),
            cancellationToken);

    public Task<PropertyServicePriceChange> WithdrawAsync(
        PropertyActor actor, Guid propertyId, WithdrawServicePrice input, CancellationToken cancellationToken) =>
        repository.UpdateAsync(propertyId, input.ServiceTypeId, state => Withdraw(actor, propertyId, input, state),
            cancellationToken);

    public async Task<IReadOnlyList<ServicePriceVersion>?> GetEffectivePricesAsync(
        Guid propertyId, DateOnly day, CancellationToken cancellationToken)
    {
        var history = await repository.ReadHistoryAsync(propertyId, cancellationToken);
        if (history is null || history.Any(price => price.PropertyId != propertyId))
            return null;

        var active = history.Where(price => IsEffectiveOn(price, day)).OrderBy(price => price.ServiceTypeId).ToList();
        if (active.Select(price => price.ServiceTypeId).Distinct().Count() != active.Count)
            return null;

        return active.AsReadOnly();
    }

    public async Task<ServicePeriodPriceSource?> GetBillingSourceAsync(
        Guid propertyId, DateOnly billingMonth, CancellationToken cancellationToken)
    {
        var history = await repository.ReadHistoryAsync(propertyId, cancellationToken);
        if (history is null)
            return null;

        var chargedServices = history.Where(price => IsEffectiveOn(price, billingMonth))
            .Select(price => price.ServiceTypeId).Distinct().Order().ToList().AsReadOnly();
        return new(propertyId, billingMonth, chargedServices, history);
    }

    public async Task<bool> CanAdvertiseAsFreeAsync(
        Guid propertyId, Guid serviceTypeId, DateOnly day, bool confirmedIncludedInRent,
        CancellationToken cancellationToken)
    {
        if (!confirmedIncludedInRent || serviceTypeId == Guid.Empty)
            return false;

        var prices = await GetEffectivePricesAsync(propertyId, day, cancellationToken);
        return prices is not null && prices.All(price => price.ServiceTypeId != serviceTypeId);
    }

    private PropertyServicePriceChange Publish(
        PropertyActor actor, Guid propertyId, PublishServicePrice input, PropertyServicePriceState state)
    {
        if (CheckAccess(actor, propertyId, state.Property) is { } denied)
            return new(denied);

        var publishedAt = clock.GetUtcNow();
        if (CheckTerms(input.ServiceTypeId, state.ServiceType, input.PricingUnit, input.UnitPriceVnd,
                input.EffectiveFrom, input.EffectiveToExclusive, publishedAt) is { } invalid)
            return new(invalid);

        ServicePriceVersion? closed = null;
        if (input.ClosePreviousPrice)
        {
            var closure = CloseAt(state.History, input.EffectiveFrom);
            if (closure.Status != PropertyServicePriceStatus.Applied)
                return closure;

            closed = closure.Closed;
        }

        var added = new ServicePriceVersion(propertyId, input.ServiceTypeId, input.UnitPriceVnd,
            input.EffectiveFrom, input.EffectiveToExclusive, publishedAt, input.PricingUnit);
        if (state.History.Any(existing => existing.EffectiveFrom != closed?.EffectiveFrom && Overlaps(existing, added)))
            return new(PropertyServicePriceStatus.OverlappingPeriod);

        return new(PropertyServicePriceStatus.Applied, Added: added, Closed: closed);
    }

    private PropertyServicePriceChange End(
        PropertyActor actor, Guid propertyId, Guid serviceTypeId, DateOnly end, PropertyServicePriceState state)
    {
        if (CheckAccess(actor, propertyId, state.Property) is { } denied)
            return new(denied);

        if (serviceTypeId == Guid.Empty || state.ServiceType?.Id != serviceTypeId)
            return new(PropertyServicePriceStatus.InvalidServiceType);

        if (!IsNextBusinessMonth(end, clock.GetUtcNow()))
            return new(PropertyServicePriceStatus.InvalidEffectivePeriod);

        return CloseAt(state.History, end);
    }

    private PropertyServicePriceChange Revise(
        PropertyActor actor, Guid propertyId, ReviseServicePrice input, PropertyServicePriceState state)
    {
        if (CheckAccess(actor, propertyId, state.Property) is { } denied)
            return new(denied);

        var now = clock.GetUtcNow();
        if (FindUpcoming(state.History, input.EffectiveFrom, now, out var current) is { } refused)
            return new(refused);

        if (CheckTerms(input.ServiceTypeId, state.ServiceType, input.PricingUnit, input.UnitPriceVnd,
                input.EffectiveFrom, input.EffectiveToExclusive, now) is { } invalid)
            return new(invalid);

        var revised = current! with
        {
            Method = input.PricingUnit,
            UnitPriceVnd = input.UnitPriceVnd,
            EffectiveToExclusive = input.EffectiveToExclusive,
            PublishedAt = now
        };
        return state.History.Any(other => other.EffectiveFrom != revised.EffectiveFrom && Overlaps(other, revised))
            ? new(PropertyServicePriceStatus.OverlappingPeriod)
            : new(PropertyServicePriceStatus.Applied, Revised: revised);
    }

    private PropertyServicePriceChange Withdraw(
        PropertyActor actor, Guid propertyId, WithdrawServicePrice input, PropertyServicePriceState state)
    {
        if (CheckAccess(actor, propertyId, state.Property) is { } denied)
            return new(denied);

        // The catalog entry may be inactive by now: that must not keep an unwanted price alive.
        if (FindUpcoming(state.History, input.EffectiveFrom, clock.GetUtcNow(), out var withdrawn) is { } refused)
            return new(refused);

        // Either choice changes what tenants pay, so it is never guessed for the caller.
        var previous = state.History.FirstOrDefault(price => price.EffectiveToExclusive == input.EffectiveFrom);
        if (previous is null)
            return input.ResumePreviousPrice == true
                ? new(PropertyServicePriceStatus.NoPriceToResume)
                : new(PropertyServicePriceStatus.Applied, Withdrawn: withdrawn);

        if (input.ResumePreviousPrice is not { } resume)
            return new(PropertyServicePriceStatus.PreviousPriceChoiceRequired);

        if (!resume)
            return new(PropertyServicePriceStatus.Applied, Withdrawn: withdrawn);

        var resumed = previous with { EffectiveToExclusive = null };
        return state.History.Any(other => other != previous && other != withdrawn && Overlaps(other, resumed))
            ? new(PropertyServicePriceStatus.OverlappingPeriod)
            : new(PropertyServicePriceStatus.Applied, Withdrawn: withdrawn, Resumed: resumed);
    }

    private static PropertyServicePriceStatus? FindUpcoming(
        IReadOnlyList<ServicePriceVersion> history, DateOnly effectiveFrom, DateTimeOffset now, out ServicePriceVersion? price)
    {
        price = history.SingleOrDefault(row => row.EffectiveFrom == effectiveFrom);
        if (price is null)
            return PropertyServicePriceStatus.PriceNotFound;

        return now.UtcTicks + VietnamOffsetTicks < effectiveFrom.ToDateTime(TimeOnly.MinValue).Ticks
            ? null
            : PropertyServicePriceStatus.AlreadyEffective;
    }

    private static PropertyServicePriceStatus? CheckTerms(Guid serviceTypeId, BillingServiceType? serviceType,
        ServicePricing unit, decimal unitPrice, DateOnly from, DateOnly? toExclusive, DateTimeOffset publishedAt)
    {
        if (serviceTypeId == Guid.Empty || serviceType is not { IsActive: true } service || service.Id != serviceTypeId)
            return PropertyServicePriceStatus.InvalidServiceType;

        if (!Enum.IsDefined(unit) || unit == ServicePricing.MeterReading && string.IsNullOrWhiteSpace(service.MeterUnit))
            return PropertyServicePriceStatus.InvalidPricingUnit;

        if (InvoiceMoney.ValidateInput(unitPrice) is not null)
            return PropertyServicePriceStatus.InvalidUnitPrice;

        return !IsNextBusinessMonth(from, publishedAt) || toExclusive is { } end && (end.Day != 1 || end <= from)
            ? PropertyServicePriceStatus.InvalidEffectivePeriod
            : null;
    }

    private static PropertyServicePriceChange CloseAt(IReadOnlyList<ServicePriceVersion> history, DateOnly end)
    {
        ServicePriceVersion? previous = null;
        foreach (var price in history)
        {
            if (price.EffectiveFrom >= end || !IsEffectiveOn(price, end))
                continue;

            if (previous is not null)
                return new(PropertyServicePriceStatus.OverlappingPeriod);

            previous = price;
        }

        return previous is null
            ? new(PropertyServicePriceStatus.NoPriceToEnd)
            : new(PropertyServicePriceStatus.Applied, Closed: previous with { EffectiveToExclusive = end });
    }

    private static PropertyServicePriceStatus? CheckAccess(PropertyActor actor, Guid propertyId, RoomingProperty? property)
    {
        if (property is null || !PropertyVisibility.CanManageProperty(actor, propertyId, property))
            return PropertyServicePriceStatus.ResourceUnavailable;

        return property.Status is PropertyStatus.Hidden or PropertyStatus.Published
            ? null
            : PropertyServicePriceStatus.PropertyIneligible;
    }

    private static bool IsNextBusinessMonth(DateOnly effectiveFrom, DateTimeOffset now)
    {
        if (effectiveFrom.Day != 1 || effectiveFrom == DateOnly.MinValue)
            return false;

        var businessTicks = now.UtcTicks + VietnamOffsetTicks;
        return businessTicks >= effectiveFrom.AddMonths(-1).ToDateTime(TimeOnly.MinValue).Ticks &&
            businessTicks < effectiveFrom.ToDateTime(TimeOnly.MinValue).Ticks;
    }

    private static bool IsEffectiveOn(ServicePriceVersion price, DateOnly day) =>
        price.EffectiveFrom <= day && (price.EffectiveToExclusive is null || day < price.EffectiveToExclusive);

    private static bool Overlaps(ServicePriceVersion first, ServicePriceVersion second) =>
        (second.EffectiveToExclusive is null || first.EffectiveFrom < second.EffectiveToExclusive) &&
        (first.EffectiveToExclusive is null || second.EffectiveFrom < first.EffectiveToExclusive);
}
