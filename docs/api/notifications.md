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

### Mở lời mời ở cùng

Với `context` là `occupancy` và `kind` là `occupant-invited`, gọi `resolve` bằng mã thông báo. Khi `workspace` là `tenant` và `hint.type` là `occupancy-invitation`, dùng `hint.id` để [đọc lời mời](occupancy.md) qua `GET /api/contracts/occupancy-invitations/{invitationId}`. Người được mời chưa có quyền xem hợp đồng hoặc hóa đơn nhờ thông báo này.

Chỉ gọi `confirm-opened` với cùng `hint` sau khi trang lời mời đã mở thành công. Thao tác này đánh dấu đã đọc thông báo. Việc xác nhận ở cùng là thao tác riêng. Từ 00 giờ ngày hết hợp đồng theo giờ Việt Nam, `resolve` và `confirm-opened` trả 410 `notification_target_expired` cho đúng người nhận khi lời mời đang chờ hết hạn. Nếu không còn quyền xem lời mời, hai thao tác trả 404 `notification_target_unavailable`. Giữ thông báo chưa đọc nếu chưa mở được trang.

### Q15 · Mở đề xuất chia cọc và bàn giao mẫu

Các đích dưới đây chỉ mở trong môi trường `Testing` khi bộ thử đăng ký `ISampleProposalStore` qua DI. Cấu hình mặc định và mọi môi trường ngoài `Testing` không mở thêm các đích này. Riêng phản đối cần đăng ký thêm cả `ISampleConfirmationStore` và `ISampleObjectionStore`.

Đối chiếu `kind` của mục trong hộp thư với `hint.type` từ `resolve`. Sau khi kiểm tra quyền thành công, chuyển sang `workspace` mà `resolve` trả về, giữ nguyên workspace mặc định. Với cả bốn loại thông báo, `hint.id` là UUID hợp đồng mẫu, cũng là mã yêu cầu thuê.

| `kind` | `hint.type` | `tenant` (khách đang đứng tên) | `landlord` (chủ đang quản lý) |
| --- | --- | --- | --- |
| `deposit-proposed` | `deposit` | `GET /api/contracts/{hint.id}/sample-deposit-proposals` | `GET /api/landlord/contracts/{hint.id}/sample-deposit-proposals` |
| `deposit-objected` | `deposit` | `GET /api/contracts/{hint.id}/sample-deposit-proposals` | `GET /api/landlord/contracts/{hint.id}/sample-deposit-proposals` |
| `deposit-settled` | `deposit` | `GET /api/contracts/{hint.id}/sample-deposit-proposals` | `GET /api/landlord/contracts/{hint.id}/sample-deposit-proposals` |
| `handover-changed` | `handover` | `GET /api/contracts/{hint.id}` | `GET /api/landlord/contracts/{hint.id}` |

