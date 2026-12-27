namespace Tronee.Api.Features.Rental.Domain;

internal enum RentalTargetKind { Room, RentalProperty }

internal sealed record RentalTarget
{
    private RentalTarget(RentalTargetKind kind, Guid id)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        Kind = kind;
        Id = id;
    }

    public RentalTargetKind Kind { get; }
    public Guid Id { get; }
    public Guid? RoomId => Kind == RentalTargetKind.Room ? Id : null;
    public Guid? RentalPropertyId => Kind == RentalTargetKind.RentalProperty ? Id : null;

    public static RentalTarget Room(Guid id) => new(RentalTargetKind.Room, id);
    public static RentalTarget WholeProperty(Guid id) => new(RentalTargetKind.RentalProperty, id);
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
        Guid id, RentalTarget target, Guid applicantUserId, Guid landlordUserId, RentalTerms terms,
        int? maxOccupantsSnapshot, DateTimeOffset createdAt,
        RentalRequestStatus status = RentalRequestStatus.Pending, string? rejectedReason = null, DateTimeOffset? updatedAt = null)
    {
        Id = id;
        Target = target;
        ApplicantUserId = applicantUserId;
        LandlordUserId = landlordUserId;
        Terms = terms;
        MaxOccupantsSnapshot = maxOccupantsSnapshot;
        CreatedAt = createdAt;
        Status = status;
        RejectedReason = rejectedReason;
        UpdatedAt = updatedAt ?? createdAt;
    }

    public Guid Id { get; }
    public RentalTarget Target { get; }
    public Guid ApplicantUserId { get; }
    public Guid LandlordUserId { get; }
    public RentalTerms Terms { get; }
    public int? MaxOccupantsSnapshot { get; }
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
    public RentalDepositStatus Status { get; private init; }
    public DateTimeOffset UpdatedAt { get; private init; }

    public bool HasReconciliationWindowEnded(DateTimeOffset at) =>
        at - PaymentDeadlineAt >= TimeSpan.FromHours(2);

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

    internal static DateTimeOffset StartOf(DateOnly day) =>
        new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), UtcOffset).ToUniversalTime();
}
