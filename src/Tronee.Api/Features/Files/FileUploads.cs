using System.Threading.RateLimiting;
using Tronee.Api.Features.Communication.Chat;
using Tronee.Api.Features.Files.Domain;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.Api.Features.Files;

internal sealed record FileUploadView(Guid UploadId, string ContentType, long Size, DateTimeOffset ExpiresAt);

/// <summary>Bounds memory use and stored volume. Each admitted upload buffers at most one file of the maximum size.</summary>
internal sealed class FileUploadLimits : IDisposable
{
    private readonly PartitionedRateLimiter<Guid> limiter = PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<Guid, Guid>(user => RateLimitPartition.GetConcurrencyLimiter(user,
            _ => new() { PermitLimit = 2, QueueLimit = 0 })),
        PartitionedRateLimiter.Create<Guid, int>(_ => RateLimitPartition.GetConcurrencyLimiter(0,
            _ => new() { PermitLimit = 4, QueueLimit = 0 })),
        PartitionedRateLimiter.Create<Guid, Guid>(user => RateLimitPartition.GetFixedWindowLimiter(user,
            _ => new() { PermitLimit = 60, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 })));

    public RateLimitLease Acquire(Guid userId) => limiter.AttemptAcquire(userId);
    public void Dispose() => limiter.Dispose();
}

internal sealed class FileUploads(FileBuckets buckets, StoredFiles files, FileUploadLimits limits,
    PropertyApplications applications, PropertyListingMedia media, ChatAccess chat)
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);

    public async Task<IResult> UploadListingImageAsync(PropertyActor actor, Guid propertyId, Guid? roomId, HttpRequest request,
        CancellationToken token)
    {
        var allowed = roomId is { } id
            ? await media.FindOwnedRoomAsync(actor, propertyId, id, forUpdate: false, token) is not null
            : await applications.FindOwnedAsync(actor, propertyId, forUpdate: false, token) is not null;
        return allowed
            ? await UploadAsync(new(actor.UserId, GalleryAssetPurpose.ListingImage, propertyId, roomId), request, token)
            : PropertyEndpoints.NotFound();
    }

    /// <summary>Accepts evidence for an owned property, or for a first application when there is no property yet.</summary>
    public async Task<IResult> UploadDocumentAsync(PropertyActor actor, Guid? propertyId, HttpRequest request,
        CancellationToken token)
    {
        if (propertyId is { } id && await applications.FindOwnedAsync(actor, id, forUpdate: false, token) is null)
            return PropertyEndpoints.NotFound();
        return await UploadAsync(new(actor.UserId, GalleryAssetPurpose.PropertyEvidence, propertyId, null), request, token);
    }

    /// <summary>Accepts a file for the next message of an active member. Only that member can use it, in that conversation.</summary>
    public async Task<IResult> UploadChatAttachmentAsync(Guid userId, Guid conversationId, HttpRequest request, CancellationToken token) =>
        await chat.FindMembershipAsync(userId, conversationId, token) is null
            ? ChatConversations.NotFound()
            // Sending checks again under the lock. This saves a transfer that could not be used.
            : await chat.RefuseClosedAsync(conversationId, token) ??
              await UploadAsync(new(userId, GalleryAssetPurpose.ChatAttachment, null, null, conversationId), request, token);

    private async Task<IResult> UploadAsync(UploadScope scope, HttpRequest request, CancellationToken token)
    {
        if (buckets.Private is null)
            return FileEndpoints.StorageUnavailable();
        if (request.ContentLength > StoredFiles.MaximumBytes)
            return TooLarge();
        using var lease = limits.Acquire(scope.OwnerId);
        if (!lease.IsAcquired)
            return IdentityEndpoints.Problem(429, "file_upload_rate_limited", "Bạn đang tải lên quá nhiều tệp. Vui lòng thử lại sau.");

        byte[]? content;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(ReadTimeout);
            try
            {
                content = await ReadLimitedAsync(request.Body, StoredFiles.MaximumBytes, deadline.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return IdentityEndpoints.Problem(408, "file_upload_timeout", "Tải tệp lên quá lâu. Vui lòng thử lại.");
            }
            catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return TooLarge();
            }
        }

        if (content is null)
            return TooLarge();
        if (content.Length == 0)
            return PropertyEndpoints.Invalid("file_empty", "Tệp tải lên không có nội dung.");

        var imagesOnly = scope.Purpose == GalleryAssetPurpose.ListingImage;
        if (FileFormats.Detect(content) is not { } format || imagesOnly && format == FileFormat.Pdf)
            return IdentityEndpoints.Problem(415, "file_type_unsupported",
                imagesOnly ? "Chỉ nhận ảnh JPEG, PNG hoặc WebP." : "Chỉ nhận tệp JPEG, PNG, WebP hoặc PDF.");
        // Images that other people see lose their metadata here. Evidence keeps its original bytes and stays private.
        var isShared = scope.Purpose is GalleryAssetPurpose.ListingImage or GalleryAssetPurpose.ChatAttachment;
        if (isShared && format != FileFormat.Pdf ? !FileFormats.TryRemoveMetadata(content, format, out content) : !FileFormats.IsComplete(content, format))
            return PropertyEndpoints.Invalid("file_damaged", "Tệp bị hỏng hoặc chưa đầy đủ. Vui lòng chọn tệp khác.");

        var staged = await files.StageAsync(scope, format, content, token);
        return Results.Json(new FileUploadView(staged.UploadId, FileFormats.ContentType(format), content.Length,
            staged.ExpiresAt), statusCode: StatusCodes.Status201Created);
    }

    /// <summary>Returns null as soon as the body exceeds the limit, without reading the rest.</summary>
    internal static async Task<byte[]?> ReadLimitedAsync(Stream body, int maximum, CancellationToken token)
    {
        using var content = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await body.ReadAsync(buffer, token)) > 0)
        {
            if (content.Length + read > maximum)
                return null;
            content.Write(buffer, 0, read);
        }

        return content.ToArray();
    }

    private static IResult TooLarge() => IdentityEndpoints.Problem(413, "file_too_large", "Tệp vượt quá giới hạn 10 MB.");
}
