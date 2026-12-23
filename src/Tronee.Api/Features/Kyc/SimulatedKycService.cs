using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Kyc;

internal sealed class SimulatedKycService(
    TroneeDbContext db,
    TimeProvider clock,
    KycOptions options,
    IDataProtectionProvider dataProtection)
{
    private const string DocumentEncryptionPurpose = "Tronee.Kyc.Simulated.DocumentNumber.v1";
    private const string DocumentEncryptionKeyId = "simulated-dp-v1";
    private const string DefaultDocumentType = "CCCD";
    private const string DefaultIssuingCountry = "VN";
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(30);

    public async Task<bool> HasCurrentKycAsync(Guid ownerId, DateTimeOffset now, CancellationToken token) =>
        await GetCurrentLegalNameAsync(ownerId, now, token) is not null;

    public async Task<string?> GetCurrentLegalNameAsync(Guid userId, DateTimeOffset now, CancellationToken token)
    {
        if (options.ActiveProvider is null)
        {
            return null;
        }

        var identity = await db.Set<UserIdentityRow>().AsNoTracking()
            .Where(row => row.UserId == userId)
            .Select(row => new { row.LegalName, row.Provider, row.RevokedAt, row.DocumentExpiresOn })
            .SingleOrDefaultAsync(token);

        return identity is not null &&
            KycDomain.IsIdentityCurrent(identity.Provider, identity.RevokedAt, identity.DocumentExpiresOn, options, now)
            ? identity.LegalName
            : null;
    }

    public async Task<IResult> GetStatusAsync(Guid userId, CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var identity = await db.Set<UserIdentityRow>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.UserId == userId && row.Provider == KycOptions.SimulatedProvider, token);
        var activeSession = await db.Set<KycSessionRow>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.UserId == userId && row.Provider == KycOptions.SimulatedProvider &&
                row.CompletedAt == null, token);
        if (activeSession?.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            activeSession = null;
        }

        var (hasCurrentKyc, status, identityDto) = DescribeIdentity(identity, activeSession, now);
        return Results.Ok(new KycStatusResponse(
            Simulated: true,
            Notice: KycOptions.SimulatedIdentityNotice,
            HasCurrentKyc: hasCurrentKyc,
            Status: status,
            Identity: identityDto,
            ActiveSession: activeSession is null ? null : ProjectSession(activeSession)));
    }

    public async Task<IResult> StartSessionAsync(Guid userId, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await LockUserAsync(userId, token);

        var now = clock.GetUtcNow();
        var open = await db.Set<KycSessionRow>()
            .SingleOrDefaultAsync(row => row.UserId == userId && row.CompletedAt == null, token);
        if (open is not null)
        {
            if (!string.Equals(open.Provider, KycOptions.SimulatedProvider, StringComparison.Ordinal))
            {
                return KycEndpoints.Conflict("kyc_session_conflict",
                    "Tài khoản đang có phiên xác minh danh tính khác đang mở.");
            }

            if (open.ExpiresAt is { } expiresAt && expiresAt <= now)
            {
                open.Status = KycSessionStatuses.Expired;
                open.CompletedAt = now;
                await db.SaveChangesAsync(token);
            }
            else
            {
                await transaction.CommitAsync(token);
                return Results.Ok(new KycSessionStartResponse(
                    Simulated: true,
                    Notice: KycOptions.SimulatedIdentityNotice,
                    Reused: true,
                    Session: ProjectSession(open)));
            }
        }

        var sessionId = Guid.NewGuid();
        var session = new KycSessionRow
        {
            Id = sessionId,
            UserId = userId,
            Provider = KycOptions.SimulatedProvider,
            ProviderSessionId = KycDomain.SyntheticProviderSessionId(sessionId),
            Status = KycSessionStatuses.InProgress,
            StartedAt = now,
            ExpiresAt = now.Add(SessionLifetime),
            CompletedAt = null
        };
        db.Add(session);
        try
        {
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: KycPersistence.ActiveSessionIndex
        })
        {
            return KycEndpoints.Conflict("kyc_session_conflict",
                "Tài khoản đang có phiên xác minh danh tính khác đang mở.");
        }

        return Results.Created($"/api/kyc/sessions/{session.Id}", new KycSessionStartResponse(
            Simulated: true,
            Notice: KycOptions.SimulatedIdentityNotice,
            Reused: false,
            Session: ProjectSession(session)));
    }

    public async Task<IResult> GetSessionAsync(Guid userId, Guid sessionId, CancellationToken token)
    {
        var session = await db.Set<KycSessionRow>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == sessionId && row.UserId == userId &&
                row.Provider == KycOptions.SimulatedProvider, token);
        if (session is null)
        {
            return KycEndpoints.NotFound();
        }

        return Results.Ok(new KycSessionResponse(
            Simulated: true,
            Notice: KycOptions.SimulatedIdentityNotice,
            Session: ProjectSession(session)));
    }

    public async Task<IResult> CompleteSessionAsync(
        Guid userId,
        Guid sessionId,
        SimulatedKycScenario scenario,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await LockUserAsync(userId, token);

        var session = await db.Set<KycSessionRow>()
            .SingleOrDefaultAsync(row => row.Id == sessionId && row.UserId == userId &&
                row.Provider == KycOptions.SimulatedProvider, token);
        if (session is null)
        {
            return KycEndpoints.NotFound();
        }

        var now = clock.GetUtcNow();
        var identity = await db.Set<UserIdentityRow>()
            .SingleOrDefaultAsync(row => row.UserId == userId, token);

        if (session.CompletedAt is not null)
        {
            if (session.Status == KycSessionStatuses.Expired &&
                session.ExpiresAt is { } timedOutAt && session.CompletedAt >= timedOutAt)
            {
                return KycEndpoints.Conflict("kyc_session_expired",
                    "Phiên KYC mô phỏng đã hết hạn. Vui lòng bắt đầu phiên mới.");
            }

            var completedScenario = session.Status switch
            {
                KycSessionStatuses.Succeeded => SimulatedKycScenario.Approved,
                KycSessionStatuses.Failed => SimulatedKycScenario.Rejected,
                KycSessionStatuses.Expired => SimulatedKycScenario.ExpiredDocument,
                _ => (SimulatedKycScenario?)null
            };
            if (completedScenario != scenario)
            {
                return KycEndpoints.Conflict("kyc_session_already_completed",
                    "Phiên KYC mô phỏng đã hoàn tất với kịch bản khác.");
            }

            await transaction.CommitAsync(token);
            return BuildCompleteResponse(scenario, session, identity, now);
        }

        if (session.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            session.Status = KycSessionStatuses.Expired;
            session.CompletedAt = now;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return KycEndpoints.Conflict("kyc_session_expired",
                "Phiên KYC mô phỏng đã hết hạn. Vui lòng bắt đầu phiên mới.");
        }

        if (scenario == SimulatedKycScenario.Rejected)
        {
            session.Status = KycSessionStatuses.Failed;
            session.CompletedAt = now;
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return BuildCompleteResponse(scenario, session, identity, now);
        }

        if (identity is not null &&
            !string.Equals(identity.Provider, KycOptions.SimulatedProvider, StringComparison.Ordinal))
        {
            return KycEndpoints.Conflict("kyc_provider_conflict",
                "Tài khoản đã có kết quả xác minh không thuộc chế độ mô phỏng.");
        }

        var today = KycDomain.VietnamDate(now);
        var expiresOn = scenario == SimulatedKycScenario.Approved ? today.AddYears(2) : today.AddDays(-1);
        var syntheticNumber = KycDomain.SyntheticDocumentNumber(session.Id);
        var fingerprint = KycDomain.ComputeSimulatedFingerprint(DefaultIssuingCountry, DefaultDocumentType, syntheticNumber);
        var protector = dataProtection.CreateProtector(DocumentEncryptionPurpose);
        var ciphertext = protector.Protect(Encoding.UTF8.GetBytes(syntheticNumber));

        var claim = new IdentityDocumentClaimRow
        {
            DocumentFingerprint = fingerprint,
            UserId = userId,
            ClaimedAt = now
        };
        db.Add(claim);

        if (identity is null)
        {
            identity = new UserIdentityRow
            {
                UserId = userId,
                Provider = KycOptions.SimulatedProvider,
                ProviderReference = KycDomain.SyntheticProviderReference(session.Id),
                LegalName = KycDomain.SyntheticLegalName(userId),
                DocumentType = DefaultDocumentType,
                IssuingCountry = DefaultIssuingCountry,
                DocumentNumberCiphertext = ciphertext,
                DocumentEncryptionKeyId = DocumentEncryptionKeyId,
                DocumentFingerprint = fingerprint,
                DocumentExpiresOn = expiresOn,
                VerifiedAt = now,
                RevokedAt = null
            };
            db.Add(identity);
        }
        else
        {
            identity.ProviderReference = KycDomain.SyntheticProviderReference(session.Id);
            identity.DocumentType = DefaultDocumentType;
            identity.IssuingCountry = DefaultIssuingCountry;
            identity.DocumentNumberCiphertext = ciphertext;
            identity.DocumentEncryptionKeyId = DocumentEncryptionKeyId;
            identity.DocumentFingerprint = fingerprint;
            identity.DocumentExpiresOn = expiresOn;
            identity.VerifiedAt = now;
            identity.RevokedAt = null;
        }

        session.Status = scenario == SimulatedKycScenario.Approved
            ? KycSessionStatuses.Succeeded
            : KycSessionStatuses.Expired;
        session.CompletedAt = now;
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return BuildCompleteResponse(scenario, session, identity, now);
    }

    private Task LockUserAsync(Guid userId, CancellationToken token) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM "AuthUsers" WHERE "Id" = {userId} FOR UPDATE
            """, token);

    private IResult BuildCompleteResponse(
        SimulatedKycScenario scenario,
        KycSessionRow session,
        UserIdentityRow? identity,
        DateTimeOffset now)
    {
        var simulatedIdentity = identity is not null &&
            string.Equals(identity.Provider, KycOptions.SimulatedProvider, StringComparison.Ordinal)
                ? identity
                : null;
        var (hasCurrentKyc, status, identityDto) = DescribeIdentity(simulatedIdentity, activeSession: null, now);
        return Results.Ok(new KycSessionCompleteResponse(
            Simulated: true,
            Notice: KycOptions.SimulatedIdentityNotice,
            Scenario: scenario.ToString(),
            HasCurrentKyc: hasCurrentKyc,
            Status: status,
            Session: ProjectSession(session),
            Identity: identityDto));
    }

    private (bool HasCurrentKyc, string Status, KycIdentitySummary? Identity) DescribeIdentity(
        UserIdentityRow? identity,
        KycSessionRow? activeSession,
        DateTimeOffset now)
    {
        if (identity is not null)
        {
            var isExpired = identity.DocumentExpiresOn < KycDomain.VietnamDate(now);
            var hasCurrentKyc = KycDomain.IsIdentityCurrent(
                identity.Provider,
                identity.RevokedAt,
                identity.DocumentExpiresOn,
                options,
                now);
            var status = identity.RevokedAt is not null
                ? "Revoked"
                : isExpired
                    ? "Expired"
                    : hasCurrentKyc
                        ? "Verified"
                        : "Unverified";
            return (hasCurrentKyc, status, new KycIdentitySummary(
                identity.Provider,
                identity.ProviderReference,
                identity.LegalName,
                identity.DocumentType,
                identity.IssuingCountry,
                identity.DocumentExpiresOn,
                identity.VerifiedAt,
                identity.RevokedAt,
                isExpired));
        }

        return (false, activeSession is not null ? "Pending" : "Unverified", null);
    }

    private static KycSessionSummary ProjectSession(KycSessionRow session) => new(
        session.Id,
        session.Provider,
        session.ProviderSessionId,
        session.Status,
        session.StartedAt,
        session.ExpiresAt,
        session.CompletedAt);
}
