# Từ trả phòng đến tất toán cọc

[Đối soát một phần đang chờ trong bộ thử](sample-payout-attempts.md)

**Web chỉ hiển thị “Đã chuyển” khi có kết quả đối soát thành công cho khoản tương ứng.** Trạng thái hợp đồng `Completed` chỉ cho biết hồ sơ đã hoàn tất.

Các API mẫu chỉ mở trong `Testing` khi bộ thử đăng ký dịch vụ tương ứng trên `TestServer` riêng hoặc Kestrel tại `127.0.0.1` với cổng tạm. Cả hai dùng dữ liệu giả và schema PostgreSQL riêng. Cấu hình mặc định và DEV không mở các API này. Không dùng tiền thật hay chữ ký thật.

Khi có dịch vụ [đề xuất chia cọc mẫu](sample-deposit-proposals.md), chủ được gửi đề xuất qua HTTP. Chủ và khách đang đứng tên được đọc bản mới nhất. Khi bộ thử bật thêm [xác nhận từng bên](sample-deposit-confirmations.md), mỗi bên có thể ghi nhận ý kiến đồng ý cho đúng bản hiện tại. Khi đăng ký thêm `ISampleObjectionStore` bên cạnh hai dịch vụ trên, chủ và khách còn có thể [phản đối bản hiện hành](sample-deposit-objections.md), kể cả khi sổ mẫu đã ghi nhận một phần cọc.

Chỉ cần một bên phản đối, GET `confirmations` vẫn giữ hai cờ xác nhận đã ghi, còn POST `confirmations` của cả hai bên trả 409 `contract_confirmation_unavailable`, kể cả khi phát lại. Phản đối không đổi trạng thái hồ sơ hay cọc. Trước khi đăng ký lệnh cuối, hợp đồng vẫn ở `AwaitingSettlement`, cọc vẫn ở `Held`. Bản mới không kế thừa xác nhận hay phản đối.

## Khoản đã nhận và lệnh đang chờ trong bộ thử

Khi có đủ ba dịch vụ mẫu trên một trong hai máy chủ, [GET trạng thái đề xuất mẫu](sample-proposal-review.md) trả phản hồi, tình trạng hóa đơn và `payoutStatus` cho cùng một bản. Kết quả có 11 trường nền và hai trường tùy chọn độc lập. API bỏ hẳn trường không áp dụng.

- Chưa có chứng từ chi thành công thì `payoutStatus` là `NotStarted` và không có `amounts`. Khi đã đối chiếu chứng từ chi một phần, trạng thái là `PartiallyPaid` và `amounts` cho biết số đã nhận và còn lại của từng bên.
- Khi lệnh mẫu ở trạng thái `Pending` hoặc `Unknown`, `inFlight` cho biết bên nhận, số tiền và trạng thái lệnh. Khoản này vẫn nằm trong số còn phải chi. Không trừ thêm hoặc hiển thị là đã chuyển.

Khi có `inFlight`, cả hai bên vẫn có thể phản đối bản hiện hành. POST đề xuất với `requestId` mới trả 409 `contract_proposal_unavailable` trước khi xét mức tối thiểu, kể cả khi giữ nguyên nội dung. Phát lại đúng yêu cầu đề xuất đã lưu với mã cũ vẫn trả 200 và bản gốc.

Khi một bên phản đối trên bản 4 sau khi đã nhận một phần, GET `review` của cả hai bên trả `responseStatus` là `Disputed`. Trên cùng phiên bản, `payoutStatus` vẫn là `PartiallyPaid`, cả bốn số trong `amounts` giữ nguyên. Các xác nhận cũ chỉ còn giá trị lịch sử. Cả hai bên đều không thể xác nhận lại bản đó.

Chủ chia **tổng cọc gốc**, kể cả phần đã nhận. Khi không có lệnh đang chờ, máy chủ xét mức tối thiểu cho yêu cầu hợp lệ. Nếu phần của một bên thấp hơn số đã nhận, POST trả 409 `contract_proposal_below_minimum`. Phản hồi lỗi trả cả `landlordMinimum` và `tenantMinimum`. Đúng bằng mức tối thiểu là hợp lệ. [Các ca PAY-13](sample-payout-cases.md) mô tả cả luồng đầy đủ. Bộ thử này chưa hỗ trợ phụ lục, rút phản đối hoặc quyết định của tòa.

