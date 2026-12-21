using Tronee.Api.Features.Property.Domain;

namespace Tronee.UnitTests.Properties;

public sealed class PropertyReviewPolicyTests
{
    private static readonly Guid PropertyId = Guid.Parse("00000000-0000-4000-8000-000000000011");
    private static readonly Guid OwnerId = Guid.Parse("00000000-0000-4000-8000-000000000012");
    private static readonly Guid AdminId = Guid.Parse("00000000-0000-4000-8000-000000000013");
    private static readonly Guid EvidenceId = Guid.Parse("00000000-0000-4000-8000-000000000014");
    private static readonly Guid OtherId = Guid.Parse("00000000-0000-4000-8000-000000000015");
    private static readonly DateTimeOffset ReviewedAt = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly PropertyReviewLocation Location = new("Fixture address", "fixture-ward", 10m, 20m);
    private static readonly PropertyReviewActor Admin = new(
        AdminId, PropertyActorRole.Admin, HasMfa: true, GrantedReviewPropertyId: PropertyId,
        PropertyReviewPermission.ApproveProperty);
    private static readonly PropertyReviewActor Landlord = new(OwnerId, PropertyActorRole.Landlord);
    private static readonly PropertyReviewSnapshot Pending = new(
        PropertyId, OwnerId, 5, PropertyStatus.Pending, PropertyReviewSubmission.AdditionalProperty, Location, EvidenceId);
    private static readonly PropertyReviewDecision Approval = new(PropertyId, 5, EvidenceId, true, "fixture-decision");
    private static readonly PropertyReviewEvidence Evidence = new(
        PropertyId, EvidenceId, IsComplete: true, PropertyEvidenceCheck.Checked,
        HasCurrentKyc: true, RentalAuthorityConfirmed: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Prop01_AdminDecidesPendingAdditionalPropertyWithoutPublishing(bool approve)
    {
        var decision = Approval with { Approve = approve };
        var outcome = PropertyReviewPolicy.Review(Admin, Pending, decision, Evidence, ReviewedAt, out var updated);

        Assert.Equal(PropertyReviewOutcome.Applied, outcome);
        Assert.Equal(Pending with
        {
            Status = approve ? PropertyStatus.Hidden : PropertyStatus.Rejected,
            Version = 6,
            Resolution = new(AdminId, ReviewedAt, "fixture-decision", EvidenceId)
        }, updated);
        Assert.Equal(PropertyStatus.Pending, Pending.Status);
        Assert.Null(Pending.Resolution);

        AssertReviewDenied(PropertyReviewOutcome.StaleVersion, Admin, updated, decision, Evidence);
        AssertReviewDenied(PropertyReviewOutcome.StateConflict, Admin, updated, decision with { ExpectedVersion = 6 }, Evidence);
        if (approve)
        {
            Assert.Equal(PropertyLocationGuard.AddressLocked, PropertyReviewPolicy.CheckLandlordLocationChange(
                Landlord, updated, PropertyId, 6, Location with { AddressLine = "Other fixture address" }));
        }
    }

    [Fact]
    public void Prop01_DeniesUnverifiedOrOutOfScopeActorsAndTargets()
    {
        PropertyReviewActor[] denied =
        [
            Admin with { UserId = Guid.Empty },
            Admin with { Role = PropertyActorRole.Landlord },
            Admin with { Role = PropertyActorRole.Tenant },
            Admin with { HasMfa = false },
            Admin with { GrantedReviewPropertyId = null },
            Admin with { GrantedReviewPropertyId = OtherId },
            Admin with { Permissions = PropertyReviewPermission.None },
            Admin with { Permissions = PropertyReviewPermission.VerifyLandlordApplication }
        ];

        foreach (var actor in denied)
        {
            AssertReviewDenied(PropertyReviewOutcome.ResourceUnavailable, actor, Pending, Approval, Evidence);
        }

        AssertReviewDenied(PropertyReviewOutcome.ResourceUnavailable, Admin, Pending, Approval with { PropertyId = OtherId }, Evidence);
        AssertReviewDenied(PropertyReviewOutcome.ResourceUnavailable, Admin with { GrantedReviewPropertyId = OtherId }, Pending,
            Approval with { PropertyId = OtherId }, Evidence);
        AssertReviewDenied(PropertyReviewOutcome.ResourceUnavailable, Admin, Pending with { OwnerUserId = Guid.Empty }, Approval, Evidence);
        AssertReviewDenied(PropertyReviewOutcome.ResourceUnavailable, Admin, Pending with { IsDeleted = true }, Approval, Evidence);
    }

    [Fact]
    public void Prop01_DeniesWrongVersionAndInconsistentOrOutOfScopeState()
    {
        AssertReviewDenied(PropertyReviewOutcome.StaleVersion, Admin, Pending, Approval with { ExpectedVersion = 4 }, Evidence);
        AssertReviewDenied(PropertyReviewOutcome.StaleVersion, Admin, Pending, Approval with { ExpectedVersion = 6 }, Evidence);
        AssertReviewDenied(PropertyReviewOutcome.StaleVersion, Admin, Pending with { Version = 0 }, Approval with { ExpectedVersion = 0 }, Evidence);
        AssertReviewDenied(PropertyReviewOutcome.StateConflict, Admin, Pending with { Version = 9_007_199_254_740_991 },
            Approval with { ExpectedVersion = 9_007_199_254_740_991 }, Evidence);
        AssertReviewDenied(PropertyReviewOutcome.StateConflict, Admin, Pending with { Status = PropertyStatus.Published }, Approval, Evidence);
        AssertReviewDenied(PropertyReviewOutcome.StateConflict, Admin, Pending with { Submission = PropertyReviewSubmission.Unknown }, Approval, Evidence);
        AssertReviewDenied(PropertyReviewOutcome.StateConflict, Admin,
            Pending with { Resolution = new(AdminId, ReviewedAt, "fixture-earlier-decision", EvidenceId) }, Approval, Evidence);
    }

    [Fact]
    public void Prop01_CanAdvanceToTheLastSupportedVersion()
    {
        const long version = 9_007_199_254_740_990;
        var outcome = PropertyReviewPolicy.Review(
            Admin, Pending with { Version = version }, Approval with { ExpectedVersion = version }, Evidence, ReviewedAt, out var updated);

        Assert.Equal(PropertyReviewOutcome.Applied, outcome);
        Assert.Equal(version + 1, updated.Version);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Prop01_RequiresCurrentEvidenceAndBlocksUnresolvedScreening(bool approve)
    {
        var decision = Approval with { Approve = approve };
        AssertReviewDenied(PropertyReviewOutcome.EvidenceConflict, Admin, Pending, decision with { EvidenceSnapshotId = OtherId }, Evidence);
        AssertReviewDenied(PropertyReviewOutcome.EvidenceConflict, Admin, Pending, decision, Evidence with { SnapshotId = OtherId });
        AssertReviewDenied(PropertyReviewOutcome.EvidenceConflict, Admin, Pending, decision, Evidence with { PropertyId = OtherId });
        AssertReviewDenied(PropertyReviewOutcome.EvidenceConflict, Admin, Pending, decision with { EvidenceSnapshotId = OtherId },
            Evidence with { SnapshotId = OtherId });

        AssertReviewDenied(PropertyReviewOutcome.EvidenceNotReady, Admin, Pending, decision, null);
        if (approve)
        {
            AssertReviewDenied(PropertyReviewOutcome.EvidenceNotReady, Admin, Pending, decision,
                Evidence with { IsComplete = false });
        }
        AssertReviewDenied(PropertyReviewOutcome.EvidenceNotReady, Admin, Pending with { CurrentEvidenceSnapshotId = Guid.Empty },
            decision with { EvidenceSnapshotId = Guid.Empty }, Evidence with { SnapshotId = Guid.Empty });
        PropertyEvidenceCheck[] notReady =
        [
            PropertyEvidenceCheck.Unknown, PropertyEvidenceCheck.RequiresRescan,
            PropertyEvidenceCheck.RequiresReplacement, PropertyEvidenceCheck.Conflicting, (PropertyEvidenceCheck)99
        ];
        foreach (var check in notReady)
        {
            AssertReviewDenied(PropertyReviewOutcome.EvidenceNotReady, Admin, Pending, decision, Evidence with { Check = check });
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Prop01_RequiresDecisionReason(string? reason)
    {
        AssertReviewDenied(PropertyReviewOutcome.InvalidDecision, Admin, Pending, Approval with { Reason = reason }, Evidence);
    }

    [Fact]
    public void Prop01_RequiresReviewTime()
    {
        var outcome = PropertyReviewPolicy.Review(Admin, Pending, Approval, Evidence, default, out var updated);
        Assert.Equal(PropertyReviewOutcome.InvalidDecision, outcome);
        Assert.Same(Pending, updated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Prop02_LocksEveryApprovedLocationFieldAndPreservesOriginal(bool published)
    {
        var approved = Pending with { Status = published ? PropertyStatus.Published : PropertyStatus.Hidden };
        PropertyReviewLocation[] changes =
        [
            Location with { AddressLine = "Other fixture address" },
            Location with { WardCode = "other-fixture-ward" },
            Location with { Latitude = 10.0000001m },
            Location with { Longitude = 20.0000001m }
        ];

        foreach (var proposed in changes)
        {
            var result = PropertyReviewPolicy.CheckLandlordLocationChange(Landlord, approved, PropertyId, 5, proposed);
            Assert.Equal(PropertyLocationGuard.AddressLocked, result);
            Assert.Equal(Location, approved.Location);
            Assert.Equal(5L, approved.Version);
        }

        Assert.Equal(PropertyLocationGuard.Unchanged,
            PropertyReviewPolicy.CheckLandlordLocationChange(Landlord, approved, PropertyId, 5, Location));
    }

    [Fact]
    public void Prop02_ChecksLandlordOwnershipTargetAndCurrentVersion()
    {
        var approved = Pending with { Status = PropertyStatus.Hidden };
        var proposed = Location with { Longitude = 21m };

        Assert.Equal(PropertyLocationGuard.ResourceUnavailable,
            PropertyReviewPolicy.CheckLandlordLocationChange(Landlord with { UserId = OtherId }, approved, PropertyId, 5, proposed));
        Assert.Equal(PropertyLocationGuard.ResourceUnavailable,
            PropertyReviewPolicy.CheckLandlordLocationChange(Landlord with { Role = PropertyActorRole.Tenant }, approved, PropertyId, 5, proposed));
        Assert.Equal(PropertyLocationGuard.ResourceUnavailable,
            PropertyReviewPolicy.CheckLandlordLocationChange(Landlord with { UserId = Guid.Empty }, approved, PropertyId, 5, proposed));
        Assert.Equal(PropertyLocationGuard.ResourceUnavailable,
            PropertyReviewPolicy.CheckLandlordLocationChange(Admin, approved, PropertyId, 5, proposed));
        Assert.Equal(PropertyLocationGuard.ResourceUnavailable,
            PropertyReviewPolicy.CheckLandlordLocationChange(Landlord, approved, OtherId, 5, proposed));
        Assert.Equal(PropertyLocationGuard.ResourceUnavailable,
            PropertyReviewPolicy.CheckLandlordLocationChange(Landlord, approved with { IsDeleted = true }, PropertyId, 5, proposed));
        Assert.Equal(PropertyLocationGuard.StaleVersion,
            PropertyReviewPolicy.CheckLandlordLocationChange(Landlord, approved, PropertyId, 4, proposed));
        Assert.Equal(PropertyLocationGuard.OutsideScope,
            PropertyReviewPolicy.CheckLandlordLocationChange(Landlord, Pending, PropertyId, 5, proposed));
        Assert.Equal(PropertyLocationGuard.OutsideScope,
            PropertyReviewPolicy.CheckLandlordLocationChange(Landlord, Pending with { Status = PropertyStatus.Rejected }, PropertyId, 5, proposed));
        Assert.Equal(Location, approved.Location);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Prop01_FirstApplicationRequiresItsOwnPermission(bool approve)
    {
        var first = Pending with { Submission = PropertyReviewSubmission.FirstProperty };
        var decision = Approval with { Approve = approve };
        var verifier = Admin with { Permissions = PropertyReviewPermission.VerifyLandlordApplication };

        AssertReviewDenied(PropertyReviewOutcome.ResourceUnavailable, Admin, first, decision, Evidence);
        Assert.Equal(PropertyReviewOutcome.Applied,
            PropertyReviewPolicy.Review(verifier, first, decision, Evidence, ReviewedAt, out var updated));
        Assert.Equal(approve ? PropertyStatus.Hidden : PropertyStatus.Rejected, updated.Status);
        Assert.Equal(EvidenceId, updated.Resolution!.EvidenceSnapshotId);
    }

    [Fact]
    public void Prop09_ScreeningAloneDoesNotProveCurrentKycOrRentalRights()
    {
        AssertReviewDenied(PropertyReviewOutcome.EvidenceNotReady, Admin, Pending, Approval,
            Evidence with { HasCurrentKyc = false });
        AssertReviewDenied(PropertyReviewOutcome.EvidenceNotReady, Admin, Pending, Approval,
            Evidence with { RentalAuthorityConfirmed = false });
    }

    [Theory]
    [InlineData("authorization-expired")]
    [InlineData("sublet-permission-missing")]
    public void Prop10_Prop11_RecordsReasonWhenScreenedEvidenceCannotProveRentalRights(string reason)
    {
        var insufficient = Evidence with { IsComplete = false, RentalAuthorityConfirmed = false };
        var decision = Approval with { Approve = false, Reason = reason };

        AssertReviewDenied(PropertyReviewOutcome.EvidenceNotReady, Admin, Pending, Approval, insufficient);
        Assert.Equal(PropertyReviewOutcome.Applied,
            PropertyReviewPolicy.Review(Admin, Pending, decision, insufficient, ReviewedAt, out var rejected));
        Assert.Equal(PropertyStatus.Rejected, rejected.Status);
        Assert.Equal(reason, rejected.Resolution!.Reason);
    }

    [Fact]
    public void Q03_QueueWarningAllowsAnOrdinaryRejection()
    {
        var warning = Evidence with { Check = PropertyEvidenceCheck.RequiresManualReview };
        var rejection = Approval with { Approve = false };

        Assert.Equal(PropertyReviewOutcome.Applied,
            PropertyReviewPolicy.Review(Admin, Pending, rejection, warning, ReviewedAt, out var rejected));
        Assert.Equal(PropertyStatus.Rejected, rejected.Status);
    }

    [Fact]
    public void Q03_ExceptionApprovalRequiresItsOwnReason()
    {
        var cleared = Evidence with { Check = PropertyEvidenceCheck.ManuallyCleared };
        var reviewer = Admin with { Permissions = Admin.Permissions | PropertyReviewPermission.ResolveEvidenceException };

        AssertReviewDenied(PropertyReviewOutcome.InvalidDecision, reviewer, Pending, Approval, cleared);
    }

    [Fact]
    public void Q03_RequiresExplicitPermissionForClearedManualReview()
    {
        var cleared = Evidence with { Check = PropertyEvidenceCheck.ManuallyCleared };
        AssertReviewDenied(PropertyReviewOutcome.ResourceUnavailable, Admin, Pending, Approval, cleared);

        var exceptionReviewer = Admin with
        {
            Permissions = Admin.Permissions | PropertyReviewPermission.ResolveEvidenceException
        };
        var decision = Approval with { ExceptionReason = "  fixture-cleared-evidence  " };
        Assert.Equal(PropertyReviewOutcome.Applied,
            PropertyReviewPolicy.Review(exceptionReviewer, Pending, decision, cleared, ReviewedAt, out var approved));
        Assert.Equal(PropertyStatus.Hidden, approved.Status);
        Assert.Equal(AdminId, approved.Resolution!.AdminUserId);
        Assert.Equal("fixture-cleared-evidence", approved.Resolution.ExceptionReason);
    }

    [Fact]
    public void Q03_RejectsConfirmedAdverseEvidenceWithReasonAndSnapshot()
    {
        var reviewer = Admin with { Permissions = Admin.Permissions | PropertyReviewPermission.ResolveEvidenceException };
        var evidence = Evidence with
        {
            Check = PropertyEvidenceCheck.ManuallyConfirmedAdverse,
            RentalAuthorityConfirmed = false
        };
        var rejection = Approval with { Approve = false, Reason = "fixture-confirmed-adverse-evidence" };

        Assert.Equal(PropertyReviewOutcome.Applied,
            PropertyReviewPolicy.Review(reviewer, Pending, rejection, evidence, ReviewedAt, out var rejected));
        Assert.Equal(Pending with
        {
            Status = PropertyStatus.Rejected,
            Version = 6,
            Resolution = new(AdminId, ReviewedAt, rejection.Reason!, EvidenceId)
        }, rejected);
        AssertReviewDenied(PropertyReviewOutcome.InvalidDecision, reviewer, Pending, rejection with { Reason = " " }, evidence);
        AssertReviewDenied(PropertyReviewOutcome.EvidenceConflict, reviewer, Pending,
            rejection with { EvidenceSnapshotId = OtherId }, evidence);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Q03_ConfirmedAdverseEvidenceRequiresExceptionAndCasePermissions(bool approve)
    {
        var evidence = Evidence with { Check = PropertyEvidenceCheck.ManuallyConfirmedAdverse };
        var decision = Approval with { Approve = approve };
        var exceptionOnly = Admin with { Permissions = PropertyReviewPermission.ResolveEvidenceException };

        AssertReviewDenied(PropertyReviewOutcome.ResourceUnavailable, Admin, Pending, decision, evidence);
        AssertReviewDenied(PropertyReviewOutcome.ResourceUnavailable, Admin, Pending,
            decision with { ExpectedVersion = 4 }, evidence);
        AssertReviewDenied(PropertyReviewOutcome.ResourceUnavailable, exceptionOnly, Pending, decision, evidence);
    }

    [Fact]
    public void Q03_ConfirmedAdverseEvidenceBlocksApprovalEvenWhenOtherChecksPass()
    {
        var reviewer = Admin with { Permissions = Admin.Permissions | PropertyReviewPermission.ResolveEvidenceException };
        var evidence = Evidence with { Check = PropertyEvidenceCheck.ManuallyConfirmedAdverse };

        AssertReviewDenied(PropertyReviewOutcome.EvidenceNotReady, reviewer, Pending, Approval, evidence);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Q03_TechnicalFailureWaitsForRescanEvenWithExceptionPermission(bool approve)
    {
        var reviewer = Admin with { Permissions = Admin.Permissions | PropertyReviewPermission.ResolveEvidenceException };
        var decision = Approval with { Approve = approve };

        AssertReviewDenied(PropertyReviewOutcome.EvidenceNotReady, reviewer, Pending, decision,
            Evidence with { Check = PropertyEvidenceCheck.RequiresRescan });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void D57146_OwnerReviewsRejectionAndResubmitsCorrectedProperty(bool first)
    {
        var actor = new PropertyActor(OwnerId, first ? PropertyActorRole.Tenant : PropertyActorRole.Landlord);
        var rejected = Rejected(first);
        var corrected = Location with { AddressLine = "Corrected fixture address" };
        var submission = new PropertyResubmission(PropertyId, 5, corrected, OtherId);
        var checks = new PropertyResubmissionChecks(PropertyId, OtherId, true, true);

        Assert.Equal(new RejectedPropertyApplication(PropertyId, 5, Location, EvidenceId, "fixture-rejection"),
            PropertyReviewPolicy.GetRejectedApplication(actor, PropertyId, rejected));

        Assert.Equal(PropertyReviewOutcome.Applied,
            PropertyReviewPolicy.Resubmit(actor, rejected, submission, checks, out var pending));
        Assert.Equal(rejected with
        {
            Status = PropertyStatus.Pending,
            Version = 6,
            Location = corrected,
            CurrentEvidenceSnapshotId = OtherId,
            Resolution = null
        }, pending);
        Assert.Null(PropertyReviewPolicy.GetRejectedApplication(actor, PropertyId, pending));
        Assert.Equal("fixture-rejection", rejected.Resolution!.Reason);
        Assert.Equal(EvidenceId, rejected.Resolution.EvidenceSnapshotId);
        AssertReviewDenied(PropertyReviewOutcome.EvidenceConflict, Admin with
        {
            Permissions = first ? PropertyReviewPermission.VerifyLandlordApplication : PropertyReviewPermission.ApproveProperty
        }, pending, Approval with { ExpectedVersion = 6 }, Evidence);
    }

    [Fact]
    public void D57146_RejectsUnauthorizedStaleUnverifiedOrIncompleteResubmissions()
    {
        var owner = new PropertyActor(OwnerId, PropertyActorRole.Tenant);
        var rejected = Rejected(first: true);
        var submission = new PropertyResubmission(PropertyId, 5, Location, OtherId);
        var checks = new PropertyResubmissionChecks(PropertyId, OtherId, true, true);

        AssertDenied(PropertyReviewOutcome.ResourceUnavailable, owner with { UserId = OtherId }, rejected, submission, checks);
        AssertDenied(PropertyReviewOutcome.ResourceUnavailable, owner with { Role = PropertyActorRole.Admin }, rejected, submission, checks);
        AssertDenied(PropertyReviewOutcome.ResourceUnavailable, owner, rejected with { IsDeleted = true }, submission, checks);
        AssertDenied(PropertyReviewOutcome.ResourceUnavailable, owner, Rejected(first: false), submission, checks);
        AssertDenied(PropertyReviewOutcome.ResourceUnavailable, owner, rejected, submission with { PropertyId = OtherId }, checks);
        AssertDenied(PropertyReviewOutcome.StaleVersion, owner, rejected, submission with { ExpectedVersion = 4 }, checks);
        AssertDenied(PropertyReviewOutcome.StateConflict, owner, rejected with { Status = PropertyStatus.Pending }, submission, checks);
        AssertDenied(PropertyReviewOutcome.EvidenceNotReady, owner, rejected, submission, checks with { HasCurrentKyc = false });
        AssertDenied(PropertyReviewOutcome.EvidenceNotReady, owner, rejected, submission, checks with { SubmissionIsComplete = false });
        AssertDenied(PropertyReviewOutcome.EvidenceConflict, owner, rejected, submission, checks with { PropertyId = OtherId });
        AssertDenied(PropertyReviewOutcome.EvidenceConflict, owner, rejected, submission, checks with { EvidenceSnapshotId = EvidenceId });
        AssertDenied(PropertyReviewOutcome.EvidenceConflict, owner, rejected,
            submission with { EvidenceSnapshotId = EvidenceId }, checks with { EvidenceSnapshotId = EvidenceId });
        AssertDenied(PropertyReviewOutcome.InvalidDecision, owner, rejected, submission with
        {
            Location = Location with { Latitude = 90.0000001m }
        }, checks);

        Assert.Null(PropertyReviewPolicy.GetRejectedApplication(owner with { UserId = OtherId }, PropertyId, rejected));
        Assert.Null(PropertyReviewPolicy.GetRejectedApplication(owner, PropertyId, rejected with { IsDeleted = true }));
        Assert.Null(PropertyReviewPolicy.GetRejectedApplication(owner, PropertyId, Rejected(first: false)));

        static void AssertDenied(PropertyReviewOutcome expected, PropertyActor actor, PropertyReviewSnapshot current,
            PropertyResubmission submission, PropertyResubmissionChecks checks)
        {
            Assert.Equal(expected, PropertyReviewPolicy.Resubmit(actor, current, submission, checks, out var updated));
            Assert.Same(current, updated);
        }
    }

    private static PropertyReviewSnapshot Rejected(bool first) => Pending with
    {
        Submission = first ? PropertyReviewSubmission.FirstProperty : PropertyReviewSubmission.AdditionalProperty,
        Status = PropertyStatus.Rejected,
        Resolution = new(AdminId, ReviewedAt, "fixture-rejection", EvidenceId)
    };

    private static void AssertReviewDenied(
        PropertyReviewOutcome expected,
        PropertyReviewActor actor,
        PropertyReviewSnapshot current,
        PropertyReviewDecision decision,
        PropertyReviewEvidence? evidence)
    {
        var outcome = PropertyReviewPolicy.Review(actor, current, decision, evidence, ReviewedAt, out var updated);
        Assert.Equal(expected, outcome);
        Assert.Same(current, updated);
    }
}
