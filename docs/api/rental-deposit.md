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
