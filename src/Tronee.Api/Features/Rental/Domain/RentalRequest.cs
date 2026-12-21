namespace Tronee.Api.Features.Rental.Domain;

internal sealed record RentalTarget
{
    private RentalTarget(Guid id, bool isRoom)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        RoomId = isRoom ? id : null;
        RentalPropertyId = isRoom ? null : id;
    }

    public Guid? RoomId { get; }
    public Guid? RentalPropertyId { get; }

    public static RentalTarget Room(Guid id) => new(id, isRoom: true);
    public static RentalTarget WholeProperty(Guid id) => new(id, isRoom: false);
}

internal readonly record struct RentalPeriod(DateOnly Start, DateOnly EndExclusive)
{
    public bool Overlaps(RentalPeriod other) =>
        Start < other.EndExclusive && other.Start < EndExclusive;
}

internal sealed record RentalTerms(
    RentalPeriod Period, int Occupants, decimal MonthlyRent, decimal DepositAmount, int PaymentDay, string? RulesText);

internal enum RentalRequestStatus { Pending, Accepted, Rejected, Cancelled, Expired }
internal enum RentalDepositStatus { PendingPayment, Held, Expired, Cancelled, Settled }

internal sealed record RentalRequest
{
    public RentalRequest(
        Guid id, RentalTarget target, Guid applicantUserId, RentalTerms terms, DateTimeOffset createdAt,
        RentalRequestStatus status = RentalRequestStatus.Pending, string? rejectedReason = null, DateTimeOffset? updatedAt = null)
    {
        Id = id;
        Target = target;
        ApplicantUserId = applicantUserId;
        Terms = terms;
        CreatedAt = createdAt;
        Status = status;
        RejectedReason = rejectedReason;
        UpdatedAt = updatedAt ?? createdAt;
    }

    public Guid Id { get; }
    public RentalTarget Target { get; }
    public Guid ApplicantUserId { get; }
    public RentalTerms Terms { get; }
    public DateTimeOffset CreatedAt { get; }
    public RentalRequestStatus Status { get; private init; }
    public string? RejectedReason { get; private init; }
    public DateTimeOffset UpdatedAt { get; private init; }

    public RentalRequest Transition(RentalRequestStatus status, DateTimeOffset now, string? reason = null) =>
        this with { Status = status, UpdatedAt = now, RejectedReason = reason };
}

internal sealed record RentalDeposit
{
    public RentalDeposit(Guid rentalRequestId, DateTimeOffset createdAt, DateTimeOffset paymentDeadlineAt,
        RentalDepositStatus status, DateTimeOffset updatedAt)
    {
        RentalRequestId = rentalRequestId;
        CreatedAt = createdAt;
        PaymentDeadlineAt = paymentDeadlineAt;
        Status = status;
        UpdatedAt = updatedAt;
    }

    public Guid RentalRequestId { get; }
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset PaymentDeadlineAt { get; }
    public DateTimeOffset ReconciliationEndsAt => PaymentDeadlineAt.AddHours(2);
    public RentalDepositStatus Status { get; private init; }
    public DateTimeOffset UpdatedAt { get; private init; }

    public static RentalDeposit Open(Guid id, DateTimeOffset now) =>
        new(id, now, now.AddHours(24), RentalDepositStatus.PendingPayment, now);

    public RentalDeposit Transition(RentalDepositStatus status, DateTimeOffset now) =>
        this with { Status = status, UpdatedAt = now };
}

internal static class VietnamCalendar
{
    private static readonly TimeSpan UtcOffset = TimeSpan.FromHours(7);

    internal static DateOnly Today(DateTimeOffset now) =>
        DateOnly.FromDateTime(now.ToOffset(UtcOffset).DateTime);
}
