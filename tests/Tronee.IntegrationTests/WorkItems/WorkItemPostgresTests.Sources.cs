using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.WorkItems;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.WorkItems;

public sealed partial class WorkItemPostgresTests
{
    private const string Certificate = "OwnershipCertificate";

    [FixtureFact(OptIn)]
    public async Task ApplicationsShowTheSameScreeningAsTheirOwnPageInOneFixedNumberOfStatements()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var other = await fixture.AccountAsync(AuthRoles.Landlord);
        await ApplicationAsync(fixture, owner, PropertyStatus.Pending);
        var (one, first) = await fixture.CountStatementsAsync(() => ItemsAsync(fixture, Received, owner));
        Assert.Equal(("property-application", "P4", "WaitingOther"), Kind(Assert.Single(first)));

        var expected = new Dictionary<Guid, string>();
        foreach (var (description, document, status, shown) in new[]
        {
            ("Mô tả", Certificate, PropertyStatus.Pending, "WaitingOther"),
            ("Mô tả", "OtherOwnershipEvidence", PropertyStatus.Pending, "WaitingOther"),
            (KycDomain.ManualReviewMarker, Certificate, PropertyStatus.Pending, "WaitingOther"),
            (KycDomain.RescanMarker, Certificate, PropertyStatus.Pending, "Processing"),
            (KycDomain.ReplacementMarker, Certificate, PropertyStatus.Pending, "ActionRequired"),
            ("Mô tả", null, PropertyStatus.Pending, "Processing"),
            ("Mô tả", Certificate, PropertyStatus.Rejected, "ActionRequired"),
            (KycDomain.RescanMarker, Certificate, PropertyStatus.Rejected, "ActionRequired")
        })
            expected.Add(await ApplicationAsync(fixture, owner, status, description, document), shown);
        await ApplicationAsync(fixture, owner, PropertyStatus.Hidden);
        var deleted = await ApplicationAsync(fixture, owner, PropertyStatus.Rejected);
        await fixture.QueryAsync(db => db.Set<PropertyRow>().Where(row => row.Id == deleted)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.DeletedAt, fixture.Clock.Now)));
        await ApplicationAsync(fixture, other, PropertyStatus.Rejected);

        var (many, items) = await fixture.CountStatementsAsync(() => ItemsAsync(fixture, Received, owner));
        Assert.Equal(one, many);
        Assert.Equal(expected.Count + 1, items.Count);
        var statuses = items.ToDictionary(item => Target(item).Id, item => Kind(item).Status);
        Assert.All(expected, application => Assert.Equal((application.Key, application.Value), (application.Key, statuses[application.Key])));
        Assert.All(items, item => Assert.Equal("property", Target(item).Type));
        Assert.DoesNotContain("Lý do", string.Concat(items.Select(item => item.GetRawText())), StringComparison.Ordinal);
        Assert.Empty(await ItemsAsync(fixture, Mine, owner));

        // One evidence alone, all of them together, and the page of the owner give the same result.
        var evidence = await fixture.QueryAsync(db => db.Set<PropertyEvidenceRow>().AsNoTracking().Include(row => row.Documents).ToListAsync());
        var together = await fixture.ServiceAsync<IPropertyVerification, IReadOnlyDictionary<Guid, PropertyEvidenceCheck>>(
            verification => PropertyScreening.CheckAsync(verification, evidence, CancellationToken.None));
        foreach (var row in evidence)
        {
            var alone = await fixture.ServiceAsync<IPropertyVerification, PropertyEvidenceCheck>(
                verification => PropertyScreening.CheckAsync(verification, row, CancellationToken.None));
            Assert.Equal(alone, together[row.Id]);
            if (expected.ContainsKey(row.RentalPropertyId))
                Assert.Equal(alone.ToString(), (await fixture.ReadAsync($"/api/properties/{row.RentalPropertyId}", owner.Token))
                    .GetProperty("screening").GetString());
        }
        Assert.Equal(5, together.Values.Distinct().Count());
    }

    [FixtureFact(OptIn)]
    public async Task TheFirstApplicationStaysInTheTenantListOfItsOwner()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var applicant = await fixture.AccountAsync();
        var stranger = await fixture.AccountAsync();
        var id = await ApplicationAsync(fixture, applicant, PropertyStatus.Rejected, submission: PropertyReviewSubmission.FirstProperty);

        var item = Assert.Single(await ItemsAsync(fixture, Mine, applicant));
        Assert.Equal((("property-application", "P4", "ActionRequired"), ("property", id)), (Kind(item), Target(item)));
        Assert.Equal(JsonValueKind.Null, item.GetProperty("dueAt").ValueKind);
        Assert.Empty(await ItemsAsync(fixture, Mine, stranger));
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"/api/properties/{id}", applicant.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/properties/{id}", stranger.Token)).StatusCode);

        // As a landlord later, the same person does not find it among the applications for further places.
        await fixture.ExecuteTableUpdateAsync("AuthUsers", $"\"Role\" = 'Landlord' WHERE \"Id\" = '{applicant.Id}'");
        Assert.Empty(await ItemsAsync(fixture, Received, applicant));
    }

    [FixtureFact(OptIn)]
    public async Task IdentityChecksAppearInBothListsUntilTheIdentityIsValid()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var never = await fixture.AccountAsync(AuthRoles.Landlord, verified: false);
        var verified = await fixture.AccountAsync(AuthRoles.Landlord);
        var now = fixture.Clock.Now;
        Assert.Empty(await ItemsAsync(fixture, Mine, never));
        Assert.Empty(await ItemsAsync(fixture, Received, never));

        foreach (var (status, minutes, shown) in new (string, int?, string?)[]
        {
            (KycSessionStatuses.Starting, 30, "ActionRequired"), (KycSessionStatuses.InProgress, 30, "ActionRequired"),
            (KycSessionStatuses.InProgress, null, "ActionRequired"), (KycSessionStatuses.NeedsReview, 30, "WaitingOther"),
            (KycSessionStatuses.InProgress, 0, null)
        })
        {
            await fixture.QueryAsync(async db =>
            {
                await db.Set<KycSessionRow>().ExecuteDeleteAsync();
                db.Add(new KycSessionRow
                {
                    Id = Guid.NewGuid(),
                    UserId = never.Id,
                    Provider = KycOptions.SimulatedProvider,
                    Status = status,
                    StartedAt = now.AddHours(-1),
                    ExpiresAt = minutes is { } left ? now.AddMinutes(left) : null
                });
                return await db.SaveChangesAsync();
            });
            foreach (var path in new[] { Mine, Received })
            {
                var items = await ItemsAsync(fixture, path, never);
                Assert.Equal((status, minutes, shown), (status, minutes, items.Select(item => Kind(item).Status).SingleOrDefault()));
                Assert.All(items, item => Assert.Equal(("kyc", "kyc", JsonValueKind.Null, JsonValueKind.Null),
                    (item.GetProperty("id").GetString(), item.GetProperty("target").GetProperty("type").GetString(),
                        item.GetProperty("target").GetProperty("id").ValueKind, item.GetProperty("place").ValueKind)));
                // An open check with less than 24 hours left is urgent like everything else.
                Assert.All(items, item => Assert.Equal(shown == "ActionRequired" && minutes is not null ? "P3" : "P4", Kind(item).Priority));
            }
            Assert.Empty(await ItemsAsync(fixture, Mine, verified));
        }

        // The document is valid for the whole of its last day in Vietnam.
        var last = fixture.Start.AddDays(20);
        await UpdateIdentityAsync(null, last);
        var end = new DateTimeOffset(last.ToDateTime(new TimeOnly(17, 0)), TimeSpan.Zero);
        foreach (var (at, count) in new[] { (end.AddSeconds(-1), 0), (end, 1) })
        {
            fixture.Clock.Now = at;
            var items = (await PageAsync()).Items;
            Assert.Equal(count, items.Count);
            Assert.All(items, item => Assert.Equal((WorkItemStatus.ActionRequired, end), (item.Status, item.Since)));
        }
        fixture.Clock.Now = now;
        await UpdateIdentityAsync(now, last);
        Assert.Equal(WorkItemStatus.ActionRequired, Assert.Single((await PageAsync()).Items).Status);

        Task<int> UpdateIdentityAsync(DateTimeOffset? revokedAt, DateOnly expiresOn) =>
            fixture.QueryAsync(db => db.Set<UserIdentityRow>().Where(row => row.UserId == verified.Id).ExecuteUpdateAsync(update =>
                update.SetProperty(row => row.RevokedAt, revokedAt).SetProperty(row => row.DocumentExpiresOn, expiresOn)));

        Task<WorkItemPage> PageAsync() => fixture.ServiceAsync<WorkItemList, WorkItemPage>(list =>
            list.ReadAsync(verified.Id, WorkItemWorkspace.Landlord, null, 50, CancellationToken.None));
    }

    [FixtureFact(OptIn)]
    public async Task WithoutAnIdentityProviderTheListsStillWork()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync(kyc: false);
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        await fixture.QueryAsync(db => db.Set<UserIdentityRow>().ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.RevokedAt, fixture.Clock.Now)));
        var pending = await ApplicationAsync(fixture, owner, PropertyStatus.Pending, KycDomain.ReplacementMarker);
        var rejected = await ApplicationAsync(fixture, owner, PropertyStatus.Rejected);

        Assert.Equal([(rejected, "ActionRequired"), (pending, "Processing")],
            (await ItemsAsync(fixture, Received, owner)).Select(item => (Target(item).Id, Kind(item).Status!)));
        Assert.Empty(await ItemsAsync(fixture, Mine, owner));
    }

    private static async Task<Guid> ApplicationAsync(RentalPostgresFixture fixture, RentalPostgresFixture.Account owner,
        PropertyStatus status, string description = "Mô tả", string? document = Certificate,
        PropertyReviewSubmission submission = PropertyReviewSubmission.AdditionalProperty)
    {
        var (id, evidenceId, reviewed) = (Guid.NewGuid(), Guid.NewGuid(), status != PropertyStatus.Pending);
        await fixture.QueryAsync(async db =>
        {
            db.Add(new PropertyRow
            {
                Id = id,
                OwnerUserId = owner.Id,
                PropertyTypeCode = "ROOMING_HOUSE",
                Name = "Nhà mẫu",
                Description = description,
                AddressLine = "Địa chỉ mẫu",
                WardCode = "TEST1",
                Latitude = 10.5m,
                Longitude = 106.5m,
                Status = status,
                ReviewedByAdminId = reviewed ? owner.Id : null,
                ReviewedAt = reviewed ? fixture.Clock.Now : null,
                RejectedReason = status == PropertyStatus.Rejected ? "Lý do mẫu" : null,
                CreatedAt = fixture.Clock.Now,
                UpdatedAt = fixture.Clock.Now
            });
            await db.SaveChangesAsync();
            db.Add(new PropertyEvidenceRow
            {
                Id = evidenceId,
                RentalPropertyId = id,
                ApplicantCapacity = "Owner",
                Documents = document is null ? [] :
                [
                    new() { Id = Guid.NewGuid(), EvidenceId = evidenceId, DocumentType = document, ObjectKey = $"fixtures/{evidenceId:N}", UploadedAt = fixture.Clock.Now }
                ]
            });
            await db.SaveChangesAsync();
            db.Add(new PropertyApplicationRow { RentalPropertyId = id, OwnerUserId = owner.Id, Submission = submission, EvidenceId = evidenceId });
            return await db.SaveChangesAsync();
        });
        return id;
    }
}
