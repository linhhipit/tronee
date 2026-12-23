using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Files.Domain;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

internal sealed record RegisterListingMediaRequest(Guid UploadId, string? MediaType = null, bool MakeCover = false);
internal sealed record ListingMediaView(Guid Id, string MediaType, bool IsCover, string? Url);

internal sealed class PropertyListingMedia(TroneeDbContext db, PropertyApplications applications,
    IListingMediaStorage storage, ILogger<PropertyListingMedia> logger)
{
    public async Task<IResult> ListPropertyMediaAsync(PropertyActor actor, Guid propertyId, CancellationToken token)
    {
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: false, token);
        if (property is null)
            return PropertyEndpoints.NotFound();

        var rows = await LoadPropertyGalleryAsync(propertyId, asNoTracking: true, token);
        return Results.Ok(await ProjectGalleryAsync(rows, token));
    }

    public async Task<IResult> RegisterPropertyMediaAsync(PropertyActor actor, Guid propertyId,
        RegisterListingMediaRequest input, CancellationToken token)
    {
        if (ValidateInput(input, out var mediaType) is { } inputError)
            return inputError;

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: true, token);
        if (property is null)
            return PropertyEndpoints.NotFound();

        var staged = await VerifyUploadAsync(actor.UserId, propertyId, roomId: null, input.UploadId, token);
        if (staged is null)
            return UnavailableMedia();

        var existing = await LoadPropertyGalleryAsync(propertyId, asNoTracking: false, token);
        var (created, conflict) = await InsertMediaAsync(existing, propertyId, roomId: null, staged.ObjectKey,
            mediaType, input.MakeCover, token);
        if (conflict is not null)
            return conflict;

        await transaction.CommitAsync(token);
        var view = await ProjectItemAsync(created!, token);
        return Results.Created($"/api/properties/{propertyId}/media/{created!.Id}", view);
    }

    public async Task<IResult> SelectPropertyCoverAsync(PropertyActor actor, Guid propertyId, Guid mediaId,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: true, token);
        if (property is null)
            return PropertyEndpoints.NotFound();

        var existing = await LoadPropertyGalleryAsync(propertyId, asNoTracking: false, token);
        if (await ApplyCoverSelectionAsync(existing, mediaId, token) is { } error)
            return error;

        await transaction.CommitAsync(token);
        return Results.Ok(await ProjectGalleryAsync(existing, token));
    }

    public async Task<IResult> DeletePropertyMediaAsync(PropertyActor actor, Guid propertyId, Guid mediaId,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate: true, token);
        if (property is null)
            return PropertyEndpoints.NotFound();

        var existing = await LoadPropertyGalleryAsync(propertyId, asNoTracking: false, token);
        var objectKey = existing.SingleOrDefault(item => item.Id == mediaId)?.ObjectKey;
        if (await ApplyMediaDeletionAsync(existing, mediaId, property.Status == PropertyStatus.Published,
                "Không thể xóa ảnh bìa cuối cùng khi tài sản đang công khai. Vui lòng ẩn tài sản hoặc thêm ảnh khác trước.",
                token) is { } error)
        {
            return error;
        }

        await transaction.CommitAsync(token);
        await RemoveUnusedObjectAsync(objectKey, token);
        return Results.Ok(await ProjectGalleryAsync(existing, token));
    }

    public async Task<IResult> ListRoomMediaAsync(PropertyActor actor, Guid propertyId, Guid roomId,
        CancellationToken token)
    {
        var room = await FindOwnedRoomAsync(actor, propertyId, roomId, forUpdate: false, token);
        if (room is null)
            return PropertyEndpoints.NotFound();

        var rows = await LoadRoomGalleryAsync(roomId, asNoTracking: true, token);
        return Results.Ok(await ProjectGalleryAsync(rows, token));
    }

    public async Task<IResult> RegisterRoomMediaAsync(PropertyActor actor, Guid propertyId, Guid roomId,
        RegisterListingMediaRequest input, CancellationToken token)
    {
        if (ValidateInput(input, out var mediaType) is { } inputError)
            return inputError;

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var room = await FindOwnedRoomAsync(actor, propertyId, roomId, forUpdate: true, token);
        if (room is null)
            return PropertyEndpoints.NotFound();

        var staged = await VerifyUploadAsync(actor.UserId, propertyId, roomId, input.UploadId, token);
        if (staged is null)
            return UnavailableMedia();

        var existing = await LoadRoomGalleryAsync(roomId, asNoTracking: false, token);
        var (created, conflict) = await InsertMediaAsync(existing, propertyId: null, roomId, staged.ObjectKey,
            mediaType, input.MakeCover, token);
        if (conflict is not null)
            return conflict;

        await transaction.CommitAsync(token);
        var view = await ProjectItemAsync(created!, token);
        return Results.Created($"/api/properties/{propertyId}/rooms/{roomId}/media/{created!.Id}", view);
    }

    public async Task<IResult> SelectRoomCoverAsync(PropertyActor actor, Guid propertyId, Guid roomId, Guid mediaId,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var room = await FindOwnedRoomAsync(actor, propertyId, roomId, forUpdate: true, token);
        if (room is null)
            return PropertyEndpoints.NotFound();

        var existing = await LoadRoomGalleryAsync(roomId, asNoTracking: false, token);
        if (await ApplyCoverSelectionAsync(existing, mediaId, token) is { } error)
            return error;

        await transaction.CommitAsync(token);
        return Results.Ok(await ProjectGalleryAsync(existing, token));
    }

    public async Task<IResult> DeleteRoomMediaAsync(PropertyActor actor, Guid propertyId, Guid roomId, Guid mediaId,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var room = await FindOwnedRoomAsync(actor, propertyId, roomId, forUpdate: true, token);
        if (room is null)
            return PropertyEndpoints.NotFound();

        var existing = await LoadRoomGalleryAsync(roomId, asNoTracking: false, token);
        var objectKey = existing.SingleOrDefault(item => item.Id == mediaId)?.ObjectKey;
        if (await ApplyMediaDeletionAsync(existing, mediaId, room.IsPublished,
                "Không thể xóa ảnh bìa cuối cùng khi phòng đang hiển thị công khai. Vui lòng ẩn phòng hoặc thêm ảnh khác trước.",
                token) is { } error)
        {
            return error;
        }

        await transaction.CommitAsync(token);
        await RemoveUnusedObjectAsync(objectKey, token);
        return Results.Ok(await ProjectGalleryAsync(existing, token));
    }

    internal async Task<ListingMediaView[]> ProjectItemsAsync(IReadOnlyList<ListingMediaRow> rows,
        CancellationToken token)
    {
        var ordered = rows.OrderByDescending(item => item.IsCover).ThenBy(item => item.Id).ToArray();
        var views = new ListingMediaView[ordered.Length];
        for (var index = 0; index < ordered.Length; index++)
            views[index] = await ProjectItemAsync(ordered[index], token);
        return views;
    }

    internal async Task<ListingMediaView> ProjectItemAsync(ListingMediaRow row, CancellationToken token) =>
        new(row.Id, row.MediaType.ToString(), row.IsCover, await storage.TryGetPublicUrlAsync(row.ObjectKey, token));

    private async Task<object> ProjectGalleryAsync(IReadOnlyList<ListingMediaRow> rows, CancellationToken token)
    {
        var items = await ProjectItemsAsync(rows, token);
        return new
        {
            CoverMediaId = items.FirstOrDefault(item => item.IsCover)?.Id,
            Items = items
        };
    }

    private static IResult? ValidateInput(RegisterListingMediaRequest input, out ListingMediaType mediaType)
    {
        mediaType = default;
        if (input.UploadId == Guid.Empty)
            return PropertyEndpoints.Invalid("listing_media_invalid_upload", "Mã tệp tải lên không hợp lệ.");

        if (!ListingPublicationPolicy.TryParseSupportedMediaType(input.MediaType, out mediaType))
            return PropertyEndpoints.Invalid("listing_media_type_unsupported", "Hiện chỉ hỗ trợ đăng ký ảnh thường (Image).");

        return null;
    }

    private async Task<StagedListingMedia?> VerifyUploadAsync(Guid ownerId, Guid propertyId, Guid? roomId,
        Guid uploadId, CancellationToken token)
    {
        var staged = await storage.ResolveUploadAsync(ownerId, propertyId, roomId, uploadId, token);
        if (staged is null || staged.RoomId != roomId || !PropertySubmission.IsText(staged.ObjectKey, 512))
            return null;

        var reference = new ListingImageReference(staged.AssetId, staged.OwnerId, staged.PropertyId,
            staged.IsOrdinaryImage, staged.Purpose, staged.Status);
        return ListingImageReference.CanAttach(ownerId, propertyId, uploadId, reference) ? staged : null;
    }

    private async Task<(ListingMediaRow? Created, IResult? Error)> InsertMediaAsync(
        List<ListingMediaRow> existing, Guid? propertyId, Guid? roomId, string objectKey,
        ListingMediaType mediaType, bool makeCover, CancellationToken token)
    {
        var existingCover = existing.SingleOrDefault(item => item.IsCover);
        var isCover = existingCover is null || makeCover;
        if (isCover && existingCover is not null)
        {
            existingCover.IsCover = false;
            await db.SaveChangesAsync(token);
        }

        var created = new ListingMediaRow
        {
            Id = Guid.NewGuid(),
            RentalPropertyId = propertyId,
            RoomId = roomId,
            ObjectKey = objectKey.Trim(),
            MediaType = mediaType,
            IsCover = isCover
        };
        db.Add(created);
        try
        {
            await db.SaveChangesAsync(token);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_ListingMedia_ObjectKey" })
        {
            return (null, PropertyEndpoints.Conflict("listing_media_duplicate_object",
                "Ảnh này đã được gắn vào một thư viện khác."));
        }

        existing.Add(created);
        return (created, null);
    }

    private async Task<IResult?> ApplyCoverSelectionAsync(List<ListingMediaRow> existing, Guid mediaId,
        CancellationToken token)
    {
        var target = existing.SingleOrDefault(item => item.Id == mediaId);
        if (target is null)
            return MediaNotFound();

        if (target.MediaType != ListingMediaType.Image)
            return PropertyEndpoints.Invalid("listing_media_cover_must_be_image", "Chỉ có thể chọn ảnh thường làm ảnh bìa.");

        if (!target.IsCover)
        {
            foreach (var current in existing.Where(item => item.IsCover))
                current.IsCover = false;
            await db.SaveChangesAsync(token);
            target.IsCover = true;
            await db.SaveChangesAsync(token);
        }

        return null;
    }

    private async Task<IResult?> ApplyMediaDeletionAsync(List<ListingMediaRow> existing, Guid mediaId,
        bool isPubliclyVisible, string blockedMessage, CancellationToken token)
    {
        var target = existing.SingleOrDefault(item => item.Id == mediaId);
        if (target is null)
            return MediaNotFound();

        var remainingImages = existing
            .Where(item => item.Id != mediaId && item.MediaType == ListingMediaType.Image)
            .Select(item => item.Id)
            .ToArray();
        var decision = ListingPublicationPolicy.EvaluateCoverDeletion(target.IsCover, isPubliclyVisible,
            remainingImages, out var replacementId);
        if (decision == ListingCoverDeleteOutcome.BlockedWhilePublic)
            return PropertyEndpoints.Conflict("listing_media_last_cover_required", blockedMessage);

        db.Remove(target);
        existing.Remove(target);
        await db.SaveChangesAsync(token);
        if (replacementId is { } nextId)
        {
            existing.Single(item => item.Id == nextId).IsCover = true;
            await db.SaveChangesAsync(token);
        }

        return null;
    }

    // The deletion is already committed. A storage failure must not report it as failed.
    private async Task RemoveUnusedObjectAsync(string? objectKey, CancellationToken token)
    {
        try
        {
            if (objectKey is not null)
                await storage.RemoveUnusedAsync(objectKey, token);
        }
        catch (Exception error) when (error is not OperationCanceledException || !token.IsCancellationRequested)
        {
            logger.LogWarning("A deleted listing image was not removed from storage: {ExceptionType}", error.GetType().Name);
        }
    }

    internal async Task<RoomRow?> FindOwnedRoomAsync(PropertyActor actor, Guid propertyId, Guid roomId,
        bool forUpdate, CancellationToken token)
    {
        var property = await applications.FindOwnedAsync(actor, propertyId, forUpdate, token);
        if (property is null || property.Type.RentalMode != "ByRoom")
            return null;

        return await db.Set<RoomRow>().SingleOrDefaultAsync(row =>
            row.Id == roomId && row.RentalPropertyId == propertyId && row.DeletedAt == null, token);
    }

    private Task<List<ListingMediaRow>> LoadPropertyGalleryAsync(Guid propertyId, bool asNoTracking,
        CancellationToken token)
    {
        var query = db.Set<ListingMediaRow>().Where(row => row.RentalPropertyId == propertyId);
        return (asNoTracking ? query.AsNoTracking() : query).OrderBy(row => row.Id).ToListAsync(token);
    }

    private Task<List<ListingMediaRow>> LoadRoomGalleryAsync(Guid roomId, bool asNoTracking,
        CancellationToken token)
    {
        var query = db.Set<ListingMediaRow>().Where(row => row.RoomId == roomId);
        return (asNoTracking ? query.AsNoTracking() : query).OrderBy(row => row.Id).ToListAsync(token);
    }

    private static IResult UnavailableMedia() =>
        PropertyEndpoints.Invalid("listing_media_unavailable", "Ảnh tải lên không khả dụng hoặc không thuộc phạm vi này.");

    private static IResult MediaNotFound() =>
        IdentityEndpoints.Problem(404, "listing_media_not_found", "Không tìm thấy ảnh trong thư viện.");
}
