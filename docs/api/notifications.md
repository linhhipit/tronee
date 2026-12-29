# Hộp thư thông báo trên Web

Cả ba route dùng `Authorization: Bearer <token>` của người nhận. Hộp thư chung cho cả tài khoản. Hai lệnh GET giữ nguyên trạng thái đọc. Trong đường dẫn dưới đây, `{noticeId}` là UUID thông báo lấy từ `items[].id`.

## 1. Đọc hộp thư

`GET /api/notifications?workspace=tenant&limit=20`

- `workspace` nhận `all` (mặc định), `tenant` hoặc `landlord`. Bộ lọc chỉ áp dụng cho `items`. Số chưa đọc trong `unread` luôn tính trên toàn tài khoản và từng vai trò, độc lập với trang hiện tại.
- `limit` từ 1 đến 100, mặc định 20. Kết quả xếp giảm dần theo `createdAt`, rồi theo `id` nếu trùng thời điểm.
- Bỏ `cursor` ở trang đầu. Để lấy trang sau, giữ bộ lọc và truyền nguyên giá trị `nextCursor` vào `cursor`. Dừng khi `nextCursor` là `null`.

Ví dụ HTTP 200 đã rút gọn sau khi [xác nhận tiền mặt mẫu](sample-cash.md) trong môi trường Testing. Ở đây chỉ minh họa một mục và số chưa đọc tương ứng. Hộp thư thực tế của khách còn có thông báo phát hành hóa đơn. Người thuê và chủ trọ nhận thông báo riêng. Đây là bản xem trước của người thuê, chưa đọc (`readAt: null`), không chứa `hint` hay mã hóa đơn.

```json
{
  "items": [{
    "id": "031c5b81-547b-43bd-9327-76885cfbcef0",
    "workspace": "tenant",
    "kind": "payment-result",
    "context": "payment",
    "title": "Có kết quả thanh toán",
    "body": "Mở Tronee để xem kết quả.",
    "createdAt": "2027-03-01T03:00:00Z",
    "readAt": null
  }],
  "unread": {"all": 1, "tenant": 1, "landlord": 0},
  "nextCursor": null
}
```

## 2. Kiểm tra quyền và mở đích

`GET /api/notifications/{noticeId}/resolve`

Máy chủ kiểm tra người nhận, quyền vào workspace và quyền hiện tại trên bản ghi. Ví dụ HTTP 200

```json
{
  "status": "available",
  "workspace": "tenant",
  "hint": {"type": "invoice", "id": "8ac069cc-f3e2-4477-a1ea-59c7b59571ec"}
}
```

Với `hint.type` là `invoice`, dùng `workspace` vừa trả về để chọn đường dẫn [chi tiết hóa đơn](invoices.md). Việc mở từ thông báo không thay đổi workspace mặc định.

| Workspace | Quyền xem | Đường dẫn |
| --- | --- | --- |
| `tenant` | Người thuê đứng tên hóa đơn | `GET /api/invoices/{hint.id}` |
| `landlord` | Chủ hiện tại của nơi thuê | `GET /api/landlord/invoices/{hint.id}` |

Chỉ dùng hai đường dẫn trên khi loại đích và vai trò khớp. Lấy trạng thái thanh toán từ chi tiết hóa đơn. Mở thông báo không gọi lại `sample-cash`.

## 3. Xác nhận đã mở

`POST /api/notifications/{noticeId}/confirm-opened`

Chỉ gửi sau khi mở đúng đích thành công. Gửi lại `hint` từ `resolve` với `Content-Type: application/json` (tối đa 4096 byte).

```json
{"hint":{"type":"invoice","id":"8ac069cc-f3e2-4477-a1ea-59c7b59571ec"}}
```

Máy chủ đối chiếu đích và kiểm tra lại quyền trước khi đánh dấu đã đọc. HTTP 200 trả thời điểm đọc đầu tiên, kể cả khi gửi lại thành công.

```json
{"readAt":"2027-03-01T03:01:00Z"}
```

## Lỗi

Cả ba route trả 401 khi thiếu xác thực hợp lệ. Các lỗi nghiệp vụ có trường `code` trong Problem Details. Lỗi mở đích hoặc xác nhận không đánh dấu đã đọc.

| HTTP | `code` | Khi nào |
| --- | --- | --- |
| 400 | `notification_query_invalid` | Sai workspace, limit ngoài khoảng hoặc cursor không hợp lệ |
| 400 | `notification_hint_invalid` | Thiếu hint, type rỗng hoặc dài hơn 50 ký tự, hoặc id là UUID toàn số 0 |
| 403 | `notification_target_forbidden` | Không có quyền vào workspace hoặc xem bản ghi |
| 404 | `notification_target_unavailable` | Thông báo không tồn tại, thuộc người khác, đích chưa khả dụng hoặc hint không khớp |
| 404 | `notification_target_deleted` | Đích đã bị xóa |
| 410 | `notification_target_expired` | Đích đã hết hạn |
