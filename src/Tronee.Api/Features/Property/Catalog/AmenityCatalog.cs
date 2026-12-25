using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property.Catalog;

internal sealed record CreateAmenityRequest(string? Name, string? Scope);

/// <summary>A missing field stays as it is.</summary>
internal sealed record UpdateAmenityRequest(string? Name, string? Scope, bool? IsActive);

internal sealed record AdminAmenity(int Id, string Name, string Scope, bool IsActive);

/// <summary>Admin changes to the amenity catalog. Each change is saved together with its audit event. Nothing is deleted.</summary>
internal sealed partial class AmenityCatalog(TroneeDbContext db, TimeProvider clock)
{
    public async Task<IResult> ListAsync(CancellationToken token)
    {
        var rows = await db.Set<AmenityRow>().AsNoTracking().OrderBy(row => row.Name).ThenBy(row => row.Id).ToListAsync(token);
        return Results.Ok(rows.Select(Project));
    }

    public async Task<IResult> CreateAsync(ClaimsPrincipal admin, CreateAmenityRequest input, CancellationToken token)
    {
        if (CleanName(input.Name) is not { } name || ParseScope(input.Scope) is not { } scope)
            return Invalid();

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // The database requires an icon key, but no icon can be uploaded yet.
        var amenity = new AmenityRow { Name = name, Scope = scope, IconKey = AmenityRow.IconPrefix + "default", IsActive = true };
        db.Add(amenity);
        if (!await TrySaveAsync(token))
            return NameTaken();

        // The generated id is known only after the first save.
        Record(admin, AdminAuditActions.AmenityCreated, $"Tạo tiện ích {amenity.Id} \"{name}\", phạm vi {scope}.");
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Created($"/api/admin/amenities/{amenity.Id}", Project(amenity));
    }

    public async Task<IResult> UpdateAsync(ClaimsPrincipal admin, int id, UpdateAmenityRequest input, CancellationToken token)
    {
        var name = CleanName(input.Name);
        var scope = ParseScope(input.Scope);
        if (input is { Name: null, Scope: null, IsActive: null } ||
            input.Name is not null && name is null || input.Scope is not null && scope is null)
        {
            return Invalid();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // PropertyAmenities holds FOR SHARE on this row until its new links are committed. The links are therefore
        // counted below only when no attachment that read the old scope or state is still running.
        var amenity = (await db.Set<AmenityRow>().FromSql($"""
            SELECT * FROM "Amenities" WHERE "Id" = {id} FOR NO KEY UPDATE
            """).ToListAsync(token)).SingleOrDefault();
        if (amenity is null)
            return IdentityEndpoints.Problem(404, "amenity_not_found", "Không tìm thấy tiện ích.");

        if (scope is { } newScope && newScope != amenity.Scope)
        {
            if (!newScope.Allows(AmenityScope.Property) && await db.Set<PropertyAmenityRow>().AnyAsync(row => row.AmenityId == id, token) ||
                !newScope.Allows(AmenityScope.Room) && await db.Set<RoomAmenityRow>().AnyAsync(row => row.AmenityId == id, token))
            {
                return PropertyEndpoints.Conflict("amenity_scope_in_use",
                    "Tiện ích đang được gắn ở cấp mà phạm vi mới không cho phép.");
            }

            Record(admin, AdminAuditActions.AmenityScopeChanged, $"Đổi phạm vi tiện ích {id} từ {amenity.Scope} thành {newScope}.");
            amenity.Scope = newScope;
        }

        if (name is not null && name != amenity.Name)
        {
            Record(admin, AdminAuditActions.AmenityRenamed, $"Đổi tên tiện ích {id} từ \"{amenity.Name}\" thành \"{name}\".");
            amenity.Name = name;
        }

        if (input.IsActive is { } active && active != amenity.IsActive)
        {
            Record(admin, active ? AdminAuditActions.AmenityActivated : AdminAuditActions.AmenityDeactivated,
                $"{(active ? "Bật" : "Tắt")} tiện ích {id} \"{amenity.Name}\".");
            amenity.IsActive = active;
        }

        if (!await TrySaveAsync(token))
            return NameTaken();
        await transaction.CommitAsync(token);
        return Results.Ok(Project(amenity));
    }

    private async Task<bool> TrySaveAsync(CancellationToken token)
    {
        try
        {
            await db.SaveChangesAsync(token);
            return true;
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_Amenities_NormalizedName" })
        {
            return false;
        }
    }

    // Amenity ids are numbers and TargetId is a uuid, so the reason names the amenity.
    private void Record(ClaimsPrincipal admin, string action, string reason) => db.Add(new AdminAuditEvent
    {
        Id = Guid.NewGuid(),
        ActorUserId = PropertyEndpoints.ActorId(admin),
        OccurredAt = clock.GetUtcNow(),
        Action = action,
        TargetType = "Amenity",
        Reason = reason
    });

    // One Unicode form, so that the unique index compares names that look the same as equal.
    private static string? CleanName(string? value)
    {
        var name = value is null ? "" : Whitespace().Replace(value, " ").Trim().Normalize();
        return name.Length is > 0 and <= AmenityRow.MaximumNameLength && !name.Any(char.IsControl) ? name : null;
    }

    private static AmenityScope? ParseScope(string? value) => value switch
    {
        nameof(AmenityScope.Property) => AmenityScope.Property,
        nameof(AmenityScope.Room) => AmenityScope.Room,
        nameof(AmenityScope.Both) => AmenityScope.Both,
        _ => null
    };

    private static IResult Invalid() =>
        PropertyEndpoints.Invalid("amenity_invalid", "Vui lòng kiểm tra tên và phạm vi của tiện ích.");

    private static IResult NameTaken() => PropertyEndpoints.Conflict("amenity_name_taken", "Đã có tiện ích dùng tên này.");

    private static AdminAmenity Project(AmenityRow row) => new(row.Id, row.Name, row.Scope.ToString(), row.IsActive);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
