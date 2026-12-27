using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property.Catalog;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.WorkItems;

namespace Tronee.Api.Features.Property;

internal static class PropertyEndpoints
{
    private const string AdminAmenitiesPath = "/api/admin/amenities";
    private const string PublicListingsPath = "/api/public/listings";

    public static void AddPropertyApi(this WebApplicationBuilder builder)
    {
        builder.Services.TryAddSingleton<IPropertyVerification, UnavailablePropertyVerification>();
        builder.Services.TryAddSingleton<IPrivatePropertyStorage, UnavailablePropertyVerification>();
        builder.Services.TryAddSingleton<IListingMediaStorage, UnavailableListingMediaStorage>();
        builder.Services.AddScoped<PropertyApplications>();
        builder.Services.AddScoped<PropertyRooms>();
        builder.Services.AddScoped<PropertyRentalSettings>();
        builder.Services.AddScoped<PropertyListingMedia>();
        builder.Services.AddScoped<PropertyAmenities>();
        builder.Services.AddScoped<AmenityCatalog>();
        builder.Services.AddScoped<PropertyPublication>();
        builder.Services.AddScoped<PublicListings>();
        builder.Services.AddScoped<PublicListingLookup>();
        builder.Services.AddScoped<FavoriteListings>();
        builder.Services.AddScoped<IWorkItemSource, PropertyWorkItems>();
    }

    public static void MapPropertyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapCatalogEndpoints();
        endpoints.MapAdminBillingServiceTypes();
        endpoints.MapFavoriteEndpoints();

        var owners = endpoints.MapGroup("/api/properties").WithTags("Property").RequireAuthorization(IdentityPolicies.Tenant);
        owners.AddEndpointFilter(NoStore).AddEndpointFilter(FileEndpoints.ReportStorageFailure);
        owners.MapGet("", (int? offset, ClaimsPrincipal user, PropertyApplications apps, CancellationToken token) =>
            Page(offset, page => apps.ListOwnedAsync(Actor(user), page, token)));
        owners.MapPost("", (SubmitPropertyRequest input, ClaimsPrincipal user, PropertyApplications apps, CancellationToken token) =>
            apps.SubmitAsync(Actor(user), null, input, token));
        owners.MapGet("/{id:guid}", (Guid id, ClaimsPrincipal user, PropertyApplications apps, CancellationToken token) =>
            apps.GetApplicationAsync(Actor(user), id, token));
        owners.MapPost("/{id:guid}/resubmit", (Guid id, SubmitPropertyRequest input, ClaimsPrincipal user,
            PropertyApplications apps, CancellationToken token) => apps.SubmitAsync(Actor(user), id, input, token));