### Khi nào cọc mẫu đã được chi đủ?

Trong [ca Kestrel trên bản 1](sample-payout-cases.md#tất-toán-bản-1-trên-kestrel-loopback), hai bên xác nhận cùng đề xuất. Bộ thử đối soát nội bộ 3.000.000 đồng cho chủ rồi 5.000.000 đồng cho khách. Trên cùng máy chủ, chủ và khách dùng quyền riêng để GET danh sách thông báo Q15, GET `resolve`, đọc lại đề xuất và GET `review`. Cả hai phải thấy `Paid`, mỗi bên còn nhận 0 đồng. Ca này không gọi `confirm-opened`, nên cả hai thông báo vẫn có `readAt = null`.

Trên `TestServer`, các ca riêng kiểm tra việc đọc lại sau khi khởi động lại máy chủ và các tình huống lỗi khi chi. Với [bản 8](sample-proposal-review.md#tất-toán-bản-8), bộ thử trong `Testing` dùng một chủ, một khách, chứng từ thu cọc gốc và sổ chi mẫu trong schema riêng. Cả hai bên đều đọc được GET `review`. Trạng thái cọc trong bảng là dữ liệu kiểm tra nội bộ.

| Mốc | Hợp đồng | Cọc | `payoutStatus` | Khoản còn phải chi |
|---|---|---|---|---|
| Chủ đã nhận đủ, chưa ghi lệnh cuối | `AwaitingSettlement` | `Held` | `PartiallyPaid` | Khách còn 3.500.000 đồng |
| Đã ghi lệnh cuối cho khách | `Completed` | `Held` | `PartiallyPaid` | Vẫn còn 3.500.000 đồng trong `inFlight` ở trạng thái `Pending` |
| Đối soát thành công, đủ toàn bộ cọc | `Completed` | `Settled` | `Paid` | Hai số còn lại trong `amounts` đều bằng 0, không có `inFlight` |

Với `sampleOnly = true`, chỉ hiển thị kết quả mô phỏng. Khi đã chi đủ, không tạo lệnh 0 đồng. Các yêu cầu mới để lập đề xuất, xác nhận hoặc phản đối đều bị từ chối.

### Giới hạn của dịch vụ mẫu

Ca Kestrel không đăng ký `ISampleInvoiceDisputes`. Trên `TestServer` có đăng ký thêm dịch vụ này, khách đứng tên được [mở tranh chấp hóa đơn mẫu](sample-invoice-disputes.md). Admin có quyền chỉ xem danh sách. Khi đủ mọi kỳ, kể cả kỳ cuối, GET `review` ưu tiên `invoiceStatus` theo thứ tự `Disputed`, `Editing`, `Outstanding`, `Clear`. Tranh chấp đang mở chỉ chặn lệnh chi mới và lần thử lại của hợp đồng liên quan. Bộ thử vẫn tra cứu được lệnh đã ghi.

HTTP mẫu không cho tạo chứng từ, ghi lệnh, duyệt chi, tra cứu kết quả lệnh hay xử lý qua Admin. Bộ thử không giải ngân thật. Web chưa thể hiển thị kết quả chuyển tiền từ API hợp đồng.

## Web đọc được gì khi trả phòng?

Theo [hướng dẫn trả phòng mẫu](sample-return.md), chủ đang quản lý đọc `GET /api/landlord/contracts/{id:guid}`, khách đang đứng tên đọc `GET /api/contracts/{id:guid}`. Dùng `status` và `returnedAt` ở chi tiết. Với khách cũ (`Former`), luôn ẩn giờ trả phòng. Giá trị `null` ở đây bảo vệ dữ liệu sau chuyển giao.

1. Từ 00:00 ngày kết thúc hiện hành theo giờ Việt Nam, hồ sơ chuyển sang `AwaitingHandover` (Chờ bàn giao). Phòng vẫn được giữ.
2. Chỉ trong bộ thử `Testing` đăng ký dịch vụ mẫu, chủ có thể ghi nhận trả phòng bằng `POST /api/landlord/contracts/{id:guid}/sample-return` với bằng chứng giả. Sau khi tải lại, nếu có `returnedAt`, hiển thị “Đã nhận lại phòng” cùng trạng thái hồ sơ. Thao tác này chưa phát hành hóa đơn, gửi đề xuất hay trả cọc.
3. Theo [mục 6](../business-flow.md#bàn-giao-và-hoàn-tất-hợp-đồng), chủ phát hành hóa đơn cuối và gửi phương án chia cọc kèm căn cứ khấu trừ. Trong bộ thử, chủ chỉ gửi được đề xuất khi đã ghi nhận trả phòng và phát hành đủ hóa đơn, kể cả kỳ cuối. Khi đề xuất đầu tiên được lưu, hồ sơ chuyển sang `AwaitingSettlement` (Chờ tất toán), hợp đồng ngừng giữ phòng và cọc vẫn ở `Held`. Không thêm nút hoàn tất bàn giao riêng. Hệ thống xét lại khả dụng của phòng theo các lượt thuê khác. Web xem trạng thái phòng riêng.

## Hai tiến độ trong mô phỏng nội bộ

[ContractHandoverService](../../src/Tronee.Api/Features/Contracts/ContractHandover.cs) cho phép chủ lập đề xuất sau khi nhận lại phòng, kể cả khi còn nợ hóa đơn. Tổng phân bổ phải khớp số cọc đang giữ và số dự kiến. Mỗi người nhận có một phần dương, tổng khấu trừ có căn cứ bằng phần của chủ. Thay phân bổ, căn cứ khấu trừ hoặc tập người cần duyệt tạo đề xuất mới, cần đủ xác nhận mới.

Bảng dưới dùng tên nội bộ `ContractStatus` và `SettlementStage`. Các dòng mô tả những tình huống thường gặp, không phải trường JSON bổ sung cho Web.

| Tình huống | Hồ sơ | Cọc |
|---|---|---|
| Đã nhận phòng, còn cọc, chưa có đề xuất | `AwaitingHandover` | `Preparing` |
| Đã có đề xuất, thiếu hóa đơn cuối hợp lệ | `AwaitingHandover` | `WaitingForInvoices` |
| Đủ hóa đơn cuối và đề xuất, còn nợ hoặc tranh chấp hóa đơn | `AwaitingSettlement` | `WaitingForInvoices` |
| Hóa đơn đã xong, chờ đủ xác nhận hợp lệ | `AwaitingSettlement` | `Confirming` |
| Phản đối đề xuất trước khi chi, đã đủ hóa đơn cuối | `AwaitingSettlement` | `Disputed` |
| Đủ xác nhận và khớp cọc, chưa bắt đầu chi | `AwaitingSettlement` | `Approved` |
| Bắt đầu chi mô phỏng | `Completed` | `Processing` |
| Chủ hoặc khách phản đối trong lúc xử lý (PAY-27) | `Completed` | `Disputed` |
| Đã xác minh đủ mọi phần của lệnh | `Completed` | `Completed` |

Trước khi chi, dịch vụ kiểm lại hóa đơn, số cọc và người cần xác nhận. Tất cả hóa đơn còn hiệu lực của hợp đồng, kể cả kỳ trước, phải đã trả hoặc không cần thanh toán. Bỏ qua hóa đơn đã hủy nhưng phải phát hành lại hóa đơn cuối nếu đã hủy bản đó. Nợ của khách cũ có thể làm chậm trả cọc cho khách mới. Không tiết lộ chi tiết hóa đơn của khách cũ.

Nếu cả số cọc dự kiến và số thực giữ đều được xác nhận bằng 0, sau khi nhận phòng và đủ điều kiện hóa đơn, mô phỏng có thể hoàn tất cả hai tiến độ mà không lập lệnh. Hiển thị “Không cần chi” khi có căn cứ này.

## Quy tắc cần triển khai cho Web và đối soát

Theo [mục 8](../business-flow.md#giữ-và-tất-toán-cọc) và D57-190 ngày 29/12/2026, các yêu cầu dưới đây là tiêu chí nghiệp vụ cho luồng đầy đủ. Mô phỏng chưa cung cấp quy trình Admin hay kết nối chi thật.

- **PAY-13.** Chỉ Admin có quyền mới được duyệt chi riêng phần không tranh chấp sau khi hai bên cùng xác nhận việc chi riêng, người nhận và số tiền. Kiểm lại mọi hóa đơn còn hiệu lực trước khi chi. Giữ phần tranh chấp. Khách có thể phản đối hóa đơn của mình kèm lý do để Admin xem xét.
- **Đề xuất sau khi đã chi riêng.** Hiển thị tổng quyền hưởng từng bên, số đã nhận, số còn phải chi, phần tranh chấp và lệnh chưa rõ kết quả. Trừ mỗi chứng từ đúng một lần, kể cả khoản hoàn theo phụ lục và khoản đã chi cho chủ. Ví dụ khách được hưởng 3 triệu đồng, đã nhận 1 triệu thì còn 2 triệu. Nếu ấn định dưới 1 triệu, từ chối ngay khi lập và báo mức tối thiểu của khách là 1 triệu. Không tự thu hồi hoặc bù trừ.
- **Căn cứ xác nhận.** Lưu từng phiên bản. Khi đổi nội dung, các bên xác nhận lại trừ phần đã có bản án hoặc quyết định có hiệu lực của cơ quan có thẩm quyền. Chỉ chuyển ngoại lệ dưới mức đã nhận cho Admin khi có căn cứ đó. Admin không tự chia cọc. Đã chi đủ và đủ điều kiện thì đóng hồ sơ, không lập lệnh 0 đồng.
- **PAY-27.** Ghi thời điểm và lý do phản đối, giữ lịch sử khi rút. Dừng lệnh mới liên quan và tra cứu lệnh cũ trước. Không tự đảo, gửi lại hoặc chi trùng phần đã dành cho lệnh chưa rõ kết quả. Chỉ ghi nhận phần đã xác minh thành công. Nếu thất bại hoặc chưa rõ, phần chưa chi vẫn chưa tất toán. Chỉ xem xét thử lại khi đã xác minh thất bại và đủ điều kiện chi.

## Kiểm tra trong bộ thử cô lập

Lọc [HandoverApprovalTests](../../tests/Tronee.UnitTests/Contracts/HandoverApprovalTests.cs) bằng `--filter FullyQualifiedName~HandoverApprovalTests`. Kiểm tra thay đề xuất cần xác nhận lại, hóa đơn hoặc phản đối chặn chi, gọi lặp không phát thêm lệnh và chứng từ thiếu hoặc sai không đóng cọc.

Với PAY-27, thử riêng chủ và khách phản đối sau khi bắt đầu chi. Hồ sơ phải giữ `Completed`, cọc giữ `Disputed` khi chưa xác minh đủ. Gọi lại thao tác bắt đầu chi không phát thêm lệnh. Chỉ sau khi xác minh đủ các khoản của lệnh gốc, cọc mới chuyển sang `Completed`. Ca này chỉ kiểm mô phỏng nội bộ.

Kiểm [từng khoản chi mẫu](../../tests/Tronee.UnitTests/Payments/PayoutDisputeTests.cs) bằng `--filter FullyQualifiedName~PayoutDisputeTests`. Khi có phản đối, ngừng tạo lệnh mới và giữ dữ liệu để đối soát lệnh đã gửi. Một khoản thành công không đủ để hiển thị toàn bộ đề xuất đã tất toán. Các kiểm thử đơn vị này chỉ giữ dữ liệu trong bộ nhớ.

Trong mô phỏng nội bộ kết hợp sổ chi trong bộ nhớ với bàn giao, chủ và khách đang đứng tên có thể phản đối khi lệnh đang xử lý. Mỗi bên phải nêu lý do. Hệ thống giữ thời điểm và lý do ban đầu khi nhận lại cùng yêu cầu. Mỗi lần ghi lệnh cần đọc đề xuất hiện hành dưới khóa hợp đồng. Để xác nhận đủ tiền, từng phần của chứng từ phải khớp mã phần chi, mã lần thử thành công, người nhận và số tiền trong sổ mẫu. Chưa hỗ trợ rút phản đối, khôi phục sổ sau khi khởi động lại hay tự động tra cứu nhà cung cấp.

Sau khi ghi lệnh đầu tiên, đề xuất mẫu chỉ nhận các lệnh tiếp theo từ cùng sổ. Mở một sổ trống khác cho đề xuất đang xử lý sẽ bị chặn. Đối soát vẫn phải dùng sổ ban đầu. Khi lưu bền cần bảo toàn liên kết này cùng định danh giao dịch qua từng lần khởi động.
