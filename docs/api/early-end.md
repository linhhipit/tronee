# Q16 | Thỏa thuận kết thúc hợp đồng sớm

**Phạm vi hiện tại.** [Quy tắc Q16](../business-flow.md) đã được triển khai trong môi trường kiểm thử cô lập. PostgreSQL lưu lịch sử đề nghị và ngày kết thúc hợp đồng để dịch vụ nội bộ đọc lại. Dịch vụ chỉ dùng với dữ liệu mẫu. Chưa đăng ký route HTTP cho Q16, Web chưa thể gọi. Hợp đồng API bên dưới vẫn là dự thảo, chưa nghiệm thu.

## Điều kiện và quyền trong miền hợp đồng

- **Hợp đồng gốc.** Khi lập đề nghị, xác nhận hoặc khôi phục lịch sử Q16, phiên ký phải hoàn tất và có tài liệu cuối. Phải có đúng hai chữ ký, một của chủ và một của người thuê gốc, đúng vai trò và mã tài khoản. Mỗi chữ ký phải nằm trong một cửa sổ ký hợp lệ, kể cả đúng lúc mở và đúng hạn chót. Đề nghị có thể lập từ lúc ký đủ, kể cả sau hạn ký nếu các chữ ký hợp lệ.
- **Điều khoản hiện hành.** Khi lập và xác nhận, hợp đồng phải đang hoạt động, chưa bàn giao trả phòng và không có phụ lục ở trạng thái `Draft`, `PendingSignatures`, `AwaitingDocument`, `Signed` hoặc `Conflict`. Với từng phụ lục đã áp dụng, thời điểm lập đề nghị phải từ mốc muộn hơn giữa 00:00 ngày hiệu lực tại Việt Nam (UTC+7) và thời điểm ký đủ. Nếu có người ở cùng đã xác nhận vào ở từ ngày kết thúc mới trở đi, hệ thống chặn cả việc lập lẫn xác nhận đề nghị.
- **Hai bên hiện tại.** Chủ hoặc người thuê chính hiện tại được lập đề nghị. Chỉ hai bên hiện tại mới được đọc và quyết định trên đề nghị ghi đúng hai bên đó. Khi áp dụng phụ lục, đề nghị đang chờ chuyển sang `Superseded`. Sau chuyển giao, người thuê cũ mất quyền, người thuê mới không được đọc hoặc quyết định trên đề nghị cũ. Chủ và người thuê mới có thể lập đề nghị khác từ khi phụ lục chuyển giao đã áp dụng và đủ các điều kiện trên. Khi kiểm chữ ký hợp đồng gốc, hệ thống vẫn đối chiếu với người thuê gốc.

Ví dụ trong test chuyển giao giữ toàn bộ cọc và không chuyển nợ, phụ lục đã ký đủ trước ngày 01/02/2027. Người thuê mới có thể lập đề nghị ngay khi phụ lục được áp dụng lúc 00:00 ngày 01/02/2027 giờ Việt Nam (17:00 UTC ngày 31/01/2027). Lịch sử ghi đề nghị sớm hơn mốc đó bị từ chối khi khôi phục.

## Trình tự quyết định

1. Đề nghị mới có trạng thái `Pending`. Việc lập đề nghị không tính là xác nhận. Mỗi bên tự xác nhận cùng mã, ngày kết thúc, phương án thanh toán và xử lý cọc. Điều khoản và số phụ lục đã áp dụng phải giữ nguyên.
2. Quyết định mới không được sớm hơn lúc lập hoặc lần xác nhận đã ghi nhận. Hai bên có thể xác nhận cùng thời điểm, nhưng cả hai lần xác nhận phải trước 00:00 ngày kết thúc mới theo giờ Việt Nam. Xác nhận lặp của cùng một bên không tính thêm lần. Chỉ khi đủ hai xác nhận, đề nghị chuyển sang `Agreed` và ngày kết thúc mới được áp dụng.
3. Khi còn `Pending`, một trong hai bên có thể từ chối, kể cả sau một xác nhận. `Declined` giữ nguyên ngày kết thúc. Có thể lập đề nghị thay thế với mã mới ngay đúng thời điểm từ chối. Hai đề nghị không được chồng thời gian.

