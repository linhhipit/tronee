using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Signed_increase_opens_an_extra_place_only_after_application()
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var appendices = Appendices(f);
        var effective = new DateOnly(2027, 1, 5);
        var first = (await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, f.Input.Terms.StartDate))!;
        var existing = Assert.IsType<ContractOccupant>(await occupancy.ConfirmAsync(f.Id, first.Id, f.Other));
        var increase = (await appendices.CreateAsync(f.Id, f.Landlord, effective, new(OccupantCount: 3)))!;
        await SignAll(f, appendices, increase);

        f.Clock.Now = f.Clock.Now.AddDays(2);
        var newcomer = Guid.NewGuid();
        var invitation = (await occupancy.InviteAsync(f.Id, f.Tenant, newcomer, effective))!;
        Assert.Equal(2, f.Contract!.Terms.OccupantCount);
        Assert.Null(await occupancy.ConfirmAsync(f.Id, invitation.Id, newcomer));
        Assert.Equal(existing, Assert.Single(await occupancy.ListAsync(f.Id, f.Landlord)));

        Assert.Equal(AppendixStatus.Applied, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);
        Assert.Equal(3, f.Contract!.Terms.OccupantCount);
        var renewed = (await occupancy.InviteAsync(f.Id, f.Tenant, newcomer, effective))!;
        var stay = Assert.IsType<ContractOccupant>(await occupancy.ConfirmAsync(f.Id, renewed.Id, newcomer));
        Assert.Equal(newcomer, stay.UserId);
        Assert.Equal(effective, stay.MoveInDate);
        Assert.Contains(stay, await occupancy.ListAsync(f.Id, f.Landlord));
    }

    [Fact]
    public async Task Reduction_awaiting_final_document_conflicts_when_a_stay_is_confirmed_before_retry()
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupancy = new OccupancyService(f.Transactions, f.Clock);
        var policy = new AppendixPolicy();
        var documents = new DelayedAppendixDocument(policy);
        var appendices = new ContractAppendixService(f.Transactions, policy, documents, f.Clock);
        var effective = new DateOnly(2027, 1, 5);
        var reduction = (await appendices.CreateAsync(f.Id, f.Landlord, effective, new(OccupantCount: 1)))!;
        await appendices.SignAsync(f.Id, reduction.Id, f.Tenant);
        var waiting = (await appendices.SignAsync(f.Id, reduction.Id, f.Landlord))!;
        Assert.Equal(AppendixStatus.AwaitingDocument, waiting.Status);
        Assert.Equal(2, waiting.Signatures.Count);
        Assert.Null(waiting.FinalDocument);

        var invitation = (await occupancy.InviteAsync(f.Id, f.Tenant, f.Other, effective))!;
        var stay = Assert.IsType<ContractOccupant>(await occupancy.ConfirmAsync(f.Id, invitation.Id, f.Other));
        Assert.Null(stay.MoveOutDate);
        Assert.Equal(stay, Assert.Single(await occupancy.ListAsync(f.Id, f.Landlord)));

        documents.Ready = true;
        var signed = (await appendices.RetryDocumentAsync(f.Id, reduction.Id))!;
        Assert.Equal(AppendixStatus.Signed, signed.Status);
        Assert.NotNull(signed.FinalDocument);
        f.Clock.Now = f.Clock.Now.AddDays(2);
        Assert.Equal(AppendixStatus.Conflict, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);
        Assert.Equal(2, f.Contract!.Terms.OccupantCount);
        Assert.Equal(stay, Assert.Single(await occupancy.ListAsync(f.Id, f.Landlord)));
        Assert.Empty(f.Events.OfType<ContractAppendixApplied>());
    }

    private sealed class DelayedAppendixDocument(IAppendixDocumentFixture documents) : IAppendixDocumentFixture
    {
        internal bool Ready { get; set; }

        public SigningDocument? Issue(AppendixDocumentBasis basis) => documents.Issue(basis);

        public SigningDocument? Finalize(Guid appendixId, SigningDocument original, IReadOnlyList<ContractSignature> signatures) =>
            Ready ? documents.Finalize(appendixId, original, signatures) : null;
    }
}