        var landlord = owners.MapGroup("/{propertyId:guid}").RequireAuthorization(IdentityPolicies.Landlord);
        landlord.MapPost("/rooms", (Guid propertyId, SaveRoomRequest input, ClaimsPrincipal user, PropertyRooms rooms,
            CancellationToken token) => rooms.SaveDraftAsync(Actor(user), propertyId, null, input, token));
        landlord.MapGet("/rooms", (Guid propertyId, ClaimsPrincipal user, PropertyRooms rooms, CancellationToken token) =>
            rooms.ListOwnedRoomsAsync(Actor(user), propertyId, token));
        landlord.MapGet("/rooms/{roomId:guid}", (Guid propertyId, Guid roomId, ClaimsPrincipal user, PropertyRooms rooms,
            CancellationToken token) => rooms.GetOwnedRoomAsync(Actor(user), propertyId, roomId, token));
        landlord.MapPost("/rooms/{roomId:guid}/draft", (Guid propertyId, Guid roomId, SaveRoomRequest input, ClaimsPrincipal user,
            PropertyRooms rooms, CancellationToken token) => rooms.SaveDraftAsync(Actor(user), propertyId, roomId, input, token));
        landlord.MapPost("/rooms/{roomId:guid}/pricing", (Guid propertyId, Guid roomId, SaveRoomPricingRequest input, ClaimsPrincipal user,
            PropertyRooms rooms, CancellationToken token) => rooms.SavePricingAsync(Actor(user), propertyId, roomId, input, token));
        landlord.MapGet("/rental-policy", (Guid propertyId, ClaimsPrincipal user, PropertyRentalSettings settings,
            CancellationToken token) => settings.GetPolicyAsync(Actor(user), propertyId, token));
        landlord.MapPost("/rental-policy", (Guid propertyId, SaveRentalPolicyRequest input, ClaimsPrincipal user,
            PropertyRentalSettings settings, CancellationToken token) => settings.SavePolicyAsync(Actor(user), propertyId, input, token));
        landlord.MapPost("/monthly-rent", (Guid propertyId, SaveWholePropertyRentRequest input, ClaimsPrincipal user,
            PropertyRentalSettings settings, CancellationToken token) =>
            settings.SaveMonthlyRentAsync(Actor(user), propertyId, input, token));
        landlord.MapGet("/service-prices", (Guid propertyId, DateOnly? day, ClaimsPrincipal user, PropertyRentalSettings settings,
            CancellationToken token) => settings.GetPricesAsync(Actor(user), propertyId, day, token));
        landlord.MapPost("/service-prices/{serviceTypeId:guid}", (Guid propertyId, Guid serviceTypeId, PublishServicePriceRequest input,
            ClaimsPrincipal user, PropertyRentalSettings settings, CancellationToken token) =>
            settings.SavePriceAsync(Actor(user), propertyId, serviceTypeId, input, token));
        landlord.MapPost("/service-prices/{serviceTypeId:guid}/end", (Guid propertyId, Guid serviceTypeId, EndServicePriceRequest input,
            ClaimsPrincipal user, PropertyRentalSettings settings, CancellationToken token) =>
            settings.EndPriceAsync(Actor(user), propertyId, serviceTypeId, input, token));
        landlord.MapPost("/service-prices/{serviceTypeId:guid}/revise", (Guid propertyId, Guid serviceTypeId, ReviseServicePriceRequest input,
            ClaimsPrincipal user, PropertyRentalSettings settings, CancellationToken token) =>
            settings.RevisePriceAsync(Actor(user), propertyId, serviceTypeId, input, token));
        landlord.MapPost("/service-prices/{serviceTypeId:guid}/withdraw", (Guid propertyId, Guid serviceTypeId, WithdrawServicePriceRequest input,
            ClaimsPrincipal user, PropertyRentalSettings settings, CancellationToken token) =>
            settings.WithdrawPriceAsync(Actor(user), propertyId, serviceTypeId, input, token));
        landlord.MapGet("/media", (Guid propertyId, ClaimsPrincipal user, PropertyListingMedia media,
            CancellationToken token) => media.ListPropertyMediaAsync(Actor(user), propertyId, token));
        landlord.MapPost("/media", (Guid propertyId, RegisterListingMediaRequest input, ClaimsPrincipal user,
            PropertyListingMedia media, CancellationToken token) =>
            media.RegisterPropertyMediaAsync(Actor(user), propertyId, input, token));
        landlord.MapPost("/media/{mediaId:guid}/cover", (Guid propertyId, Guid mediaId, ClaimsPrincipal user,
            PropertyListingMedia media, CancellationToken token) =>
            media.SelectPropertyCoverAsync(Actor(user), propertyId, mediaId, token));
        landlord.MapDelete("/media/{mediaId:guid}", (Guid propertyId, Guid mediaId, ClaimsPrincipal user,
            PropertyListingMedia media, CancellationToken token) =>
            media.DeletePropertyMediaAsync(Actor(user), propertyId, mediaId, token));
        landlord.MapGet("/rooms/{roomId:guid}/media", (Guid propertyId, Guid roomId, ClaimsPrincipal user,
            PropertyListingMedia media, CancellationToken token) =>
            media.ListRoomMediaAsync(Actor(user), propertyId, roomId, token));
        landlord.MapPost("/rooms/{roomId:guid}/media", (Guid propertyId, Guid roomId, RegisterListingMediaRequest input,
            ClaimsPrincipal user, PropertyListingMedia media, CancellationToken token) =>
            media.RegisterRoomMediaAsync(Actor(user), propertyId, roomId, input, token));
        landlord.MapPost("/rooms/{roomId:guid}/media/{mediaId:guid}/cover", (Guid propertyId, Guid roomId, Guid mediaId,
            ClaimsPrincipal user, PropertyListingMedia media, CancellationToken token) =>
            media.SelectRoomCoverAsync(Actor(user), propertyId, roomId, mediaId, token));
        landlord.MapDelete("/rooms/{roomId:guid}/media/{mediaId:guid}", (Guid propertyId, Guid roomId, Guid mediaId,
            ClaimsPrincipal user, PropertyListingMedia media, CancellationToken token) =>
            media.DeleteRoomMediaAsync(Actor(user), propertyId, roomId, mediaId, token));
        landlord.MapGet("/amenities", (Guid propertyId, ClaimsPrincipal user, PropertyAmenities amenities,
            CancellationToken token) => amenities.GetPropertyAsync(Actor(user), propertyId, token));
        landlord.MapPost("/amenities", (Guid propertyId, SaveAmenitiesRequest input, ClaimsPrincipal user,
            PropertyAmenities amenities, CancellationToken token) =>
            amenities.SavePropertyAsync(Actor(user), propertyId, input, token));
        landlord.MapGet("/rooms/{roomId:guid}/amenities", (Guid propertyId, Guid roomId, ClaimsPrincipal user,
            PropertyAmenities amenities, CancellationToken token) =>
            amenities.GetRoomAsync(Actor(user), propertyId, roomId, token));
        landlord.MapPost("/rooms/{roomId:guid}/amenities", (Guid propertyId, Guid roomId, SaveAmenitiesRequest input,
            ClaimsPrincipal user, PropertyAmenities amenities, CancellationToken token) =>
            amenities.SaveRoomAsync(Actor(user), propertyId, roomId, input, token));
        landlord.MapPost("/publication", (Guid propertyId, SetPublicationRequest input, ClaimsPrincipal user,
            PropertyPublication publication, CancellationToken token) =>
            publication.SetPropertyPublicationAsync(Actor(user), propertyId, input, token));
        landlord.MapPost("/rooms/{roomId:guid}/publication", (Guid propertyId, Guid roomId, SetPublicationRequest input,
            ClaimsPrincipal user, PropertyPublication publication, CancellationToken token) =>
            publication.SetRoomPublicationAsync(Actor(user), propertyId, roomId, input, token));

