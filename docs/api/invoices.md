# T07 · Hóa đơn cho Web

Dùng `Authorization: Bearer <token>`. POST và PUT nhận `Content-Type: application/json`. GET và DELETE không có body. Các mã đối tượng là UUID. Ví dụ dùng dữ liệu giả và trích các trường cần cho từng thao tác.

## Route và quyền

| Phương thức và đường dẫn | Ai được dùng | Dữ liệu gửi | Thành công |
|---|---|---|---|
| `GET /api/invoices` | Tenant đứng tên hóa đơn | Bộ lọc | 200 trang hóa đơn |
| `GET /api/invoices/{id}` | Tenant đứng tên hóa đơn | ID hóa đơn | 200 chi tiết |
| `GET /api/landlord/invoices` | Landlord đang sở hữu nơi thuê | Bộ lọc | 200 trang hóa đơn |
| `GET /api/landlord/invoices/{id}` | Chủ hiện tại | ID hóa đơn | 200 chi tiết |
| `POST /api/landlord/invoices/preview` | Chủ hiện tại | Kỳ mới hoặc phiên sửa | 200 kết quả tính thử |
| `POST /api/landlord/invoices` | Chủ hiện tại | Kỳ mới và `id` | 201 chi tiết và header `Location`, 200 khi gửi lại đúng yêu cầu |
| `POST /api/landlord/invoices/{id}/edit` | Chủ hiện tại | `revision` | 200 chi tiết kèm `editToken` |
| `PUT /api/landlord/invoices/{id}` | Chủ hiện tại | Phiên sửa và toàn bộ dữ liệu nhập | 200 chi tiết đã phát hành |
| `DELETE /api/landlord/invoices/{id}/edit` | Chủ hiện tại | Query `revision` và `editToken` | 200 chi tiết sau khi bỏ sửa |
| `POST /api/landlord/invoices/{id}/cancel` | Chủ hiện tại | `revision`, `reason`, thêm `editToken` nếu đang sửa | 200 chi tiết đã hủy |

Khách cũ vẫn xem được hóa đơn đứng tên mình. Người nhận chuyển giao và người ở cùng không tự có quyền đọc hóa đơn của người khác. Admin không có quyền đọc qua hai nhóm route này. API kiểm tra quyền theo tài khoản đăng nhập, không nhận ID người thao tác trong body.

### [Tranh chấp hóa đơn mẫu](sample-invoice-disputes.md)

Chỉ trên `TestServer` trong `Testing` có đăng ký `ISampleInvoiceDisputes`. Dùng dữ liệu giả, kể cả lý do.

- `POST /api/invoices/{id:guid}/sample-disputes` dành cho Tenant đứng tên hóa đơn còn hiệu lực. Gửi `revision` vừa xem và `reason`.
- `GET /api/admin/sample-invoice-disputes?offset=0` chỉ cho Admin có MFA và quyền `Disputes` ở phạm vi `Global` xem danh sách.

## Đọc danh sách và chi tiết

Hai danh sách nhận cùng bộ lọc tùy chọn. Ví dụ `GET /api/invoices?status=Unpaid&billingMonth=2027-04&overdue=false&offset=0`. Có thể thêm `contractId` để lọc theo hợp đồng. Dùng đúng chữ hoa, chữ thường của `status`. Với cả chủ và khách đứng tên, danh sách và chi tiết dùng cùng quy tắc tính `isOverdue`. Cả hai danh sách lọc theo giá trị này trước khi tính `total` và phân trang. `overdue=true` chọn các hóa đơn có `isOverdue=true`, `overdue=false` chọn phần còn lại.

`offset` là số mục bỏ qua, mặc định 0. Mỗi trang tối đa 20 mục. Kết quả sắp giảm dần theo kỳ, ngày tạo rồi ID. `total` ở cấp trang là số hóa đơn khớp bộ lọc, còn `total` của từng hóa đơn là số tiền VND.

```json
{
  "items": [{
    "id": "8ac069cc-f3e2-4477-a1ea-59c7b59571ec",
    "invoiceNumber": "HD2704ABCDE234",
    "contractId": "fee1abe5-3eca-45de-aec8-16d817a57c12",
    "contractStatus": "Active",
    "relationship": "Current",
    "landlordDisplayName": "An",
    "billingMonth": "2027-04",
    "periodStart": "2027-04-01",
    "periodEnd": "2027-05-01",
    "status": "Unpaid",
    "revision": 1,
    "isBeingEdited": false,
    "isOverdue": false,
    "dueDate": "2027-06-05",
    "total": 4162000
  }],
  "total": 1,
  "offset": 0,
  "limit": 20
}
```

