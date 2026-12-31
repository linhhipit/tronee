# Q11 | Đọc phụ lục chuyển giao

Web dùng hai GET phụ lục chung khi đã biết `contractId`. Gửi Bearer token còn hiệu lực, không gửi body. Dùng UUID cho mã hợp đồng và mã phụ lục. Cả phản hồi thành công và lỗi đều có `Cache-Control: no-store`. Không lưu vào bộ nhớ đệm, xóa dữ liệu trên màn hình khi đổi tài khoản.

| Vai | Danh sách | Chi tiết |
|---|---|---|
| Tenant | `GET /api/contracts/{contractId}/appendices?offset=0` | `GET /api/contracts/{contractId}/appendices/{id}` |
| Landlord | `GET /api/landlord/contracts/{contractId}/appendices?offset=0` | `GET /api/landlord/contracts/{contractId}/appendices/{id}` |

## Ai thấy phụ lục nào?

Cả danh sách và chi tiết đều kiểm lại tài khoản trong cùng giao dịch đọc phụ lục. Tài khoản đã xác minh có vai `Landlord` có thể dùng tuyến `Tenant` khi thuê nơi khác. Vai `Tenant` không cấp quyền dùng tuyến `Landlord`. Nếu quyền theo vai hoặc xác minh bị thu hồi sau khi đã qua bước kiểm tra tuyến và trước lúc đọc dữ liệu, cả hai GET trả `404 contract_not_found` và không trả số lượng phụ lục.

Chủ đang quản lý nơi thuê được xem cả `Draft` và `Cancelled` dù chưa có phiên ký. Người thuê không thấy hai trạng thái này. Với các trạng thái còn lại, cả chủ và người thuê chỉ thấy phụ lục có hồ sơ ký hợp lệ. Người thuê còn phải là bên thuê ghi trên chính phụ lục hoặc là người nhận trong thay đổi `PrimaryTenant`. Người đọc chưa cần ký.

Sau khi tạo hoặc hủy nháp, máy chủ cũng đọc lại chi tiết để trả kết quả. Nếu mất quyền ở bước đọc lại, phản hồi `404 contract_not_found` không cho biết thao tác ghi đã được hoàn tác hay chưa. Khi có lại quyền, hãy đọc lại đúng mã phụ lục trước khi gửi lại lệnh.

### Hồ sơ ký của phụ lục đã phát hành

Bảng dưới mô tả trạng thái đã lưu. Trong [ca qua nửa đêm](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.TransferExpiry.cs), Web thấy `Expired` ngay cả khi hồ sơ vẫn lưu `PendingSignatures`. Sau khi quét, danh sách và chi tiết vẫn hiện cùng phụ lục với các chữ ký cũ.

Máy chủ kiểm tra cùng một hồ sơ cho danh sách và chi tiết. Phụ lục phải có đúng một phiên ký, dùng tệp `SigningOriginal` của chính phụ lục. Phiên của hợp đồng gốc không thay thế được. Một phiên thứ hai dùng bất kỳ tệp nào của phụ lục làm bản gốc, kể cả `FullySigned`, cũng khiến phụ lục bị ẩn.

| Trạng thái phụ lục | Trạng thái phiên | Chữ ký | Tệp cuối mà phiên trỏ tới |
|---|---|---|---|
| `PendingSignatures` | `AwaitingSignatures` | Chưa đủ, có thể chưa ai ký | Không có |
| `AwaitingDocument` | `Finalizing` | Đủ | Không có |
| `Signed`, `Applied`, `Conflict` | `Completed` | Đủ | `FullySigned` của chính phụ lục |
| `Withdrawn`, `Declined`, `Expired` đã lưu | `Expired` | Chưa đủ | Không có |

Chuyển giao chỉ chuyển sang `Conflict` khi đã ký đủ nhưng không áp dụng được. Nếu hồ sơ ghi `Conflict` mà phiên đã hết hạn hoặc thiếu tệp cuối, máy chủ từ chối khôi phục. Khi đó cả hai thao tác mở đích và xác nhận đã mở thông báo hợp đồng trả 404, giữ nguyên trạng thái chưa đọc.

