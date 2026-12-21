using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.Api.Features.Property;

internal static class PropertyEndpoints
{
    public static void AddPropertyApi(this WebApplicationBuilder builder)
    {
        builder.Services.TryAddSingleton<IPropertyVerification, UnavailablePropertyVerification>();
        builder.Services.TryAddSingleton<IPrivatePropertyStorage, UnavailablePropertyVerification>();
        builder.Services.AddScoped<PropertyApplications>();
        builder.Services.AddScoped<PropertyRooms>();
        builder.Services.AddScoped<PropertyRentalSettings>();
    }

    public static void MapPropertyEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var owners = endpoints.MapGroup("/api/properties").WithTags("Property").RequireAuthorization(IdentityPolicies.Tenant);
        owners.AddEndpointFilter(NoStore);
        owners.MapGet("", (int? offset, ClaimsPrincipal user, PropertyApplications apps, CancellationToken token) =>
            Page(offset, page => apps.ListOwnedAsync(Actor(user), page, token)));
        owners.MapPost("", (SubmitPropertyRequest input, ClaimsPrincipal user, PropertyApplications apps, CancellationToken token) =>
            apps.SubmitAsync(Actor(user), null, input, token));
        owners.MapGet("/{id:guid}", (Guid id, ClaimsPrincipal user, PropertyApplications apps, CancellationToken token) =>
            apps.GetApplicationAsync(Actor(user), id, token));
        owners.MapPost("/{id:guid}/resubmit", (Guid id, SubmitPropertyRequest input, ClaimsPrincipal user,
            PropertyApplications apps, CancellationToken token) => apps.SubmitAsync(Actor(user), id, input, token));

        var landlord = owners.MapGroup("/{propertyId:guid}").RequireAuthorization(IdentityPolicies.Landlord);
        landlord.MapPost("/publication", (Guid propertyId, SetPublicationRequest input, ClaimsPrincipal user, PropertyRooms rooms,
            CancellationToken token) => Publication(input, publish => rooms.PublishPropertyAsync(Actor(user), propertyId, publish, token)));
        landlord.MapPost("/rooms", (Guid propertyId, SaveRoomRequest input, ClaimsPrincipal user, PropertyRooms rooms,
            CancellationToken token) => rooms.SaveDraftAsync(Actor(user), propertyId, null, input, token));
        landlord.MapGet("/rooms/{roomId:guid}", (Guid propertyId, Guid roomId, ClaimsPrincipal user, PropertyRooms rooms,
            CancellationToken token) => rooms.GetOwnedRoomAsync(Actor(user), propertyId, roomId, token));
        landlord.MapPost("/rooms/{roomId:guid}/draft", (Guid propertyId, Guid roomId, SaveRoomRequest input, ClaimsPrincipal user,
            PropertyRooms rooms, CancellationToken token) => rooms.SaveDraftAsync(Actor(user), propertyId, roomId, input, token));
        landlord.MapPost("/rooms/{roomId:guid}/publication", (Guid propertyId, Guid roomId, SetPublicationRequest input,
            ClaimsPrincipal user, PropertyRooms rooms, CancellationToken token) =>
            Publication(input, publish => rooms.PublishRoomAsync(Actor(user), propertyId, roomId, publish, token)));
        landlord.MapGet("/rental-policy", (Guid propertyId, ClaimsPrincipal user, PropertyRentalSettings settings,
            CancellationToken token) => settings.GetPolicyAsync(Actor(user), propertyId, token));
        landlord.MapPost("/rental-policy", (Guid propertyId, SaveRentalPolicyRequest input, ClaimsPrincipal user,
            PropertyRentalSettings settings, CancellationToken token) => settings.SavePolicyAsync(Actor(user), propertyId, input, token));
        landlord.MapGet("/service-prices", (Guid propertyId, DateOnly? day, ClaimsPrincipal user, PropertyRentalSettings settings,
            CancellationToken token) => settings.GetPricesAsync(Actor(user), propertyId, day, token));
        landlord.MapPost("/service-prices/{serviceTypeId:guid}", (Guid propertyId, Guid serviceTypeId, PublishServicePriceRequest input,
            ClaimsPrincipal user, PropertyRentalSettings settings, CancellationToken token) =>
            settings.SavePriceAsync(Actor(user), propertyId, serviceTypeId, input, token));
        landlord.MapPost("/service-prices/{serviceTypeId:guid}/end", (Guid propertyId, Guid serviceTypeId, EndServicePriceRequest input,
            ClaimsPrincipal user, PropertyRentalSettings settings, CancellationToken token) =>
            settings.EndPriceAsync(Actor(user), propertyId, serviceTypeId, input, token));

        var review = endpoints.MapGroup("/api/admin/property-applications").WithTags("Property review").RequireAuthorization();
        review.AddEndpointFilter(NoStore);
        review.MapGet("", (int? offset, ClaimsPrincipal user, PropertyApplications apps, CancellationToken token) =>
            Page(offset, page => apps.QueueAsync(user, page, token)));
        review.MapGet("/{id:guid}", (Guid id, ClaimsPrincipal user, PropertyApplications apps, CancellationToken token) =>
            apps.GetForReviewAsync(user, id, token));
        review.MapPost("/{id:guid}/decision", (Guid id, ReviewPropertyRequest input, ClaimsPrincipal user,
            PropertyApplications apps, CancellationToken token) => apps.ReviewAsync(user, id, input, token));

        endpoints.MapGet("/api/public/properties/{propertyId:guid}/rooms/{roomId:guid}",
            (Guid propertyId, Guid roomId, PropertyRooms rooms, CancellationToken token) =>
                rooms.GetPublicRoomAsync(propertyId, roomId, token)).WithTags("Public property").AllowAnonymous()
            .AddEndpointFilter(NoStore);
    }

    internal static Guid ActorId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private static PropertyActor Actor(ClaimsPrincipal user) => new(ActorId(user),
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
        path.StartsWithSegments("/api/admin/property-applications") || path.StartsWithSegments("/api/public/properties");

    private static Task<IResult> Page(int? offset, Func<int, Task<IResult>> read) =>
        offset is < 0 ? Task.FromResult(Invalid("property_invalid_offset", "Vị trí bắt đầu danh sách không hợp lệ."))
            : read(offset ?? 0);

    private static Task<IResult> Publication(SetPublicationRequest input, Func<bool, Task<IResult>> save) =>
        input.Published is { } published ? save(published)
            : Task.FromResult(Invalid("property_invalid_publication", "Vui lòng chọn công khai hoặc ẩn."));

    private static ValueTask<object?> NoStore(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return next(context);
    }
}
