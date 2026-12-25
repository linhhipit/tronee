using System.Security.Cryptography;

namespace Tronee.Api.Features.Communication.Support;

internal enum SupportCaseStatus { Received, InProgress, AwaitingRequester, Closed }

/// <summary>What a case can be about. A new kind needs its own check of the requester's right in <see cref="SupportContexts"/>.</summary>
internal enum SupportContextType { Kyc, Contract, RentalRequest }

internal static class SupportRules
{
    /// <summary>The requester sees this name for everybody who answers. The history and the audit keep the real account.</summary>
    public const string StaffName = "Hỗ trợ Tronee";
    public const int PageSize = 20;

    // Without letters and digits that look alike. A random number does not show how many cases there are.
    private const string CaseNumberCharacters = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

    public static string NewCaseNumber() => $"HT-{RandomNumberGenerator.GetString(CaseNumberCharacters, 10)}";

    /// <summary>Only an Admin moves a case. A closed case stays closed.</summary>
    public static bool CanMove(SupportCaseStatus from, SupportCaseStatus to) => (from, to) is
        (SupportCaseStatus.Received, SupportCaseStatus.InProgress) or
        (SupportCaseStatus.InProgress, SupportCaseStatus.AwaitingRequester or SupportCaseStatus.Closed) or
        (SupportCaseStatus.AwaitingRequester, SupportCaseStatus.InProgress or SupportCaseStatus.Closed);

    /// <summary>A closed case is read-only for both sides.</summary>
    public static bool AcceptsMessages(SupportCaseStatus status) => status != SupportCaseStatus.Closed;
}
