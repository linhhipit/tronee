using System.Buffers;
using System.Text;

namespace Tronee.Api.Features.Property.Domain;

internal static class RoomDraftCreation
{
    private const int MaxRoomNumberLength = 50;
    private const decimal MaxAreaM2 = 999_999.99m;

    internal readonly record struct Property(
        Guid Id, Guid OwnerUserId, bool IsByRoom, PropertyStatus State, DateTimeOffset? DeletedAt);

    internal enum PricingMode { Fixed = 1, ByOccupancy }

    internal readonly record struct Input(
        string? Number, int Floor, decimal AreaM2, int MaxOccupants, PricingMode PricingMode);

    internal readonly record struct ExistingRoomNumber(Guid PropertyId, string Number, DateTimeOffset? DeletedAt);

    internal sealed record Draft(
        Guid PropertyId, string Number, int Floor, decimal AreaM2, int MaxOccupants, PricingMode PricingMode)
    {
        public RoomStatus Status => RoomStatus.Available;
        public bool IsPublished => false;
        public decimal? MonthlyRent => null;
    }

    internal enum Outcome
    {
        ResourceUnavailable,
        PropertyIneligible,
        InvalidRoomNumber,
        InvalidArea,
        InvalidMaxOccupants,
        InvalidPricingMode,
        NumberAlreadyInUse,
        Ready
    }

    internal readonly record struct Result(Outcome Outcome, Draft? Draft = null);

    internal static Result Evaluate(
        PropertyActor actor,
        Guid propertyId,
        Property? property,
        Input input,
        IEnumerable<ExistingRoomNumber> existingRoomNumbers)
    {
        if (actor.Role != PropertyActorRole.Landlord || actor.UserId == Guid.Empty || propertyId == Guid.Empty ||
            property is not { } target || target.Id != propertyId || target.OwnerUserId != actor.UserId)
        {
            return new(Outcome.ResourceUnavailable);
        }

        if (!target.IsByRoom || target.DeletedAt.HasValue ||
            target.State is not (PropertyStatus.Hidden or PropertyStatus.Published))
        {
            return new(Outcome.PropertyIneligible);
        }

        var number = input.Number?.Trim();
        if (string.IsNullOrEmpty(number) || !IsStorableRoomNumber(number))
            return new(Outcome.InvalidRoomNumber);

        if (input.AreaM2 <= 0m || input.AreaM2 > MaxAreaM2 || input.AreaM2 % 0.01m != 0m)
            return new(Outcome.InvalidArea);

        if (input.MaxOccupants <= 0)
            return new(Outcome.InvalidMaxOccupants);

        if (input.PricingMode is not (PricingMode.Fixed or PricingMode.ByOccupancy))
            return new(Outcome.InvalidPricingMode);

        // Active numbers include Hidden rooms. The write path must enforce uniqueness at storage time.
        if (existingRoomNumbers.Any(room =>
            room.PropertyId == target.Id &&
            !room.DeletedAt.HasValue &&
            string.Equals(room.Number.Trim(), number, StringComparison.OrdinalIgnoreCase)))
        {
            return new(Outcome.NumberAlreadyInUse);
        }

        return new(Outcome.Ready, new(target.Id, number, input.Floor, input.AreaM2, input.MaxOccupants, input.PricingMode));
    }

    private static bool IsStorableRoomNumber(ReadOnlySpan<char> number)
    {
        var scalarCount = 0;
        while (!number.IsEmpty)
        {
            if (scalarCount == MaxRoomNumberLength ||
                Rune.DecodeFromUtf16(number, out var rune, out var charsConsumed) != OperationStatus.Done ||
                rune.Value == '\0')
            {
                return false;
            }

            number = number[charsConsumed..];
            scalarCount++;
        }

        return true;
    }
}