Phụ lục thông thường cần hai chữ ký, mỗi vai một chữ ký. `Landlord` phải là người tạo phụ lục và `Tenant` phải là bên thuê ghi trên phụ lục. Chuyển giao cần thêm chữ ký thứ ba của `IncomingTenant`. Trong hồ sơ lưu, `PrimaryTenant` và `TransferTerms` phải cùng có hoặc cùng vắng. Giá trị cũ của `PrimaryTenant` phải khớp bên thuê trên phụ lục, giá trị mới phải có và xác định người nhận. Máy chủ đối chiếu từng chữ ký hiện có với đúng người của vai đó, kể cả khi chưa ký đủ.

### Ví dụ về quyền của người thuê

Giả sử A gửi yêu cầu thuê ban đầu, chuyển cho B, sau đó B chuyển cho C. Bảng chỉ xét hai phụ lục chuyển giao.

| Mốc | A | B | C |
|---|---|---|---|
| A → B còn nháp hoặc đã hủy nháp | Không thấy | Không thấy | Không thấy |
| A → B đã phát hành, kể cả khi đã ký đủ trước ngày hiệu lực | A → B | A → B | Không thấy |
| A → B đã áp dụng, B → C còn nháp | A → B | A → B | Không thấy |
| B → C đã phát hành và cả sau khi áp dụng | A → B | B → C và A → B | B → C |

Trong [TransferInvitation](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.TransferInvitation.cs), B đọc được lời mời từ `PendingSignatures` đến `Signed` với ba chữ ký. Trước ngày hiệu lực, GET hợp đồng và GET `/api/contracts/{contractId}/signing` vẫn trả 404 cho B. Khi B đang đứng tên, B có thể xem hợp đồng với `signing` bằng `null` và `documents` rỗng. Quyền đọc phụ lục không cấp quyền đọc phiên ký hay tệp gốc của hợp đồng.

Trong [TransferChain](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.TransferChain.cs), khi cả hai phụ lục đều `Applied`, B không còn thấy hợp đồng trong danh sách và GET hợp đồng trả 404. Web vẫn có thể gọi trực tiếp hai GET phụ lục cho B. A vẫn có quyền xem hợp đồng vì đã gửi yêu cầu thuê ban đầu.

## Đọc phản hồi 200

`offset` là số mục bỏ qua, mặc định 0. Máy chủ lọc theo quyền trước khi đếm `total`, xếp theo `createdAt` giảm dần rồi `id` giảm dần và trả tối đa 20 mục mỗi trang. Dùng `offset + limit` cho trang tiếp nếu còn mục. Ví dụ trang đầu của B khi chỉ có một lời mời đã phát hành.

```json
{
  "items": [
    {
      "id": "7c687a57-897e-48a7-b305-d1b33a0bf4c1",
      "contractId": "fee1abe5-3eca-45de-aec8-16d817a57c12",
      "status": "PendingSignatures",
      "effectiveDate": "2027-03-01",
      "changes": [],
      "signatures": [],
      "createdAt": "2027-02-27T09:00:00+07:00"
    }
  ],
  "total": 1,
  "offset": 0,
  "limit": 20
}
```

GET chi tiết trả trực tiếp đối tượng như `items[0]`. Dùng `id` của mục cho đoạn cuối đường dẫn. Với cùng dữ liệu, `?offset=1` trả 200 như sau.

```json
{"items":[],"total":1,"offset":1,"limit":20}
```

- `effectiveDate` là ngày hiệu lực bắt buộc theo lịch Việt Nam. Theo Q11, mốc đổi trách nhiệm là 00:00 ngày hiệu lực của chuyển giao hợp lệ. Hiển thị đúng `status` máy chủ trả về, không tự đổi `Signed` thành `Applied` theo đồng hồ Web.
- `changes` chỉ liệt kê điều khoản thay đổi dưới dạng `key`, `old`, `new` cho `MonthlyRent`, `PaymentDay`, `EndDate`, `OccupantCount`, `Rules`. Chuyển giao thuần túy có mảng rỗng. Nếu phụ lục lịch sử vừa chuyển giao vừa đổi điều khoản, Web vẫn hiển thị đủ giá trị `old` và `new` của từng điều khoản được trả về, ví dụ `{"key":"PaymentDay","old":5,"new":6}`. Hai GET không đưa `PrimaryTenant` hay `TransferTerms` vào `changes`. Không dùng mảng rỗng để nhận diện loại phụ lục.
- `signatures` trả vai `party` (`Tenant`, `IncomingTenant`, `Landlord`) và thời điểm `signedAt` của từng chữ ký, theo thời gian tăng dần. Hai GET không trả mã tài khoản các bên, mã phiên, tệp ký, chi tiết phân bổ cọc hay hóa đơn nhận chuyển giao.

