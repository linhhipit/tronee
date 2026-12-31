using System.Data;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Contracts;

internal enum ContractSide { Tenant, Landlord }

internal sealed record ContractPage(IReadOnlyList<object> Items, int Total, int Offset, int Limit);
internal sealed record ContractReadTerms(DateOnly StartDate, DateOnly EndDate, decimal MonthlyRent, int PaymentDay, int Occupants, string? RulesText);
internal sealed record ContractSigningState(string Stage, DateTimeOffset? DeadlineAt, DateTimeOffset? TenantSignedAt,
    DateTimeOffset? LandlordSignedAt, string? Message);
internal sealed record ContractDocument(Guid Id, string Kind, DateTimeOffset CreatedAt);

// Each side sees the name the other one chose and nothing else about them: no account ID, legal name or contact details.
internal sealed record TenantContractSummary(Guid Id, string Status, string Relationship, string? LandlordDisplayName,
    RentalPlaceSummary Place, DateOnly StartDate, DateOnly EndDate, decimal MonthlyRent, DateTimeOffset? SigningDeadlineAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
internal sealed record LandlordContractSummary(Guid Id, string Status, string? TenantDisplayName,
    RentalPlaceSummary Place, DateOnly StartDate, DateOnly EndDate, decimal MonthlyRent, DateTimeOffset? SigningDeadlineAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
internal sealed record TenantContract(Guid Id, string Status, string Relationship, string? LandlordDisplayName,
    RentalPlaceSummary Place, ContractReadTerms Terms, decimal DepositAmount, ContractSigningState? Signing,
    IReadOnlyList<ContractDocument> Documents, DateTimeOffset? ReturnedAt, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
internal sealed record LandlordContract(Guid Id, string Status, string? TenantDisplayName,
    RentalPlaceSummary Place, ContractReadTerms Terms, decimal DepositAmount, ContractSigningState Signing,
    IReadOnlyList<ContractDocument> Documents, DateTimeOffset? ReturnedAt, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

internal sealed partial class ContractQueries(TroneeDbContext db, TimeProvider clock)
{
    private const int PageSize = 20;

    public async Task<ContractPage> ListAsync(ContractSide side, Guid actorId, RentalContractStatus? status, int offset,
        CancellationToken token)
    {
        var today = RentalContract.LocalDate(clock.GetUtcNow());
        var records = VisibleTo(side, actorId);
        if (status is { } selected)
            records = WithStatus(records, selected, today);

        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var total = await records.CountAsync(token);
        var page = await records.OrderByDescending(record => record.Contract.CreatedAt).ThenByDescending(record => record.Contract.RentalRequestId)
            .Skip(offset).Take(PageSize).ToListAsync(token);
        return new([.. page.Select(record => Summary(side, actorId, record, today))], total, offset, PageSize);
    }

    public async Task<object?> FindAsync(ContractSide side, Guid actorId, Guid id, CancellationToken token)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        if (await VisibleTo(side, actorId).SingleOrDefaultAsync(record => record.Contract.RentalRequestId == id, token) is not { } record)
            return null;

        var contract = record.Contract;
        var returnedAt = contract.ReturnedAt?.ToUniversalTime();
        var status = Status(record, RentalContract.LocalDate(clock.GetUtcNow()));
        var terms = new ContractReadTerms(record.StartDate, record.EndDate, record.MonthlyRent, record.PaymentDay, record.Occupants,
            record.Request.RulesTextSnapshot);
        if (!SeesOriginal(side, actorId, record))
            return TenantView(null, []);

        var signing = await ReadSigningAsync(contract, record.Request.ApplicantUserId, record.LandlordId, token);
        var documents = await db.Set<ContractFileRow>().AsNoTracking().Where(file => file.RentalContractId == id)
            .OrderBy(file => file.CreatedAt).ThenBy(file => file.Id)
            .Select(file => new ContractDocument(file.Id, file.FileKind.ToString(), file.CreatedAt)).ToListAsync(token);

        var state = new ContractSigningState(signing.Stage, signing.DeadlineAt, signing.TenantSignedAt, signing.LandlordSignedAt, signing.Message);
        return side == ContractSide.Tenant
            ? TenantView(state, documents)
            : new LandlordContract(id, status, Name(record.TenantName), Place(record), terms,
                record.Request.DepositAmountSnapshot, state, documents, returnedAt, contract.CreatedAt, contract.UpdatedAt);

        TenantContract TenantView(ContractSigningState? progress, IReadOnlyList<ContractDocument> files) =>
            new(id, status, Relationship(record, actorId), Name(record.LandlordName), Place(record), terms,
                record.Request.DepositAmountSnapshot, progress, files, contract.PrimaryTenantUserId == actorId ? returnedAt : null,
                contract.CreatedAt, TenantUpdatedAt(contract, actorId));
    }

    /// <summary>The record of a document this person may open, or null.</summary>
    public async Task<ContractFileRow?> FindDocumentAsync(ContractSide side, Guid actorId, Guid id, Guid documentId, CancellationToken token) =>
        await VisibleTo(side, actorId).SingleOrDefaultAsync(record => record.Contract.RentalRequestId == id, token) is { } record &&
        SeesOriginal(side, actorId, record)
            ? await db.Set<ContractFileRow>().AsNoTracking()
                .SingleOrDefaultAsync(file => file.Id == documentId && file.RentalContractId == id, token)
            : null;

    // Recheck the route's workspace in the same snapshot as the protected details.
    internal IQueryable<Guid> VerifiedWorkspaceActors(ContractSide side) =>
        db.Set<AuthUser>().Where(user => user.VerifiedAt != null &&
            (user.Role == AuthRoles.Landlord || side == ContractSide.Tenant && user.Role == AuthRoles.Tenant))
            .Select(user => user.Id);

    /// <summary>The same right as opening the contract itself.</summary>
    public Task<bool> CanSeeAsync(ContractSide side, Guid actorId, Guid id, CancellationToken token) =>
        VisibleTo(side, actorId).AnyAsync(record => record.Contract.RentalRequestId == id, token);

    // A transfer grants access to current terms, but the original signing and files belong to the original parties.
    private static bool SeesOriginal(ContractSide side, Guid actorId, Record record) =>
        side == ContractSide.Landlord || record.Request.ApplicantUserId == actorId;

    // A tenant keeps the contract they signed after a transfer, with the terms they signed and none of the later changes.
    private IQueryable<Record> VisibleTo(ContractSide side, Guid actorId) =>
        from contract in db.Set<RentalContractRow>().AsNoTracking()
        join request in db.Set<RentalRequestRow>() on contract.RentalRequestId equals request.Id
        join tenant in db.Set<AuthUser>() on contract.PrimaryTenantUserId equals tenant.Id
        from room in db.Set<RoomRow>().Where(room => room.Id == request.RoomId).DefaultIfEmpty()
        from property in db.Set<PropertyRow>().Where(property =>
            property.Id == request.RentalPropertyId || property.Id == room!.RentalPropertyId)
        join landlord in db.Set<AuthUser>() on property.OwnerUserId equals landlord.Id
        from ward in db.Set<WardRow>().Where(ward => ward.Code == property.WardCode).DefaultIfEmpty()
        where side == ContractSide.Landlord
            ? property.OwnerUserId == actorId
            : contract.PrimaryTenantUserId == actorId || request.ApplicantUserId == actorId
        let former = side == ContractSide.Tenant && contract.PrimaryTenantUserId != actorId
        select new Record
        {
            Contract = contract,
            Request = request,
            StartDate = former ? request.DesiredStartDate : contract.StartDate,
            EndDate = former ? request.ExpectedEndDate : contract.EndDate,
            MonthlyRent = former ? request.MonthlyRentSnapshot : contract.MonthlyRent,
            PaymentDay = former ? request.PaymentDaySnapshot : contract.PaymentDay,
            Occupants = former ? request.ExpectedOccupantCount : contract.OccupantCount,
            PropertyId = property.Id,
            PropertyName = property.Name,
            AddressLine = property.AddressLine,
            RoomCapacity = (int?)room!.MaxOccupants,
            RoomNumber = room!.RoomNumber,
            WardName = ward!.Name,
            ProvinceName = ward.Province.Name,
            TenantName = tenant.DisplayName,
            LandlordId = landlord.Id,
            LandlordName = landlord.DisplayName
        };

    // The same rule as RentalContract.StatusOn, in a form the database can filter by.
    private static IQueryable<Record> WithStatus(IQueryable<Record> records, RentalContractStatus status, DateOnly today) => status switch
    {
        RentalContractStatus.Signed => records.Where(record =>
            record.Contract.Status == RentalContractStatus.Signed && record.StartDate > today),
        RentalContractStatus.Active => records.Where(record => record.EndDate > today &&
            (record.Contract.Status == RentalContractStatus.Active ||
                record.Contract.Status == RentalContractStatus.Signed && record.StartDate <= today)),
        RentalContractStatus.AwaitingHandover => records.Where(record =>
            record.Contract.Status == RentalContractStatus.AwaitingHandover ||
            (record.Contract.Status == RentalContractStatus.Signed || record.Contract.Status == RentalContractStatus.Active) &&
                record.EndDate <= today),
        _ => records.Where(record => record.Contract.Status == status)
    };

    private static object Summary(ContractSide side, Guid actorId, Record record, DateOnly today)
    {
        var (contract, status) = (record.Contract, Status(record, today));
        return side == ContractSide.Tenant
            ? new TenantContractSummary(contract.RentalRequestId, status, Relationship(record, actorId), Name(record.LandlordName),
                Place(record), record.StartDate, record.EndDate, record.MonthlyRent,
                SeesOriginal(side, actorId, record) ? contract.SigningDeadlineAt : null, contract.CreatedAt, TenantUpdatedAt(contract, actorId))
            : new LandlordContractSummary(contract.RentalRequestId, status, Name(record.TenantName),
                Place(record), record.StartDate, record.EndDate, record.MonthlyRent, contract.SigningDeadlineAt, contract.CreatedAt, contract.UpdatedAt);
    }

    private static string Status(Record record, DateOnly today) =>
        RentalContract.StatusOn(record.Contract.Status, record.StartDate, record.EndDate, today).ToString();

    private static string Relationship(Record record, Guid actorId) =>
        record.Contract.PrimaryTenantUserId == actorId ? "Current" : "Former";

    // No transfer timestamp is stored. Later updates can reveal when the next tenant returned the room.
    private static DateTimeOffset TenantUpdatedAt(RentalContractRow contract, Guid actorId) =>
        contract.PrimaryTenantUserId == actorId ? contract.UpdatedAt : contract.CreatedAt;

    private static string? Name(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    private static RentalPlaceSummary Place(Record record) => new(record.PropertyId, record.Request.RoomId, record.PropertyName,
        record.RoomNumber, record.AddressLine, record.WardName, record.ProvinceName);

    private sealed class Record
    {
        public required RentalContractRow Contract { get; init; }
        public required RentalRequestRow Request { get; init; }
        public DateOnly StartDate { get; init; }
        public DateOnly EndDate { get; init; }
        public decimal MonthlyRent { get; init; }
        public int PaymentDay { get; init; }
        public int Occupants { get; init; }
        public Guid PropertyId { get; init; }
        public required string PropertyName { get; init; }
        public required string AddressLine { get; init; }
        public int? RoomCapacity { get; init; }
        public string? RoomNumber { get; init; }
        public string? WardName { get; init; }
        public string? ProvinceName { get; init; }
        public string? TenantName { get; init; }
        public Guid LandlordId { get; init; }
        public string? LandlordName { get; init; }
    }
}
