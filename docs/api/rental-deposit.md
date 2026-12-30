# Web | Khoản cọc của người yêu cầu thuê

Sau khi gửi yêu cầu bằng `POST /api/rental-requests`, dùng trường `id` trong phản hồi. Chủ chấp nhận bằng `POST /api/landlord/rental-requests/{id}/accept`. Khi vào màn hình cọc hoặc mở thông báo DepositDue, khách đọc lại số tiền và trạng thái từ máy chủ.

## GET /api/rental-requests/{id:guid}/deposit

Chỉ tài khoản có quyền Tenant đã đăng nhập và là người gửi yêu cầu. Dùng Bearer token như khi xem yêu cầu. Không gửi body, số tiền, ID người thuê hay thông tin ngân hàng. Phản hồi của trình xử lý có `Cache-Control: private, no-store`. Không lưu vào bộ nhớ đệm.

```http
GET /api/rental-requests/fee1abe5-3eca-45de-aec8-16d817a57c12/deposit
Authorization: Bearer <access-token>
```

Ví dụ 200 sau khi chủ chấp nhận

```json
{
  "rentalRequestId": "fee1abe5-3eca-45de-aec8-16d817a57c12",
  "requestStatus": "Accepted",
  "status": "PendingPayment",
  "amount": 8000000,
  "currency": "VND",
  "paymentDeadlineAt": "2027-01-05T02:00:00+00:00",
  "nextAction": "PaymentUnavailable"
}
```

Số tiền là tiền cọc trong điều khoản đã chốt lúc gửi. Đọc paymentDeadlineAt từ máy chủ. Trong ví dụ, hạn là 09:00 ngày 05/01/2027 giờ Việt Nam. Không tính lại từ thời điểm mở thông báo. Yêu cầu có thể ở trạng thái Accepted, Cancelled hoặc Expired khi có cọc. Trạng thái cọc độc lập với trạng thái yêu cầu.

| status | nextAction | Web hiển thị |
|---|---|---|
| PendingPayment | PaymentUnavailable | Chưa mở kênh đóng cọc. Không tạo QR hoặc mời chuyển tiền |
| PendingPayment | AwaitResolution | Đã có tín hiệu thanh toán hoặc yêu cầu thanh toán, chờ kiểm tra. Không kết luận đã thu, không giục trả lần nữa hoặc báo quá hạn |
| PendingPayment | DeadlineReached | Đã đến hạn theo đồng hồ máy chủ, chờ kết quả xử lý giữ chỗ |
| Held | ViewContract | Cọc đang giữ. Đọc danh sách hợp đồng, có thể đang tạo |
| Cancelled, Expired, Settled | None | Hiển thị kết quả cuối. Không yêu cầu nộp thêm |

Tín hiệu chờ được ưu tiên hơn mốc hết hạn. GET không làm thay đổi dữ liệu. Đọc canWithdraw từ `GET /api/rental-requests/{id}`. Khi khách chọn rút, gọi `POST /api/rental-requests/{id}/withdraw` không body. Nếu nhận 409 rental_withdrawal_blocked thì tải lại cả yêu cầu và khoản cọc. Không suy quyền từ nextAction.

| HTTP | code | Xử lý |
|---|---|---|
| 401 | rental_sign_in_required | Đăng nhập lại |
| 403 | rental_action_forbidden | Không đủ quyền Tenant |
| 404 | rental_request_not_found | Không tồn tại, không thuộc tài khoản hoặc chưa phát sinh cọc. Quay về danh sách yêu cầu |

Ví dụ lỗi 404, trích các trường dùng trên Web

```json
{"status":404,"code":"rental_request_not_found","title":"Không tìm thấy yêu cầu thuê."}
```

Các tình huống cần kiểm tra gồm khách khác, khách chưa đăng nhập, yêu cầu đang chờ duyệt, đọc lặp sau chấp nhận, đúng hạn, tín hiệu chờ tại hạn, đã giữ và đã hủy. Không phát sinh tiền hoặc hợp đồng khi đọc.

## POST /api/rental-requests/{id:guid}/deposit/sample-checkout

Chỉ dùng trong bộ kiểm thử cô lập. Máy chủ Testing phải đăng ký một `SampleDepositFund` với đúng tài khoản và kết nối mẫu của bộ kiểm thử. Các máy chủ khác và cấu hình mặc định không có đường dẫn này. Không bật nút trên Web thật. GET vẫn báo PaymentUnavailable khi chưa có tín hiệu.