## Khi Web gặp lỗi

| HTTP và `code` | Cách xử lý |
|---|---|
| 400 `contract_invalid_filter` | Kiểm tra `offset` là số nguyên không âm. |
| 401 `contract_sign_in_required` | Đăng nhập lại. |
| 403 `contract_action_forbidden` | Kiểm tra vai và đường dẫn. |
| 404 `contract_not_found` | Không có quyền xem hợp đồng và cũng không có phụ lục nào được xem, hoặc hợp đồng không tồn tại. Cả hai GET đều trả lỗi này cho B khi chỉ có nháp hoặc bản hủy, cũng như cho người ngoài. Đóng màn hình. |
| 404 `appendix_not_found` | Được xem danh sách nhưng mục yêu cầu thiếu hoặc bị ẩn. Ví dụ B đã nhận lời mời nhưng mở phụ lục đổi giá trước đó của A, hoặc C mở A → B. Quay lại danh sách phụ lục. |
| 409 `appendix_history_inconsistent` | Dừng và liên hệ hỗ trợ. |

Không suy đoán sự tồn tại của dữ liệu bị ẩn từ lỗi 404. Nếu được xem hợp đồng nhưng chưa có phụ lục nào được xem, GET danh sách trả 200 với `items` rỗng và `total` bằng 0.

### Hai trường hợp hồ sơ ký sai

Máy chủ loại phụ lục sai khỏi tập được xem trước khi đếm `total` và phân trang. Nếu người đọc không được xem hợp đồng và không còn phụ lục nào khác được xem, cả hai GET trả 404 `contract_not_found`. Nếu vẫn được xem hợp đồng hoặc một phụ lục khác, danh sách trả 200 và chi tiết mục bị ẩn trả 404 `appendix_not_found`.

- [TransferWrongParty](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.TransferWrongParty.cs) đổi người nhận sau khi B đã ký. Cả B và người bị ghi thay đều nhận `contract_not_found` ở hai GET. A vẫn xem được hợp đồng, nhận danh sách rỗng với `total` bằng 0 và `appendix_not_found` khi mở chi tiết.
- [TransferDuplicate](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.TransferDuplicate.cs) thêm một phiên trên `SigningOriginal` hoặc `FullySigned` của phụ lục đã ký. B nhận `contract_not_found` ở hai GET. Chủ nhận danh sách rỗng với `total` bằng 0 và `appendix_not_found` khi mở chi tiết.

## Hạn ký chuyển giao

Từ **00:00 ngày D+1 theo giờ Việt Nam (UTC+7)**, cả GET danh sách và GET chi tiết trả `status` là `Expired` nếu phụ lục đang ở trạng thái `PendingSignatures` và còn thiếu chữ ký của chủ, A hoặc B. GET chỉ đọc và trả đúng trạng thái ngay cả khi tác vụ quét chưa chạy.

Trong [ca kiểm thử lưu lịch sử](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.TransferExpiredStorage.cs), khi một bên thử ký muộn hoặc khi `ApplyDueAsync` quét phụ lục quá hạn, hệ thống lưu `Expired` vào cơ sở dữ liệu. A vẫn đứng tên hợp đồng. Hệ thống giữ lịch sử phụ lục và các chữ ký đã ghi nhận, không cho ký bù. Muốn chuyển giao tiếp, các bên phải lập phụ lục mới.

Nếu cả ba bên đã ký đúng hạn nhưng chưa có tệp cuối đã ký, phụ lục vẫn ở trạng thái `AwaitingDocument` sau ngày D để chờ tệp.