Việc lập và xác nhận không chuyển tiền. Theo Q16, yêu cầu đơn phương hoặc tranh chấp giữ mốc cũ và chuyển cho vận hành xử lý.

## Lưu bền nội bộ trong PostgreSQL

Mỗi đề nghị có một dòng trong `ContractEarlyEnds`, khóa chính gồm `RentalContractId` và `ProposalId`. Dòng này lưu người lập, hai bên, điều khoản tại lúc lập, `AppliedCount`, ngày đề xuất và nguyên văn hai phương án xử lý tiền. Hệ thống suy ra trạng thái từ các quyết định trên dòng đó. Mỗi hợp đồng có tối đa một đề nghị chưa bị từ chối hoặc thay thế, kể cả khi đã `Agreed`.

| Thao tác | Ghi vào `ContractEarlyEnds` | Ghi vào `RentalContracts` |
|---|---|---|
| Lập đề nghị | Thêm dòng `Pending` với `ProposedAt`, cả hai mốc xác nhận còn trống | Không ghi |
| Bên đầu tiên xác nhận | Chỉ ghi mốc của chính bên đó, `LandlordConfirmedAt` hoặc `TenantConfirmedAt`, cùng phần dư tick tương ứng | Không ghi |
| Bên còn lại xác nhận | Chỉ bổ sung mốc và phần dư của bên còn lại, giữ nguyên lần đầu | Cùng giao dịch, chỉ cập nhật `EndDate` và `UpdatedAt` khi chuyển từ `Pending` sang `Agreed` |

Xác nhận không sửa nội dung đề nghị, người lập, hai bên hay mã phụ lục thay thế. Từ chối ghi `DeclinedBy`, `DeclinedAt` và phần dư. Khi áp dụng phụ lục thay thế đề nghị đang chờ, hệ thống ghi `SupersededByAppendixId`. Không xóa lịch sử hoặc sửa quyết định đã chốt. Các ngày dự kiến trên yêu cầu thuê gốc không đổi.

**Độ chính xác thời gian.** Với thời điểm lập, từng lần xác nhận và thời điểm từ chối, hệ thống lưu mốc UTC đến microgiây nguyên và phần dư từ 0 đến 9 tick trong cột tương ứng có hậu tố `Ticks` (1 tick bằng 100 ns). Mốc tùy chọn và phần dư phải cùng có giá trị hoặc cùng trống. PostgreSQL so sánh cả cặp khi kiểm tra thứ tự, còn khi đọc, hệ thống cộng lại phần dư. Đề nghị thay thế sớm hơn lúc từ chối một tick vẫn bị chặn dù cùng microgiây. Đúng tick từ chối thì được phép lập lại.

PostgreSQL chỉ lưu thời điểm tạo phụ lục và bản ghi cư trú của người ở cùng đến microgiây, không lưu phần dư tick. Khi khôi phục, hệ thống vẫn so sánh các mốc Q16 với nhau đến từng tick.

**Ghi đồng thời và thử lại.** Giao dịch khóa đối tượng thuê rồi khóa yêu cầu thuê trước khi đọc hợp đồng. Hai xác nhận đồng thời được xử lý lần lượt và chỉ rút ngắn kỳ một lần. Lặp đúng đề nghị của cùng người lập hoặc xác nhận đã ghi khi còn `Pending` hay đã `Agreed` trả lại kết quả hiện có, giữ nguyên các mốc và phiên bản dòng.

**Chặn dữ liệu lệch.** Hạn ký lưu trên hợp đồng phải khớp với phiên ký khi đọc và ghi Q16. Trước khi rút ngắn kỳ, ngày cũ phải khớp với điều khoản lúc lập, ngày mới phải sớm hơn và không được kèm thay đổi khác trên hợp đồng, phiên ký hay chữ ký. Mỗi lệnh cập nhật phải khớp đúng một dòng với dữ liệu đã đọc, kể cả phần dư thời gian trên đề nghị. Nếu dữ liệu lệch, hệ thống dừng thao tác. Nếu giao dịch xác nhận cuối thất bại khi commit, cả lần xác nhận cuối lẫn thay đổi ngày đều được hoàn tác. Lần xác nhận đầu và ngày cũ vẫn còn để hai bên có thể thử lại.

