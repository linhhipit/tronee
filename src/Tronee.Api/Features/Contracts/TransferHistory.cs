namespace Tronee.Api.Features.Contracts;

public sealed partial class RentalContract
{
    // A corrupt signing session is not evidence that the invitation expired.
    private bool ValidTransferProgress(ContractAppendix appendix)
    {
        if (appendix.Changes.Transfer is null)
            return appendix.Status != AppendixStatus.Expired;
        if (appendix.Status is not (AppendixStatus.PendingSignatures or AppendixStatus.AwaitingDocument or AppendixStatus.Expired))
            return true;

        var signatures = appendix.Signatures;
        return appendix.CreatedBy == Source.LandlordUserId && appendix.Id != Guid.Empty &&
            appendix.Signing is { } session && session.SessionId != Guid.Empty && session.Original.IsValid() &&
            session.OpenedAt >= appendix.CreatedAt && LocalDate(session.OpenedAt) <= appendix.EffectiveDate &&
            appendix.FinalDocument is null && appendix.RequiredSigners.All(x => x.UserId != Guid.Empty) &&
            appendix.RequiredSigners.Select(x => x.UserId).Distinct().Count() == 3 &&
            (appendix.Status == AppendixStatus.AwaitingDocument ? signatures.Count == 3 : signatures.Count < 3) &&
            signatures.DistinctBy(x => x.Party).Count() == signatures.Count &&
            signatures.All(x => appendix.PartyFor(x.SignerUserId) == x.Party &&
                x.SignedAt >= session.OpenedAt && LocalDate(x.SignedAt) <= appendix.EffectiveDate);
    }
}
