using System.Globalization;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Chat;
using Tronee.Api.Features.Files.Domain;
using Tronee.Api.Features.Property;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Files;

/// <summary>The two configured buckets. Empty when object storage is off.</summary>
internal sealed record FileBuckets(S3ObjectStore? Public, S3ObjectStore? Private, string? PublicBaseUrl,
    TimeSpan RequestBudget)
{
    public static FileBuckets Create(ObjectStorageSettings? settings, ObjectStorageTransport transport, TimeProvider clock) =>
        settings is null
            ? new(null, null, null, transport.RequestBudget)
            : new(new(settings.Endpoint, settings.Public, transport, clock),
                new(settings.Endpoint, settings.Private, transport, clock), settings.PublicBaseUrl, transport.RequestBudget);
}

/// <summary>Who may use a staged upload and for what. PropertyId is null for a first application.</summary>
internal sealed record UploadScope(Guid OwnerId, GalleryAssetPurpose Purpose, Guid? PropertyId, Guid? RoomId,
    Guid? ConversationId = null);

/// <summary>Busy: another request is using an upload now. Used: a saved message already has one of them.</summary>
internal enum ChatUploadState { Free, Busy, Used }
internal sealed record ChatFile(Guid UploadId, string ObjectKey, FileFormat Format, long Size);

internal sealed record StagedUpload(Guid UploadId, DateTimeOffset ExpiresAt);

