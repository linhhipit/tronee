using System.Text.Json;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Contracts;

public sealed class RentalRequestSnapshotTests
{
    [Fact]
    public async Task Contract_generation_accepts_the_T05_snapshot_without_rules()
    {
        var fixture = new ContractFixture();
        fixture.Input = fixture.Input with { Terms = fixture.Input.Terms with { Rules = null } };

        var generated = Assert.IsType<ContractSigningView>(await fixture.Generate());

        Assert.NotNull(generated.Original);
        Assert.Equal(SigningStage.AwaitingSignatures, generated.Stage);
        Assert.Null(fixture.Contract!.Terms.Rules);
        Assert.Null(fixture.RenderedTerms!.Rules);
    }

    [Theory]
    [InlineData(true, 3, null)]
    [InlineData(false, null, "Nội quy từ yêu cầu thuê")]
    public async Task Generation_uses_target_landlord_capacity_and_occupancy_from_snapshot(
        bool isRoom, int? capacity, string? rules)
    {
        var fixture = new ContractFixture();
        var target = isRoom ? fixture.Input.Target : RentalTarget.WholeProperty(fixture.Input.Target.Id);
        var submittedLandlord = Guid.NewGuid();
        var snapshot = fixture.Input with
        {
            Target = target,
            LandlordUserId = submittedLandlord,
            MaxOccupants = capacity,
            Terms = fixture.Input.Terms with { OccupantCount = 3, Rules = rules }
        };
        fixture.Input = snapshot;
        var files = new ContractFiles();
        var service = new ContractSigningService(fixture.Transactions, new HeldRentalRequestSource(),
            new FixtureContractDocuments(files), fixture.RentalService, fixture.Clock);

        var generated = Assert.IsType<ContractSigningView>(await service.GenerateAsync(fixture.Id));
        Assert.Equal(target, files.RequestedTarget);
        Assert.Equal(snapshot, fixture.Contract!.Source);
        Assert.Equal(fixture.Id, snapshot.DepositId);
        using var rendered = JsonDocument.Parse(files.Content!);
        var document = rendered.RootElement;
        Assert.Equal(submittedLandlord, document.GetProperty("LandlordUserId").GetGuid());
        Assert.Equal((int)target.Kind, document.GetProperty("Target").GetProperty("Kind").GetInt32());
        Assert.Equal(target.Id, document.GetProperty("Target").GetProperty("Id").GetGuid());
        Assert.Equal(3, document.GetProperty("Terms").GetProperty("OccupantCount").GetInt32());
        Assert.Equal(rules ?? "không có nội quy",
            document.GetProperty("Terms").GetProperty("Rules").GetString());
        Assert.Null(await service.SignAsync(fixture.Id, generated.SessionId!.Value, fixture.Landlord));
        Assert.Equal(submittedLandlord,
            Assert.Single((await service.SignAsync(fixture.Id, generated.SessionId.Value, submittedLandlord))!
                .Signatures).SignerUserId);
        await service.SignAsync(fixture.Id, generated.SessionId.Value, fixture.Tenant);
        await service.ReconcileAsync(fixture.Id, generated.SessionId.Value, generated.Original!.Id, [],
            new(new(Guid.NewGuid(), "fixture/signed"), generated.SessionId.Value, generated.Original.Id), null);
        Assert.Equal(target, Assert.Single(fixture.Events.OfType<ContractSigned>()).Target);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Generation_rejects_an_invalid_room_capacity(int? capacity)
    {
        var fixture = new ContractFixture();
        fixture.Input = fixture.Input with { MaxOccupants = capacity };

        Assert.Null(await fixture.Generate());
        Assert.Null(fixture.Contract);
        Assert.Empty(fixture.Events);
    }

    private sealed class ContractFiles : IFixtureContractFiles
    {
        public RentalTarget? RequestedTarget { get; private set; }
        public string? Content { get; private set; }

        public string? FindCurrentLayout(RentalTarget target)
        {
            RequestedTarget = target;
            return "layout";
        }

        public SigningDocument WriteImmutableOriginal(Guid rentalRequestId, string content)
        {
            Content = content;
            return new(Guid.NewGuid(), "fixture/original");
        }
    }
}
