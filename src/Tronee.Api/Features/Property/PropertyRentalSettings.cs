using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

internal sealed record SaveRentalPolicyRequest(int MinRentalMonths, int? MaxRentalMonths, int PaymentDay,
    Guid ContractTemplateId, string? RulesText, string? DepositMode, int? DepositMonths, decimal? DepositAmount);
internal sealed record SaveWholePropertyRentRequest(decimal? MonthlyRent);
internal sealed record PublishServicePriceRequest(string? PricingUnit, decimal UnitPrice, DateOnly EffectiveFrom,
    DateOnly? EffectiveTo, bool ClosePreviousPrice = false);
internal sealed record EndServicePriceRequest(DateOnly EffectiveTo);
internal sealed record ReviseServicePriceRequest(string? PricingUnit, decimal UnitPrice, DateOnly EffectiveFrom, DateOnly? EffectiveTo);
internal sealed record WithdrawServicePriceRequest(DateOnly EffectiveFrom, bool? ResumePreviousPrice);

internal sealed class PropertyRentalSettings(TroneeDbContext db, PropertyApplications applications, TimeProvider clock)
{
    public async Task<IResult> SavePolicyAsync(PropertyActor actor, Guid propertyId, SaveRentalPolicyRequest input,
        CancellationToken token)
    {
        var mode = input.DepositMode switch
        {
            "ByRentMonths" => RentalDepositMode.ByRentMonths,
            "FixedAmount" => RentalDepositMode.FixedAmount,
            _ => (RentalDepositMode)(-1)
        };
        var result = await new RentalPolicyConfiguration(new PolicyRepository(db, applications, actor, clock))
            .SaveAsync(actor, propertyId, new(input.MinRentalMonths, input.MaxRentalMonths, input.PaymentDay,
                input.ContractTemplateId, input.RulesText, mode, input.DepositMonths, input.DepositAmount), token);
        return result.Status switch
        {
            RentalPolicyStatus.Applied => Results.Ok(Project(result.Policy!.Terms)),
            RentalPolicyStatus.ResourceUnavailable => PropertyEndpoints.NotFound(),
            RentalPolicyStatus.PropertyIneligible => PropertyEndpoints.Conflict("property_not_approved", "Tài sản chưa được duyệt."),
            RentalPolicyStatus.MissingTemplate => PropertyEndpoints.Invalid("property_invalid_template",
                "Vui lòng chọn mẫu hợp đồng đang hoạt động."),
            _ => PropertyEndpoints.Invalid("property_invalid_policy", "Vui lòng kiểm tra thời hạn thuê, hạn thanh toán (ngày 2 đến 28) và tiền cọc.")
        };
    }

    public async Task<IResult> GetPolicyAsync(PropertyActor actor, Guid id, CancellationToken token)
    {
        var result = await (from property in db.Set<PropertyRow>().AsNoTracking()
                            join policy in db.Set<PropertyPolicyRow>().AsNoTracking() on property.Id equals policy.RentalPropertyId
                            where property.Id == id && property.OwnerUserId == actor.UserId && property.DeletedAt == null
                            select new { Policy = policy, property.RulesText }).SingleOrDefaultAsync(token);
        if (result is null)
            return PropertyEndpoints.NotFound();
        var row = result.Policy;
        return Results.Ok(Project(new(row.MinRentalMonths, row.MaxRentalMonths, row.PaymentDay, row.ContractTemplateId,
            result.RulesText, row.DepositMode, row.DepositMonths, row.DepositAmount)));
    }

    public async Task<IResult> SavePriceAsync(PropertyActor actor, Guid id, Guid serviceTypeId,
        PublishServicePriceRequest input, CancellationToken token)
    {
        var service = new PropertyServicePrices(new PriceRepository(db, applications, actor), clock);
        return PriceResult(await service.PublishAsync(actor, id,
            new(serviceTypeId, ParseUnit(input.PricingUnit), input.UnitPrice, input.EffectiveFrom, input.EffectiveTo, input.ClosePreviousPrice), token));
    }

