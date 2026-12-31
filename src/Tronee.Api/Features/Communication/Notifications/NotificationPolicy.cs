namespace Tronee.Api.Features.Communication.Notifications;

internal sealed record NotificationPolicy(
    NotificationContext Context, string TargetType, string Title, string Body, bool Email)
{
    internal static readonly (string Title, string Body) RentalWithdrawnText =
        ("Khách đã rút yêu cầu thuê đã được chấp nhận", "Kỳ thuê đã được nhả. Mở Tronee để xem yêu cầu.");
    // A transfer can still be unresolved when the check window ends (RENT-11), so this never says that the tenant did not pay.
    internal static readonly (string Title, string Body) RentalDepositExpiredText =
        ("Yêu cầu thuê đã hết hạn thanh toán tiền cọc", "Tronee chưa xác nhận được khoản cọc đúng hạn nên kỳ thuê đã được nhả. Mở Tronee để xem yêu cầu.");

    internal static NotificationPolicy For(NotificationKind kind) => kind switch
    {
        NotificationKind.EarlyEndProposed => new(NotificationContext.Contract, "early-end",
            "Có đề nghị kết thúc hợp đồng sớm", "Mở Tronee để xem đề nghị.", false),
        NotificationKind.EarlyEndConfirmed => new(NotificationContext.Contract, "early-end",
            "Đề nghị kết thúc sớm đang chờ bạn", "Mở Tronee để xem xét và phản hồi.", false),
        NotificationKind.EarlyEndAgreed => new(NotificationContext.Contract, "early-end",
            "Hai bên đã xác nhận kết thúc sớm", "Mở Tronee để xem thỏa thuận.", false),
        NotificationKind.EarlyEndDeclined => new(NotificationContext.Contract, "early-end",
            "Đề nghị kết thúc sớm đã bị từ chối", "Mở Tronee để xem kết quả.", false),
        NotificationKind.ContractReady => new(NotificationContext.Contract, "contract",
            "Hợp đồng đã sẵn sàng ký", "Mở Tronee để xem hạn ký và thực hiện ký.", true),
        NotificationKind.ContractSigningRecovered => new(NotificationContext.Contract, "contract",
            "Phiên ký hợp đồng đã được khôi phục", "Hạn ký chung mới là", false),
        NotificationKind.AppendixReady => new(NotificationContext.Appendix, "appendix",
            "Phụ lục đã sẵn sàng ký", "Mở Tronee để xem phụ lục cần ký.", true),
        NotificationKind.LandlordApproved => new(NotificationContext.LandlordRegistration, "landlord-registration",
            "Hồ sơ chủ trọ đã được duyệt", "Mở kết quả đăng ký rồi chọn Chuyển sang Chủ trọ.", true),
        NotificationKind.LandlordRejected => new(NotificationContext.LandlordRegistration, "landlord-registration",
            "Hồ sơ chủ trọ chưa được duyệt", "Mở Đăng ký chủ trọ để xem lý do và cập nhật hồ sơ.", true),
        NotificationKind.PropertyReview => new(NotificationContext.Property, "property",
            "Có kết quả duyệt tài sản", "Mở Tronee để xem kết quả.", false),
        NotificationKind.RentalRequested => new(NotificationContext.RentalRequest, "rental-request",
            "Có yêu cầu thuê mới", "Mở Tronee để xem yêu cầu thuê.", false),
        NotificationKind.RentalResult => new(NotificationContext.RentalRequest, "rental-request",
            "Có kết quả xử lý yêu cầu thuê", "Mở Tronee để xem kết quả.", false),
        NotificationKind.DepositDue => new(NotificationContext.Deposit, "deposit",
            "Có hạn thanh toán tiền cọc cần lưu ý", "Mở Tronee để xem thời hạn.", false),
        NotificationKind.DepositReconciled => new(NotificationContext.Deposit, "deposit",
            "Có kết quả đối soát cọc", "Mở Tronee để xem kết quả.", false),
        NotificationKind.InvoiceIssued => new(NotificationContext.Invoice, "invoice",
            "Có hóa đơn mới", "Mở Tronee để xem hóa đơn.", false),
        NotificationKind.InvoiceCancelled => new(NotificationContext.Invoice, "invoice",
            "Một hóa đơn đã bị hủy", "Mở Tronee để xem thông tin hóa đơn.", false),
        NotificationKind.PaymentResult => new(NotificationContext.Payment, "invoice",
            "Có kết quả thanh toán", "Mở Tronee để xem kết quả.", false),
        NotificationKind.HandoverChanged => new(NotificationContext.Handover, "handover",
            "Tiến độ bàn giao đã thay đổi", "Mở Tronee để xem bước tiếp theo.", false),
        NotificationKind.DepositProposed => new(NotificationContext.Deposit, "deposit",
            "Có đề xuất xử lý cọc", "Mở Tronee để xem đề xuất.", false),
        NotificationKind.DepositObjected => new(NotificationContext.Deposit, "deposit",
            "Có phản đối đề xuất chia cọc", "Mở Tronee để xem tình trạng đề xuất.", false),
        NotificationKind.DepositSettled => new(NotificationContext.Deposit, "deposit",
            "Có kết quả xử lý cọc", "Mở Tronee để xem kết quả hoàn hoặc chuyển cọc.", false),
        NotificationKind.OccupantInvited => new(NotificationContext.Occupancy, "occupancy-invitation",
            "Có lời mời liên kết cư trú", "Mở Tronee để xem lời mời.", false),
        NotificationKind.OccupantChanged => new(NotificationContext.Occupancy, "occupancy",
            "Thông tin cư trú của bạn đã thay đổi", "Mở Tronee để xem thay đổi.", false),
        NotificationKind.ViewingChanged => new(NotificationContext.Viewing, "viewing",
            "Lịch xem đã thay đổi", "Mở Tronee để xem cập nhật.", false),
        NotificationKind.SupportStatusChanged => new(NotificationContext.Support, "support-case",
            "Trạng thái hồ sơ hỗ trợ đã thay đổi", "Mở Trung tâm hỗ trợ để xem cập nhật.", false),
        NotificationKind.ContractAttention => new(NotificationContext.Contract, "contract",
            "Trạng thái ký hợp đồng đã thay đổi", "Mở Tronee để theo dõi tiến độ.", false),
        NotificationKind.ContractCompleted => new(NotificationContext.Contract, "contract",
            "Hợp đồng đã được ký", "Mở Tronee để xem hợp đồng.", false),
        NotificationKind.ContractSigningExpired => new(NotificationContext.Contract, "contract",
            "Phiên ký hợp đồng đã hết hạn", "Mở Tronee để xem trạng thái.", false),
        NotificationKind.AppendixApplied => new(NotificationContext.Appendix, "appendix",
            "Phụ lục hợp đồng đã có hiệu lực", "Mở Tronee để xem phụ lục.", false),
        NotificationKind.DepositProcessing => new(NotificationContext.Deposit, "deposit",
            "Hệ thống đang xử lý tất toán cọc", "Mở Tronee để theo dõi tiến độ.", false),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static void RequireUnmappedProducer(NotificationKind kind)
    {
        if (kind is not (NotificationKind.LandlordApproved or NotificationKind.LandlordRejected or
            NotificationKind.PropertyReview or NotificationKind.DepositProposed or NotificationKind.DepositSettled or
            NotificationKind.OccupantInvited or NotificationKind.OccupantChanged or NotificationKind.SupportStatusChanged))
        {
            throw new ArgumentException("Use the existing producer contract for this notification.", nameof(kind));
        }
    }

    internal static bool Includes(NotificationKind kind, NotificationPartyRole role) => kind switch
    {
        NotificationKind.LandlordApproved or NotificationKind.LandlordRejected => role is NotificationPartyRole.Applicant,
        NotificationKind.PropertyReview => role is NotificationPartyRole.Landlord,
        NotificationKind.DepositProposed or NotificationKind.DepositSettled =>
            role is NotificationPartyRole.DepositObligor or NotificationPartyRole.DepositBeneficiary,
        NotificationKind.OccupantInvited => role is NotificationPartyRole.InvitedOccupant,
        NotificationKind.OccupantChanged => role is NotificationPartyRole.AffectedOccupant,
        NotificationKind.SupportStatusChanged => role is NotificationPartyRole.SupportRequester,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static NotificationWorkspace Workspace(NotificationKind kind, IEnumerable<NotificationParty> parties) =>
        kind switch
        {
            NotificationKind.LandlordApproved or NotificationKind.LandlordRejected => NotificationWorkspace.Tenant,
            NotificationKind.PropertyReview => NotificationWorkspace.Landlord,
            _ => WorkspaceFromParties(parties)
        };

    private static NotificationWorkspace WorkspaceFromParties(IEnumerable<NotificationParty> parties)
    {
        var workspaces = parties.Select(party => party.Workspace).Distinct().ToArray();
        // A source with multiple relationships must select its business workspace before publication.
        return workspaces.Length == 1 ? workspaces[0]
            : throw new ArgumentException("The source must identify one workspace for each recipient.", nameof(parties));
    }
}
