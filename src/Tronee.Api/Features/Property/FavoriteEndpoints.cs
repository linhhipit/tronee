using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Tronee.Api.Features.Identity;

namespace Tronee.Api.Features.Property;

internal static class FavoriteEndpoints
{
    internal const string Path = "/api/favorites";
    private const int MaximumRequestBytes = 16 * 1024;

    // Saving and removing are two actions, so a repeated or late request never reverses what the user asked for.
    public static void MapFavoriteEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var favorites = endpoints.MapGroup(Path).WithTags("Favorites").RequireAuthorization(IdentityPolicies.Tenant)
            .WithMetadata(new RequestSizeLimitAttribute(MaximumRequestBytes)).AddEndpointFilter(PropertyEndpoints.NoStore);
        favorites.MapGet("", (int? limit, string? cursor, ClaimsPrincipal user, FavoriteListings saved, CancellationToken token) =>
            saved.ListAsync(PropertyEndpoints.ActorId(user), limit, cursor, token)).Produces<FavoritePage>().ProducesProblem(400);
        favorites.MapPost("/save", (FavoriteRequest input, ClaimsPrincipal user, FavoriteListings saved, CancellationToken token) =>
            saved.SaveAsync(PropertyEndpoints.ActorId(user), input, token)).Produces(204).ProducesProblem(400).ProducesProblem(404);
        favorites.MapPost("/remove", (FavoriteRequest input, ClaimsPrincipal user, FavoriteListings saved, CancellationToken token) =>
            saved.RemoveAsync(PropertyEndpoints.ActorId(user), input, token)).Produces(204).ProducesProblem(400);
        favorites.MapPost("/status", (FavoriteStatusRequest input, ClaimsPrincipal user, FavoriteListings saved, CancellationToken token) =>
            saved.StatusAsync(PropertyEndpoints.ActorId(user), input, token)).Produces<FavoriteStatusView>().ProducesProblem(400);
    }
}