## Kiểm tra kỳ đã phát hành

Khi lập đề nghị mới và trước **từng xác nhận mới** trên đề nghị `Pending`, dịch vụ Q16 kiểm tra hóa đơn trong cùng giao dịch, dưới cùng khóa đối tượng thuê và yêu cầu thuê như khi phát hành. Gọi `D` là ngày kết thúc đề xuất. [Truy vấn nội bộ](../../src/Tronee.Api/Features/Billing/Persistence/EarlyEndInvoices.cs) chỉ xét hóa đơn của cùng hợp đồng, bỏ qua `Cancelled`. Chỉ cần một trong hai điều kiện sau để chặn thao tác hợp lệ về mặt ngày và nội dung với kết quả nội bộ `Conflict`.

- Hóa đơn có `BillingMonth >= D`, kể cả khi không có dòng nào.
- Có ít nhất một dòng cùng `InvoiceId` và cùng `Revision` với bản hiện hành của hóa đơn có `PeriodStart >= D` hoặc `PeriodEnd > D`. Dòng của bản cũ không tham gia. Dòng bắt đầu trước `D` và kết thúc đúng `D` vẫn nằm trọn trong thời gian thuê.

Hai ca kiểm thử sau phát hành hóa đơn tháng 04/2027 qua HTTP rồi lùi đồng hồ riêng của fixture để ngày đề xuất vẫn ở tương lai. Các thao tác Q16 gọi dịch vụ nội bộ.

- [Khi lập đề nghị](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.EarlyEndOverlap.cs), kỳ từ 01/04 đến trước 01/05 chặn ngày 25/04. Hệ thống không lưu đề nghị, giữ nguyên hợp đồng, hóa đơn, phiên bản, các dòng và thông báo. Dùng lại mã chưa lưu với ngày 15/05 thì lập được đề nghị `Pending`.
- [Khi phát hành giữa hai xác nhận](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.EarlyEndConfirmBoundary.cs), chủ đã xác nhận ngày kết thúc 25/04. Xác nhận mới của người thuê bị chặn, đề nghị vẫn `Pending` và hợp đồng vẫn kết thúc ngày 01/06. Chủ xác nhận lại nhận `Found` với mốc cũ. Người thuê vẫn có thể từ chối để chuyển sang `Declined`. Dịch vụ không kiểm lại kỳ khi lặp đúng đề nghị đã lưu, lặp xác nhận đã ghi hoặc từ chối.

## Kỳ hóa đơn sau quyết định Q16

Trong fixture không có phụ lục đã áp dụng, `Pending` (kể cả khi một bên đã xác nhận) và `Declined` giữ nguyên lịch tính tiền và nhắc phát hành. Chỉ `Agreed` có lịch sử hợp lệ mới rút ngắn kỳ. Ngày kết thúc mới phải khớp với hợp đồng và là thay đổi duy nhất so với điều khoản gốc. Người thuê đứng tên hóa đơn và giá thuê vẫn giữ nguyên.

