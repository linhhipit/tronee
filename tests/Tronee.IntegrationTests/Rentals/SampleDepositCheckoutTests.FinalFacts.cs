using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckFinalFactsAsync(RentalPostgresFixture fixture, ObservedCheckout sample, bool paid)
    {
        var id = sample.Key.DepositId;
        var tenant = sample.Tenant.Id;
        var checkedUnderLock = await fixture.ServiceAsync<IServiceProvider, bool>(async services =>
        {
            var db = services.GetRequiredService<TroneeDbContext>();
            return await services.GetRequiredService<ContractTransactions>().TransactLockedAsync<bool>(
                id, async (tx, _) =>
                {
                    var contract = Assert.IsType<RentalContract>(tx.Contract);
                    Assert.Equal(id, contract.RentalRequestId);
                    Assert.Equal(RentalContractStatus.AwaitingHandover, contract.Status);
                    Assert.Equal(tenant, contract.PrimaryTenantUserId);
                    Assert.Equal(sample.Owner.Id, contract.Source.LandlordUserId);
                    var terms = contract.Terms;
                    var start = terms.StartDate;
                    var end = start.AddMonths(3);
                    Assert.Equal(end, terms.EndDate);

                    var result = await new FinalInvoiceSource(db).ReadAsync(contract, default);
                    var rows = await db.Set<InvoiceRow>().AsNoTracking().Where(x => x.RentalContractId == id)
                        .OrderBy(x => x.BillingMonth).ToListAsync();
                    var rents = await (from invoice in db.Set<InvoiceRow>()
                                       join item in db.Set<InvoiceItemRow>() on invoice.Id equals item.InvoiceId
                                       where invoice.RentalContractId == id && item.Revision == invoice.Revision &&
                                           item.ItemType == InvoiceItemType.Rent
                                       select item).AsNoTracking().ToListAsync();

                    // A three-month term can include partial months at both ends.
                    var first = new DateOnly(start.Year, start.Month, 1);
                    var expected = new List<IssuedInvoiceEvidence>();
                    for (var month = first; month < end; month = month.AddMonths(1))
                    {
                        var next = month.AddMonths(1);
                        var settled = next < end || paid;
                        var row = Assert.Single(rows, x => x.BillingMonth == month);
                        Assert.Equal(tenant, row.BillToUserId);
                        Assert.Equal(1, row.Revision);
                        Assert.Equal(settled ? InvoiceStatus.Paid : InvoiceStatus.Unpaid, row.Status);
                        Assert.Equal(settled, row.PaidAt.HasValue);
                        var rent = Assert.Single(rents, x => x.InvoiceId == row.Id);
                        Assert.Equal(month == first ? start : month, rent.PeriodStart);
                        Assert.Equal(next < end ? next : end, rent.PeriodEnd);
                        expected.Add(new(row.Id, row.InvoiceNumber, row.Revision, id, tenant, month,
                            settled ? BillingState.Paid : BillingState.Outstanding));
                    }

                    Assert.Equal(expected.Select(x => x.InvoiceId), rows.Select(x => x.Id));
                    Assert.Equal(expected, result.Evidence);
                    Assert.Equal(Enumerable.Repeat(BillingState.Paid, expected.Count - 1), result.Facts.EarlierEffectiveInvoices);
                    var last = expected[^1];
                    var final = Assert.Single(result.Facts.FinalInvoices);
                    Assert.Equal(new BillingTermSlice(tenant, last.BillingMonth, end, terms.MonthlyRent,
                        terms.OccupantCount, terms.PaymentDay), final.Terms);
                    Assert.Equal(last.State, final.State);
                    Assert.Equal($"invoice/{last.InvoiceId:D}/revision/1", final.EvidenceReference);

                    // Paid invoices alone do not authorize a deposit payout.
                    var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(x => x.RentalRequestId == id);
                    Assert.Equal(RentalDepositStatus.Held, deposit.Status);
                    Assert.Equal(sample.Confirmed.Amount, contract.ExpectedHeldDepositAmount);
                    Assert.Null(contract.CurrentProposal);
                    Assert.False(await db.Set<BankTransactionRow>().AnyAsync(x =>
                        x.ConnectionId == sample.Key.ConnectionId && x.Direction == TransferDirection.Outgoing));
                    return true;
                }, default);
        });
        Assert.True(checkedUnderLock);
    }
}
