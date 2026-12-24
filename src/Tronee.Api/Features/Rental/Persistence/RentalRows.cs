using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Rental.Persistence;

// The terms are written once. After the insert only Status, RejectedReason and UpdatedAt change.
internal sealed class RentalRequestRow
{
    public Guid Id { get; init; }
    public Guid? RoomId { get; init; }
    public Guid? RentalPropertyId { get; init; }
    public Guid ApplicantUserId { get; init; }
    public DateOnly DesiredStartDate { get; init; }
    public DateOnly ExpectedEndDate { get; init; }
    public int ExpectedOccupantCount { get; init; }
    public decimal MonthlyRentSnapshot { get; init; }
    public decimal DepositAmountSnapshot { get; init; }
    public short PaymentDaySnapshot { get; init; }
    public string? RulesTextSnapshot { get; init; }
    public RentalRequestStatus Status { get; init; }
    public string? RejectedReason { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    public static RentalRequestRow From(RentalRequest request) => new()
    {
        Id = request.Id,
        RoomId = request.Target.RoomId,
        RentalPropertyId = request.Target.RentalPropertyId,
        ApplicantUserId = request.ApplicantUserId,
        DesiredStartDate = request.Terms.Period.Start,
        ExpectedEndDate = request.Terms.Period.EndExclusive,
        ExpectedOccupantCount = request.Terms.Occupants,
        MonthlyRentSnapshot = request.Terms.MonthlyRent,
        DepositAmountSnapshot = request.Terms.DepositAmount,
        PaymentDaySnapshot = (short)request.Terms.PaymentDay,
        RulesTextSnapshot = request.Terms.RulesText,
        Status = request.Status,
        RejectedReason = request.RejectedReason,
        CreatedAt = request.CreatedAt,
        UpdatedAt = request.UpdatedAt
    };

    public RentalTarget Target() => RoomId is { } room ? RentalTarget.Room(room) : RentalTarget.WholeProperty(RentalPropertyId!.Value);

    // The landlord and the capacity come from the property and the room. The table does not repeat them.
    public RentalRequest ToDomain(Guid landlordUserId, int? maxOccupants) => new(Id, Target(), ApplicantUserId, landlordUserId,
        new(new(DesiredStartDate, ExpectedEndDate), ExpectedOccupantCount, MonthlyRentSnapshot, DepositAmountSnapshot,
            PaymentDaySnapshot, RulesTextSnapshot), maxOccupants, CreatedAt, Status, RejectedReason, UpdatedAt);
}

internal sealed class RentalDepositRow
{
    public Guid RentalRequestId { get; init; }
    public DateTimeOffset PaymentDeadlineAt { get; init; }
    public RentalDepositStatus Status { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    public RentalDeposit ToDomain() => new(RentalRequestId, CreatedAt, PaymentDeadlineAt, Status, UpdatedAt);
}
