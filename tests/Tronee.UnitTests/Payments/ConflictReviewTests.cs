using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Payments;

public sealed class ConflictReviewTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2030-06-01T00:00:00Z");
    private static readonly Guid Actor = Guid.NewGuid(), Session = Guid.NewGuid();
    private static readonly PaymentScope A = new(Guid.NewGuid(), 2, null);
    private static readonly PaymentScope B = new(null, null, Guid.NewGuid());
    private static readonly PaymentScope C = new(Guid.NewGuid(), 1, null);
    private static readonly Transfer First = new(Guid.NewGuid(), "external", "ref", A, 100, "VND", TransferDirection.Incoming, Now.AddMinutes(-1));
    private static readonly ConflictReviewRow Original = new(Guid.NewGuid(), First);
    private static readonly ConflictReviewRow Second = new(Guid.NewGuid(), First with { Scope = B });
    private static readonly ConflictReviewRow Third = new(Guid.NewGuid(), First with { Scope = C });
    private static readonly ConflictReviewEvidence All = new(Original, [Second, Third]);
    private static readonly ConflictReviewBasis Basis = new(Guid.NewGuid(), All, B, "Verified against the original transfer");
    private static readonly ConflictReviewAccess Access = new(Actor, Session, Original.Id, First.ConnectionId,
        Guid.NewGuid(), Now.AddDays(-1), null, Now.AddHours(1), null, Now, true);

    private sealed class Source : IConflictReviewAuthority
    {
        public ConflictReviewAccess? Grant { get; set; } = Access;
        public ConflictReviewBasis? Verified { get; set; } = Basis;

        public List<(Guid Actor, Guid Session, ConflictReviewEvidence Current, PaymentScope Selected, DateTimeOffset Now)> Calls { get; } = [];
        public List<Guid> BasisIds { get; } = [];

        public ConflictReviewAccess? ForDetermination(Guid actor, Guid session, ConflictReviewEvidence current,
            PaymentScope selected, DateTimeOffset now)
        {
            Calls.Add((actor, session, current, selected, now));
            return Grant;
        }

        public ConflictReviewBasis? VerifiedBasis(Guid id)
        {
            BasisIds.Add(id);
            return Verified;
        }
    }

    private static ConflictReviewResult Check(Source source, ConflictReviewBasis? basis = null,
        ConflictReviewEvidence? current = null, ConflictReviewProposal? latest = null) =>
        ConflictReview.Check(source, Actor, Session, Now, current ?? All, basis ?? Basis, latest);

    [Fact]
    public void Pay07B_OnlyProposesAndKeepsAuditForAnyVerifiedObligation()
    {
        foreach (var choice in new[] { A, B, C })
        {
            var basis = Basis with { Selected = choice };
            var result = Check(new() { Verified = basis }, basis, new(Original, [Third, Second]));
            Assert.Equal(ConflictReviewStatus.Proposed, result.Status);
            Assert.Equal(new ConflictReviewProposal(Actor, Session, Access.GrantId, Now, basis), result.Proposal);
        }
    }

    private static void Reject(ConflictReviewResult result, ConflictReviewStatus status = ConflictReviewStatus.Invalid)
    {
        Assert.Equal(status, result.Status);
        Assert.Null(result.Proposal);
    }

    [Fact]
    public void Admin01_Pay09_RequiresFreshAuthorityEvenOnReplay()
    {
        var source = new Source();
        var prior = Assert.IsType<ConflictReviewProposal>(Check(source).Proposal);
        foreach (var grant in new ConflictReviewAccess?[]
        {
            null,
            Access with { Actor = Guid.NewGuid() },
            Access with { Session = Guid.NewGuid() },
            Access with { TransactionId = Guid.NewGuid() },
            Access with { ConnectionId = Guid.NewGuid() },
            Access with { MfaVerifiedAt = null },
            Access with { MfaVerifiedAt = Now.AddTicks(1) },
            Access with { ActiveEnrollment = false },
            Access with { ExpiresAt = Now },
            Access with { SessionRevokedAt = Now },
            Access with { GrantedAt = Now.AddTicks(1) },
            Access with { GrantId = Guid.Empty },
            Access with { GrantRevokedAt = Now }
        })
        {
            source.Grant = grant;
            Reject(Check(source), ConflictReviewStatus.Denied);
            Reject(Check(source, latest: prior), ConflictReviewStatus.Denied);
        }
    }

    [Fact]
    public void Pay07B_BindsEveryReportAndOriginalToTheReviewedSet()
    {
        foreach (var report in new[]
        {
            Third.Report with { Amount = 101 },
            Third.Report with { ReferenceCode = "REF" },
            Third.Report with { Currency = "USD" },
            Third.Report with { OccurredAt = First.OccurredAt.AddTicks(1) },
            Third.Report with { Direction = TransferDirection.Outgoing },
            Third.Report with { Scope = C with { Revision = 2 } }
        })
            Reject(Check(new(), current: new(Original, [Second, Third with { Report = report }])));
        Reject(Check(new(), current: new(Original, [Second])));
        Reject(Check(new(), current: new(Second, [Original, Third])), ConflictReviewStatus.Denied);
        Reject(Check(new(), current: new(Original with { Report = Second.Report }, [Second with { Report = First }, Third])));
        Reject(Check(new(), current: new(Original with { Id = Guid.NewGuid() }, [Second, Third])), ConflictReviewStatus.Denied);
        Reject(Check(new(), current: new(Original, [Second, Third with { Id = Guid.NewGuid() }])));
    }

    [Fact]
    public void Pay07B_InvalidSetsFailEvenWhenTheVerificationRepeatsThem()
    {
        foreach (var evidence in new ConflictReviewEvidence[]
        {
            new(Original, []),
            new(Original, [Second, Second]),
            new(Original, [Second, Second with { Id = Guid.NewGuid() }]),
            new(Original, [Second, Third with { Id = Original.Id }]),
            new(Original, [Second, Third with { Report = First }]),
            new(Original, [Second, Third with { Report = Third.Report with { ConnectionId = Guid.NewGuid() } }]),
            new(Original, [Second, Third with { Report = Third.Report with { ExternalTransactionId = "EXTERNAL" } }])
        })
        {
            var basis = Basis with { Evidence = evidence };
            Reject(Check(new() { Verified = basis }, basis, evidence));
        }
    }

    [Fact]
    public void Pay07B_ReferenceMustResolveOnTheSameConnectionAndBePartOfTheSnapshot()
    {
        var link = new ConflictReviewLink(Guid.NewGuid(), First.ConnectionId, "ref", C);
        ConflictReviewEvidence Snapshot(ConflictReviewLink value) => new(Original, [Second with { Link = value }]);
        var current = Snapshot(link);
        var basis = Basis with { Evidence = current, Selected = C };
        Assert.Equal(ConflictReviewStatus.Proposed, Check(new() { Verified = basis }, basis, current).Status);
        Reject(Check(new() { Verified = basis }, basis, Snapshot(link with { RequestId = Guid.NewGuid() })));
        foreach (var wrong in new[] { link with { ConnectionId = Guid.NewGuid() }, link with { ReferenceCode = "REF" } })
        {
            var changed = basis with { Evidence = Snapshot(wrong) };
            Reject(Check(new() { Verified = changed }, changed, changed.Evidence));
        }
    }

    [Fact]
    public void Pay07B_RequiresIndependentVerificationAndExactChoice()
    {
        Reject(Check(new() { Verified = null }));
        foreach (var changed in new[]
        {
            Basis with { Id = Guid.NewGuid() },
            Basis with { Reason = "Edited" },
            Basis with { Selected = A },
            Basis with { Evidence = new(Original, [Second]) }
        })
            Reject(Check(new() { Verified = changed }));
        foreach (var malformed in new[]
        {
            Basis with { Id = Guid.Empty },
            Basis with { Reason = " " },
            Basis with { Selected = A with { Revision = 1 } },
            Basis with { Selected = new(null, null, null) }
        })
            Reject(Check(new() { Verified = malformed }, malformed));
    }

    [Fact]
    public void Pay07B_AnotherAuthorizedAdminCannotReplayTheSameBasis()
    {
        var prior = Assert.IsType<ConflictReviewProposal>(Check(new()).Proposal);
        Reject(Check(new(), latest: prior), ConflictReviewStatus.Replay);

        var other = Access with { Actor = Guid.NewGuid(), Session = Guid.NewGuid(), GrantId = Guid.NewGuid() };
        var current = new ConflictReviewEvidence(Original, [Third, Second]);
        var now = Now.AddMinutes(1);
        ConflictReviewResult Review(Source source, ConflictReviewProposal? latest) =>
            ConflictReview.Check(source, other.Actor, other.Session, now, current, Basis, latest);

        Reject(Review(new() { Grant = null }, prior), ConflictReviewStatus.Denied);
        Assert.Equal(ConflictReviewStatus.Proposed, Review(new() { Grant = other }, null).Status);

        var source = new Source { Grant = other };
        Reject(Review(source, prior), ConflictReviewStatus.Conflict);
        var call = Assert.Single(source.Calls);
        Assert.Equal(other.Actor, call.Actor);
        Assert.Equal(other.Session, call.Session);
        Assert.Same(current, call.Current);
        Assert.Equal(Basis.Selected, call.Selected);
        Assert.Equal(now, call.Now);
        Assert.Equal(Basis.Id, Assert.Single(source.BasisIds));
    }

    [Fact]
    public void Pay07B_ReplayCannotReplaceTheDecisionOrItsBasis()
    {
        var prior = Assert.IsType<ConflictReviewProposal>(Check(new()).Proposal);
        Reject(Check(new(), latest: prior), ConflictReviewStatus.Replay);
        foreach (var changed in new[]
        {
            Basis with { Selected = A },
            Basis with { Reason = "Replaced" },
            Basis with { Id = Guid.NewGuid() }
        })
            Reject(Check(new() { Verified = changed }, changed, latest: prior), ConflictReviewStatus.Conflict);
        Assert.Equal(Basis, prior.Basis);
    }

    [Fact]
    public void Pay07B_NewReportDuringOrAfterReviewRequiresFreshVerification()
    {
        var earlier = Basis with { Id = Guid.NewGuid(), Evidence = new(Original, [Second]) };
        var source = new Source { Verified = earlier };
        var prior = Assert.IsType<ConflictReviewProposal>(Check(source, earlier, earlier.Evidence).Proposal);
        Reject(Check(source, earlier));
        Reject(Check(source, earlier, latest: prior));
        Reject(Check(source, latest: prior));
        var fresh = Check(new(), latest: prior);
        Assert.Equal(ConflictReviewStatus.Proposed, fresh.Status);
        Assert.Single(prior.Basis.Evidence.Variants);
        Reject(Check(source, earlier, earlier.Evidence, fresh.Proposal), ConflictReviewStatus.Conflict);
    }

    [Fact]
    public void Pay07B_CannotReuseBasisOrRewritePriorRowsWhenTheSetGrows()
    {
        var old = Basis with { Evidence = new(Original, [Second]) };
        var prior = Assert.IsType<ConflictReviewProposal>(Check(new() { Verified = old }, old, old.Evidence).Proposal);
        Reject(Check(new(), latest: prior), ConflictReviewStatus.Conflict);
        var changed = new ConflictReviewEvidence(Original, [Second with { Id = Guid.NewGuid() }, Third]);
        var fresh = Basis with { Id = Guid.NewGuid(), Evidence = changed };
        Reject(Check(new() { Verified = fresh }, fresh, changed, prior), ConflictReviewStatus.Conflict);
    }
}
