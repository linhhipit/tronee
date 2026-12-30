using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckMultiRestoreAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        string owner, string tenant, SamplePayoutHistory history, Func<SamplePayoutHistory, Task<HttpClient>> restart,
        Func<Task<bool>> replay)
    {
        var shares = history.AdditionalShares;
        var landlord = shares[0];
        var renter = shares[1];
        var report = Assert.Single(history.Reports.Values, lookup =>
            lookup.Observation.Status == PayoutStatus.Succeeded && lookup.Observation.Attempt.Part == landlord.Part);
        var observation = report.Observation;
        var attemptId = observation.Attempt.AttemptId;
        Assert.NotNull(observation.Fee);

        await RejectAsync(history with { AdditionalShares = shares.RemoveAt(0) });
        await RejectAsync(ChangeLandlord(landlord.Part with { PartId = renter.Part.PartId }));
        var redirected = landlord.Part with { RecipientId = renter.Part.RecipientId };
        await RejectAsync(ChangeLandlord(redirected));

        // Match the report to the altered approval so only the persisted attempt exposes the recipient mismatch.
        var redirectedReport = report with
        {
            Observation = observation with { Attempt = observation.Attempt with { Part = redirected } }
        };
        await RejectAsync(ChangeLandlord(redirected) with { Reports = history.Reports.SetItem(attemptId, redirectedReport) });

        var changed = report with { Observation = observation with { Fee = observation.Fee + 0.01m } };
        await RejectAsync(history with { Reports = history.Reports.SetItem(attemptId, changed) });
        await RejectAsync(history with { Reports = history.Reports.Remove(attemptId) });

        SamplePayoutHistory ChangeLandlord(ApprovedPayout part) => history with
        {
            AdditionalShares = shares.SetItem(0, landlord with { Part = part, OwnerConsent = part, TenantConsent = part })
        };

        async Task RejectAsync(SamplePayoutHistory invalid)
        {
            using var client = await restart(invalid);
            Assert.False(await replay());
            await CheckReceiptUnavailableAsync(fixture, sample, client, owner, tenant, 8);
        }
    }
}
