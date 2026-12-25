using System.Security.Claims;
using Microsoft.Net.Http.Headers;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.Api.Features.Files;

/// <summary>Streams private evidence through the API after the property feature has authorized the record.</summary>
internal sealed class EvidenceDownloads(FileBuckets buckets, StoredFiles files, PropertyApplications applications,
    ILogger<EvidenceDownloads> logger)
{
    public async Task<IResult> GetOwnedAsync(PropertyActor actor, Guid propertyId, Guid documentId, CancellationToken token) =>
        await applications.FindOwnedDocumentAsync(actor, propertyId, documentId, token) is { } document
            ? await OpenAsync(document, () => Task.CompletedTask, token)
            : PropertyEndpoints.NotFound();

    public async Task<IResult> GetForReviewAsync(ClaimsPrincipal user, Guid propertyId, Guid documentId, CancellationToken token)
    {
        var (document, error) = await applications.FindReviewDocumentAsync(user, propertyId, documentId, token);
        if (document is null)
            return error ?? PropertyEndpoints.NotFound();

        return await OpenAsync(document, async () =>
        {
            await applications.RecordDocumentViewAsync(user, documentId, token);
            logger.LogInformation("Property document {DocumentId} of {PropertyId} opened for review by {AdminId}",
                documentId, propertyId, PropertyEndpoints.ActorId(user));
        }, token);
    }

    // The record is written only for a file that exists, and before any of its bytes are sent.
    private async Task<IResult> OpenAsync(PropertyDocumentRow document, Func<Task> record, CancellationToken token)
    {
        if (buckets.Private is null)
            return FileEndpoints.StorageUnavailable();

        if (await files.OpenEvidenceAsync(document.ObjectKey, token) is not { } file)
            return PropertyEndpoints.NotFound();

        try
        {
            await record();
        }
        catch
        {
            file.Dispose();
            throw;
        }

        // The type comes from the content check at upload.
        var extension = FileFormats.FromContentType(file.Info.ContentType)?.ToString().ToLowerInvariant() ?? "bin";
        return new PrivateFileResult(file, $"attachment; filename=\"document-{document.Id:N}.{extension}\"");
    }
}

/// <summary>Streams a private file that the caller has already authorized. Browsers save it and never run it.</summary>
internal sealed class PrivateFileResult(StoredObject file, string disposition) : IResult
{
    private static readonly TimeSpan StreamTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Encodes the name for the header, including names that are not ASCII.</summary>
    public static PrivateFileResult WithName(StoredObject file, string fileName)
    {
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(fileName);
        return new(file, disposition.ToString());
    }

    public async Task ExecuteAsync(HttpContext context)
    {
        using (file)
        {
            // Anything that is not a supported format is sent as plain binary data.
            var format = FileFormats.FromContentType(file.Info.ContentType);
            var response = context.Response;
            response.ContentType = format is { } known ? FileFormats.ContentType(known) : "application/octet-stream";
            response.ContentLength = file.Info.Length;
            response.Headers.CacheControl = "no-store";
            response.Headers.XContentTypeOptions = "nosniff";
            response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            response.Headers.ContentDisposition = disposition;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            deadline.CancelAfter(StreamTimeout);
            try
            {
                await file.Content.CopyToAsync(response.Body, deadline.Token);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or HttpRequestException)
            {
                // The status is already sent, so a broken transfer must close the connection instead of looking complete.
                context.Abort();
            }
        }
    }
}