- Khách nhận `relationship` là `Current` hoặc `Former` và `landlordDisplayName`. Phía chủ nhận `billToDisplayName`. Tên hiển thị có thể là `null`.
- Hai phía đều nhận `place` gồm `propertyId`, `roomId`, `propertyName`, `roomNumber`, `addressLine`, `wardName`, `provinceName`. Thuê nguyên căn thì hai trường phòng là `null`. Các mốc gồm `createdAt`, `issuedAt`, `paidAt`, `cancelledAt` và lý do hủy `cancellationReason` nếu có.
- Chỉ chi tiết có `items` bên trong hóa đơn. Đây là các dòng của phiên bản đang hiệu lực, kể cả khi `isBeingEdited=true`. Loại dòng gồm `Rent`, `Service`, `Surcharge`, `Deduction`. Hiển thị `amount` và `total` từ API. `quantity` và chỉ số là chuỗi, đơn giá là số.

Ví dụ một dòng trong chi tiết

```json
{
  "id": "87dc57f2-c6aa-409e-8eff-4ca96bf5e632",
  "type": "Service", "description": "Điện",
  "periodStart": "2027-04-01", "periodEnd": "2027-05-01",
  "quantity": "25.5", "unit": "kWh", "unitPrice": 4000,
  "startReading": "120", "endReading": "145.5", "amount": 102000
}
```

| `status` | Hiển thị và hành động |
|---|---|
| `Unpaid` | Chưa trả. Chủ có thể đề nghị sửa hoặc hủy. API kiểm tra lại khóa và điều khoản. Từ 00:00 ngày sau `dueDate` theo giờ Việt Nam, `isOverdue=true` trừ khi có báo có đang chờ kết luận. |
| `NoPaymentRequired` | Tổng bằng 0, `dueDate=null`, không thu tiền, không sửa hoặc hủy. |
| `Cancelled` | Đã hủy, vẫn xem được lý do và các dòng cũ. |
| `Paid` | Đã trả, khóa sửa và hủy. Chưa mở ghi Paid qua PostgreSQL. |

Giữ chỗ QR mà chưa có báo có hoặc chỉ nêu ID yêu cầu trong báo có đều không làm mất dấu quá hạn. Nếu khóa ngoại `PaymentRequestId` của giao dịch hoặc biến thể trỏ tới đúng `PaymentRequest` của hóa đơn, API trả `isOverdue=false` [trong lúc chờ kết luận](sample-invoice-transfer.md), giữ nguyên `Unpaid` và `dueDate` gốc. Việc chờ không tự kết thúc sau 24 giờ.

Ứng dụng mặc định chưa có route thu tiền, xuất biên nhận hay hoàn tiền. Máy chủ thử riêng có thể bật [xác nhận tiền mặt mẫu](sample-cash.md). `isBeingEdited` và `isOverdue` là hai cờ riêng, không phải giá trị của `status`.

## Xem trước và phát hành

**1. Lấy các đồng hồ cần nhập.** Gọi `POST /api/landlord/invoices/preview` bằng `contractId` và `billingMonth` dạng `yyyy-MM`. Có thể bỏ hai mảng ở lần đầu. API trả `meters` cùng lỗi thiếu chỉ số nếu có. Dùng `meters[].serviceTypeId` để gắn các ô nhập. Khi `startReadingLocked=true`, giữ nguyên chỉ số đầu kỳ do API cung cấp. API cũng tự điền từ hóa đơn trước nếu bỏ trống chỉ số này và có dữ liệu liền kỳ.

**2. Tính lại trước khi phát hành.** Ví dụ kỳ tháng 4 có tiền thuê 4.000.000 đồng, dịch vụ cố định 60.000 đồng và tiền điện 102.000 đồng. Khi phát hành ngày 10/05, ngày thanh toán theo hợp đồng là ngày 5 nên hạn tiếp theo là 05/06.

```json
{
  "contractId": "fee1abe5-3eca-45de-aec8-16d817a57c12",
  "billingMonth": "2027-04",
  "readings": [{
    "serviceTypeId": "875cb238-3436-48d9-9321-c37d04897485",
    "startReading": "120", "endReading": "145.5"
  }],
  "adjustments": []
}
```

- Tối đa 100 chỉ số và 100 điều chỉnh. Mỗi dịch vụ đồng hồ gửi một dòng. Chỉ số không âm, tối đa 15 chữ số nguyên và 6 chữ số thập phân, dùng dấu chấm, không thêm số 0 ở đầu phần nguyên. Chỉ số cuối phải từ chỉ số đầu trở lên và khớp kỳ kế tiếp nếu có.
- Ví dụ điều chỉnh `{"type":"Deduction","description":"Giảm giá","amount":50000}`. Chọn `Surcharge` cho phụ thu. Cả hai gửi số **nguyên đồng dương**, máy chủ tự trừ khấu trừ. Số âm hoặc lẻ bị từ chối ở bước đọc yêu cầu. Số 0 gây lỗi `adjustment_invalid` ở bước tính. Mô tả bắt buộc, tối đa 255 ký tự.
- Máy chủ lấy giá, người trả và kỳ từ hợp đồng, bảng giá và lịch sử hóa đơn. Không gửi tổng tiền hoặc tự chia kỳ. Hợp đồng phải ký xong và chưa hoàn tất. Luồng hiện tại có thể từ chối khi có phụ lục đã áp dụng hoặc đến ngày hiệu lực mà đang ở `Signed` hay `AwaitingDocument`.