Chỉ môi trường thử nghiệm mới mở ký mẫu trong schema riêng. Ngoài schema đó, ràng buộc `CK_ContractAppendices_SigningClosed` vẫn chỉ cho phép lưu `Draft` và `Cancelled`. API HTTP vẫn chưa mở gửi ký hoặc ký phụ lục.

## Người trả cho cả kỳ hóa đơn

Theo D57-190, người đứng tên vào ngày thuê cuối cùng trong tháng chịu trách nhiệm cho cả kỳ thuê của tháng đó. Ví dụ, nếu A chuyển giao cho B từ 01/06 hoặc 10/06, tháng 5 vẫn thuộc A và tháng 6 thuộc B. Nếu ngày chuyển giao là 10/05, B trả cả kỳ tháng 5. Ngày phát hành muộn không đổi người trả.

Nếu ngày kết thúc là 18/06, ngày thuê cuối là 17/06. B nhận hợp đồng ngày 04/06 rồi chuyển lại cho A từ 17/06 thì A trả cho thời gian từ 01/06 đến hết 17/06. Lịch sử từng ngày vẫn ghi khoảng B đứng tên. Khi tính hóa đơn, hai khoảng liền nhau chỉ gộp nếu giá thuê, số người theo thỏa thuận và ngày thanh toán đều giống nhau.

Quy tắc này đã có trong hàm tính nội bộ. API phát hành hóa đơn vẫn chặn hợp đồng có phụ lục đã áp dụng. Web chưa thể phát hành hóa đơn sau chuyển giao hoặc dùng quyền đọc phụ lục để xem hóa đơn của bên khác.

Các ca [đổi người trả](../../tests/Tronee.UnitTests/Contracts/ContractLifecycleTests.TransferMonth.cs), [đổi giá](../../tests/Tronee.UnitTests/Contracts/ContractLifecycleTests.TransferPrice.cs) và [ngày thuê cuối](../../tests/Tronee.UnitTests/Contracts/ContractLifecycleTests.TransferLastDay.cs) minh họa các mốc trên.

## Khôi phục phụ lục đã ký

Khi khôi phục hợp đồng, máy chủ kiểm tra riêng từng phụ lục chuyển giao `Signed` hoặc `Applied`. Phiên ký phải hoàn thành và có hai tệp khác nhau, gồm tệp gốc và tệp cuối đã ký. Phải có đúng ba người khác nhau ký đúng vai trò trên phụ lục đó. Chủ ký với vai trò `Landlord`, A với `Tenant` và B với `IncomingTenant`.

Chữ ký hợp lệ từ lúc mở phiên đến hết ngày hiệu lực theo giờ Việt Nam. Với ngày hiệu lực 10/06, chữ ký lúc 00 giờ ngày 11/06 đã quá hạn. Khi đọc lại từ PostgreSQL, thời điểm mở phiên và ký chỉ chính xác đến microgiây. Hai mốc trùng microgiây không chứng minh được thứ tự trong microgiây đó. Tệp cuối có thể đến sau khi cả ba người đã ký đúng hạn. Nếu chuyển giao phụ thuộc vào một phụ lục gia hạn đang chờ áp dụng, máy chủ kiểm tra ngày kết thúc theo kết quả áp dụng gia hạn. [Hai ca kiểm thử](../../tests/Tronee.UnitTests/Contracts/TransferAfterExtensionTests.cs) minh họa khi gia hạn thành công và khi gia hạn xung đột.

Đây là bước kiểm tra nội bộ. Web chưa có thao tác ký chuyển giao hoặc chuyển trạng thái khi hết hạn.

## Kiểm tra hóa đơn trước chuyển giao

Máy chủ tính các kỳ đã kết thúc theo lịch thuê và giờ Việt Nam. Ví dụ, với hợp đồng bắt đầu ngày 16/06 và còn hiệu lực hết tháng 8, lúc 00 giờ ngày 01/09 phải kiểm ba kỳ. Kỳ tháng 6 có 15 ngày thuê. Dù tháng 6 và tháng 8 đều đã trả, thiếu hóa đơn tháng 7 vẫn chặn chuyển giao. [Ca kiểm tra tháng giữa](../../tests/Tronee.UnitTests/Billing/TransferInvoiceCoverageTests.cs) cũng chặn sai người trả, sai giá hoặc thiếu dòng ở phiên bản hiện hành.