    public async Task<IResult> EndPriceAsync(PropertyActor actor, Guid id, Guid serviceTypeId,
        EndServicePriceRequest input, CancellationToken token)
    {
        var service = new PropertyServicePrices(new PriceRepository(db, applications, actor), clock);
        return PriceResult(await service.EndAsync(actor, id, serviceTypeId, input.EffectiveTo, token));
    }

    public async Task<IResult> RevisePriceAsync(PropertyActor actor, Guid id, Guid serviceTypeId,
        ReviseServicePriceRequest input, CancellationToken token)
    {
        var service = new PropertyServicePrices(new PriceRepository(db, applications, actor), clock);
        return PriceResult(await service.ReviseAsync(actor, id,
            new(serviceTypeId, input.EffectiveFrom, ParseUnit(input.PricingUnit), input.UnitPrice, input.EffectiveTo), token));
    }

    public async Task<IResult> WithdrawPriceAsync(PropertyActor actor, Guid id, Guid serviceTypeId,
        WithdrawServicePriceRequest input, CancellationToken token)
    {
        var service = new PropertyServicePrices(new PriceRepository(db, applications, actor), clock);
        return PriceResult(await service.WithdrawAsync(actor, id,
            new(serviceTypeId, input.EffectiveFrom, input.ResumePreviousPrice), token));
    }

    public async Task<IResult> GetPricesAsync(PropertyActor actor, Guid id, DateOnly? day, CancellationToken token)
    {
        var repository = new PriceRepository(db, applications, actor);
        var service = new PropertyServicePrices(repository, clock);
        var prices = day is { } effectiveOn ? await service.GetEffectivePricesAsync(id, effectiveOn, token)
            : await repository.ReadHistoryAsync(id, token);
        return prices is null ? PropertyEndpoints.NotFound() : Results.Ok(prices.Select(ProjectPrice));
    }

    public async Task<IResult> SaveMonthlyRentAsync(PropertyActor actor, Guid propertyId,
        SaveWholePropertyRentRequest input, CancellationToken token)
    {
        if (!PropertySubmission.IsRent(input.MonthlyRent))
            return PropertyEndpoints.Invalid("property_invalid_rent", "Vui lòng kiểm tra giá thuê nguyên căn.");

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: true, token);
        if (property is null)
            return PropertyEndpoints.NotFound();

        if (property.Status is not (PropertyStatus.Hidden or PropertyStatus.Published))
            return PropertyEndpoints.Conflict("property_not_approved", "Tài sản chưa được duyệt.");

        if (property.Type.RentalMode != "WholeProperty")
            return PropertyEndpoints.Conflict("property_not_whole_property",
                "Chỉ tài sản cho thuê nguyên căn mới cấu hình giá thuê tháng trên tài sản.");