Ví dụ phản hồi 200 khi đủ dữ liệu, đã lược mảng dòng tiền `items`. Các dòng xem trước chưa có `id`.

```json
{
  "canIssue": true, "issuableFrom": "2027-05-01",
  "periodStart": "2027-04-01", "periodEnd": "2027-05-01",
  "dueDate": "2027-06-05", "total": 4162000,
  "meters": [{
    "serviceTypeId": "875cb238-3436-48d9-9321-c37d04897485",
    "name": "Điện", "unit": "kWh", "unitPrice": 4000,
    "startReading": null, "startReadingLocked": false
  }],
  "issues": []
}
```

`periodEnd` là ngày đầu tiên **ngoài** kỳ. Chỉ cho phát hành khi `canIssue=true`. Kỳ thường mở từ 00:00 giờ Việt Nam ngày đầu tháng sau. Kỳ cuối kết thúc sớm trong tháng mở từ 00:00 ngày kết thúc hợp đồng. Khi xem trước quá sớm, `total` có thể đã có giá trị và `dueDate` được tính theo ngày đầu tiên cho phép phát hành. Hạn thực tế là ngày thanh toán đầu tiên sau ngày phát hành.

**3. Phát hành.** Gọi `POST /api/landlord/invoices` với dữ liệu đã xem trước, thêm `id` do Web tạo một lần. Ví dụ yêu cầu đầy đủ

```json
{
  "id": "8ac069cc-f3e2-4477-a1ea-59c7b59571ec",
  "contractId": "fee1abe5-3eca-45de-aec8-16d817a57c12",
  "billingMonth": "2027-04",
  "readings": [{"serviceTypeId":"875cb238-3436-48d9-9321-c37d04897485","startReading":"120","endReading":"145.5"}],
  "adjustments": []
}
```

Nếu mất phản hồi, giữ nguyên ID, chuỗi chỉ số và thứ tự điều chỉnh khi gửi lại. Lần phát hành thành công trả 201 với `Location: /api/landlord/invoices/8ac069cc-f3e2-4477-a1ea-59c7b59571ec`. Gửi lại cùng lệnh trả 200 và chi tiết **hiện tại** của hóa đơn, kể cả khi đã sửa hoặc hủy. Cùng ID mà đổi nội dung gây `invoice_request_conflict`. Muốn thay hóa đơn đã hủy, xem trước lại và dùng ID mới nếu đủ điều kiện.

### Kỳ cuối theo thỏa thuận Q16

[Đề nghị Q16](early-end.md) có hai GET theo vai. Chỉ môi trường kiểm thử cô lập `Testing` có đăng ký riêng dịch vụ mẫu mới mở các POST lập, xác nhận và từ chối đề nghị. Khi còn `Pending` hoặc đã `Declined`, ngày đề xuất không mở kỳ sớm. Với `Agreed`, máy chủ đối chiếu lịch sử và điều khoản gốc. Chỉ ngày kết thúc được rút ngắn, người trả và giá thuê không đổi. Các điều kiện về phụ lục ở trên vẫn áp dụng.

