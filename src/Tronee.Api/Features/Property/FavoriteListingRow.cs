using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;

namespace Tronee.Api.Features.Property;

/// <summary>One place saved by one account: a property or a room. Removing the favorite deletes the row.</summary>
internal sealed class FavoriteListingRow
{
    public Guid Id { get; init; }
    public Guid UserId { get; init; }
    public Guid? RentalPropertyId { get; init; }
    public Guid? RoomId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }

    public static void Configure(ModelBuilder model)
    {
        var favorites = model.Entity<FavoriteListingRow>();
        favorites.ToTable("FavoriteListings", table => table.HasCheckConstraint("CK_FavoriteListings_Target",
            """ num_nonnulls("RentalPropertyId", "RoomId") = 1 """));
        favorites.HasIndex(row => new { row.UserId, row.RentalPropertyId }, "IX_FavoriteListings_UserProperty").IsUnique()
            .HasFilter("\"RentalPropertyId\" IS NOT NULL");
        favorites.HasIndex(row => new { row.UserId, row.RoomId }, "IX_FavoriteListings_UserRoom").IsUnique()
            .HasFilter("\"RoomId\" IS NOT NULL");
        favorites.HasIndex(row => new { row.UserId, row.CreatedAt, row.Id }).IsDescending(false, true, true);
        favorites.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.UserId).OnDelete(DeleteBehavior.Restrict);
        favorites.HasOne<PropertyRow>().WithMany().HasForeignKey(row => row.RentalPropertyId).OnDelete(DeleteBehavior.Restrict);
        favorites.HasOne<RoomRow>().WithMany().HasForeignKey(row => row.RoomId).OnDelete(DeleteBehavior.Restrict);
    }
}