        property.MonthlyRent = input.MonthlyRent;
        property.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Ok(new
        {
            property.Id,
            property.MonthlyRent,
            Status = property.Status.ToString(),
            property.UpdatedAt
        });
    }

    private static object Project(RentalPolicyInput terms) => new
    {
        terms.MinRentalMonths,
        terms.MaxRentalMonths,
        terms.PaymentDay,
        ContractTemplateId = terms.TemplateId,
        terms.RulesText,
        DepositMode = terms.DepositMode.ToString(),
        terms.DepositMonths,
        DepositAmount = terms.DepositAmountVnd
    };

    private static ServicePricing ParseUnit(string? unit) => unit switch
    {
        "MeterReading" => ServicePricing.MeterReading,
        "PerMonth" => ServicePricing.PerMonth,
        "PerPersonPerMonth" => ServicePricing.PerPersonPerMonth,
        _ => (ServicePricing)(-1)
    };

    private static object? ProjectPrice(ServicePriceVersion? price) => price is null ? null : new
    {
        price.ServiceTypeId,
        PricingUnit = price.Method.ToString(),
        UnitPrice = price.UnitPriceVnd,
        price.EffectiveFrom,
        EffectiveTo = price.EffectiveToExclusive,
        price.PublishedAt
    };

    private static IResult PriceResult(PropertyServicePriceChange result) => result.Status switch
    {
        PropertyServicePriceStatus.Applied when result.Revised is { } revised => Results.Ok(new { Revised = ProjectPrice(revised) }),
        PropertyServicePriceStatus.Applied when result.Withdrawn is { } withdrawn =>
            Results.Ok(new { Withdrawn = ProjectPrice(withdrawn), Resumed = ProjectPrice(result.Resumed) }),
        PropertyServicePriceStatus.Applied => Results.Ok(new { Added = ProjectPrice(result.Added), Closed = ProjectPrice(result.Closed) }),
        PropertyServicePriceStatus.ResourceUnavailable => PropertyEndpoints.NotFound(),
        PropertyServicePriceStatus.PropertyIneligible => PropertyEndpoints.Conflict("property_not_approved", "Tài sản chưa được duyệt."),
        PropertyServicePriceStatus.OverlappingPeriod => PropertyEndpoints.Conflict("property_service_price_overlap",
            "Khoảng hiệu lực trùng với một mức giá đã lưu."),
        PropertyServicePriceStatus.NoPriceToEnd => PropertyEndpoints.Conflict("property_service_price_missing",
            "Không có mức giá đang áp dụng để kết thúc vào ngày này."),
        PropertyServicePriceStatus.PriceNotFound => IdentityEndpoints.Problem(404, "property_service_price_not_found",
            "Không tìm thấy mức giá bắt đầu từ ngày này."),
        PropertyServicePriceStatus.AlreadyEffective => PropertyEndpoints.Conflict("property_service_price_started",
            "Mức giá này đã tới ngày áp dụng nên không thể sửa hoặc rút."),
        PropertyServicePriceStatus.PreviousPriceChoiceRequired => PropertyEndpoints.Conflict("property_service_price_choice_required",
            "Hãy chọn để giá trước tiếp tục áp dụng hoặc ngừng thu từ ngày này."),
        PropertyServicePriceStatus.NoPriceToResume => PropertyEndpoints.Conflict("property_service_price_no_previous",
            "Không có mức giá trước để tiếp tục áp dụng."),
        _ => PropertyEndpoints.Invalid("property_invalid_service_price", "Vui lòng kiểm tra dịch vụ, đơn giá và ngày hiệu lực.")
    };

    private sealed class PolicyRepository(TroneeDbContext db, PropertyApplications applications, PropertyActor actor,
        TimeProvider clock) : IRentalPolicyRepository
    {
        public async Task<RentalPolicyResult> UpdateAsync(Guid id, Func<RoomingProperty?, RentalPolicyResult> evaluate,
            CancellationToken token)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            var property = await applications.FindOwnedAsync(actor, id, forUpdate: true, token);
            var result = evaluate(property?.Visibility());
            if (property is null || result.Policy is not { } policy)
                return result;
            var terms = policy.Terms;
            if (!await db.Set<ContractTemplateRow>().AnyAsync(row => row.Id == terms.TemplateId && row.IsActive, token))
                return new(RentalPolicyStatus.MissingTemplate);

            var row = await db.Set<PropertyPolicyRow>().FindAsync([id], token);
            if (row is null)
            {
                row = new() { RentalPropertyId = id };
                db.Add(row);
            }
            row.MinRentalMonths = (short)terms.MinRentalMonths;
            row.MaxRentalMonths = (short?)terms.MaxRentalMonths;
            row.DepositMode = terms.DepositMode;
            row.DepositMonths = (short?)terms.DepositMonths;
            row.DepositAmount = terms.DepositAmountVnd;
            row.PaymentDay = (short)terms.PaymentDay;
            row.ContractTemplateId = terms.TemplateId;
            property.RulesText = terms.RulesText;
            property.UpdatedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return result;
        }
    }

    private sealed class PriceRepository(TroneeDbContext db, PropertyApplications applications, PropertyActor actor)
        : IPropertyServicePriceRepository
    {
        public async Task<PropertyServicePriceChange> UpdateAsync(Guid id, Guid serviceTypeId,
            Func<PropertyServicePriceState, PropertyServicePriceChange> evaluate, CancellationToken token)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            // The parent lock serializes even the first price for a service, when there is no history row to lock.
            var property = await applications.FindOwnedAsync(actor, id, forUpdate: true, token);
            if (property is null)
                return new(PropertyServicePriceStatus.ResourceUnavailable);

            var serviceType = await db.Set<BillingServiceTypeRow>().Where(row => row.Id == serviceTypeId)
                .Select(row => new BillingServiceType(row.Id, row.IsActive, row.MeterUnit)).SingleOrDefaultAsync(token);
            var history = await db.Set<PropertyServicePriceRow>().Include(row => row.Publication)
                .Where(row => row.RentalPropertyId == id && row.ServiceTypeId == serviceTypeId).ToListAsync(token);
            var change = evaluate(new(property.Visibility(), serviceType, history.Select(row => row.ToDomain()).ToArray()));
            if (change.Status != PropertyServicePriceStatus.Applied)
                return change;

            if (change.Closed is { } closed)
                history.Single(row => row.EffectiveFrom == closed.EffectiveFrom).EffectiveTo = closed.EffectiveToExclusive;
            if (change.Resumed is { } resumed)
                history.Single(row => row.EffectiveFrom == resumed.EffectiveFrom).EffectiveTo = resumed.EffectiveToExclusive;
            if (change.Withdrawn is { } withdrawn)
            {
                var row = history.Single(item => item.EffectiveFrom == withdrawn.EffectiveFrom);
                if (row.Publication is { } publication)
                    db.Remove(publication);
                db.Remove(row);
            }
            if (change.Revised is { } revised)
            {
                var row = history.Single(item => item.EffectiveFrom == revised.EffectiveFrom);
                row.PricingUnit = revised.Method;
                row.UnitPrice = revised.UnitPriceVnd;
                row.EffectiveTo = revised.EffectiveToExclusive;
                row.Publication ??= new() { RentalPropertyId = id, ServiceTypeId = serviceTypeId, EffectiveFrom = revised.EffectiveFrom };
                row.Publication.PublishedAt = revised.PublishedAt!.Value;
            }
            if (change.Added is { } added)
            {
                db.Add(new PropertyServicePriceRow
                {
                    RentalPropertyId = id,
                    ServiceTypeId = serviceTypeId,
                    PricingUnit = added.Method,
                    UnitPrice = added.UnitPriceVnd,
                    EffectiveFrom = added.EffectiveFrom,
                    EffectiveTo = added.EffectiveToExclusive,
                    Publication = new()
                    {
                        RentalPropertyId = id,
                        ServiceTypeId = serviceTypeId,
                        EffectiveFrom = added.EffectiveFrom,
                        PublishedAt = added.PublishedAt!.Value
                    }
                });
            }
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return change;
        }

        public async Task<IReadOnlyList<ServicePriceVersion>?> ReadHistoryAsync(Guid id, CancellationToken token)
        {
            if (!await db.Set<PropertyRow>().AnyAsync(row =>
                    row.Id == id && row.OwnerUserId == actor.UserId && row.DeletedAt == null, token))
                return null;
            var history = await db.Set<PropertyServicePriceRow>().AsNoTracking().Include(row => row.Publication)
                .Where(row => row.RentalPropertyId == id).OrderBy(row => row.ServiceTypeId).ThenBy(row => row.EffectiveFrom)
                .ToListAsync(token);
            return history.Select(row => row.ToDomain()).ToArray();
        }
    }
}
