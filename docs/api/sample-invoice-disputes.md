# Tranh chấp hóa đơn mẫu

Khách đứng tên hóa đơn có thể mở tranh chấp kèm lý do. Admin chỉ xem danh sách hồ sơ. Đây là luồng riêng với [phản đối đề xuất chia cọc](sample-deposit-objections.md).

Hai đường dẫn chỉ dùng trên `TestServer` trong môi trường `Testing` có đăng ký `ISampleInvoiceDisputes` qua DI. Hồ sơ mẫu dùng schema riêng. Chỉ dùng dữ liệu giả, kể cả lý do. Không dùng DEV, tiền thật hay chữ ký thật. Gửi `Authorization: Bearer <token>` cho cả hai yêu cầu.

## Khách mở tranh chấp

`POST /api/invoices/{id:guid}/sample-disputes`

Người gửi phải có quyền `Tenant` và có ID trùng `BillToUserId` của hóa đơn. Lấy `id` và `revision` từ [chi tiết hóa đơn](invoices.md) qua `GET /api/invoices/{id}`. Cho phép gửi khi hóa đơn còn hiệu lực ở trạng thái `Unpaid`, `Paid` hoặc `NoPaymentRequired`.

Không gửi query. Dùng `Content-Type: application/json` và gửi đúng hai trường, mỗi trường một lần.

```json
{
  "revision": 2,
  "reason": "  Chỉ số điện cuối kỳ khác số trên biên bản.  "
}
```

- `revision` là số nguyên dương của bản khách vừa xem.
- `reason` là chuỗi bắt buộc, không chứa ký tự điều khiển, kể cả tab và xuống dòng. Sau khi bỏ khoảng trắng ở hai đầu, chuỗi phải có từ 1 đến 500 giá trị vô hướng Unicode (Unicode scalar). Trên Web, dùng `Array.from(reason.trim()).length` để đếm và kiểm tra ký tự điều khiển trên chuỗi gốc.

HTTP 200 trả trực tiếp năm trường sau. `createdAt` là thời điểm mở hồ sơ theo UTC.

```json
{
  "disputeId": "e39b9e13-4091-47f6-a3a3-afeb0a6622d2",
  "invoiceId": "8ac069cc-f3e2-4477-a1ea-59c7b59571ec",
  "revision": 2,
  "status": "Open",
  "createdAt": "2027-05-02T08:30:00Z"
}
```

Nếu mất phản hồi, gửi lại cùng yêu cầu. Với cùng hóa đơn còn hiệu lực, đúng phiên bản hiện hành và cùng lý do sau khi bỏ khoảng trắng ở hai đầu, máy chủ trả lại HTTP 200 với cùng `disputeId` và `createdAt`. Không tự chuyển lý do sang phiên bản mới.

## Admin xem danh sách

`GET /api/admin/sample-invoice-disputes?offset=0`

Cần vai trò `Admin`, xác thực đa yếu tố (MFA) và quyền `Disputes` ở phạm vi `Global`. Chỉ gửi `offset` là số nguyên từ 0 đến 10000, tính cả hai đầu. Danh sách xếp hồ sơ mới nhất trước, mỗi trang tối đa 20 hồ sơ. Mỗi mục chỉ thêm `reason` đã bỏ khoảng trắng ở hai đầu vào năm trường của kết quả POST.

```json
{
  "items": [
    {
      "disputeId": "e39b9e13-4091-47f6-a3a3-afeb0a6622d2",
      "invoiceId": "8ac069cc-f3e2-4477-a1ea-59c7b59571ec",
      "revision": 2,
      "status": "Open",
      "createdAt": "2027-05-02T08:30:00Z",
      "reason": "Chỉ số điện cuối kỳ khác số trên biên bản."
    }
  ],
  "total": 1,
  "offset": 0,
  "limit": 20
}
```

Không ghi lý do vào nhật ký. API mẫu không có thao tác duyệt hoặc đóng hồ sơ. Web không giả định việc hủy hay thay thế hóa đơn sẽ xử lý tranh chấp.

## Xử lý lỗi

| HTTP | `code` | Cách xử lý trên Web |
|---|---|---|
| 400 | `invoice_invalid_request` | Kiểm tra query và hai trường của POST. |
| 400 | `invoice_invalid_filter` | Kiểm tra `offset` của GET. |
| 404 | `invoice_not_found` | Dừng gửi nếu không tìm thấy hóa đơn hoặc hóa đơn ngoài phạm vi của khách. |
| 409 | `invoice_dispute_unavailable` | Phiên bản đã cũ, hóa đơn đã hủy hoặc hồ sơ đã có với nội dung khác. Tải lại chi tiết và để khách xem lại. |
| 415 | `invoice_invalid_content_type` | Gửi POST với `Content-Type: application/json`. |

## Ảnh hưởng đến chi cọc mẫu

Khi đã có đủ hóa đơn cho mọi kỳ, kể cả kỳ cuối, [GET review](sample-proposal-review.md) ưu tiên `invoiceStatus` theo thứ tự `Disputed`, `Editing`, `Outstanding`, `Clear`. Nếu có hồ sơ tranh chấp hóa đơn đang mở, hiển thị `invoiceStatus: "Disputed"` riêng với `responseStatus` của đề xuất chia cọc.

Hồ sơ đang mở chặn cả lần chi mới và lần thử chi lại cho hợp đồng liên quan. Vẫn tiếp tục tra cứu kết quả lệnh đã có. Không tự đảo lệnh, gửi lại lệnh hay hiển thị phần chưa chi là đã tất toán.