Ví dụ, hai bên đổi ngày kết thúc từ 01/06/2027 sang 15/04/2027. Kỳ cuối tính đến hết 14/04. Từ 00:00 ngày 15/04 (UTC+7), chủ hiện tại thấy việc phát hành nếu kỳ này chưa có hóa đơn còn hiệu lực. Hai xác nhận không tự phát hành hóa đơn. Xem [ví dụ xem trước, phát hành và sửa hóa đơn](invoices.md#kỳ-cuối-theo-thỏa-thuận-q16).

## Lịch thuê tiếp theo và cọc mẫu (HAND-04)

**Trước ngày kết thúc mới.** Khi đề nghị còn `Pending`, kể cả đã có một xác nhận, lịch cũ vẫn giữ chỗ. Sau `Agreed`, hệ thống xét lịch theo `EndDate` của hợp đồng đã ký đủ. `DesiredStartDate` và `ExpectedEndDate` trên yêu cầu thuê gốc không đổi. Ví dụ, nếu hạn mới là 15/04, lượt bắt đầu ngày 14/04 vẫn chồng lịch, còn lượt bắt đầu ngày 15/04 có thể gửi và được chấp nhận trước ngày đó nếu đủ điều kiện.

**Từ 00:00 ngày 15/04 giờ Việt Nam (UTC+7).** Nếu bên trước chưa bàn giao, phòng vẫn là `Occupied`. Hệ thống chặn gửi mới và chấp nhận lượt bắt đầu hôm nay, kể cả khi đã ghi `ReturnedAt` nhưng hợp đồng còn `AwaitingHandover`. Chủ nhận `409 rental_period_unavailable` khi chấp nhận, yêu cầu vẫn `Pending`. Lượt bắt đầu ngày mai vẫn có thể gửi nếu không chồng lịch. Khi hợp đồng trước chuyển sang `AwaitingSettlement`, hệ thống gỡ chặn bàn giao, vẫn kiểm tra quyền, lịch khác, ngày bắt đầu, sức chứa và dữ liệu hợp đồng.

**API Web hiện có.** Q16 vẫn là dịch vụ nội bộ. Người thuê có quyền Tenant và KYC hợp lệ gửi `POST /api/rental-requests`. Chủ có quyền Landlord chấp nhận qua `POST /api/landlord/rental-requests/{id}/accept`. Người gửi đọc [khoản cọc của lượt mới](rental-deposit.md) qua `GET /api/rental-requests/{id}/deposit`.

**Mở cọc và gọi lại.** Chỉ trong `Testing` có cấu hình quỹ mẫu, chính người gửi có quyền Tenant mới dùng `POST /api/rental-requests/{id}/deposit/sample-checkout`. Với lượt đã `Accepted`, cọc `PendingPayment`, hệ thống kiểm tra bàn giao sau khi lấy khóa tài khoản. Nếu chờ qua nửa đêm đến ngày nhận phòng mà bên trước chưa bàn giao, cả mở mới và gọi lại đều bị chặn (`409 rental_sample_checkout_unavailable`). Hai trạng thái vẫn giữ nguyên. Sau khi gỡ chặn, nếu còn hạn, quỹ mẫu hợp lệ, đủ dữ liệu hợp đồng và không có tín hiệu giao dịch cản trở, có thể mở mới hoặc nhận lại đúng mã và giờ tạo của yêu cầu thanh toán đã có. Thao tác này không thu tiền.

## API dự kiến cho Web

Các route, mã HTTP, mã lỗi và ví dụ JSON sau đây chỉ mô tả hợp đồng dự kiến.

| Route dự kiến | Quyền | Dữ liệu | Kết quả |
|---|---|---|---|
| POST /api/contracts/{id}/early-ends | Một trong hai bên | JSON bên dưới, mã UUID mới | 201 Pending, trùng đúng yêu cầu 200 |
| GET /api/contracts/{id}/early-ends/{proposalId} | Một trong hai bên | Không body | 200 trả nội dung, trạng thái, thời điểm hai bên xác nhận |
| POST /api/contracts/{id}/early-ends/{proposalId}/confirm | Từng bên tự xác nhận | Không body, lấy danh tính từ phiên | 200 Pending hoặc Agreed, gọi lặp không tạo thêm lần xác nhận |
| POST /api/contracts/{id}/early-ends/{proposalId}/decline | Một trong hai bên | Không body | 200 Declined, giữ nguyên ngày kết thúc |

Ví dụ tạo đề nghị

```json
{"proposalId":"ba2210a0-014c-4add-8f2f-62450dc83307","endDate":"2027-03-15","paymentPlan":"Thanh toán hóa đơn kỳ cuối theo chỉ số bàn giao.","depositPlan":"Chốt cọc sau khi thanh toán đủ hóa đơn."}
```

Ví dụ sau xác nhận thứ hai

```json
{"proposalId":"ba2210a0-014c-4add-8f2f-62450dc83307","status":"Agreed","endDate":"2027-03-15","paymentPlan":"Thanh toán hóa đơn kỳ cuối theo chỉ số bàn giao.","depositPlan":"Chốt cọc sau khi thanh toán đủ hóa đơn.","landlordConfirmedAt":"2027-03-10T02:00:00Z","tenantConfirmedAt":"2027-03-10T03:00:00Z"}
```

Mỗi phần hướng dẫn xử lý tiền bắt buộc có nội dung, tối đa 1.000 ký tự. Ngày mới phải sau ngày hiện tại theo giờ Việt Nam và trước ngày kết thúc hiện hành. Ngày kết thúc là cận không tính tiền. Chờ bàn giao từ 00:00 ngày 15 thì tính đến hết ngày 14. Khi ngày mới là 01/03, tháng cuối là tháng 02. Việc trả phòng thực tế và quyết toán tiếp tục theo quy trình bàn giao chung.

| HTTP | code | Ý nghĩa |
|---|---|---|
| 400 | early_end_invalid | Thiếu nội dung, mã hoặc ngày không hợp lệ |
| 401 | early_end_sign_in_required | Cần đăng nhập |
| 404 | early_end_not_found | Không tìm thấy hoặc không được xem |
| 409 | early_end_conflict | Trùng mã khác nội dung, đã có đề xuất chờ, trạng thái thay đổi, quá ngày hoặc có phụ lục chưa xử lý |

```json
{"status":409,"code":"early_end_conflict","title":"Không thể xác nhận đề nghị này. Vui lòng tải lại hợp đồng."}
```

## Các mục cần nghiệm thu trước khi mở API

- Kiểm tra lưu bền chứng từ, hóa đơn đã phát hành, quyền quản lý hiện tại, phạm vi giữ chỗ và các lần thanh toán đang chờ.
- Xác nhận lần lượt và đồng thời, lặp cùng người, sai mã, sai tài khoản, thay nội dung cùng mã. Chỉ đúng hai bên trên một tài liệu mới thay ngày.
- Hợp đồng chưa hoạt động, đề nghị bị từ chối, xác nhận quá mốc hoặc khi điều khoản thay đổi đều không rút ngắn kỳ.
- Từ chối nếu người ở cùng đã xác nhận vào ở đúng ngày kết thúc mới hoặc sau đó, kể cả khi họ xác nhận trong lúc đề nghị còn chờ.
- Kiểm trước và đúng 00:00 giờ Việt Nam, ngày đầu tháng, ngày giữa tháng, hóa đơn cũ còn nợ, không tự đóng cọc hoặc giải phóng phòng.
- Kiểm thêm sau khởi động lại, giao dịch ghi dở, tranh chấp và lỗi nhà cung cấp mẫu trước khi kết nối Web.

## Kiểm tra khi khôi phục hợp đồng mẫu

Miền hợp đồng dựng lại điều khoản và người thuê từ hợp đồng gốc, lần lượt áp dụng các phụ lục. Tại mỗi bước, hệ thống kiểm các đề nghị có đúng số phụ lục đã áp dụng (`AppliedCount`), đối chiếu mã hợp đồng, hai bên, người lập và điều khoản tại bước đó.

- Trong cùng một nhóm, hệ thống xếp theo thời điểm lập, rồi theo thời điểm từ chối nếu trùng lúc lập. Đề nghị bị từ chối đứng trước đề nghị chưa bị từ chối khi cùng lúc lập. Thứ tự bản ghi đầu vào không làm thay đổi mốc cho phép lập lại.
- Hệ thống kiểm thời điểm từng xác nhận và từ chối. Đề nghị chưa đủ hai xác nhận không rút ngắn kỳ.
- **Mã phụ lục duy nhất.** Trước khi xếp thứ tự, hệ thống từ chối khôi phục nếu một mã xuất hiện nhiều lần trong danh sách phụ lục của hợp đồng, kể cả khi hai bản khác ngày hiệu lực hoặc trạng thái. Các lần đổi điều khoản lặp lại vẫn hợp lệ nếu từng phụ lục có mã riêng và thỏa các điều kiện áp dụng.
- **Nhiều phụ lục cùng ngày hiệu lực.** Khi khôi phục lịch sử Q16, phải tìm được thứ tự dùng hết các phụ lục `Applied` của ngày đó, mỗi bản đúng một lần. Với mỗi bản, giá trị cũ của từng điều khoản được sửa và các bên phải khớp với hợp đồng ngay trước bước đó. Các thay đổi độc lập đã ký với người thuê cũ phải hoàn tất trước khi chuyển giao. Nếu chọn một bản khớp trước mắt khiến các bước sau không còn phù hợp, phải xét thứ tự khác trong cùng ngày.
- **Đề nghị bị thay thế.** Với `Superseded`, ngay sau `AppliedCount` lần áp dụng, phụ lục kế tiếp bắt buộc có đúng mã `SupersededByAppendixId`. Bản này vẫn phải khớp giá trị cũ và các bên. Không được bỏ qua mã để chọn bản khác hoặc đảo thứ tự giữa các ngày hiệu lực.
- **Đối chiếu toàn bộ lịch sử.** Thứ tự được chấp nhận phải khớp với từng đề nghị tại mốc `AppliedCount` tương ứng. Sau khi dựng lại toàn bộ lịch sử, người thuê chính và các điều khoản có lưu trên hợp đồng, kể cả ngày thanh toán và ngày kết thúc, phải khớp với dữ kiện cuối. Nếu không có thứ tự nào thỏa tất cả điều kiện, phải từ chối khôi phục. Nếu nhiều thứ tự đều phù hợp, chỉ các dữ kiện này không đủ để xác định thứ tự áp dụng thực tế.
- **Ví dụ cùng ngày.** Ngày 31/01/2027, chủ từ chối đề nghị của người thuê muốn kết thúc ngày 15/03/2027. Đề nghị giữ trạng thái `Declined`, `AppliedCount = 0` và không có mã thay thế. Ba phụ lục A, B, C được tạo theo thứ tự đó, cùng hiệu lực ngày 01/02/2027. Ngày thanh toán ban đầu là 5. Nếu áp dụng A (5 → 15) trước, cả B (5 → 10) và C (10 → 5) đều không khớp giá trị 15. Thứ tự **B, C, A** cho chuỗi **5 → 10 → 5 → 15**. Dù các bản ghi được đưa vào theo thứ tự nào, kết quả cần giữ nguyên người thuê, trạng thái `Declined` và ngày kết thúc 01/05/2027, với ngày thanh toán là 15.
- **Mốc lập và từng lần xác nhận.** Tại mỗi mốc, hệ thống kiểm các phụ lục đang mở, đang xung đột hoặc được áp dụng sau bước đó, cùng các bản ghi cư trú có ngày vào ở từ ngày kết thúc đề xuất trở đi. Khi khôi phục từ PostgreSQL, hệ thống chỉ coi trở ngại đã có trước và bác lịch sử nếu microgiây tạo trở ngại sớm hơn microgiây chứa mốc Q16 đang xét. Trong cùng microgiây, dữ liệu lưu không đủ để xác định thứ tự. Khi ghi, trở ngại đang có vẫn chặn việc lập và xác nhận, kể cả trong cùng microgiây. Một bên vẫn có thể từ chối đề nghị sau khi phát sinh trở ngại.
- **Phụ lục về sau bị rút hoặc bị từ chối.** Với mỗi phụ lục `Withdrawn` hoặc `Declined` được tạo trong một microgiây sớm hơn mốc đang xét, hệ thống vẫn kiểm phiên ký và các chữ ký. Nếu phiên mở hoặc có chữ ký sau mốc đó, phụ lục khi ấy vẫn còn mở và lịch sử bị từ chối. Nếu thiếu thời điểm đóng, không suy diễn phụ lục còn mở chỉ từ thời điểm tạo và trạng thái cuối.
- **Ví dụ cùng microgiây.** Bên đầu tiên xác nhận khi phần dư là 7 tick, sau đó chủ tạo nháp phụ lục khi phần dư là 8 tick trong cùng microgiây. Khi đọc lại từ PostgreSQL, đề nghị vẫn là `Pending` và giữ nguyên lần xác nhận đầu. Khi phụ lục đó được áp dụng, đề nghị chuyển sang `Superseded`. Đọc lại lịch sử phải thấy `SupersededByAppendixId` đúng bằng mã phụ lục vừa áp dụng.
- Sau `Agreed`, ngày mới là mốc để kiểm phụ lục tiếp theo. Phụ lục gia hạn phải ký đủ trước 00:00 giờ Việt Nam ngày kết thúc đang có hiệu lực. Người ở cùng xác nhận sau khi gia hạn được kiểm theo hạn mới.

Nếu thiếu chứng từ, lịch sử mâu thuẫn hoặc ngày kết thúc hay người thuê chính dựng lại không khớp với hợp đồng, quá trình khôi phục dừng.