Sau khi chủ chấp nhận, người gửi có quyền Tenant có thể mở yêu cầu thanh toán mẫu trước hạn. Gửi Bearer token, không kèm tham số truy vấn. Gửi đối tượng JSON rỗng. Máy chủ tự chọn số tiền, tài khoản, mã tham chiếu và thời hạn.

```http
POST /api/rental-requests/fee1abe5-3eca-45de-aec8-16d817a57c12/deposit/sample-checkout
Authorization: Bearer <access-token>
Content-Type: application/json

{}
```

Ví dụ 200 khi mở hoặc thử lại cùng yêu cầu còn đủ điều kiện

```json
{
  "rentalRequestId": "fee1abe5-3eca-45de-aec8-16d817a57c12",
  "paymentRequestId": "e78e39a8-0991-469c-9ab7-7c8a43e36947",
  "amount": 8000000,
  "currency": "VND",
  "paymentDeadlineAt": "2026-12-30T03:00:00+00:00",
  "sampleOnly": true,
  "nextAction": "AwaitResolution"
}
```

Hiển thị “Đã mở yêu cầu mẫu, chưa thu tiền”. Không tạo QR, chuyển tiền hay xác nhận đã cọc. GET trả PendingPayment và AwaitResolution ngay sau khi mở. Yêu cầu mẫu đã lưu có thể chặn rút yêu cầu thuê. Không dùng dữ liệu thật. Khi mất phản hồi, thử lại cùng ID trước hạn sẽ dùng lại cùng paymentRequestId nếu chưa có tín hiệu mới. Không lưu vào bộ nhớ đệm.

| HTTP | code | Xử lý |
|---|---|---|
| 400 | rental_invalid_request | Bỏ dữ liệu bổ sung |
| 401, 403 | như GET | Kiểm tra phiên và quyền |
| 404 | rental_request_not_found | Không tìm thấy khoản cọc thuộc tài khoản hoặc kênh mẫu không mở |
| 409 | rental_sample_checkout_unavailable | Tải lại GET. Khi đã tới ngày nhận phòng theo giờ Việt Nam mà bên trước chưa bàn giao, hệ thống chặn cả mở mới và gọi lại, kể cả khi phải chờ khóa qua nửa đêm. Yêu cầu đã có vẫn giữ nguyên mã và giờ tạo. Không tự thử lại khi đã hết hạn, trạng thái thay đổi, có bằng chứng giao dịch hoặc cấu hình mẫu không hợp lệ |
| 429 | | Chờ trước khi thử lại |

## Kiểm thử qua Kestrel trên loopback

Mỗi ca chỉ chạy Kestrel tại `127.0.0.1` trên cổng tạm trong môi trường `Testing` của bộ thử. Fixture dùng dữ liệu tổng hợp, khởi động máy chủ khi bắt đầu và dừng khi kết thúc. Không kết nối DEV, không mở cổng công khai, không thu tiền hay ký thật.

Người thuê và chủ đăng nhập qua HTTP lấy token riêng. Người thuê tạo yêu cầu thuê, chủ chấp nhận, rồi người thuê mở yêu cầu cọc mẫu. Hai ca kiểm tra các mốc khác nhau.

- `SampleCheckoutOverLoopbackUsesOnlyAuthenticatedHttp` kiểm tra hai lần mở dùng lại cùng `paymentRequestId` và dừng ở `PendingPayment` với `AwaitResolution`. Chưa có giao dịch ngân hàng hay hợp đồng.
- `SampleCheckoutAndSignaturesShareOneLoopbackHost` tiếp tục trên cùng máy chủ. Fixture [ghi nhận và đối soát khoản thu mẫu](sample-deposit-confirmation.md) qua dịch vụ nội bộ. Web không gửi bằng chứng hoặc xác nhận tiền vào qua HTTP. Sau khi cọc chuyển sang `Held` và hợp đồng được tạo, hai bên [ký mẫu và đọc lại cùng phiên](sample-signing.md#từ-mở-cọc-đến-hoàn-tất-phiên-trên-loopback). Ca này tiếp tục đến ngày nhận phòng, thu tiền mặt mẫu cho các kỳ hóa đơn và [ghi nhận trả phòng](sample-return.md) trên cùng máy chủ. Khi chủ gửi lại yêu cầu, cả hai bên vẫn thấy thời điểm trả phòng ban đầu. Cọc vẫn ở trạng thái `Held` và hợp đồng đang `AwaitingHandover` tại bước này.
