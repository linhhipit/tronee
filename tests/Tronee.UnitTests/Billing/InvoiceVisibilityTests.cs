using Tronee.Api.Features.Billing.Domain;

namespace Tronee.UnitTests.Billing;

public sealed class InvoiceVisibilityTests
{
    private static readonly Guid TenantA = Id(1);
    private static readonly Guid TenantB = Id(2);
    private static readonly Guid OccupantC = Id(3);
    private static readonly Guid Landlord = Id(4);
    private static readonly Guid Property = Id(5);
    private static readonly Guid OtherProperty = Id(6);

    [Fact]
    public void Room101TransferPreservesEachBillToAcrossTheMayHandover()
    {
        // A leaves on 15 May. B takes over on 16 May and C lives with B.
        var previous = new IssuedInvoiceAccess(Id(101), Property, TenantA);
        var current = new IssuedInvoiceAccess(Id(102), Property, TenantB);

        Assert.True(InvoiceVisibility.CanView(TenantA, previous, [], []));
        Assert.False(InvoiceVisibility.CanView(TenantA, current, [], []));
        Assert.True(InvoiceVisibility.CanView(TenantB, current, [], []));
        Assert.False(InvoiceVisibility.CanView(TenantB, previous, [], []));
        Assert.False(InvoiceVisibility.CanView(OccupantC, previous, [], []));
        Assert.False(InvoiceVisibility.CanView(OccupantC, current, [], []));
    }

    [Fact]
    public void OverlappingPeriodsAndAnExplicitAllocationDoNotRevealTheOriginalDebt()
    {
        // Both documents reference May and may include the same service period.
        // The signed allocation to B is represented by a distinct obligation document.
        var original = new IssuedInvoiceAccess(Id(101), Property, TenantA);
        var allocated = new IssuedInvoiceAccess(Id(103), Property, TenantB);
        var grants = new InvoiceViewGrant[] { new(allocated.InvoiceId, TenantB) };

        Assert.True(InvoiceVisibility.CanView(TenantA, original, grants, []));
        Assert.True(InvoiceVisibility.CanView(TenantB, allocated, grants, []));
        Assert.False(InvoiceVisibility.CanView(TenantB, original, grants, []));
        Assert.False(InvoiceVisibility.CanView(TenantA, allocated, grants, []));
    }

    [Fact]
    public void MultipleLiablePartiesNeedAnExplicitGrantToTheSameInvoice()
    {
        var invoice = new IssuedInvoiceAccess(Id(102), Property, TenantB);
        var previous = new IssuedInvoiceAccess(Id(101), Property, TenantA);
        var grants = new InvoiceViewGrant[] { new(invoice.InvoiceId, OccupantC), new(invoice.InvoiceId, TenantA) };

        Assert.True(InvoiceVisibility.CanView(TenantB, invoice, grants, []));
        Assert.True(InvoiceVisibility.CanView(OccupantC, invoice, grants, []));
        Assert.True(InvoiceVisibility.CanView(TenantA, invoice, grants, []));
        Assert.False(InvoiceVisibility.CanView(OccupantC, previous, grants, []));
    }

    [Fact]
    public void LandlordMustHaveManagementRightsOverTheSpecificProperty()
    {
        var invoice = new IssuedInvoiceAccess(Id(101), Property, TenantA);
        var other = invoice with { InvoiceId = Id(201), PropertyId = OtherProperty };
        var grants = new InvoiceManagementGrant[] { new(Property, Landlord) };

        Assert.True(InvoiceVisibility.CanView(Landlord, invoice, [], grants));
        Assert.False(InvoiceVisibility.CanView(Landlord, other, [], grants));
        Assert.False(InvoiceVisibility.CanView(Landlord, invoice, [], []));
        Assert.False(InvoiceVisibility.CanView(OccupantC, invoice, [], grants));
    }

    [Fact]
    public void MissingViewerOrInvoiceEvidenceDeniesEvenWithAnOtherwiseMatchingGrant()
    {
        var invoice = new IssuedInvoiceAccess(Id(101), Property, TenantA);

        Assert.False(InvoiceVisibility.CanView(Guid.Empty, invoice, [new(invoice.InvoiceId, Guid.Empty)], []));
        Assert.False(InvoiceVisibility.CanView(TenantA, invoice with { InvoiceId = Guid.Empty }, [], []));
        Assert.False(InvoiceVisibility.CanView(TenantA, invoice with { PropertyId = Guid.Empty }, [], []));
        Assert.False(InvoiceVisibility.CanView(TenantA, invoice with { BillToUserId = Guid.Empty },
            [new(invoice.InvoiceId, TenantA)], []));
    }

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
}
