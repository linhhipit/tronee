using System.Security.Claims;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Files;

internal static class FileEndpoints
{
    /// <summary>Call before AddPropertyApi, which adds unavailable storage only when no adapter is registered.</summary>
    public static void AddObjectStorage(this WebApplicationBuilder builder)
    {
        var settings = ObjectStorageSettings.FromConfiguration(builder.Configuration);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton(_ => ObjectStorageTransport.CreateDefault());
        builder.Services.AddSingleton(services => FileBuckets.Create(settings,
            services.GetRequiredService<ObjectStorageTransport>(), services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<FileUploadLimits>();
        builder.Services.AddScoped<StoredFiles>();
        builder.Services.AddScoped<FileUploads>();
        builder.Services.AddScoped<EvidenceDownloads>();
        if (settings is null)
            return;

        builder.Services.AddScoped<IListingMediaStorage>(services => services.GetRequiredService<StoredFiles>());
        builder.Services.AddScoped<IPrivatePropertyStorage>(services => services.GetRequiredService<StoredFiles>());
    }

    /// <summary>
    /// The request body is the file itself. Its name and Content-Type are ignored. The web proxy allows larger bodies only
    /// under the upload prefix.
    /// </summary>
    public static void MapFileEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var uploads = endpoints.MapGroup("/api/files/uploads").WithTags("Files").RequireAuthorization(IdentityPolicies.Tenant);
        uploads.AddEndpointFilter(PropertyEndpoints.NoStore).AddEndpointFilter(ReportStorageFailure);
        uploads.MapPost("/property-documents", (Guid? propertyId, HttpRequest request, ClaimsPrincipal user, FileUploads files,
            CancellationToken token) => files.UploadDocumentAsync(PropertyEndpoints.Actor(user), propertyId, request, token));
        uploads.MapPost("/listing-media", (Guid propertyId, Guid? roomId, HttpRequest request, ClaimsPrincipal user,
            FileUploads files, CancellationToken token) =>
            files.UploadListingImageAsync(PropertyEndpoints.Actor(user), propertyId, roomId, request, token))
            .RequireAuthorization(IdentityPolicies.Landlord);

        uploads.MapPost("/chat-attachments", (Guid conversationId, HttpRequest request, ClaimsPrincipal user, FileUploads files,
            CancellationToken token) => files.UploadChatAttachmentAsync(PropertyEndpoints.ActorId(user), conversationId, request, token));

        const string document = "/{propertyId:guid}/documents/{documentId:guid}";
        endpoints.MapGet($"/api/properties{document}", (Guid propertyId, Guid documentId, ClaimsPrincipal user,
            EvidenceDownloads downloads, CancellationToken token) =>
            downloads.GetOwnedAsync(PropertyEndpoints.Actor(user), propertyId, documentId, token))
            .WithTags("Files").RequireAuthorization(IdentityPolicies.Tenant).AddEndpointFilter(PropertyEndpoints.NoStore)
            .AddEndpointFilter(ReportStorageFailure);
        endpoints.MapGet($"/api/admin/property-applications{document}", (Guid propertyId, Guid documentId, ClaimsPrincipal user,
            EvidenceDownloads downloads, CancellationToken token) =>
            downloads.GetForReviewAsync(user, propertyId, documentId, token))
            .WithTags("Files").RequireAuthorization().AddEndpointFilter(PropertyEndpoints.NoStore)
            .AddEndpointFilter(ReportStorageFailure);
    }

    /// <summary>Turns a storage failure into a retryable response. The handler's transaction has already rolled back.</summary>
    internal static async ValueTask<object?> ReportStorageFailure(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (ObjectStorageException error)
        {
            context.HttpContext.RequestServices.GetRequiredService<ILogger<StoredFiles>>()
                .LogWarning("A file request failed: {Reason}", error.Message);
            return StorageUnavailable();
        }
    }

    internal static IResult StorageUnavailable() =>
        IdentityEndpoints.Problem(503, "file_storage_unavailable", "Kho tệp tạm thời không khả dụng. Vui lòng thử lại sau.");
}
