using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property.Catalog;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

internal sealed record ReviewPropertyRequest(long ExpectedVersion, Guid EvidenceId, bool? Approve, string? Reason,
    bool RentalAuthorityConfirmed, string? ExceptionReason = null);

internal sealed class PropertyApplications(TroneeDbContext db, TimeProvider clock, IPropertyVerification verification,
    IPrivatePropertyStorage storage, LandlordCapability landlord, IAuthorizationService authorization,
    NotificationPublisher notifications, ILogger<PropertyApplications> logger)
{
    public async Task<IResult> SubmitAsync(PropertyActor actor, Guid? propertyId, SubmitPropertyRequest input,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var existing = propertyId is { } id ? await FindOwnedAsync(actor, id, forUpdate: true, token) : null;
        if (propertyId.HasValue && existing is null)
            return PropertyEndpoints.NotFound();
        PropertyEvidenceCheck? currentCheck = null;
        if (existing?.Status == PropertyStatus.Pending)
            currentCheck = await GetScreeningAsync(await LoadEvidenceAsync(existing, token), token);
        if (existing is not null && existing.Status != PropertyStatus.Rejected &&
            currentCheck != PropertyEvidenceCheck.RequiresReplacement)
            return PropertyEndpoints.Conflict("property_state_conflict", "Hồ sơ hiện tại chưa thể nộp lại.");

        var now = clock.GetUtcNow();
        if (!await verification.HasCurrentKycAsync(actor.UserId, now, token))
            return PropertyEndpoints.Conflict("property_kyc_required", "Vui lòng xác minh danh tính trước khi nộp hồ sơ.");

        var documents = input.Documents;
        if (!PropertySubmission.IsText(input.PropertyTypeCode, 40) || !PropertySubmission.IsText(input.Name, 255) ||
            !PropertySubmission.IsText(input.Description, 5000) || !PropertySubmission.IsText(input.AddressLine, 500) ||
            !PropertySubmission.IsText(input.ProvinceCode, 20) || !PropertySubmission.IsText(input.WardCode, 20) ||
            !PropertySubmission.IsValidLocation(input.Latitude, input.Longitude) ||
            documents is not { Count: >= 1 and <= 10 } ||
            documents.Any(file => file is null || file.UploadId == Guid.Empty ||
                !PropertySubmission.IsDocumentType(file.DocumentType)) ||
            documents.Select(file => file.UploadId).Distinct().Count() != documents.Count ||
            !PropertySubmission.HasRequiredDocuments(input.ApplicantCapacity, documents.Select(file => file.DocumentType!)))
        {
            return PropertyEndpoints.Invalid("property_invalid_submission",
                "Vui lòng kiểm tra thông tin tài sản, địa chỉ và giấy tờ theo tư cách người nộp.");
        }

        var type = await db.Set<PropertyTypeRow>().SingleOrDefaultAsync(row =>
            row.Code == input.PropertyTypeCode!.Trim() && row.IsActive, token);
        var wardCode = input.WardCode!.Trim();
        var provinceCode = input.ProvinceCode!.Trim();
        await ImportAdministrativeUnits.HoldCatalogAsync(db, token);
        if (type is null || !await db.Set<WardRow>().AnyAsync(row =>
            row.Code == wardCode && row.ProvinceCode == provinceCode && row.IsActive && row.Province.IsActive, token))
        {
            return PropertyEndpoints.Invalid("property_invalid_catalog", "Loại tài sản hoặc địa giới đã chọn không khả dụng.");
        }
        if (input.MonthlyRent is not null && (type.RentalMode != "WholeProperty" || !PropertySubmission.IsRent(input.MonthlyRent)))
            return PropertyEndpoints.Invalid("property_invalid_rent", "Vui lòng kiểm tra giá thuê nguyên căn.");

        // Report a repeated first application before its documents, which already belong to the saved one. This is the
        // condition of IX_RentalPropertyApplications_FirstOwner, which still decides between parallel requests.
        var submissionType = actor.Role == PropertyActorRole.Landlord ? PropertyReviewSubmission.AdditionalProperty
            : PropertyReviewSubmission.FirstProperty;
        if (existing is null && submissionType == PropertyReviewSubmission.FirstProperty &&
            await db.Set<PropertyApplicationRow>().AnyAsync(row =>
                row.OwnerUserId == actor.UserId && row.Submission == PropertyReviewSubmission.FirstProperty, token))
        {
            return FirstApplicationExists();
        }

        var property = existing ?? new PropertyRow { Id = Guid.NewGuid(), OwnerUserId = actor.UserId, CreatedAt = now };
        var evidence = new PropertyEvidenceRow
        {
            Id = Guid.NewGuid(),
            RentalPropertyId = property.Id,
            ApplicantCapacity = input.ApplicantCapacity!
        };
        foreach (var document in documents)
        {
            var file = await storage.ResolveAsync(actor.UserId, property.Id, document.UploadId, token);
            if (file is null || file.UploadedAt == default || file.UploadedAt > now ||
                !PropertySubmission.IsText(file.Key, 512) || evidence.Documents.Any(item => item.ObjectKey == file.Key))
            {
                return PropertyEndpoints.Invalid("property_document_unavailable", "Giấy tờ không khả dụng. Vui lòng tải lại.");
            }

            evidence.Documents.Add(new PropertyDocumentRow
            {
                Id = Guid.NewGuid(),
                EvidenceId = evidence.Id,
                DocumentType = document.DocumentType!,
                ObjectKey = file.Key,
                UploadedAt = file.UploadedAt.ToUniversalTime()
            });
        }

        var location = new PropertyReviewLocation(input.AddressLine!.Trim(), wardCode, input.Latitude!.Value,
            input.Longitude!.Value);
        if (existing is not null)
        {
            var current = existing.ReviewSnapshot();
            var submission = new PropertyResubmission(existing.Id, input.ExpectedVersion ?? 0, location, evidence.Id);
            var checks = new PropertyResubmissionChecks(existing.Id, evidence.Id, HasCurrentKyc: true, SubmissionIsComplete: true);
            var outcome = currentCheck is { } screening
                ? PropertyReviewPolicy.ReplacePendingEvidence(actor, current, submission, checks, screening, out var updated)
                : PropertyReviewPolicy.Resubmit(actor, current, submission, checks, out updated);
            if (outcome != PropertyReviewOutcome.Applied)
                return ReviewError(outcome);

            property.Application.Version = updated.Version;
        }
        else
        {
            property.Application = new()
            {
                RentalPropertyId = property.Id,
                OwnerUserId = actor.UserId,
                Submission = submissionType
            };
            db.Add(property);
        }

        property.Application.EvidenceId = evidence.Id;
        property.Type = type;
        property.PropertyTypeCode = type.Code;
        property.Name = input.Name!.Trim();
        property.Description = input.Description!.Trim();
        property.AddressLine = location.AddressLine;
        property.WardCode = location.WardCode;
        property.Latitude = location.Latitude;
        property.Longitude = location.Longitude;
        property.MonthlyRent = input.MonthlyRent;
        property.Status = PropertyStatus.Pending;
        property.RejectedReason = null;
        property.ReviewedAt = null;
        property.ReviewedByAdminId = null;
        property.UpdatedAt = now;
        db.Add(evidence);
        try
        {
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_RentalPropertyApplications_FirstOwner" })
        {
            return FirstApplicationExists();
        }

        return existing is null ? Results.Created($"/api/properties/{property.Id}", Project(property)) : Results.Ok(Project(property));
    }

    public async Task<IResult> GetApplicationAsync(PropertyActor actor, Guid id, CancellationToken token)
    {
        var property = await FindOwnedAsync(actor, id, forUpdate: false, token);
        if (property is null)
            return PropertyEndpoints.NotFound();

        return await DescribeAsync(property, token);
    }

    private async Task<IResult> DescribeAsync(PropertyRow property, CancellationToken token)
    {
        var evidence = await LoadEvidenceAsync(property, token);
        var check = await GetScreeningAsync(evidence, token);
        var (simulated, notice) = ScreeningMetadata();
        // The form for a new submission selects the province before the ward.
        var provinceCode = await db.Set<WardRow>().AsNoTracking().Where(row => row.Code == property.WardCode)
            .Select(row => row.ProvinceCode).SingleAsync(token);
        return Results.Ok(new
        {
            Property = Project(property),
            evidence.ApplicantCapacity,
            Documents = ProjectDocuments(evidence),
            Screening = check.ToString(),
            ScreeningSimulated = simulated,
            ScreeningNotice = notice,
            ProvinceCode = provinceCode
        });
    }

    public async Task<IResult> ListOwnedAsync(PropertyActor actor, int offset, CancellationToken token)
    {
        var rows = await db.Set<PropertyRow>().AsNoTracking()
            .Where(row => row.OwnerUserId == actor.UserId && row.DeletedAt == null)
            .OrderByDescending(row => row.CreatedAt).ThenBy(row => row.Id).Skip(offset).Take(25)
            .Select(row => new { row.Id, row.Name, row.Status, row.Application.Version }).ToArrayAsync(token);
        return Results.Ok(rows.Select(row => new { row.Id, row.Name, Status = row.Status.ToString(), row.Version }));
    }

    public async Task<IResult> QueueAsync(ClaimsPrincipal user, int offset, CancellationToken token)
    {
        var global = (await authorization.AuthorizeAsync(user, AdminAuthorizationScope.EntireSystem,
            IdentityPolicies.ForAdmin(AdminPermissions.PropertyReview))).Succeeded;
        if (!user.HasClaim(IdentityAccess.CapabilityClaim, AuthRoles.Admin) ||
            !user.HasClaim(IdentityAccess.MfaClaim, "true") ||
            !user.HasClaim(IdentityAccess.AdminPermissionClaim, AdminPermissions.PropertyReview))
            return PropertyEndpoints.NotFound();

        var adminId = PropertyEndpoints.ActorId(user);
        var now = clock.GetUtcNow();
        var scopedIds = db.Set<AdminPermissionGrant>().Where(grant =>
            grant.AdminUserId == adminId && grant.Permission == AdminPermissions.PropertyReview &&
            grant.ScopeType == AdminAuthorizationScope.RentalProperty && grant.RevokedAt == null &&
            grant.GrantedAt <= now).Select(grant => grant.ScopeId);
        var canVerifyFirst = (await authorization.AuthorizeAsync(user,
            IdentityPolicies.ForAdmin(AdminPermissions.LandlordVerification))).Succeeded;
        var candidates =
            from property in db.Set<PropertyRow>().AsNoTracking()
            join evidence in db.Set<PropertyEvidenceRow>().AsNoTracking().Include(row => row.Documents)
                on new { RentalPropertyId = property.Id, property.Application.EvidenceId }
                equals new { evidence.RentalPropertyId, EvidenceId = evidence.Id }
            where property.Status == PropertyStatus.Pending && property.DeletedAt == null &&
                (global || scopedIds.Contains(property.Id)) &&
                (canVerifyFirst || property.Application.Submission == PropertyReviewSubmission.AdditionalProperty)
            select new { Property = property, property.Application, Evidence = evidence };
        const int pageSize = 25;
        var items = new List<object>(pageSize);
        var (simulated, notice) = ScreeningMetadata();
        (DateTimeOffset CreatedAt, Guid Id)? cursor = null;
        var remainingOffset = offset;

        // Screening is supplied by the verification adapter. Apply the offset only to eligible candidates.
        while (items.Count < pageSize)
        {
            var window = cursor is { } after
                ? candidates.Where(row => EF.Functions.GreaterThan(
                    ValueTuple.Create(row.Property.CreatedAt, row.Property.Id), ValueTuple.Create(after.CreatedAt, after.Id)))
                : candidates;
            var batch = await window.OrderBy(row => row.Property.CreatedAt).ThenBy(row => row.Property.Id)
                .Take(pageSize).ToArrayAsync(token);

            foreach (var candidate in batch)
            {
                var screening = await GetScreeningAsync(candidate.Evidence, token);
                if (!PropertyReviewPolicy.IsQueuedForReview(screening))
                    continue;
                if (remainingOffset > 0)
                {
                    remainingOffset--;
                    continue;
                }

                candidate.Property.Application = candidate.Application;
                items.Add(new
                {
                    Property = Project(candidate.Property),
                    Screening = screening.ToString(),
                    ScreeningSimulated = simulated,
                    ScreeningNotice = notice
                });
                if (items.Count == pageSize)
                    break;
            }

            if (batch.Length < pageSize)
                break;
            var last = batch[^1].Property;
            cursor = (last.CreatedAt, last.Id);
        }
        logger.LogInformation("Property review queue opened by {AdminId}, offset {Offset}, returned {ApplicationCount}",
            adminId, offset, items.Count);
        return Results.Ok(items);
    }

    public async Task<IResult> GetForReviewAsync(ClaimsPrincipal user, Guid id, CancellationToken token)
    {
        var (application, error) = await LoadForReviewAsync(user, id, token);
        if (application is null)
            return error!;

        await RecordViewAsync(user, AdminAuditActions.PropertyApplicationViewed, "PropertyApplication", id,
            "Admin mở hồ sơ tài sản để duyệt.", token);
        logger.LogInformation("Property application {PropertyId} opened for review by {AdminId}", id, PropertyEndpoints.ActorId(user));
        return await DescribeForReviewAsync(application, token);
    }

    /// <summary>Adds what a reviewer compares with the documents. The owner's response stays without these fields.</summary>
    private async Task<IResult> DescribeForReviewAsync(ReviewableApplication application, CancellationToken token)
    {
        var (property, evidence, check) = application;
        var (screeningSimulated, screeningNotice) = ScreeningMetadata();
        var metadata = verification as IPropertyVerificationMetadata;
        var verifiedName = metadata is null
            ? null : await metadata.GetVerifiedNameAsync(property.OwnerUserId, clock.GetUtcNow(), token);
        var identitySimulated = verifiedName is not null && metadata!.IsSimulated;
        var location = await db.Set<WardRow>().AsNoTracking().Where(row => row.Code == property.WardCode)
            .Select(row => new { WardName = row.Name, ProvinceName = row.Province.Name }).SingleAsync(token);
        return Results.Ok(new
        {
            Property = Project(property),
            evidence.ApplicantCapacity,
            Documents = ProjectDocuments(evidence),
            Screening = check.ToString(),
            ScreeningSimulated = screeningSimulated,
            ScreeningNotice = screeningNotice,
            ApplicantVerifiedName = verifiedName,
            ApplicantIdentitySimulated = identitySimulated,
            ApplicantIdentityNotice = identitySimulated ? metadata!.IdentityNotice : null,
            location.WardName,
            location.ProvinceName
        });
    }

    /// <summary>Finds a document of the evidence under review with the same access rules as the application itself.</summary>
    internal async Task<(PropertyDocumentRow? Document, IResult? Error)> FindReviewDocumentAsync(ClaimsPrincipal user, Guid id,
        Guid documentId, CancellationToken token)
    {
        var (application, error) = await LoadForReviewAsync(user, id, token);
        return (application?.Evidence.Documents.SingleOrDefault(document => document.Id == documentId), error);
    }

    internal Task RecordDocumentViewAsync(ClaimsPrincipal user, Guid documentId, CancellationToken token) =>
        RecordViewAsync(user, AdminAuditActions.PropertyDocumentViewed, "PropertyDocument", documentId,
            "Admin mở giấy tờ riêng tư để duyệt.", token);

    // Call this before returning the data. When the event cannot be saved, the exception keeps the data back.
    private async Task RecordViewAsync(ClaimsPrincipal user, string action, string targetType, Guid targetId, string reason,
        CancellationToken token)
    {
        db.Add(new AdminAuditEvent
        {
            Id = Guid.NewGuid(),
            ActorUserId = PropertyEndpoints.ActorId(user),
            OccurredAt = clock.GetUtcNow(),
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            Reason = reason
        });
        await db.SaveChangesAsync(token);
    }

    /// <summary>Finds any document that the owner submitted for this property, including replaced evidence.</summary>
    internal async Task<PropertyDocumentRow?> FindOwnedDocumentAsync(PropertyActor actor, Guid id, Guid documentId,
        CancellationToken token) =>
        await FindOwnedAsync(actor, id, forUpdate: false, token) is null
            ? null
            : await db.Set<PropertyEvidenceRow>().AsNoTracking().Where(row => row.RentalPropertyId == id)
                .SelectMany(row => row.Documents).SingleOrDefaultAsync(document => document.Id == documentId, token);

    private async Task<(ReviewableApplication? Application, IResult? Error)> LoadForReviewAsync(ClaimsPrincipal user, Guid id,
        CancellationToken token)
    {
        if (!await CanReviewAsync(user, id))
            return (null, PropertyEndpoints.NotFound());
        var property = await db.Set<PropertyRow>().AsNoTracking().Include(row => row.Application)
            .SingleOrDefaultAsync(row => row.Id == id && row.DeletedAt == null, token);
        if (property is null || property.Application.Submission == PropertyReviewSubmission.FirstProperty &&
            !await CanVerifyLandlordAsync(user))
            return (null, PropertyEndpoints.NotFound());
        var evidence = await LoadEvidenceAsync(property, token);
        var check = await GetScreeningAsync(evidence, token);
        if (property.Status == PropertyStatus.Pending && !PropertyReviewPolicy.IsQueuedForReview(check))
            return (null, ReviewError(PropertyReviewOutcome.EvidenceNotReady));

        return (new(property, evidence, check), null);
    }

    private sealed record ReviewableApplication(PropertyRow Property, PropertyEvidenceRow Evidence, PropertyEvidenceCheck Check);

    public async Task<IResult> ReviewAsync(ClaimsPrincipal user, Guid id, ReviewPropertyRequest input, CancellationToken token)
    {
        if (!await CanReviewAsync(user, id))
            return PropertyEndpoints.NotFound();

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM "RentalProperties" WHERE "Id" = {id} AND "DeletedAt" IS NULL FOR UPDATE
            """, token);
        var property = await db.Set<PropertyRow>().Include(row => row.Application)
            .SingleOrDefaultAsync(row => row.Id == id && row.DeletedAt == null, token);
        if (property is null)
            return PropertyEndpoints.NotFound();
        var verify = await CanVerifyLandlordAsync(user);
        var first = property.Application.Submission == PropertyReviewSubmission.FirstProperty;
        if (first && !verify)
            return PropertyEndpoints.NotFound();
        if (input.Approve is null || !PropertySubmission.IsText(input.Reason, 2000))
            return PropertyEndpoints.Invalid("property_invalid_decision", "Vui lòng chọn quyết định và ghi rõ căn cứ.");

        var evidence = await LoadEvidenceAsync(property, token);
        var check = await GetScreeningAsync(evidence, token);
        var now = clock.GetUtcNow();
        var adminId = PropertyEndpoints.ActorId(user);
        var permissions = PropertyReviewPermission.ApproveProperty;
        if (verify)
            permissions |= PropertyReviewPermission.VerifyLandlordApplication | PropertyReviewPermission.ResolveEvidenceException;
        var outcome = PropertyReviewPolicy.Review(new(adminId, PropertyActorRole.Admin, true, id, permissions),
            property.ReviewSnapshot(),
            new(id, input.ExpectedVersion, input.EvidenceId, input.Approve.Value, input.Reason!.Trim(), input.ExceptionReason),
            new(id, evidence.Id, true, check,
                input.Approve.Value && await verification.HasCurrentKycAsync(property.OwnerUserId, now, token),
                input.RentalAuthorityConfirmed), now, out var updated);
        if (outcome != PropertyReviewOutcome.Applied)
            return ReviewError(outcome);

        var resolution = updated.Resolution!;
        property.Status = updated.Status;
        property.Application.Version = updated.Version;
        property.ReviewedByAdminId = resolution.AdminUserId;
        property.ReviewedAt = resolution.ReviewedAt;
        property.RejectedReason = input.Approve.Value ? null : resolution.Reason;
        property.UpdatedAt = now;
        if (first && input.Approve.Value && !await landlord.GrantAfterFirstApprovalAsync(property.OwnerUserId, token))
            return PropertyEndpoints.Conflict("property_role_unavailable", "Không thể cấp quyền Chủ trọ cho tài khoản này.");

        var audit = new PropertyDecisionRow
        {
            Id = Guid.NewGuid(),
            RentalPropertyId = id,
            EvidenceId = evidence.Id,
            ReviewerId = adminId,
            ReviewedAt = now,
            Reason = resolution.Reason,
            ExceptionReason = resolution.ExceptionReason,
            Approved = input.Approve.Value,
            EvidenceCheck = check,
            AuthorityConfirmed = input.RentalAuthorityConfirmed
        };
        await notifications.PublishAsync(ToNotification(property, audit), token);
        audit.NotificationStaged = true;
        db.Add(audit);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Ok(Project(property));
    }

    private async Task<bool> CanReviewAsync(ClaimsPrincipal user, Guid id) =>
        (await authorization.AuthorizeAsync(user, new AdminAuthorizationScope(AdminAuthorizationScope.RentalProperty, id),
            IdentityPolicies.ForAdmin(AdminPermissions.PropertyReview))).Succeeded;

    private async Task<bool> CanVerifyLandlordAsync(ClaimsPrincipal user) =>
        (await authorization.AuthorizeAsync(user, IdentityPolicies.ForAdmin(AdminPermissions.LandlordVerification))).Succeeded;

    internal static NotificationEvent ToNotification(PropertyRow property, PropertyDecisionRow audit)
    {
        var first = property.Application.Submission == PropertyReviewSubmission.FirstProperty;
        var kind = first
            ? (audit.Approved ? NotificationKind.LandlordApproved : NotificationKind.LandlordRejected)
            : NotificationKind.PropertyReview;
        return new(audit.Id, kind, property.Id, audit.ReviewedAt,
            [first ? new(property.OwnerUserId, NotificationPartyRole.Applicant, NotificationWorkspace.Tenant)
                : new(property.OwnerUserId, NotificationPartyRole.Landlord, NotificationWorkspace.Landlord)]);
    }

    internal async Task<PropertyRow?> FindOwnedAsync(PropertyActor actor, Guid id, bool forUpdate, CancellationToken token)
    {
        if (forUpdate)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                SELECT "Id" FROM "RentalProperties"
                WHERE "Id" = {id} AND "OwnerUserId" = {actor.UserId} AND "DeletedAt" IS NULL
                FOR UPDATE
                """, token);
        return await db.Set<PropertyRow>().Include(row => row.Type).Include(row => row.Application)
            .SingleOrDefaultAsync(row => row.Id == id && row.OwnerUserId == actor.UserId && row.DeletedAt == null, token);
    }

    private Task<PropertyEvidenceRow> LoadEvidenceAsync(PropertyRow property, CancellationToken token) =>
        db.Set<PropertyEvidenceRow>().AsNoTracking().Include(row => row.Documents)
            .SingleAsync(row => row.Id == property.Application.EvidenceId && row.RentalPropertyId == property.Id, token);

    private async Task<PropertyEvidenceCheck> GetScreeningAsync(PropertyEvidenceRow evidence, CancellationToken token)
    {
        var check = await verification.GetScreeningAsync(evidence.RentalPropertyId, evidence.Id,
            evidence.Documents.Select(document => new PrivatePropertyObject(document.ObjectKey, document.UploadedAt)).ToArray(), token);
        return check == PropertyEvidenceCheck.Checked && evidence.Documents.Any(document => document.DocumentType == "OtherOwnershipEvidence")
            ? PropertyEvidenceCheck.RequiresManualReview : check;
    }

    private static IResult FirstApplicationExists() =>
        PropertyEndpoints.Conflict("property_first_application_exists", "Bạn đã có hồ sơ đăng ký chủ trọ.");

    private (bool Simulated, string? Notice) ScreeningMetadata() =>
        verification is IPropertyVerificationMetadata { IsSimulated: true } metadata
            ? (true, metadata.ScreeningNotice)
            : (false, null);

    private static IResult ReviewError(PropertyReviewOutcome outcome) => outcome switch
    {
        PropertyReviewOutcome.ResourceUnavailable => PropertyEndpoints.NotFound(),
        PropertyReviewOutcome.InvalidDecision => PropertyEndpoints.Invalid("property_invalid_decision", "Thông tin hồ sơ chưa hợp lệ."),
        PropertyReviewOutcome.EvidenceNotReady => PropertyEndpoints.Conflict("property_evidence_not_ready",
            "Giấy tờ chưa đủ điều kiện để xử lý. Vui lòng kiểm tra lại kết quả xác minh."),
        PropertyReviewOutcome.StaleVersion or PropertyReviewOutcome.EvidenceConflict => PropertyEndpoints.Conflict(
            "property_stale_application", "Hồ sơ đã thay đổi. Vui lòng tải lại trước khi tiếp tục."),
        _ => PropertyEndpoints.Conflict("property_state_conflict", "Trạng thái hồ sơ hiện tại không cho phép thao tác.")
    };

    private static IEnumerable<object> ProjectDocuments(PropertyEvidenceRow evidence) =>
        evidence.Documents.OrderBy(document => document.Id).Select(document =>
            new { document.Id, document.DocumentType, document.UploadedAt });

    internal static object Project(PropertyRow row) => new
    {
        row.Id,
        row.Name,
        row.Description,
        row.PropertyTypeCode,
        row.AddressLine,
        row.WardCode,
        row.Latitude,
        row.Longitude,
        Status = row.Status.ToString(),
        row.MonthlyRent,
        row.RejectedReason,
        row.ReviewedAt,
        row.Application.Version,
        row.Application.EvidenceId,
        Submission = row.Application.Submission.ToString()
    };
}