Mỗi kỳ cần đúng một hóa đơn còn hiệu lực, đã trả hoặc có số phải trả bằng 0 với chứng từ hợp lệ. Hóa đơn đã hủy không thay thế được hóa đơn còn thiếu. Bản đang sửa, kỳ chưa kết thúc hoặc chứng từ thanh toán có thời gian trước lúc phát hành đều làm bước đối chiếu thất bại. [Ca đổi giá trong tháng](../../tests/Tronee.UnitTests/Billing/TransferInvoiceLinesTests.cs) kiểm từng đoạn thuê và phân bổ tiền.

Bước kiểm tra nội bộ này chỉ xét dữ liệu được truyền vào. Còn phải đối chiếu giao dịch và kiểm tra lại trước chữ ký cuối. Web chưa được dùng kết quả này để cho phép chuyển giao.

## Phạm vi tạo mới

Theo D57-190, khi lập chuyển giao mới phải giữ nguyên giá thuê, ngày kết thúc và hạn thanh toán. Muốn đổi các điều khoản này phải lập phụ lục riêng. Quy tắc tạo mới không làm mất các thay đổi trong lịch sử.

Khi tạo nháp mới trong môi trường thử nghiệm, phụ lục ghi rõ B hưởng toàn bộ cọc đang giữ từ ngày hiệu lực. Với cọc 8.000.000 đồng, ba khoản giữ lại, chuyển cho B và hoàn cho A lần lượt là 0, 8.000.000 và 0 đồng. B không nhận nợ của A và không phải nộp thêm cọc. Máy chủ kiểm tra lại tổng cọc khi gửi ký.

Trước **mỗi chữ ký mới** của chủ, A hoặc B, máy chủ phải đối chiếu số cọc ghi cho B trên phụ lục với tổng cọc đang giữ tại thời điểm đó. Nếu hai số lệch nhau hoặc thiếu căn cứ xác định tổng cọc, máy chủ chưa ghi thêm chữ ký, giữ nguyên các chữ ký trước đó và không tự sửa tệp đã phát hành.

Người đã ký gửi lại yêu cầu thì không phát sinh chữ ký thứ hai. Nếu cả ba đã ký đúng hạn mà còn thiếu tệp cuối, máy chủ có thể tạo lại tệp từ các chữ ký đã có mà không yêu cầu ký lại. Khi đến hạn áp dụng, máy chủ vẫn kiểm tra lại tổng cọc. Nếu tổng cọc không khớp hoặc thiếu căn cứ xác định, phụ lục chuyển sang `Conflict` và A vẫn đứng tên hợp đồng.

[Chuyển giao mới](../../tests/Tronee.UnitTests/Contracts/ContractLifecycleTests.TransferRestrictions.cs) cũng không kèm thay đổi số người ở, nội quy hoặc yêu cầu kết thúc khoảng cư trú. [Ca đọc lịch sử](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.TransferMixed.cs) chỉ cho phép nhập lại dữ liệu cũ theo đúng mã hợp đồng và phụ lục đã đăng ký trong bộ thử. Web không thể dùng quyền xem lịch sử để tạo lại một thỏa thuận chia cọc hay nhận nợ.

Việc đối chiếu cọc chưa bao gồm đầy đủ các kiểm tra hóa đơn theo D57-190. Khi tạo và trước chữ ký cuối, mỗi tháng đã kết thúc phải có hóa đơn. Mọi hóa đơn còn hiệu lực phải ở trạng thái `Paid` hoặc “Không cần thanh toán” và không còn hóa đơn đang sửa hoặc đang đối soát.

Các ca kiểm thử dùng dữ liệu mẫu và dịch vụ nội bộ để tạo, phát hành, ký và áp dụng chuyển giao. Chưa mở chuyển giao thật qua HTTP. Web chỉ hiển thị dữ liệu đọc được, không dùng thao tác tạo bản nháp điều khoản hay ký hợp đồng gốc để chuyển giao.