/// <summary>
/// Staged files stay in the private bucket under a temporary prefix with a lifecycle rule. Using an upload copies it to
/// a permanent key derived from its ID, so a retry finds the same object and the database can reject a second use.
/// </summary>
internal sealed class StoredFiles(FileBuckets buckets, TroneeDbContext db, TimeProvider clock,
    ILogger<StoredFiles> logger)
    : IListingMediaStorage, IPrivatePropertyStorage, IDisposable
{
    public const int MaximumBytes = 10 * 1024 * 1024;
    public const string StagedPrefix = "staged/";
    public const string EvidencePrefix = "evidence/";
    public const string ListingPrefix = "listing/";
    public const string ContractPrefix = "contracts/";
    public const string ChatPrefix = "chat/";
    // The bucket lifecycle rule removes staged objects after two days, always later than this limit.
    public static readonly TimeSpan StagedLifetime = TimeSpan.FromHours(24);

    private static readonly TimeSpan RemovalTimeout = TimeSpan.FromSeconds(8);
    // Together with the request budget this stays below the 15 seconds that the web proxy waits.
    private static readonly TimeSpan ChatRemovalTimeout = TimeSpan.FromSeconds(3);
    private CancellationTokenSource? budget;

    private S3ObjectStore PrivateBucket => buckets.Private ?? throw new ObjectStorageException("is not configured");
    private S3ObjectStore PublicBucket => buckets.Public ?? throw new ObjectStorageException("is not configured");

    public async Task<StagedUpload> StageAsync(UploadScope scope, FileFormat format, ReadOnlyMemory<byte> content,
        CancellationToken token)
    {
        var uploadId = Guid.NewGuid();
        var now = DateTimeOffset.FromUnixTimeMilliseconds(clock.GetUtcNow().ToUnixTimeMilliseconds());
        var metadata = new Dictionary<string, string>
        {
            [S3ObjectStore.MetadataHeader("owner")] = Text(scope.OwnerId),
            [S3ObjectStore.MetadataHeader("purpose")] = scope.Purpose.ToString(),
            [S3ObjectStore.MetadataHeader("property")] = Text(scope.PropertyId),
            [S3ObjectStore.MetadataHeader("room")] = Text(scope.RoomId),
            [S3ObjectStore.MetadataHeader("uploaded")] = now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
        };
        // Only chat files carry this value, so uploads staged by an earlier version stay valid.
        if (scope.ConversationId is { } conversationId)
            metadata[S3ObjectStore.MetadataHeader("conversation")] = Text(conversationId);
        await PrivateBucket.PutAsync(Key(StagedPrefix, uploadId), content, FileFormats.ContentType(format), metadata, token);
        return new(uploadId, now + StagedLifetime);
    }

    public Task<StagedListingMedia?> ResolveUploadAsync(Guid ownerId, Guid propertyId, Guid? roomId, Guid uploadId,
        CancellationToken token) =>
        WithinBudgetAsync(limited => AttachImageAsync(ownerId, propertyId, roomId, uploadId, limited), token);

    public Task<PrivatePropertyObject?> ResolveAsync(Guid ownerId, Guid propertyId, Guid uploadId, CancellationToken token) =>
        WithinBudgetAsync(limited => AttachEvidenceAsync(ownerId, propertyId, uploadId, limited), token);

    /// <summary>Keeps the uploads for the current transaction. It asks only the database, never storage.</summary>
    public async Task<ChatUploadState> ReserveChatUploadsAsync(IReadOnlyList<Guid> uploadIds, CancellationToken token)
    {
        foreach (var uploadId in uploadIds)
        {
            if (!await TryLockAsync(uploadId, token))
                return ChatUploadState.Busy;
        }

        string[] keys = [.. uploadIds.Select(ChatKey)];
        return await db.Set<ChatAttachmentRow>().AnyAsync(row => keys.Contains(row.ObjectKey), token)
            ? ChatUploadState.Used : ChatUploadState.Free;
    }

    /// <summary>Checks every reserved upload and copies none. Returns null when one of them cannot be used.</summary>
    public Task<IReadOnlyList<ChatFile>?> CheckChatFilesAsync(Guid ownerId, Guid conversationId, IReadOnlyList<Guid> uploadIds,
        CancellationToken token) =>
        WithinBudgetAsync<IReadOnlyList<ChatFile>?>(async limited =>
        {
            var scope = new UploadScope(ownerId, GalleryAssetPurpose.ChatAttachment, null, null, conversationId);
            var checkedFiles = new List<ChatFile>(uploadIds.Count);
            foreach (var uploadId in uploadIds)
            {
                if (await PrivateBucket.HeadAsync(Key(StagedPrefix, uploadId), limited) is not { } staged ||
                    CheckStaged(staged, scope) is not { } check)
                    return null;
                checkedFiles.Add(new(uploadId, ChatKey(uploadId), check.Format, staged.Length));
            }

            return checkedFiles;
        }, token);

    /// <summary>Copies a checked upload to its permanent key. The caller saves the message in the same transaction.</summary>
    public Task CopyChatFileAsync(ChatFile file, CancellationToken token) =>
        WithinBudgetAsync(async limited =>
        {
            await PrivateBucket.CopyAsync(Key(StagedPrefix, file.UploadId), file.ObjectKey, limited);
            return true;
        }, token);

    public static string ChatKey(Guid uploadId) => Key(ChatPrefix, uploadId);

    public void Dispose() => budget?.Dispose();

    private async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> use, CancellationToken token)
    {
        // This service is scoped, so every document of one submission shares the same time limit.
        budget ??= new(buckets.RequestBudget);
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(token, budget.Token);
        try
        {
            limited.Token.ThrowIfCancellationRequested();
            return await use(limited.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new ObjectStorageException("exceeded the time limit of the request");
        }
    }

    private async Task<StagedListingMedia?> AttachImageAsync(Guid ownerId, Guid propertyId, Guid? roomId, Guid uploadId,
        CancellationToken token)
    {
        if (!await TryLockAsync(uploadId, token))
            return null;

        using var staged = await PrivateBucket.GetAsync(Key(StagedPrefix, uploadId), token);
        if (staged is null ||
            CheckStaged(staged.Info, new(ownerId, GalleryAssetPurpose.ListingImage, propertyId, roomId)) is not { } check ||
            check.Format == FileFormat.Pdf)
            return null;

        // An image that is already attached keeps its object. The caller's unique index reports the duplicate.
        var key = Key(ListingPrefix, uploadId);
        if (!await db.Set<ListingMediaRow>().AnyAsync(row => row.ObjectKey == key, token))
        {
            var content = await ReadAllAsync(staged, token);
            await PublicBucket.PutAsync(key, content, FileFormats.ContentType(check.Format),
                new Dictionary<string, string> { ["cache-control"] = "public, max-age=300" }, token);
        }

        return new(uploadId, ownerId, propertyId, roomId, key, IsOrdinaryImage: true, GalleryAssetPurpose.ListingImage,
            GalleryAssetStatus.Ready);
    }

    public Task<string?> TryGetPublicUrlAsync(string objectKey, CancellationToken token) =>
        Task.FromResult(IsKey(objectKey, ListingPrefix) ? $"{buckets.PublicBaseUrl}/{objectKey}" : null);

    public async Task RemoveUnusedAsync(string objectKey)
    {
        if (!IsKey(objectKey, ListingPrefix))
            return;

        using var deadline = new CancellationTokenSource(RemovalTimeout);
        await RemoveUnusedAsync("Listing image", Guid.ParseExact(objectKey[ListingPrefix.Length..], "N"),
            limited => db.Set<ListingMediaRow>().AnyAsync(row => row.ObjectKey == objectKey, limited),
            limited => PublicBucket.DeleteAsync(objectKey, limited), deadline.Token);
    }

    /// <summary>Removes copies made for a message that was not saved. A file of a saved message always stays.</summary>
    public async Task RemoveUnusedChatFilesAsync(IEnumerable<Guid> uploadIds)
    {
        using var deadline = new CancellationTokenSource(ChatRemovalTimeout);
        foreach (var uploadId in uploadIds)
        {
            var key = ChatKey(uploadId);
            await RemoveUnusedAsync("Chat file", uploadId,
                limited => db.Set<ChatAttachmentRow>().AnyAsync(row => row.ObjectKey == key, limited),
                limited => PrivateBucket.DeleteAsync(key, limited), deadline.Token);
        }
    }

    private async Task RemoveUnusedAsync(string kind, Guid uploadId, Func<CancellationToken, Task<bool>> isUsed,
        Func<CancellationToken, Task> delete, CancellationToken token)
    {
        try
        {
            // The lock keeps a concurrent registration of the same upload from losing its object.
            await using var transaction = await db.Database.BeginTransactionAsync(token);
            if (!await TryLockAsync(uploadId, token))
                logger.LogWarning("{Kind} {UploadId} was not removed from storage: the upload is in use", kind, uploadId);
            else if (!await isUsed(token))
                await delete(token);
        }
        catch (Exception error)
        {
            // Only storage messages are known to be free of keys and addresses.
            logger.LogWarning("{Kind} {UploadId} was not removed from storage: {Reason}", kind, uploadId,
                error is ObjectStorageException ? error.Message : error.GetType().Name);
        }
    }

    private async Task<PrivatePropertyObject?> AttachEvidenceAsync(Guid ownerId, Guid propertyId, Guid uploadId,
        CancellationToken token)
    {
        if (!await TryLockAsync(uploadId, token))
            return null;

        // The first application gets its property ID during submission, after its documents were uploaded without one.
        // Such an upload can only join a property that is being created now, or the one it already belongs to.
        var key = Key(EvidencePrefix, uploadId);
        var usedBy = await db.Set<PropertyEvidenceRow>().Where(row => row.Documents.Any(document => document.ObjectKey == key))
            .Select(row => (Guid?)row.RentalPropertyId).FirstOrDefaultAsync(token);
        if (usedBy is not null && usedBy != propertyId)
            return null;
        var acceptsUnbound = usedBy == propertyId || !await db.Set<PropertyRow>().AnyAsync(row => row.Id == propertyId, token);

        var stagedKey = Key(StagedPrefix, uploadId);
        var staged = await PrivateBucket.HeadAsync(stagedKey, token);
        if (staged is null)
            return null;
        var check = CheckStaged(staged, new(ownerId, GalleryAssetPurpose.PropertyEvidence, propertyId, null)) ??
            (acceptsUnbound ? CheckStaged(staged, new(ownerId, GalleryAssetPurpose.PropertyEvidence, null, null)) : null);
        if (check is null)
            return null;

        // Evidence that was already submitted is never written again.
        if (usedBy is null)
            await PrivateBucket.CopyAsync(stagedKey, key, token);
        return new(key, check.Value.UploadedAt);
    }

    /// <summary>Opens submitted evidence. The caller authorizes access to the document record first.</summary>
    public Task<StoredObject?> OpenEvidenceAsync(string objectKey, CancellationToken token) =>
        OpenPrivateAsync(objectKey, EvidencePrefix, token);

    /// <summary>Opens a file of a saved message. The caller authorizes access to the message first.</summary>
    public Task<StoredObject?> OpenChatFileAsync(string objectKey, CancellationToken token) =>
        OpenPrivateAsync(objectKey, ChatPrefix, token);

    private async Task<StoredObject?> OpenPrivateAsync(string objectKey, string prefix, CancellationToken token)
    {
        if (!IsKey(objectKey, prefix))
            return null;

        var file = await PrivateBucket.GetAsync(objectKey, token);
        if (file is null || file.Info.Length is >= 1 and <= MaximumBytes)
            return file;

        file.Dispose();
        throw new ObjectStorageException("returned an unexpected length");
    }

    /// <summary>
    /// Reads a contract document and checks it against the hash saved with its record, before any byte is sent.
    /// The caller authorizes access to the record first.
    /// </summary>
    public Task<byte[]> ReadContractAsync(string objectKey, byte[] sha256, CancellationToken token) =>
        WithinBudgetAsync(async limited =>
        {
            if (!IsKey(objectKey, ContractPrefix))
                throw new ObjectStorageException("has no valid key for the contract document");
            using var file = await PrivateBucket.GetAsync(objectKey, limited) ??
                throw new ObjectStorageException("has no file for the contract document");
            if (file.Info.Length is < 1 or > MaximumBytes)
                throw new ObjectStorageException("returned an unexpected length");

            var content = await ReadAllAsync(file, limited);
            return CryptographicOperations.FixedTimeEquals(SHA256.HashData(content), sha256)
                ? content
                : throw new ObjectStorageException("returned a contract document that does not match its saved hash");
        }, token);

    private (FileFormat Format, DateTimeOffset UploadedAt)? CheckStaged(StoredObjectInfo staged, UploadScope expected)
    {
        var data = staged.Metadata;
        if (data.GetValueOrDefault("owner") != Text(expected.OwnerId) ||
            data.GetValueOrDefault("purpose") != expected.Purpose.ToString() ||
            data.GetValueOrDefault("property") != Text(expected.PropertyId) ||
            data.GetValueOrDefault("room") != Text(expected.RoomId) ||
            data.GetValueOrDefault("conversation") != expected.ConversationId?.ToString("N") ||
            staged.Length is < 1 or > MaximumBytes ||
            FileFormats.FromContentType(staged.ContentType) is not { } format ||
            !long.TryParse(data.GetValueOrDefault("uploaded"), NumberStyles.None, CultureInfo.InvariantCulture, out var uploaded))
            return null;

        var age = clock.GetUtcNow().ToUnixTimeMilliseconds() - uploaded;
        return age >= 0 && age < StagedLifetime.TotalMilliseconds
            ? (format, DateTimeOffset.FromUnixTimeMilliseconds(uploaded))
            : null;
    }

    private async Task<byte[]> ReadAllAsync(StoredObject file, CancellationToken token)
    {
        var content = new byte[file.Info.Length];
        using var deadline = PrivateBucket.Deadline(token);
        try
        {
            await file.Content.ReadExactlyAsync(content, deadline.Token);
            return content;
        }
        catch (Exception error) when (S3ObjectStore.IsTransportFailure(error, token))
        {
            throw new ObjectStorageException("did not return the complete file");
        }
    }

    // Callers hold a transaction. It releases the lock when it ends, after the record that uses the upload is saved.
    private async Task<bool> TryLockAsync(Guid uploadId, CancellationToken token)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Using an upload requires an open transaction.");

        var name = $"file-upload:{uploadId:N}";
        return await db.Database.SqlQuery<bool>(
            $"""SELECT pg_try_advisory_xact_lock(hashtextextended({name}, 0)) AS "Value" """).SingleAsync(token);
    }

    private static string Key(string prefix, Guid uploadId) => $"{prefix}{uploadId:N}";

    private static bool IsKey(string? key, string prefix) =>
        key is not null && key.StartsWith(prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(key[prefix.Length..], "N", out var id) && key == Key(prefix, id);

    private static string Text(Guid? id) => id?.ToString("N") ?? "none";
}
