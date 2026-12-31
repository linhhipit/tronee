using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task EarlyEnd_rechecks_transfer_midnight_after_invoice_lookup_for_proposals_and_confirmations()
    {
        await CheckAsync(confirm: false);
        await CheckAsync(confirm: true);

        static async Task CheckAsync(bool confirm)
        {
            var f = new ContractFixture();
            await Activate(f);
            var contract = f.Contract!;
            var original = contract.Terms;
            var previous = Proposal();
            contract.ProposeEarlyEnd(f.Tenant, previous, f.Clock.Now);
            var pending = contract.DecideEarlyEnd(f.Tenant, previous.ProposalId, true, f.Clock.Now).Agreement!;
            Assert.Equal(EarlyEndStatus.Pending, pending.Status);
            Assert.Null(pending.LandlordConfirmedAt);

            var appendices = Appendices(f);
            var day = new DateOnly(2027, 2, 1);
            var transfer = new TenantTransfer(f.Other, day, new(0, f.Input.DepositAmount, 0), []);
            var appendix = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(Transfer: transfer)))!;
            await appendices.SignAsync(f.Id, appendix.Id, f.Landlord);
            await appendices.SignAsync(f.Id, appendix.Id, f.Tenant);
            await appendices.SignAsync(f.Id, appendix.Id, f.Other);
            Assert.Equal(AppendixStatus.Signed, Assert.Single(contract.Appendices).Status);

            var store = await ContractStoreFixture.FromAsync(f);
            var service = new ContractEarlyEndService(f.Transactions, f.Clock);
            var events = store.Events.ToArray();
            var next = Proposal(16);
            var midnight = new DateTimeOffset(2027, 1, 31, 17, 0, 0, TimeSpan.Zero);
            f.Clock.Now = midnight.AddTicks(-1);
            store.OnIssuedPeriodCheck = () => f.Clock.Now = midnight;

            var result = confirm
                ? await service.DecideAsync(f.Id, f.Landlord, previous.ProposalId, true, side: ContractSide.Landlord)
                : await service.ProposeAsync(f.Id, f.Tenant, next, side: ContractSide.Tenant);

            Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Unavailable), result);
            Assert.Equal(confirm ? previous.EndDate : next.EndDate, Assert.Single(store.IssuedPeriodChecks));
            Assert.Equal(midnight, f.Clock.Now);
            Assert.Equal(pending, Assert.Single(contract.EarlyEnds));
            Assert.Equal(original, contract.Terms);
            Assert.Equal(f.Tenant, contract.PrimaryTenantUserId);
            Assert.Equal(AppendixStatus.Signed, Assert.Single(contract.Appendices).Status);
            Assert.Equal<ContractEvent>(events, store.Events);
        }
    }
}