**Kỳ đã phát hành.** Dịch vụ [kiểm tra lại kỳ](early-end.md#kiểm-tra-kỳ-đã-phát-hành) khi lập đề nghị mới và mỗi khi một bên xác nhận lần đầu. Với mỗi hóa đơn cùng hợp đồng chưa bị hủy (`Cancelled`), ngày mới phải sau ngày đầu tháng của hóa đơn. Trên từng dòng của phiên bản hiện hành, ngày mới phải sau `periodStart` và không sớm hơn `periodEnd`. Hai mốc có thể trùng nhau ở cuối kỳ vì `periodEnd` là cận ngoài kỳ. Nếu hóa đơn vừa phát hành chặn xác nhận tiếp theo, lần xác nhận trước vẫn được giữ và hai bên vẫn có thể từ chối đề nghị đang chờ.

**QR tháng trước chưa tất toán.** Trong [ca giữ chỗ tháng 04/2027](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.EarlyEndReservation.cs), người thuê đứng tên hóa đơn dùng [HTTP giữ chỗ QR mẫu](sample-invoice-qr.md). Fixture ghi báo có `Candidate` qua dịch vụ nội bộ. Kỳ tháng 04 kết thúc trước ngày 15/05 nên hai bên vẫn có thể chốt Q16 đến ngày đó.

Sau `Agreed`, hóa đơn tháng 04 vẫn `Unpaid`, `paidAt` vẫn trống. Người trả, các dòng, mã yêu cầu QR, phiên bản, số tiền và báo có liên kết không đổi. Khi báo có còn chờ xử lý, chủ gửi [`POST /api/landlord/invoices/{id}/sample-cash`](sample-cash.md) với đúng `revision` vẫn nhận 409 `invoice_locked`. Không phát sinh thông báo thanh toán, không thay đổi cọc hay outbox. Cả hai route thanh toán mẫu chỉ có trong `Testing` khi đăng ký dịch vụ tương ứng.

Trong [ca kỳ cuối](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.EarlyEndFinal.cs), hợp đồng từ 01/04 đến trước 01/06/2027 được rút ngắn đến trước 15/04/2027. Với chỉ số điện từ `120` đến `145.5`, xem trước và hóa đơn cùng tính 14 ngày thuê. Riêng dòng `Rent` là 3.000.000 × 14/30 = 1.400.000 đồng.

| Giờ Việt Nam (UTC+7) | Xem trước tháng 04 | Phát hành và việc của chủ hiện tại |
|---|---|---|
| 14/04 lúc 23:59:59 | 200, `canIssue=false`, lỗi `not_yet_issuable` trong `issues` | Chưa có việc. Phát hành trả 409 `invoice_too_early` với `issuableFrom=2027-04-15`, không tạo hóa đơn. |
| 15/04 lúc 00:00 (`2027-04-14T17:00:00Z`) | 200, `canIssue=true` | `GET /api/landlord/work-items` có một việc `invoice-issue:{contractId}:2027-04` mức P3, `expectedDueDate=2027-05-05`. Phát hành trả 201 và việc này biến mất. |

Trích kết quả xem trước lúc mở kỳ với ngày thanh toán là ngày 5. Khi phát hành ngay, các dòng hóa đơn giữ cùng khoảng ngày.

```json
{
  "canIssue": true, "issuableFrom": "2027-04-15",
  "periodStart": "2027-04-01", "periodEnd": "2027-04-15",
  "dueDate": "2027-05-05",
  "items": [{"type": "Rent", "amount": 1400000}]
}
```

- **Tháng ngoài hợp đồng.** Trong ví dụ trên, cả xem trước và phát hành cho `2027-05` trả 409 `invoice_period_unavailable`. Chỉ có hóa đơn tháng 04.
- **Không xác minh được lịch sử.** Hai fixture khác mở kỳ cuối lúc 00:00 ngày 05/05/2027. Nếu [nội quy gốc lưu trong đề nghị bị lệch](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.EarlyEndMismatch.cs) hoặc [chữ ký người thuê gốc sai tài khoản hay bị thiếu](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.EarlyEndSignature.cs), chủ không thấy việc phát hành. Xem trước và phát hành đều trả 409 `invoice_terms_changed`. Không ghi hóa đơn, phiên bản, dòng tiền hay thông báo. Khi khôi phục dữ liệu gốc, việc xuất hiện lại và có thể xem trước để phát hành.

**WORK-04 · Lịch sử phụ lục và cư trú.** Nếu [lịch sử Q16](../../src/Tronee.Api/Features/Contracts/EarlyEndHistory.cs) cho thấy trở ngại đã tồn tại khi lập đề nghị hoặc khi một trong hai bên xác nhận, hệ thống loại lời nhắc phát hành trước khi áp dụng giới hạn số việc. Xem trước và phát hành đều trả 409 `invoice_terms_changed`. Hệ thống kiểm tra riêng từng lần xác nhận và bỏ qua thời điểm từ chối đề nghị khi xét trở ngại.

Khi đọc từ PostgreSQL, hệ thống chỉ coi trở ngại có trước nếu microgiây tạo phụ lục hoặc bản ghi cư trú sớm hơn microgiây chứa mốc đang xét. Trong cùng microgiây, dữ liệu không đủ để xác định thứ tự.

- Phụ lục đang mở, đang xung đột hoặc được áp dụng sau mốc đó là trở ngại. Phụ lục đã rút hoặc bị từ chối chỉ chặn khi có bằng chứng lúc đó vẫn mở, tức là phiên ký mở hoặc có chữ ký sau mốc đang xét.
- Phụ lục chuyển giao còn thiếu chữ ký chặn việc lập đề nghị Q16 hoặc xác nhận đồng ý đến hết ngày chuyển giao D. Từ 00:00 ngày D+1 theo giờ Việt Nam, riêng phụ lục này không còn chặn dù cơ sở dữ liệu vẫn ghi `PendingSignatures` hay đã lưu `Expired`. [Lần quét lưu trạng thái hết hạn](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.TransferExpiredStorage.cs) sau đó không hợp thức hóa đề nghị hoặc xác nhận sai trong ngày D. Sau ngày D, hệ thống vẫn ẩn lời nhắc phát hành hóa đơn nếu danh sách hóa đơn nhận nợ có phần tử `null` hoặc thiếu số tiền. Chuỗi tiền cọc hay tiền hóa đơn phải có ít nhất một chữ số và chỉ được dùng tối đa một dấu chấm thập phân.
- Bản ghi cư trú của người ở cùng chỉ chặn nếu ngày vào ở từ ngày kết thúc đề xuất trở đi.

Với hợp đồng có lịch sử Q16, [truy vấn lời nhắc phát hành](../../src/Tronee.Api/Features/Billing/InvoiceWorkItems.cs) phải loại hợp đồng trước `LIMIT` nếu có bất kỳ trường hợp nào sau đây.

- Phiên ký gắn với phụ lục nháp (`Draft`) hoặc đã hủy (`Cancelled`).
- Có từ hai phiên ký cùng gắn với một phụ lục.
- Tệp gốc của phiên ký phụ lục không có loại `SigningOriginal`.
- Tệp cuối, nếu có, không có loại `FullySigned` hoặc thuộc phụ lục khác.

Phần kiểm tra riêng trong SQL chỉ lọc lời nhắc, không thay thế việc [đọc lại lịch sử hợp đồng](../../src/Tronee.Api/Features/Contracts/Persistence/ContractHistoryReader.cs). [Ca `Cancelled`](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndCancelled.cs) kiểm tra việc ẩn lời nhắc khi gắn phiên ký và hiện lại khi gỡ phiên. [Ca `EarlyEndDraftTime`](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.EarlyEndDraftTime.cs) kiểm tra riêng thời điểm tạo nháp trong cùng microgiây với lần xác nhận và sớm hơn một microgiây.

Quy tắc đối chiếu khi đọc không thay đổi điều kiện ghi hay API.

**Cửa sổ ký gốc.** Hai bên có chung 48 giờ kể từ khi phiên sẵn sàng cho cả hai ký. Chữ ký đúng hạn chót vẫn hợp lệ. Khi có lịch sử Q16, nếu chữ ký quá hạn hoặc hạn ký lưu trên hợp đồng không khớp với phiên ký, hệ thống ẩn lời nhắc trước khi giới hạn số kết quả. Chủ cho thuê nhận 409 `invoice_terms_changed` khi xem trước, phát hành hoặc sửa hóa đơn. Các thao tác này giữ nguyên hợp đồng và hóa đơn. Mốc này độc lập với hạn xác nhận đề nghị Q16.

### Đối chiếu kỳ cuối khi bàn giao

Web hiển thị `items[].amount`, `total` và `status` từ JSON chi tiết. `Missing` và `ValidZero` là kết quả đối chiếu nội bộ, không xuất hiện trong `status`.

Kỳ cuối là tháng chứa ngày thuê cuối cùng. Hệ thống bỏ qua hóa đơn `Cancelled`. Với mỗi hóa đơn còn hiệu lực, kể cả hóa đơn thay thế, hệ thống chỉ dùng các dòng của `revision` hiện tại. Theo [Q11](transfer.md), người thuê vào ngày thuê cuối cùng của tháng chịu toàn bộ kỳ đó. Khi bàn giao, hệ thống cần đúng một hóa đơn còn hiệu lực cho kỳ cuối và không được có hóa đơn còn hiệu lực ở tháng sau. Mỗi đoạn thuê phải có đúng một dòng tiền thuê đúng ngày bắt đầu, ngày kết thúc và giá tháng. Mọi dòng đều phải nằm trong kỳ thuê. Các đoạn phải cùng tham chiếu đến một hóa đơn và một phiên bản.

Ví dụ, B là người thuê vào ngày 30/06. Giá tháng đổi từ 3.000.000 lên 3.600.000 VND vào ngày 16/06. Nếu thuê đủ tháng 6, hóa đơn của B có hai dòng tiền thuê, lần lượt là 1.500.000 và 1.800.000 VND. [Ca kiểm thử](../../tests/Tronee.UnitTests/Billing/FinalInvoiceMonthTests.cs) kiểm cả hai thứ tự dòng. Ghép hai phiên bản của hóa đơn hoặc dùng hai hóa đơn riêng cho A và B đều cho kết quả `Missing`. Đây là bước kiểm tra nội bộ khi bàn giao. API vẫn chặn phát hành cho hợp đồng đã áp dụng phụ lục.

Chỉ ở kỳ cuối, bước bàn giao mới tính lại số tiền từng dòng và kiểm tra phân bổ. Tiền thuê bằng giá tháng × số ngày thuê thực tế ÷ số ngày trong tháng. Hệ thống cộng các dòng chưa làm tròn, làm tròn tổng một lần đến đồng gần nhất (đúng nửa đồng thì làm tròn ra xa 0). Để phân bổ tổng này, hệ thống lấy số tiền từng dòng làm tròn xuống đến đồng rồi cộng lần lượt một đồng cho các dòng có phần dư lớn nhất. Khoản giảm (`Deduction`) mang dấu âm, nên −10,20 VND làm tròn xuống thành −11 và phần dư 0,80.

Khi phần dư bằng nhau, tiền thuê được ưu tiên trước dịch vụ, rồi đến điều chỉnh (phụ thu hoặc khoản giảm). Dữ liệu đối chiếu thiếu khóa gốc để kiểm tra thứ tự giữa các dòng cùng nhóm có cùng phần dư.

**Phí không dùng đồng hồ.** Với mỗi mã dịch vụ không dùng đồng hồ có trên hóa đơn, mỗi đoạn thuê trong kỳ phải có đúng một dòng phí cho mã đó. Các dòng cùng mã phải dùng cùng một đơn giá và cùng một đơn vị tính, hoặc tháng (`month`) hoặc người-tháng (`person-month`). Ngày bắt đầu và ngày kết thúc loại trừ của dòng phải khớp với đoạn thuê. Nếu dòng chỉ bao phủ một phần đoạn thì kết quả là `Missing`, dù số lượng và thành tiền đúng cho phần đó.

Ví dụ, kỳ có hai đoạn thuê. Nếu phí vệ sinh có hai dòng cùng tính cho đoạn đầu và không có dòng nào cho đoạn sau, kết quả là `Missing`.

Với `month`, số lượng bằng số ngày của đoạn chia cho số ngày trong tháng. Với `person-month`, nhân tỷ lệ này với số người tính phí theo điều khoản của đoạn.

**Phí dùng đồng hồ.** Mỗi mã dịch vụ dùng đồng hồ có trên hóa đơn phải có đúng một dòng cho trọn kỳ thuê, kể cả khi kỳ có nhiều đoạn. Số lượng bằng chỉ số cuối trừ chỉ số đầu.

Bước đối chiếu chỉ xét các mã dịch vụ có trên hóa đơn và tính lại tiền theo đơn giá ghi trên dòng. Hệ thống không đối chiếu với bảng giá nên không phát hiện được dịch vụ bị thiếu toàn bộ các dòng.

Ví dụ, điều khoản quy định hai người trong 14 ngày của tháng 4. Với đơn giá 30.000 VND/người-tháng, dòng phí ghi `quantity` là `"0.9333333333"`. Thành tiền tính theo tỷ lệ chính xác 30.000 × 2 × 14/30 = 28.000 VND. Nếu dòng phí chỉ tính một người, 30.000 × 1 × 14/30 = 14.000 VND vẫn đúng về số học nhưng sai số người theo điều khoản. Kết quả đối chiếu là `Missing` vì thiếu bằng chứng hợp lệ cho đoạn thuê đó.

**Ví dụ tháng 4.** Tiền thuê 3.000.000 × 14/30 = 1.400.000 VND. Điện 1 kWh giá 10,50 VND và phụ thu 20,50 VND cùng dư 0,50. Dù đọc phụ thu trước, hệ thống vẫn phân bổ 11 VND cho điện và 20 VND cho phụ thu. Nếu ghi 10 và 21 VND thì tổng vẫn là 1.400.031 VND, nhưng mỗi dòng lệch một đồng.

- `Missing` nghĩa là thiếu căn cứ hợp lệ để xác nhận nghĩa vụ, kể cả khi hóa đơn tồn tại nhưng phân bổ sai như trên. Kết quả cho đoạn thuê đó có tham chiếu bằng chứng rỗng.
- `ValidZero` cần hóa đơn hợp lệ có `status` là `NoPaymentRequired`, `paidAt=null` và tổng hiển thị bằng 0. Ví dụ, riêng tiền thuê 1.400.000 VND và khoản giảm −1.400.000 VND bù hết cho nhau. Nếu giảm thêm 0,01 VND, tổng chính xác âm nên kết quả là `Missing` dù làm tròn thành 0.

## Kỳ đầu từ hợp đồng ký mẫu

Trong `Testing`, sau khi hai bên [ký mẫu](sample-signing.md), chờ phiên ký chuyển sang `Completed`. [Xác nhận cọc](sample-deposit-confirmation.md) và đối soát bản ký cuối là việc nội bộ. Chỉ bộ thử chỉnh đồng hồ và gọi xử lý vòng đời hợp đồng. Web không có API cho các bước này.

Trong ví dụ, hợp đồng chuyển từ `Signed` sang `Active` lúc 00:00 giờ Việt Nam ngày bắt đầu thuê. Cọc vẫn là `Held`. Tiền thuê **trả sau**. Kỳ đầu tính từ ngày bắt đầu thuê đến trước ngày đầu tháng sau hoặc ngày kết thúc hợp đồng nếu sớm hơn.

1. Chủ gọi `POST /api/landlord/invoices/preview` với `contractId` của hợp đồng và `billingMonth` là tháng bắt đầu thuê. Mẫu chỉ có tiền thuê nên gửi `readings: []` và `adjustments: []`. Trước 00:00 giờ Việt Nam ngày `issuableFrom`, xem trước trả 200 với `canIssue=false` và `not_yet_issuable`. Phát hành sớm trả 409 `invoice_too_early`, chưa tạo hóa đơn.
2. Đến mốc đó, chủ xem trước lại. Khi `canIssue=true`, thêm `id` và gọi `POST /api/landlord/invoices`. Lần đầu trả 201, gửi lại cùng lệnh trả 200. Khách gọi phát hành nhận 403.
3. Chủ đọc `GET /api/landlord/invoices/{id}`, khách đứng tên đọc `GET /api/invoices/{id}` bằng cùng ID hóa đơn. Mẫu có `status=Unpaid`, `revision=1` và một dòng `Rent` tính theo số ngày thuê trong tháng. Hiển thị `total` và `dueDate` từ API.

### Kiểm thử thanh toán mẫu sau khi phát hành

Web chỉ đọc hóa đơn qua hai GET ở bước 3. Ứng dụng mặc định chưa có API HTTP thu tiền hóa đơn, tạo QR hay đọc biên nhận. Không hiển thị trạng thái đã trả dựa trên kết quả của bộ thử.

Bộ thử lấy `total` từ GET của khách đứng tên, đối chiếu với các dòng và phiên bản đã lưu. Hai kịch bản độc lập cùng bắt đầu từ bản `Unpaid` đó.

- **Tiền mặt.** `RentPaymentSimulator.ConfirmCash` kiểm quyền chủ và số tiền VND. Biên nhận ghi `PaidAt` lúc chủ xác nhận. Gửi lại cùng `RequestId` và nội dung vẫn phải qua kiểm tra quyền và trả lại biên nhận cũ. Đổi số tiền với cùng mã gây xung đột. Gửi mã khác sau khi đã ghi nhận thì phải đối soát.
- **Chuyển khoản mẫu.** Khách đứng tên yêu cầu QR mô phỏng. Khi báo có đã xác minh khớp đích nhận, phiên bản và số tiền, biên nhận ghi `PaidAt` theo giờ tiền vào. Phát lại báo có giữ nguyên biên nhận. Nếu chủ tiếp tục xác nhận tiền mặt, bộ mô phỏng trả `ReviewRequired` với lý do `CashAfterTransfer`, không tạo biên nhận thứ hai.

Biên nhận chỉ tồn tại trong từng bộ mô phỏng. Ngay sau hai kịch bản mô phỏng, PostgreSQL và cả hai GET vẫn trả `status=Unpaid`, `paidAt=null`.

[POST giữ chỗ cho yêu cầu QR mẫu](sample-invoice-qr.md) chỉ mở trong `Testing` khi đăng ký `ISampleInvoiceQr` qua DI. Bộ thử dùng `TestServer` hoặc Kestrel trên địa chỉ loopback với dữ liệu giả và schema PostgreSQL riêng.

Trong ca Kestrel loopback, khách đứng tên gửi `POST sample-qr` hai lần cho cùng phiên bản hóa đơn kỳ đầu. Cả hai lần đều trả `Reserved` với cùng `paymentRequestId`. Thao tác này không tạo mã QR, không thu tiền và không chuyển hóa đơn sang `Paid`.

Bộ thử [xác minh nội bộ một khoản chuyển mẫu](sample-invoice-transfer.md) cho đúng hóa đơn kỳ đầu. Khi báo có còn là `Candidate`, hóa đơn vẫn là `Unpaid`. Sau khi xác minh khớp và lưu thành công, cả hai GET trả `Paid` với `paidAt` là thời điểm ghi có. Các kỳ sau dùng [POST xác nhận tiền mặt mẫu](sample-cash.md).

## Sửa, bỏ sửa và hủy

**Mở hoặc lấy lại phiên** bằng `POST /api/landlord/invoices/{id}/edit` với `{"revision":1}`. Lấy phiên bản đang xem từ chi tiết. Chỉ phản hồi mở phiên trả `editToken`. Giữ mã trong phiên làm việc, tránh ghi mã vào log. Nếu tải lại trang khi đang sửa, gọi lại thao tác mở với phiên bản hiện tại để lấy mã.

```json
{"id":"8ac069cc-f3e2-4477-a1ea-59c7b59571ec","revision":1,"status":"Unpaid","isBeingEdited":true,"editToken":"<token>"}
```

**Đối chiếu hồ sơ ký Q16.** Hợp đồng cần đúng một phiên ký gốc. Tệp gốc và tệp đã ký phải khác nhau, đúng loại và cùng thuộc hợp đồng đó. Nếu có phiên trùng, tệp sai loại hoặc tệp cuối thuộc hợp đồng khác, chủ không thấy lời nhắc và cả xem trước lẫn phát hành đều trả 409 `invoice_terms_changed`. Web cần tải lại hồ sơ sau khi dữ liệu được đối chiếu.

**Phiên sửa đang mở cho kỳ trước.** Trong [ca sửa hóa đơn tháng 04](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.EarlyEndEditing.cs), chủ đã mở phiên sửa trước khi hai bên đổi ngày kết thúc từ 01/06 sang 15/05/2027. Mở lại với `revision=1` trả cùng `editToken`. Xem trước với chỉ số điện từ `120` đến `146` cho tổng mới, vẫn tính từ 01/04 đến trước 01/05. Bỏ sửa trả 200, chỉ xóa mốc mở phiên. Hóa đơn đã công bố giữ nguyên người trả, phiên bản và các dòng tiền. Ca này không thực hiện lưu bản sửa.

**Xem trước bản sửa** bằng `POST /api/landlord/invoices/preview`. Dùng `invoiceId` để chọn nhánh sửa. Gửi đủ hai mảng vì bỏ mảng được hiểu là danh sách rỗng. Phản hồi có thêm `currentDueDate` nếu có hạn cũ. `dueDate` là hạn dự kiến khi phát hành bản sửa.

```json
{
  "invoiceId": "8ac069cc-f3e2-4477-a1ea-59c7b59571ec",
  "revision": 1, "editToken": "<token>",
  "readings": [{"serviceTypeId":"875cb238-3436-48d9-9321-c37d04897485","startReading":"120","endReading":"146"}],
  "adjustments": []
}
```

**Phát hành bản sửa** bằng `PUT /api/landlord/invoices/{id}`. ID nằm trên đường dẫn. Trước khi PUT thành công, khách vẫn xem bản đã phát hành.

```json
{
  "revision": 1, "editToken": "<token>",
  "readings": [{"serviceTypeId":"875cb238-3436-48d9-9321-c37d04897485","startReading":"120","endReading":"146"}],
  "adjustments": []
}
```

```json
{"revision":2,"status":"Unpaid","total":4164000,"isBeingEdited":false}
```

**Bỏ phiên thay vì lưu** bằng `DELETE /api/landlord/invoices/{id}/edit?revision=1&editToken={token}`. Mã hóa URL cho token. Giữ nguyên phiên bản, tiền và các dòng đã công bố. Nếu phụ lục đổi giá đã áp dụng khi đang sửa, chủ có thể lấy lại phiên cũ và bỏ sửa khi người trả vẫn phù hợp. Không dùng mã cũ cho phiên mới.

**Hủy hóa đơn** bằng `POST /api/landlord/invoices/{id}/cancel`. Gửi lý do từ 1 đến 1.000 ký tự sau khi bỏ khoảng trắng hai đầu. Nếu đang sửa, phải kèm mã phiên. Nếu chưa mở phiên, bỏ hẳn trường `editToken`. Ví dụ khi còn ở phiên bản 1

```json
{"revision":1,"reason":"Sai chỉ số","editToken":"<token>"}
```

```json
{"revision":1,"status":"Cancelled","isBeingEdited":false,"cancellationReason":"Sai chỉ số"}
```

## Xử lý lỗi

Đọc `code` để chọn hành động. Khi xem trước, HTTP 200 với `canIssue=false` vẫn cần hiển thị lỗi. Ví dụ dưới đây cũng minh họa cách tìm dòng khi API trả 422 lúc phát hành.

```json
{
  "canIssue": false, "total": null, "items": [],
  "issues": [{
    "code": "reading_missing", "serviceTypeId": "875cb238-3436-48d9-9321-c37d04897485",
    "adjustmentIndex": null, "message": "Vui lòng nhập đủ chỉ số đầu và cuối kỳ của Điện."
  }]
}
```

`issues[].adjustmentIndex` tính từ 0. Các mã theo dòng gồm `reading_missing`, `reading_invalid`, `reading_conflict`, `adjustment_invalid`, `adjustment_description_invalid`. Các mã còn lại gồm `not_yet_issuable`, `total_negative`, `total_too_large`, `service_price_missing`, `occupants_invalid`, `data_invalid`.

```json
{"status":409,"code":"invoice_revision_conflict","title":"Phiên bản hóa đơn đã thay đổi. Vui lòng tải lại."}
```

| HTTP | Mã | Cách xử lý |
|---|---|---|
| 400 | `invoice_invalid_filter`, `invoice_invalid_request` | Kiểm tra bộ lọc, JSON, ID, kỳ, revision từ 1 hoặc lý do hủy. |
| 401, 403 | `invoice_sign_in_required`, `invoice_action_forbidden` | Đăng nhập lại hoặc ẩn thao tác thiếu quyền. |
| 404 | `invoice_not_found`, `invoice_contract_not_found` | Hóa đơn hoặc hợp đồng không có trong phạm vi đọc. Trở về danh sách. |
| 409 | `invoice_contract_not_billable`, `invoice_period_unavailable`, `invoice_terms_changed` | Đọc lại hợp đồng, kỳ thuê và phụ lục. |
| 409 | `invoice_too_early`, `invoice_already_issued` | Hiển thị `issuableFrom` hoặc mở hóa đơn hiện có bằng `invoiceId`. |
| 409 | `invoice_reading_conflict` | So chỉ số với kỳ liền kề theo `issues`. |
| 409 | `invoice_request_conflict` | Đối chiếu lệnh gốc trước khi thử lại. |
| 409 | `invoice_revision_conflict`, `invoice_edit_conflict`, `invoice_not_being_edited` | Đọc lại chi tiết và kiểm tra phiên. Không ghi đè bản mới. |
| 409 | `invoice_locked` | Dừng thay đổi, kiểm tra trạng thái hóa đơn. |
| 415 | `invoice_invalid_content_type` | Gửi JSON. |
| 422 | `invoice_incomplete` | Hiển thị từng lỗi trong `issues` nếu có. |
| 429 | `auth_rate_limited` | Chờ theo `Retry-After` khi có. |
| Khác | `invoice_request_failed` | Đọc lại trạng thái trước khi thử lại. |

Đối chiếu [route và mã lỗi](../../src/Tronee.Api/Features/Billing/InvoiceEndpoints.cs), [trường dữ liệu và quyền đọc](../../src/Tronee.Api/Features/Billing/InvoiceQueries.cs), [phát hành](../../src/Tronee.Api/Features/Billing/InvoiceIssuing.cs), [phiên sửa](../../src/Tronee.Api/Features/Billing/InvoiceEditing.cs) và [kiểm thử PostgreSQL](../../tests/Tronee.IntegrationTests/Billing/).