        var publicListings = endpoints.MapGroup("/api/public/properties").WithTags("Public listings").AllowAnonymous();
        publicListings.AddEndpointFilter(NoStore);
        publicListings.MapGet("/{id:guid}", (Guid id, PropertyPublication publication, CancellationToken token) =>
            publication.GetPublicPropertyAsync(id, token));
        publicListings.MapGet("/{id:guid}/rooms/{roomId:guid}", (Guid id, Guid roomId, PropertyPublication publication,
            CancellationToken token) => publication.GetPublicRoomAsync(id, roomId, token));
        endpoints.MapGet(PublicListingsPath, ([AsParameters] PublicListingParameters input, PublicListings listings,
            CancellationToken token) => listings.SearchAsync(input, token)).WithTags("Public listings").AllowAnonymous()
            .AddEndpointFilter(NoStore).Produces<PublicListingPage>().ProducesProblem(400);

        var review = endpoints.MapGroup("/api/admin/property-applications").WithTags("Property review").RequireAuthorization();
        review.AddEndpointFilter(NoStore);
        review.MapGet("", (int? offset, ClaimsPrincipal user, PropertyApplications apps, CancellationToken token) =>
            Page(offset, page => apps.QueueAsync(user, page, token)));
        review.MapGet("/{id:guid}", (Guid id, ClaimsPrincipal user, PropertyApplications apps, CancellationToken token) =>
            apps.GetForReviewAsync(user, id, token));
        review.MapPost("/{id:guid}/decision", (Guid id, ReviewPropertyRequest input, ClaimsPrincipal user,
            PropertyApplications apps, CancellationToken token) => apps.ReviewAsync(user, id, input, token));

        var adminAmenities = endpoints.MapGroup(AdminAmenitiesPath).WithTags("Amenity catalog")
            .RequireAuthorization(IdentityPolicies.ForAdmin(AdminPermissions.Catalog));
        adminAmenities.AddEndpointFilter(NoStore);
        adminAmenities.MapGet("", (AmenityCatalog amenities, CancellationToken token) => amenities.ListAsync(token));
        adminAmenities.MapPost("", (CreateAmenityRequest input, ClaimsPrincipal user, AmenityCatalog amenities,
            CancellationToken token) => amenities.CreateAsync(user, input, token));
        adminAmenities.MapPost("/{id:int}", (int id, UpdateAmenityRequest input, ClaimsPrincipal user, AmenityCatalog amenities,
            CancellationToken token) => amenities.UpdateAsync(user, id, input, token));
    }

    internal static Guid ActorId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    internal static PropertyActor Actor(ClaimsPrincipal user) => new(ActorId(user),
        user.HasClaim(IdentityAccess.CapabilityClaim, AuthRoles.Landlord) ? PropertyActorRole.Landlord : PropertyActorRole.Tenant);

    internal static IResult NotFound() => IdentityEndpoints.Problem(404, "property_not_found", "Không tìm thấy tài sản hoặc hồ sơ.");
    internal static IResult Invalid(string code, string title) => IdentityEndpoints.Problem(400, code, title);
    internal static IResult Conflict(string code, string title) => IdentityEndpoints.Problem(409, code, title);

    internal static IResult FrameworkProblem(int status) => status switch
    {
        400 => Invalid("property_invalid_request", "Dữ liệu gửi lên không hợp lệ."),
        401 => IdentityEndpoints.Problem(401, "property_sign_in_required", "Vui lòng đăng nhập để tiếp tục."),
        403 => IdentityEndpoints.Problem(403, "property_action_forbidden", "Bạn chưa có quyền thực hiện thao tác này."),
        404 => NotFound(),
        415 => IdentityEndpoints.Problem(415, "property_invalid_content_type", "Vui lòng gửi dữ liệu ở định dạng JSON."),
        _ => IdentityEndpoints.Problem(status, "property_request_failed", "Không thể xử lý yêu cầu. Vui lòng thử lại.")
    };

    internal static bool OwnsPath(PathString path) => path.StartsWithSegments("/api/properties") ||
        path.StartsWithSegments("/api/files") ||
        path.StartsWithSegments("/api/admin/property-applications") ||
        path.StartsWithSegments(AdminAmenitiesPath) ||
        path.StartsWithSegments(AdminBillingServiceTypes.Path) ||
        path.StartsWithSegments("/api/public/properties") ||
        path.StartsWithSegments(PublicListingsPath) ||
        path.StartsWithSegments(FavoriteEndpoints.Path);

    private static Task<IResult> Page(int? offset, Func<int, Task<IResult>> read) =>
        offset is < 0 ? Task.FromResult(Invalid("property_invalid_offset", "Vị trí bắt đầu danh sách không hợp lệ."))
            : read(offset ?? 0);

    internal static ValueTask<object?> NoStore(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return next(context);
    }
}
