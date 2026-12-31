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

### Mở hợp đồng từ thông báo ký

Với đích `contract`, nếu máy chủ không thể khôi phục lịch sử hợp đồng, cả `resolve` và `confirm-opened` trả 404 `notification_target_unavailable`. Ví dụ, chữ ký của người nhận chuyển giao có thời điểm trước khi mở phiên ký. Dù Web đã nhận `hint` trước đó, lần xác nhận bị từ chối vẫn giữ nguyên `readAt`. Xem [kiểm thử khôi phục](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.TransferDuplicate.cs).

### Mở lời mời ở cùng

**Bước 1.** Tìm mục có `workspace` là `tenant`, `context` là `occupancy` và `kind` là `occupant-invited`. Bản xem trước không có `hint`. Dùng `items[].id` làm `noticeId` cho `GET /api/notifications/{noticeId}/resolve`. Ví dụ phản hồi 200

```json
{
  "status": "available",
  "workspace": "tenant",
  "hint": {"type": "occupancy-invitation", "id": "ff9fddea-60e7-47cb-a237-1c799096cbcf"}
}
```

**Bước 2.** Khi ba giá trị `status`, `workspace` và `hint.type` khớp ví dụ, dùng `hint.id` làm `invitationId` cho [GET lời mời](occupancy.md#xem-lời-mời) tại `/api/contracts/occupancy-invitations/{invitationId}`. Thông báo không cấp quyền xem hợp đồng hay hóa đơn.

**Bước 3.** Chỉ sau khi hiển thị thành công lời mời có `invitationId` khớp, gọi `POST /api/notifications/{noticeId}/confirm-opened` với mã thông báo ban đầu và nguyên `hint` vừa nhận.

```json
{"hint":{"type":"occupancy-invitation","id":"ff9fddea-60e7-47cb-a237-1c799096cbcf"}}
```

Thao tác này chỉ đánh dấu đã đọc. Khi người nhận đồng ý ở cùng, gọi riêng [POST xác nhận cư trú](occupancy.md#xác-nhận-và-xem-khoảng-cư-trú) với `invitationId` và không gửi body. Nếu GET thất bại, dừng trước bước 3. Nếu máy chủ từ chối đích ở bất kỳ bước nào, giữ nguyên `readAt`, kể cả khi Web đã lấy được `hint` trước đó.

| Tình huống | GET lời mời | `resolve` và `confirm-opened` (gửi đúng `hint` ở bước 3) |
| --- | --- | --- |
| Từ 00 giờ ngày kết thúc hợp đồng theo giờ Việt Nam, nếu lời mời vẫn đang chờ và người nhận qua các bước kiểm tra quyền | 404 `contract_not_found` | 410 `notification_target_expired` |
| Sai người nhận, lời mời đã xác nhận hoặc người mời không còn quyền theo [đợt đứng tên](occupancy.md#quyền-theo-từng-đợt-đứng-tên) | 404 `contract_not_found` | 404 `notification_target_unavailable` |

Chỉ hiển thị “Đã hết hạn” khi nhận 410. Ví dụ, khi A chuyển giao cho B rồi lại đứng tên, lời mời cũ của A vẫn bị ẩn, kể cả sau ngày hết hợp đồng. Xét riêng lời mời của chủ trọ. Nếu lớp phân quyền từ chối truy cập workspace Tenant, xem lỗi 403 của từng API.

### Mở khoảng cư trú

Sau lần xác nhận thành công đầu tiên, máy chủ gửi riêng cho người xác nhận một thông báo mới `OccupantChanged`. Gửi lại xác nhận không tạo thêm thông báo. Khi [luồng nội bộ trong fixture ghi ngày ra](occupancy.md#ghi-ngày-ra-trong-fixture), chỉ người ở cùng của khoảng vừa đóng nhận thêm một `OccupantChanged` trong ứng dụng. Phát lại cùng thay đổi không tạo thêm mục.

Cả mục xác nhận và mục đóng đều có `workspace` là `tenant`, `context` là `occupancy` và `kind` là `occupant-changed`. Bản xem trước không chứa `hint`. **Giữ riêng từng mục theo `items[].id`** vì hai thông báo có `noticeId` khác nhau dù cùng trỏ tới một khoảng ở.

Mỗi lần mở, gọi `GET /api/notifications/{noticeId}/resolve` với ID của mục được chọn. Ví dụ phản hồi 200 cho cả hai mục khi người nhận còn quyền xem

```json
{
  "status": "available",
  "workspace": "tenant",
  "hint": {"type": "occupancy", "id": "ff9fddea-60e7-47cb-a237-1c799096cbcf"}
}
```

Khi `status`, `workspace` và `hint.type` khớp ví dụ, dùng `hint.id` làm `occupancyId` cho [GET chi tiết cá nhân](occupancy.md#xác-nhận-và-xem-khoảng-cư-trú) tại `/api/contracts/occupancies/{occupancyId}`, kể cả khi khoảng ở đã đóng. Dù ID trùng với mã lời mời, đích `occupancy-invitation` cũ đã mất hiệu lực.

Chỉ sau khi hiển thị thành công khoảng ở có `occupancyId` khớp, gọi `POST /api/notifications/{noticeId}/confirm-opened` với `noticeId` của chính mục đã chọn và nguyên `hint` vừa nhận.

```json
{"hint":{"type":"occupancy","id":"ff9fddea-60e7-47cb-a237-1c799096cbcf"}}
```

Máy chủ kiểm tra lại người nhận, quyền vào workspace Tenant và quyền xem khoảng ở của chính mình ở cả `resolve` và `confirm-opened`. Nếu GET thất bại, dừng trước khi đánh dấu đã đọc. Nếu quyền thay đổi sau `resolve` và `confirm-opened` bị từ chối, giữ nguyên `readAt`. Với tài khoản Tenant khác, GET chi tiết trả 404 `contract_not_found`, còn `resolve` và `confirm-opened` trả 404 `notification_target_unavailable` và giữ nguyên `readAt`.

Ví dụ, nếu cả hai mục đều chưa đọc, Web mở mục đóng rồi gọi `confirm-opened` thành công. Máy chủ chỉ ghi `readAt` cho mục đóng. Gửi lại cùng `noticeId` và `hint` khi còn quyền trả về thời điểm đọc đầu tiên. Mục xác nhận vẫn chưa đọc. Mở mục đó sau này vẫn hiển thị ngày ra hiện tại từ GET chi tiết. Cả hai thông báo đều không cấp thêm quyền ký hay quyền tài chính.

### Mở đề nghị kết thúc sớm Q16

Thông báo Q16 chỉ xuất hiện trong hộp thư, không gửi email. Các mục có `context = contract`, `workspace` là `landlord` cho chủ hoặc `tenant` cho người thuê chính. Bản xem trước không chứa `hint`, mã hợp đồng, mã đề nghị hay phương án thanh toán và xử lý cọc.

| `kind` | Sự kiện | Người nhận |
| --- | --- | --- |
| `early-end-proposed` | Lập đề nghị | Chủ nếu người thuê lập, người thuê chính nếu chủ lập |
| `early-end-confirmed` | Xác nhận lần đầu, vẫn `Pending` | Chỉ bên chưa xác nhận |
| `early-end-agreed` | Xác nhận thứ hai, chuyển sang `Agreed` | Chủ và người thuê chính, mỗi bên một mục |
| `early-end-declined` | Chuyển sang `Declined` | Cả hai bên, kể cả người từ chối, mỗi bên một mục |

**1. Kiểm tra quyền.** Dùng `items[].id` của mục vừa chọn làm `noticeId` cho `GET /api/notifications/{noticeId}/resolve`. Ví dụ phản hồi 200 của người thuê chính

```json
{
  "status": "available",
  "workspace": "tenant",
  "hint": {
    "type": "early-end",
    "id": "4859c533-fb15-415e-a7c1-57b8df0923df",
    "proposalId": "ba2210a0-014c-4add-8f2f-62450dc83307"
  }
}
```

**2. Mở đúng đề nghị.** Chỉ tiếp tục khi `status = available`, `workspace` khớp mục đã chọn và `hint.type = early-end`. Dùng `hint.id` làm `contractId` và `hint.proposalId` làm `proposalId` cho [GET chi tiết Q16](early-end.md#đọc-chi-tiết-đề-nghị-q16) theo vai vừa nhận.

| `workspace` | Đường dẫn |
| --- | --- |
| `tenant` | `GET /api/contracts/{contractId}/early-ends/{proposalId}` |
| `landlord` | `GET /api/landlord/contracts/{contractId}/early-ends/{proposalId}` |

Lấy trạng thái hiện tại từ GET. Ví dụ, thông báo lúc lập có thể mở đề nghị đã `Agreed`. [Thông báo từ chối](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndDeclinedInbox.cs) vẫn mở bản `Declined` ban đầu dù cùng hợp đồng đã có bản `Pending` mới.

**3. Đánh dấu đã đọc.** Chỉ sau khi GET thành công và Web đã hiển thị đề nghị có `proposalId` khớp, gọi `POST /api/notifications/{noticeId}/confirm-opened` với chính `noticeId` ở bước 1 và nguyên `hint`.

```json
{"hint":{"type":"early-end","id":"4859c533-fb15-415e-a7c1-57b8df0923df","proposalId":"ba2210a0-014c-4add-8f2f-62450dc83307"}}
```

Nếu bước 1 hoặc 2 lỗi hay dữ liệu không khớp, dừng trước bước 3. Máy chủ kiểm tra lại quyền khi xác nhận đã mở. Sai người nhận ở bước 1 hoặc 3, hoặc gửi mã đề nghị khác cùng hợp đồng ở bước 3, trả 404 `notification_target_unavailable` và giữ nguyên `readAt`. Gửi lại thành công trả mốc đọc đầu tiên của riêng mục đó. Mở thông báo không xác nhận hay từ chối đề nghị. [Các POST quyết định Q16](early-end.md#post-trong-testing) chỉ có trong `Testing` khi đăng ký riêng `ContractEarlyEndService`.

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
