using System.Data;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Rental;

internal sealed record RentalPlaceSummary(Guid PropertyId, Guid? RoomId, string PropertyName, string? RoomNumber,
    string AddressLine, string? WardName, string? ProvinceName);
internal sealed record RentalPriceOption(int? Occupants, decimal MonthlyRent, decimal DepositAmount);
internal sealed record RentalTermsResponse(RentalPlaceSummary Place, int? MaxOccupants, int MinimumMonths, int? MaximumMonths,
    int PaymentDay, string? RulesText, DateOnly EarliestStartDate, IReadOnlyList<RentalPriceOption> Prices,
    bool AcceptsRequests, bool IsOwner, bool HasCurrentKyc);

internal sealed record RentalRequestTerms(DateOnly StartDate, DateOnly EndDate, int Occupants, decimal MonthlyRent,
    decimal DepositAmount, int PaymentDay, string? RulesText);
internal sealed record RentalDepositView(string Status, DateTimeOffset PaymentDeadlineAt);
internal sealed record TenantDeposit(Guid RentalRequestId, string RequestStatus, string Status, decimal Amount,
    string Currency, DateTimeOffset PaymentDeadlineAt, string NextAction)
{
    internal static string ActionFor(RentalDepositStatus status, bool hasSignal, DateTimeOffset deadline, DateTimeOffset now) =>
        status switch
        {
            RentalDepositStatus.PendingPayment when hasSignal => "AwaitResolution",
            RentalDepositStatus.PendingPayment when now >= deadline => "DeadlineReached",
            RentalDepositStatus.PendingPayment => "PaymentUnavailable",
            RentalDepositStatus.Held => "ViewContract",
            _ => "None"
        };
}

internal sealed record TenantRentalRequest(Guid Id, string Status, RentalPlaceSummary Place, RentalRequestTerms Terms,
    string? RejectedReason, RentalDepositView? Deposit, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, bool CanWithdraw);

// The landlord sees the name the applicant chose and nothing else about them:
// no account ID, legal name, contact details, documents or KYC state.
internal sealed record LandlordRentalRequest(Guid Id, string Status, string? ApplicantDisplayName, RentalPlaceSummary Place,
    RentalRequestTerms Terms, string? RejectedReason, RentalDepositView? Deposit, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, bool CanDecide);

internal sealed record RentalRequestPage<T>(IReadOnlyList<T> Items, int Total, int Offset, int Limit);

