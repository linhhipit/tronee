# Xác nhận đủ tiền mặt mẫu cho hóa đơn

**Hợp đồng đang kiểm thử.** Route chỉ có trên máy chủ `Testing` khi fixture cung cấp dịch vụ xác nhận mẫu và schema PostgreSQL riêng cho ca thử. Ứng dụng thông thường và DEV không có route này. Cấu hình mặc định, migration và rào ghi `Paid` trên schema chung giữ nguyên. Thao tác không tạo QR, không nhận webhook và không tự xác nhận tiền thật.

## Yêu cầu

`POST /api/landlord/invoices/{id:guid}/sample-cash`

Gửi `Authorization: Bearer <token>` và `Content-Type: application/json`. Chỉ tài khoản `Landlord` hiện quản lý nơi thuê của hóa đơn được xác nhận. Lấy UUID hóa đơn và phiên bản đang xem từ [chi tiết hóa đơn](invoices.md).

```json
{"revision":1}
```

Không gửi query. Body phải là một đối tượng JSON chỉ có một khóa `revision`, giá trị là số nguyên dương. Máy chủ từ chối khóa trùng, trường thừa (kể cả số tiền, người xác nhận hoặc thời điểm), chuỗi số và JSON sai cú pháp.

## Xác nhận và gửi lại

Lần đầu, hóa đơn phải là `Unpaid`, đúng phiên bản, không đang sửa và không có yêu cầu thanh toán hay báo có chặn thu tiền mặt. Máy chủ đối chiếu các dòng của phiên bản này với bản ghi độc lập mà fixture lưu lúc phát hành. Chỉ xác nhận toàn bộ tổng tiền dương, tính bằng đồng Việt Nam. Không thu từng phần.

Ví dụ phản hồi HTTP 200 cho hóa đơn `8ac069cc-f3e2-4477-a1ea-59c7b59571ec`

```json
{
  "sampleOnly": true,
  "invoiceId": "8ac069cc-f3e2-4477-a1ea-59c7b59571ec",
  "revision": 1,
  "total": 4015000,
  "status": "Paid",
  "paidAt": "2027-03-01T03:00:00Z"
}
```

Máy chủ ghi `Paid` cùng thời điểm xác nhận `paidAt` theo UTC, giữ nguyên phiên bản và các dòng hóa đơn. Gửi lại cùng yêu cầu cho phiên bản đã xác nhận mẫu trả HTTP 200 với cùng biên nhận, kể cả `paidAt`. Phiên bản cũ vẫn bị từ chối dù hóa đơn đã trả.

### Thông báo trong ứng dụng

Lần xác nhận thành công đầu tiên ghi kết quả thanh toán và thông báo trong cùng giao dịch. Chủ đang quản lý và khách đứng tên hóa đơn nhận mỗi người một thông báo `payment-result` trong vai trò tương ứng. Không gửi email. Gửi lại yêu cầu không tạo thêm thông báo. Nếu xác nhận bị từ chối hoặc giao dịch bị hủy, hộp thư giữ nguyên.

1. Đọc `GET /api/notifications?workspace=tenant` hoặc `GET /api/notifications?workspace=landlord` bằng token của người nhận. Bản xem trước không chứa mã hóa đơn.
2. Khi người nhận mở thông báo, gọi `GET /api/notifications/{noticeId}/resolve`. Dùng `hint.id` khi `hint.type` là `invoice` và vai trò khớp. Chủ đọc `GET /api/landlord/invoices/{id}`, khách đọc `GET /api/invoices/{id}`. Không dùng thông báo để tự gửi lại lệnh thanh toán.
3. Chỉ sau khi mở chi tiết thành công, gọi `POST /api/notifications/{noticeId}/confirm-opened` với gợi ý vừa nhận. Ví dụ cho hóa đơn trên

```json
{"hint":{"type":"invoice","id":"8ac069cc-f3e2-4477-a1ea-59c7b59571ec"}}
```

Mỗi người chỉ mở được thông báo của mình. Nếu máy chủ từ chối quyền truy cập, giữ nguyên trạng thái chưa đọc và không đoán đích từ nội dung hiển thị.

Khi mất phản hồi, đọc lại chi tiết bằng cùng tài khoản. Nếu cần gửi lại, chỉ dùng đúng mã và phiên bản ban đầu. Khi chưa rõ kết quả, không yêu cầu khách giao tiền lần nữa.

Trong [bộ mô phỏng tiền mặt](invoices.md#kiểm-thử-thanh-toán-mẫu-sau-khi-phát-hành), biên nhận mất khi khởi động lại và hai API đọc vẫn trả `Unpaid`. Với route này, khi khởi động lại máy chủ dùng cùng schema thử, chủ và khách đứng tên vẫn đọc được `Paid` và cùng `paidAt` qua API chi tiết tương ứng.

## Lỗi

| HTTP | `code` | Khi nào |
|---|---|---|
| 400 | `invoice_invalid_request` | Có query, thiếu body, JSON sai hoặc dữ liệu không đúng quy cách. |
| 401 | `invoice_sign_in_required` | Thiếu thông tin đăng nhập hợp lệ. |
| 403 | `invoice_action_forbidden` | Tài khoản thiếu quyền Landlord. |
| 404 | `invoice_not_found` | Không tìm được hóa đơn thuộc quyền chủ hoặc hạn ký đã lưu lệch phiên. |
| 409 | `invoice_revision_conflict` | Phiên bản đã thay đổi. Đọc lại hóa đơn trước khi quyết định. |
| 409 | `invoice_locked` | Hóa đơn đang sửa, đã hủy, không cần trả, bị chặn thanh toán hoặc không xác minh được bản phát hành. |
| 415 | `invoice_invalid_content_type` | Kiểu nội dung không phù hợp. Gửi `application/json`. |
| 429 | `auth_rate_limited` | Vượt giới hạn ghi hóa đơn. Chờ theo `Retry-After` nếu có. |
| 500 | Lỗi máy chủ | Tải lại trạng thái. Không coi yêu cầu thất bại là bằng chứng chưa nhận tiền. |

## Phạm vi tự động

[Ca kiểm thử PostgreSQL](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.SampleCash.cs) cấp riêng một mốc phát hành trước khi thử thu tiền. Máy chủ thứ hai dùng cùng cơ sở dữ liệu và được cấp lại mốc đó. Khi thiếu mốc hoặc có yêu cầu QR chưa đóng, dừng xác nhận. Việc lưu mốc lâu dài, xử lý webhook và ghi phí nằm ngoài ca này.

Chạy nhóm `FullyQualifiedName~SampleCash` theo [điều kiện cô lập PostgreSQL](sample-deposit-confirmation.md#chạy-lại-trên-máy-thử). Nhóm gồm ba lượt kiểm route mặc định đóng và chín lượt trên PostgreSQL. Các ca bao gồm hóa đơn đã hủy, tổng bằng 0, bản sửa thứ hai, báo có và báo mâu thuẫn không có yêu cầu thanh toán. Khi kiểm kết quả, yêu cầu cả mười hai lượt đều chạy và đạt. Không dùng bộ đọc TRX của luồng thuê vì bộ đó chỉ nhận hai tên ca riêng của luồng thuê.
