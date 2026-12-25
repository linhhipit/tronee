using System.Globalization;

namespace Tronee.Api.Features.Property;

// Every value binds as text, so a wrong type gives the documented error instead of the framework's binding failure.
internal sealed record PublicListingParameters(string? ProvinceCode, string? WardCode, string? MaxRent, string? Occupants,
    string? AvailableOnly, string? Offset, string? Limit,
    string? AmenityIds = null);

internal sealed record PublicListingFilter(string? ProvinceCode, string? WardCode, long? MaxRent, int? Occupants,
    bool AvailableOnly, int Offset, int Limit)
{
    public const int MaximumOccupants = 50;
    public const int MaximumOffset = 10_000;
    public const int MaximumLimit = 48;
    public const int DefaultLimit = 24;
    public const int MaximumAmenities = 20;
    private const int MaximumCodeLength = 20;

    public static readonly PublicListingFilter None = new(null, null, null, null, false, 0, DefaultLimit);

    /// <summary>Without repeats. A place must have all of them.</summary>
    public IReadOnlyList<int> AmenityIds { get; init; } = [];

    public static bool TryParse(PublicListingParameters input, out PublicListingFilter filter)
    {
        filter = new(input.ProvinceCode, input.WardCode, null, null, false, 0, DefaultLimit);
        if (!IsCode(input.ProvinceCode) || !IsCode(input.WardCode) ||
            !TryNumber(input.MaxRent, 1, long.MaxValue, out var maxRent) ||
            !TryNumber(input.Occupants, 1, MaximumOccupants, out var occupants) ||
            !TryNumber(input.Offset, 0, MaximumOffset, out var offset) ||
            !TryNumber(input.Limit, 1, MaximumLimit, out var limit) ||
            !TryAmenities(input.AmenityIds, out var amenities))
        {
            return false;
        }

        var availableOnly = false;
        if (input.AvailableOnly is { } flag && !bool.TryParse(flag, out availableOnly))
            return false;

        filter = filter with
        {
            MaxRent = maxRent,
            Occupants = (int?)occupants,
            AvailableOnly = availableOnly,
            Offset = (int)(offset ?? 0),
            Limit = (int)(limit ?? DefaultLimit),
            AmenityIds = amenities
        };
        return true;
    }

    // A comma-separated list. A repeated parameter binds as the same text. A repeated id counts once.
    private static bool TryAmenities(string? value, out IReadOnlyList<int> amenities)
    {
        amenities = [];
        if (value is null)
            return true;
        var ids = new HashSet<int>();
        foreach (var part in value.Split(','))
        {
            if (!TryNumber(part, 1, int.MaxValue, out var id))
                return false;
            ids.Add((int)id!.Value);
        }

        amenities = [.. ids];
        return ids.Count <= MaximumAmenities;
    }

    private static bool IsCode(string? value) =>
        value is null || value.Length <= MaximumCodeLength && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool TryNumber(string? value, long minimum, long maximum, out long? number)
    {
        number = null;
        if (value is null)
            return true;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
            parsed < minimum || parsed > maximum)
        {
            return false;
        }

        number = parsed;
        return true;
    }
}
