using Microsoft.EntityFrameworkCore;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Contracts.Persistence;

// The caller holds the rental target and request locks through the contract commit.
internal sealed class EarlyEndStorage(RentalContract? original)
{
    private Dictionary<Guid, EarlyEndAgreement> saved = original?.EarlyEnds.ToDictionary(x => x.Proposal.ProposalId) ?? [];

    internal static EarlyEndAgreement Read(EarlyEndRow row) => new(row.RentalContractId,
        new(row.ProposalId, row.EndDate, row.PaymentPlan, row.DepositPlan), row.ProposedBy,
        row.ProposedAt.AddTicks(row.ProposedAtTicks),
        new(row.OriginalStartDate, row.OriginalEndDate, row.OriginalMonthlyRent, row.OriginalPaymentDay,
            row.OriginalOccupantCount, row.OriginalRules), row.Tenant, row.Landlord, row.AppliedCount,
        Restore(row.LandlordConfirmedAt, row.LandlordConfirmedAtTicks),
        Restore(row.TenantConfirmedAt, row.TenantConfirmedAtTicks),
        row.DeclinedBy, Restore(row.DeclinedAt, row.DeclinedAtTicks), row.SupersededByAppendixId);

    private static DateTimeOffset? Restore(DateTimeOffset? time, short? ticks) =>
        time?.AddTicks(ticks ?? throw new ContractHistoryMismatchException());

    private static short Remainder(DateTimeOffset time) => (short)(time.UtcTicks % TimeSpan.TicksPerMicrosecond);
    private static short? Ticks(DateTimeOffset? time) => time is { } value ? Remainder(value) : null;
    private static DateTimeOffset Instant(DateTimeOffset time) => time.ToUniversalTime().AddTicks(-Remainder(time));
    private static DateTimeOffset? Instant(DateTimeOffset? time) => time is { } value ? Instant(value) : null;

    private static EarlyEndRow Write(EarlyEndAgreement entry)
    {
        var terms = entry.OriginalTerms;
        var proposal = entry.Proposal;
        return new(entry.RentalContractId, proposal.ProposalId, entry.ProposedBy, Instant(entry.ProposedAt),
            proposal.EndDate, proposal.PaymentPlan, proposal.DepositPlan, entry.AppliedCount,
            terms.StartDate, terms.EndDate, terms.MonthlyRent, terms.PaymentDay, terms.OccupantCount, terms.Rules,
            entry.Tenant, entry.Landlord, Instant(entry.LandlordConfirmedAt), Instant(entry.TenantConfirmedAt),
            entry.DeclinedBy, Instant(entry.DeclinedAt), entry.SupersededByAppendixId, Remainder(entry.ProposedAt),
            Ticks(entry.LandlordConfirmedAt), Ticks(entry.TenantConfirmedAt), Ticks(entry.DeclinedAt));
    }

    internal EarlyEndAgreement? NewlyAgreed(RentalContract contract) =>
        contract.EarlyEnds.SingleOrDefault(x => x.Status == EarlyEndStatus.Agreed &&
            saved.TryGetValue(x.Proposal.ProposalId, out var before) && before.Status == EarlyEndStatus.Pending);

    internal async Task SaveAsync(RentalContract current, TroneeDbContext db,
        Func<object, CancellationToken, Task> insert, CancellationToken token)
    {
        var entries = current.EarlyEnds.ToDictionary(x => x.Proposal.ProposalId);
        // Release the unique pending slot before writing a replacement in the same transaction.
        foreach (var (id, prior) in saved)
        {
            if (!entries.TryGetValue(id, out var entry))
                throw new ContractHistoryMismatchException();
            if (entry == prior)
                continue;
            if (prior.Status != EarlyEndStatus.Pending || entry != prior with
            {
                LandlordConfirmedAt = prior.LandlordConfirmedAt ?? entry.LandlordConfirmedAt,
                TenantConfirmedAt = prior.TenantConfirmedAt ?? entry.TenantConfirmedAt,
                DeclinedAt = entry.DeclinedAt,
                DeclinedBy = entry.DeclinedBy,
                SupersededByAppendixId = entry.SupersededByAppendixId
            })
                throw new ContractHistoryMismatchException();

            var before = Write(prior);
            var next = Write(entry);
            var changed = await db.Set<EarlyEndRow>()
                .Where(x => x.RentalContractId == current.RentalRequestId && x.ProposalId == id &&
                    x.ProposedBy == before.ProposedBy && x.ProposedAt == before.ProposedAt &&
                    x.ProposedAtTicks == before.ProposedAtTicks && x.EndDate == before.EndDate &&
                    x.Tenant == before.Tenant && x.Landlord == before.Landlord && x.AppliedCount == before.AppliedCount &&
                    x.PaymentPlan == before.PaymentPlan && x.DepositPlan == before.DepositPlan &&
                    x.OriginalStartDate == before.OriginalStartDate && x.OriginalEndDate == before.OriginalEndDate &&
                    x.OriginalMonthlyRent == before.OriginalMonthlyRent && x.OriginalPaymentDay == before.OriginalPaymentDay &&
                    x.OriginalOccupantCount == before.OriginalOccupantCount && x.OriginalRules == before.OriginalRules &&
                    x.DeclinedBy == null && x.DeclinedAt == null && x.DeclinedAtTicks == null &&
                    x.SupersededByAppendixId == null &&
                    x.LandlordConfirmedAt == before.LandlordConfirmedAt && x.LandlordConfirmedAtTicks == before.LandlordConfirmedAtTicks &&
                    x.TenantConfirmedAt == before.TenantConfirmedAt && x.TenantConfirmedAtTicks == before.TenantConfirmedAtTicks)
                .ExecuteUpdateAsync(update =>
                {
                    if (entry.LandlordConfirmedAt != prior.LandlordConfirmedAt)
                        update.SetProperty(x => x.LandlordConfirmedAt, next.LandlordConfirmedAt)
                            .SetProperty(x => x.LandlordConfirmedAtTicks, next.LandlordConfirmedAtTicks);
                    if (entry.TenantConfirmedAt != prior.TenantConfirmedAt)
                        update.SetProperty(x => x.TenantConfirmedAt, next.TenantConfirmedAt)
                            .SetProperty(x => x.TenantConfirmedAtTicks, next.TenantConfirmedAtTicks);
                    if (entry.DeclinedBy is not null)
                        update.SetProperty(x => x.DeclinedBy, next.DeclinedBy)
                            .SetProperty(x => x.DeclinedAt, next.DeclinedAt)
                            .SetProperty(x => x.DeclinedAtTicks, next.DeclinedAtTicks);
                    if (entry.SupersededByAppendixId is not null)
                        update.SetProperty(x => x.SupersededByAppendixId, next.SupersededByAppendixId);
                }, token);
            if (changed != 1)
                throw new DbUpdateConcurrencyException("The early end decision changed during confirmation.");
        }

        foreach (var (id, entry) in entries)
        {
            if (entry.RentalContractId != current.RentalRequestId)
                throw new ContractHistoryMismatchException();
            if (!saved.ContainsKey(id))
                await insert(Write(entry), token);
        }

        saved = entries;
    }
}