- `DepositProposed`, `DepositObjected` và `DepositSettled` cùng dùng đích `deposit` để đọc [đề xuất mới nhất](sample-deposit-proposals.md), kể cả khi mở thông báo của bản cũ. Các thông báo cọc khác không đi tới GET đề xuất.
- Giống `DepositProposed`, `DepositObjected` gửi một thông báo cho chủ và một cho khách đang đứng tên. Mỗi bên phản đối lần đầu trên mỗi bản đều tạo một cặp thông báo riêng. Phát lại không gửi thêm. Thông báo không chứa lý do.
- Với `deposit-objected`, sau khi đọc đề xuất, nối `/{proposalId}/objections` vào đường dẫn GET tương ứng trong bảng để đọc [trạng thái phản đối](sample-deposit-objections.md) của bản hiện hành. Chỉ hiển thị khi `contractId`, `proposalId` và `revision` khớp với đề xuất vừa đọc. Nếu bản đã đổi, tải lại đề xuất trước khi đọc lại phản đối.
- Với `deposit-settled`, sau khi đọc đề xuất hiện hành, nối `/{proposalId}/review` vào đường dẫn GET của cùng vai trò. Dùng `proposalId` vừa nhận. Chỉ hiển thị [kết quả tất toán mẫu](sample-proposal-review.md#tất-toán-bản-8) khi `contractId`, `proposalId` và `revision` khớp với đề xuất và `payoutStatus` là `Paid`. Nếu bản đã đổi, tải lại từ bước đọc đề xuất.
- Với `handover-changed`, đọc `returnedAt` ở cấp ngoài cùng của [chi tiết hợp đồng](sample-return.md) để hiển thị giờ trả phòng.

### Kiểm tra hộp thư trên Kestrel loopback

Sau [hai lệnh chi mẫu của bản 1](sample-payout-cases.md#tất-toán-bản-1-trên-kestrel-loopback), tiếp tục trên cùng máy chủ `Testing`. Với hợp đồng vừa tất toán, cần đúng hai thông báo `DepositSettled`, một cho chủ (`landlord`) và một cho khách (`tenant`). Mỗi bên dùng token của mình và chỉ thực hiện hai thao tác sau.

1. Gọi `GET /api/notifications?workspace={workspace}&limit=100` với vai trò tương ứng. Tìm đúng một mục `kind = deposit-settled`, đúng `workspace`, `context = rental`, `readAt = null` và không có `hint`.
2. Lấy `id` của mục đó làm `noticeId` cho `GET /api/notifications/{noticeId}/resolve`. Kiểm tra `status = available`, đúng `workspace`, `hint.type = deposit` và `hint.id` trùng mã hợp đồng.

Dừng ở `resolve`. Cả hai thông báo vẫn có `readAt = null`. Các ca trên [TestServer](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.SettledInbox.cs) tiếp tục kiểm tra việc mở đích, lỗi sai người nhận hoặc sai `hint` và ghi thời điểm đọc qua `confirm-opened`.

### Mở kết quả tất toán trên Web

Khi mở [thông báo tất toán mẫu](sample-payout-attempts.md#thông-báo-tất-toán-mẫu), máy chủ kiểm tra lại quyền hiện tại và dữ liệu sổ cọc ở cả `resolve` và `confirm-opened`. Nếu người nhận mất quyền hoặc sổ thiếu chứng từ, sai liên kết lệnh cuối hay không khớp số tiền đã chi, máy chủ trả lỗi và giữ nguyên trạng thái đọc.

Chỉ gọi `confirm-opened` với nguyên `hint` sau khi tất cả các yêu cầu GET đúng vai trò đều thành công và Web đã hiển thị đích. Nếu GET thất bại, kể cả khi mất chứng từ thu cọc gốc khiến GET đề xuất trả 404, giữ nguyên trạng thái đọc.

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

Hai ca kiểm tra lại quyền và liên kết tất toán mẫu áp dụng cho cả chủ nhà và khách thuê.

- Khi máy chủ thử khởi động lại mà thiếu báo cáo của lệnh chi cuối, cả `resolve` và `confirm-opened` đều trả 404. Người nhận chưa lấy được `hint` từ `resolve`.
- Khi đề xuất bản 8 đã `Paid`, mỗi bên đã lấy `hint` từ `resolve` và xem kết quả. Ngay trước `confirm-opened`, đặt `SampleSettlements.SettledAt` trong schema thử lệch một giây so với `UpdatedAt` của khoản cọc. Giữ nguyên client, JWT và `hint` của từng bên, xác nhận trả 404 `notification_target_unavailable` và `readAt` vẫn là `null`. Khôi phục mốc cũ rồi gửi lại cùng yêu cầu, máy chủ trả 200 và ghi `readAt`.

## Lỗi

Cả ba route trả 401 khi thiếu xác thực hợp lệ. Các lỗi nghiệp vụ có trường `code` trong Problem Details. Lỗi mở đích hoặc xác nhận không đánh dấu đã đọc.

| HTTP | `code` | Khi nào |
| --- | --- | --- |
| 400 | `notification_query_invalid` | Sai workspace, limit ngoài khoảng hoặc cursor không hợp lệ |
| 400 | `notification_hint_invalid` | Thiếu hint, type rỗng hoặc dài hơn 50 ký tự, hoặc id là UUID toàn số 0 |
| 403 | `notification_target_forbidden` | Không có quyền vào workspace hoặc nguồn đích trả về lỗi quyền truy cập |
| 404 | `notification_target_unavailable` | Thông báo không tồn tại, thuộc người khác, đích chưa khả dụng hoặc hint không khớp. Với hai đích mẫu Q15, trả 404 khi tài khoản còn quyền vào workspace nhưng không còn xem được bản ghi |
| 404 | `notification_target_deleted` | Đích đã bị xóa |
| 410 | `notification_target_expired` | Đích đã hết hạn |
