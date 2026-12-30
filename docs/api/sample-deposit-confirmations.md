# Xác nhận đề xuất chia cọc mẫu

Các đường dẫn này chỉ mở trong môi trường `Testing` khi fixture đăng ký `ISampleProposalStore` và `ISampleConfirmationStore` qua DI. Chỉ dùng dữ liệu giả trong fixture cô lập trên `TestServer` riêng hoặc Kestrel tại `127.0.0.1` trên cổng tạm. Cấu hình mặc định và DEV không mở các đường dẫn này. Không dùng tiền thật hoặc chữ ký thật.

## Quyền và đường dẫn

Gửi `Authorization: Bearer <token>`. Máy chủ lấy người thao tác và quyền từ token, xác định bên xác nhận theo đường dẫn. Cả GET và POST đều không nhận query. GET không cần body.

| Người có quyền | Phương thức | Đường dẫn |
|---|---|---|
| Người thuê có quyền `Tenant` đang đứng tên hợp đồng (`Current`) | GET, POST | `/api/contracts/{id:guid}/sample-deposit-proposals/{proposalId:guid}/confirmations` |
| Chủ trọ có quyền `Landlord` đang quản lý nơi thuê | GET, POST | `/api/landlord/contracts/{id:guid}/sample-deposit-proposals/{proposalId:guid}/confirmations` |

1. Gọi GET [đề xuất chia cọc mẫu](sample-deposit-proposals.md) theo đúng vai. Hiển thị nội dung bản mới nhất và giữ lại `contractId`, `proposalId`, `revision` của bản đó.
2. Dùng `contractId` làm `id` và `proposalId` làm mã đề xuất trên đường dẫn xác nhận. GET chỉ trả trạng thái xác nhận nếu mã này vẫn là bản mới nhất.
3. Nếu bộ thử đăng ký thêm `ISampleObjectionStore`, đọc [phản đối mẫu](sample-deposit-objections.md) của cùng bản. Khi `landlordObjected` hoặc `tenantObjected` là `true`, tắt thao tác xác nhận cho cả hai bên.
4. Khi người dùng chọn xác nhận bản chưa có phản đối, gửi POST trên cùng đường dẫn. Mỗi bên chỉ có thể xác nhận cho chính mình.

## POST xác nhận

Gửi `Content-Type: application/json` với đúng hai khóa, phân biệt chữ hoa và chữ thường, không lặp khóa. Không gửi người thao tác, vai, số tiền hay cờ xác nhận.

```json
{
  "requestId": "510ba218-e247-489b-8868-c1eacf00857d",
  "expectedRevision": 1
}
```

- `requestId` là chuỗi UUID khác UUID toàn số 0. Tạo một lần cho mỗi yêu cầu mới.
- `expectedRevision` là số nguyên dương bằng `revision` của bản người dùng đã xem. Máy chủ kiểm tra cả `proposalId` và `expectedRevision` với bản mới nhất trong mọi lần POST, kể cả khi thử lại.

## Kết quả và giới hạn

GET và POST thành công đều trả HTTP 200 với đúng sáu trường. Ví dụ sau khi người thuê xác nhận bản 1 và chủ chưa xác nhận

```json
{
  "contractId": "4c91dbff-440d-4a6e-8057-803de96c7fd7",
  "proposalId": "02be8db2-5fee-4be8-ad50-443407d04c7a",
  "revision": 1,
  "landlordConfirmed": false,
  "tenantConfirmed": true,
  "sampleOnly": true
}
```

Lập đề xuất không tự xác nhận cho chủ. Mỗi bản mới bắt đầu với cả hai cờ bằng `false`. Web chỉ hiển thị các cờ cho đúng hợp đồng, mã đề xuất và phiên bản đang xem. `sampleOnly` luôn là `true`.

Sau phản đối đầu tiên, GET vẫn trả lịch sử xác nhận của bản hiện hành. Cả `landlordConfirmed` và `tenantConfirmed` có thể vẫn là `true`. Mọi POST xác nhận hợp lệ cho bản đó, kể cả phát lại yêu cầu từng thành công, đều trả 409 `contract_confirmation_unavailable`. Bản mới không kế thừa xác nhận hay phản đối.

Nếu chưa có phản đối và đã phát hành đủ hóa đơn cho mọi kỳ áp dụng, kể cả kỳ cuối, hai bên có thể xác nhận đề xuất dù còn nợ. Hai xác nhận không đổi trạng thái hợp đồng hay cọc. Khi ghi lệnh cuối trong bộ thử, hợp đồng chuyển sang `Completed`. Cọc vẫn `Held` cho đến khi đối soát đủ, sau đó chuyển sang `Settled`. Xác nhận không cho phép chi, không chuyển tiền, tự khấu trừ, hoàn cọc hay tự động hoàn tất quyết toán.

## Thử lại và xử lý lỗi

Nếu mất phản hồi, gửi lại cùng đường dẫn và cùng hai giá trị ban đầu. Với bản hiện hành chưa có phản đối và cọc chưa tất toán, cùng một bên gửi lại sẽ không tạo thêm xác nhận, kể cả khi dùng `requestId` mới. Máy chủ lưu khóa `requestId` riêng theo hợp đồng và vai. Trong cùng phạm vi đó, dùng lại khóa cho bản khác trả 409.

Sau khi cọc đã `Settled`, mọi POST xác nhận hợp lệ, kể cả gửi lại đúng khóa cũ, đều trả 409 `contract_confirmation_unavailable`. Bộ thử phát [thông báo tất toán](notifications.md) cho cả hai bên khi đối soát đủ.

Máy chủ kiểm lại chứng từ cọc gốc trước mỗi lần đọc hoặc ghi. Khi thiếu chứng từ, GET trả 404 và POST hợp lệ trả 409 kể cả khi phát lại đúng khóa. Hãy tải lại đề xuất theo đúng vai. Nếu vẫn gặp 404, dừng thao tác và giữ nguyên trạng thái đọc của thông báo. Không suy ra các cờ là `false`, tự tạo bản mới hoặc đổi khóa để gửi lại.

| HTTP | `code` | Cách xử lý trên Web |
|---|---|---|
| 400 | `contract_invalid_confirmation_request` | Bỏ query ở cả hai phương thức. Với POST, kiểm tra kiểu nội dung, hai khóa JSON, UUID và số phiên bản. |
| 401 | `contract_sign_in_required` | Đăng nhập lại. |
| 403 | `contract_action_forbidden` | Kiểm tra quyền theo đường dẫn. |
| 404 | `contract_not_found` | Hợp đồng ngoài phạm vi hoặc GET đang đọc bản cũ. Tải lại đề xuất theo đúng vai, dừng nếu không còn quyền xem. |
| 409 | `contract_confirmation_unavailable` | POST dùng mã hoặc phiên bản cũ, dùng lại khóa cho bản khác, bản đã bị phản đối hoặc chưa đủ điều kiện xác nhận. Đọc lại đề xuất, trạng thái xác nhận và phản đối nếu có. |
| 429 | `auth_rate_limited` | Chờ theo `Retry-After` nếu có rồi thử lại cùng yêu cầu. |

Nếu đề xuất đã đổi, bỏ các cờ của bản cũ và hiển thị bản mới để người dùng xem lại. Chỉ gửi POST với mã, phiên bản mới và `requestId` mới khi người dùng chủ động xác nhận lại.