internal sealed class RentalRequestQueries(TroneeDbContext db, RentalPlaces places, IPropertyVerification verification,
    TimeProvider clock, IDepositPaymentSignals signals)
{
    private const int PageSize = 20;

    public async Task<RentalTermsResponse?> GetTermsAsync(Guid actorId, RentalTarget target, CancellationToken token)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        if (await places.FindAsync(target, token) is not { IsPublic: true, Policy: { } policy } place)
            return null;

        var area = await db.Set<WardRow>().AsNoTracking().Where(ward => ward.Code == place.Property.WardCode)
            .Select(ward => new { ward.Name, Province = ward.Province.Name }).SingleOrDefaultAsync(token);
        var offers = place.Prices().Select(price => (price.Occupants, Offer: place.Offer(price.MonthlyRent)!)).ToArray();
        var now = clock.GetUtcNow();
        return new(new(place.Property.Id, place.Room?.Id, place.Property.Name, place.Room?.RoomNumber,
                place.Property.AddressLine, area?.Name, area?.Province),
            place.MaxOccupants, policy.MinRentalMonths, policy.MaxRentalMonths, policy.PaymentDay, offers[0].Offer.Rules,
            VietnamCalendar.Today(now),
            [.. offers.Select(option => new RentalPriceOption(option.Occupants, option.Offer.MonthlyRent, option.Offer.DepositAmount))],
            place.AcceptsRequests, place.Property.OwnerUserId == actorId,
            await verification.HasCurrentKycAsync(actorId, now, token));
    }

    public Task<RentalRequestPage<TenantRentalRequest>> ListForTenantAsync(Guid applicantId, RentalRequestStatus? status,
        int offset, CancellationToken token) =>
        PageAsync(Records().Where(record => record.Request.ApplicantUserId == applicantId), status, offset, ForTenantAsync, token);

    public Task<RentalRequestPage<LandlordRentalRequest>> ListForLandlordAsync(Guid ownerId, RentalRequestStatus? status,
        int offset, CancellationToken token) =>
        PageAsync(Records().Where(record => record.Property.OwnerUserId == ownerId), status, offset,
            (page, _) => Task.FromResult(page.Select(ForLandlord).ToArray()), token);

    public async Task<TenantRentalRequest?> FindForTenantAsync(Guid applicantId, Guid id, CancellationToken token)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var record = await Records().SingleOrDefaultAsync(row => row.Request.Id == id && row.Request.ApplicantUserId == applicantId, token);
        return record is null ? null : (await ForTenantAsync([record], token)).Single();
    }

    public async Task<TenantDeposit?> FindDepositAsync(Guid applicantId, Guid id, CancellationToken token)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var row = await (from request in db.Set<RentalRequestRow>()
                         join deposit in db.Set<RentalDepositRow>() on request.Id equals deposit.RentalRequestId
                         where request.Id == id && request.ApplicantUserId == applicantId
                         select new
                         {
                             RequestStatus = request.Status,
                             request.DepositAmountSnapshot,
                             deposit.Status,
                             deposit.PaymentDeadlineAt
                         }).SingleOrDefaultAsync(token);
        if (row is null)
            return null;

        // A signal can also be just an open request. It is never proof of a credit.
        var signaled = row.Status == RentalDepositStatus.PendingPayment &&
            (await signals.FindSignaledDepositsAsync([id], token)).Contains(id);
        return new(id, row.RequestStatus.ToString(), row.Status.ToString(), row.DepositAmountSnapshot, "VND",
            row.PaymentDeadlineAt, TenantDeposit.ActionFor(row.Status, signaled, row.PaymentDeadlineAt, clock.GetUtcNow()));
    }

    public async Task<LandlordRentalRequest?> FindForLandlordAsync(Guid ownerId, Guid id, CancellationToken token) =>
        await Records().SingleOrDefaultAsync(record => record.Request.Id == id && record.Property.OwnerUserId == ownerId, token)
            is { } record ? ForLandlord(record) : null;

    private async Task<RentalRequestPage<T>> PageAsync<T>(IQueryable<Record> records, RentalRequestStatus? status, int offset,
        Func<List<Record>, CancellationToken, Task<T[]>> project, CancellationToken token)
    {
        if (status is { } selected)
            records = records.Where(record => record.Request.Status == selected);

        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var total = await records.CountAsync(token);
        var page = await records.OrderByDescending(record => record.Request.CreatedAt).ThenByDescending(record => record.Request.Id)
            .Skip(offset).Take(PageSize).ToListAsync(token);
        return new(await project(page, token), total, offset, PageSize);
    }

    private IQueryable<Record> Records() =>
        from request in db.Set<RentalRequestRow>().AsNoTracking()
        join applicant in db.Set<AuthUser>() on request.ApplicantUserId equals applicant.Id
        from room in db.Set<RoomRow>().Where(room => room.Id == request.RoomId).DefaultIfEmpty()
        from property in db.Set<PropertyRow>().Where(property =>
            property.Id == request.RentalPropertyId || property.Id == room!.RentalPropertyId)
        from ward in db.Set<WardRow>().Where(ward => ward.Code == property.WardCode).DefaultIfEmpty()
        from deposit in db.Set<RentalDepositRow>().Where(deposit => deposit.RentalRequestId == request.Id).DefaultIfEmpty()
        select new Record
        {
            Request = request,
            Property = property,
            Deposit = deposit,
            RoomNumber = room!.RoomNumber,
            WardName = ward!.Name,
            ProvinceName = ward.Province.Name,
            ApplicantDisplayName = applicant.DisplayName
        };

    private async Task<TenantRentalRequest[]> ForTenantAsync(List<Record> page, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var candidates = page.Where(record => record.Request.Status == RentalRequestStatus.Accepted &&
            record.Deposit is { Status: RentalDepositStatus.PendingPayment } deposit && deposit.PaymentDeadlineAt > now)
            .Select(record => record.Request.Id).ToHashSet();
        if (candidates.Count > 0)
            candidates.ExceptWith(await signals.FindSignaledDepositsAsync([.. candidates], token));

        if (candidates.Count > 0)
            candidates.ExceptWith(await db.Set<RentalContractRow>()
                .Where(contract => candidates.Contains(contract.RentalRequestId))
                .Select(contract => contract.RentalRequestId).ToListAsync(token));

        return [.. page.Select(record =>
        {
            var request = record.Request;
            return new TenantRentalRequest(request.Id, request.Status.ToString(), Place(record), Terms(request),
                request.RejectedReason, Deposit(record), request.CreatedAt, request.UpdatedAt,
                IsOpen(request) || candidates.Contains(request.Id));
        })];
    }

    private LandlordRentalRequest ForLandlord(Record record)
    {
        var request = record.Request;
        var name = record.ApplicantDisplayName?.Trim();
        return new(request.Id, request.Status.ToString(), string.IsNullOrEmpty(name) ? null : name, Place(record), Terms(request),
            request.RejectedReason, Deposit(record), request.CreatedAt, request.UpdatedAt, IsOpen(request));
    }

    private bool IsOpen(RentalRequestRow request) => request.Status == RentalRequestStatus.Pending &&
        request.DesiredStartDate >= VietnamCalendar.Today(clock.GetUtcNow());

    private static RentalPlaceSummary Place(Record record) => new(record.Property.Id, record.Request.RoomId, record.Property.Name,
        record.RoomNumber, record.Property.AddressLine, record.WardName, record.ProvinceName);

    private static RentalRequestTerms Terms(RentalRequestRow request) => new(request.DesiredStartDate, request.ExpectedEndDate,
        request.ExpectedOccupantCount, request.MonthlyRentSnapshot, request.DepositAmountSnapshot, request.PaymentDaySnapshot,
        request.RulesTextSnapshot);

    private static RentalDepositView? Deposit(Record record) =>
        record.Deposit is { } deposit ? new(deposit.Status.ToString(), deposit.PaymentDeadlineAt) : null;

    private sealed class Record
    {
        public required RentalRequestRow Request { get; init; }
        public required PropertyRow Property { get; init; }
        public RentalDepositRow? Deposit { get; init; }
        public string? RoomNumber { get; init; }
        public string? WardName { get; init; }
        public string? ProvinceName { get; init; }
        public string? ApplicantDisplayName { get; init; }
    }
}
