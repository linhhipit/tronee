# Phản đối đề xuất chia cọc mẫu

Các đường dẫn này chỉ mở trong môi trường `Testing` khi fixture đăng ký `ISampleProposalStore`, `ISampleConfirmationStore` và `ISampleObjectionStore` qua DI. Chỉ dùng dữ liệu giả trong fixture cô lập trên `TestServer` riêng hoặc Kestrel tại `127.0.0.1` trên cổng tạm. Cấu hình mặc định và DEV không mở các đường dẫn này. Không dùng tiền thật hoặc chữ ký thật.

Phản đối đề xuất và [tranh chấp hóa đơn](sample-invoice-disputes.md) là hai thao tác riêng. Kestrel của ca ký mẫu không đăng ký `ISampleInvoiceDisputes` nên không mở các đường dẫn tranh chấp hóa đơn.

## Quyền và đường dẫn

Gửi `Authorization: Bearer <token>`. Cả GET và POST đều không nhận query. GET không cần body. Mỗi bên chỉ gửi phản đối cho chính mình.

| Người có quyền | Phương thức | Đường dẫn |
|---|---|---|
| Khách có quyền `Tenant` đang đứng tên hợp đồng (`Current`) | GET, POST | `/api/contracts/{id:guid}/sample-deposit-proposals/{proposalId:guid}/objections` |
| Chủ có quyền `Landlord` đang quản lý nơi thuê | GET, POST | `/api/landlord/contracts/{id:guid}/sample-deposit-proposals/{proposalId:guid}/objections` |

Luôn GET [đề xuất hiện hành](sample-deposit-proposals.md) theo đúng vai trước khi GET phản đối. Dùng `contractId` làm `id`, lấy `proposalId` từ bản vừa đọc và giữ `revision` cho POST. Chỉ hiển thị trạng thái khớp cả ba giá trị. Nếu đề xuất thay đổi, tải lại bản hiện hành để người dùng xem và quyết định lại.

## POST phản đối

Gửi `Content-Type: application/json` với đúng ba khóa như sau, phân biệt hoa thường, không lặp khóa.

```json
{
  "requestId": "510ba218-e247-489b-8868-c1eacf00857d",
  "expectedRevision": 1,
  "reason": null
}
```

- `requestId` là chuỗi UUID khác UUID toàn số 0. Tạo một lần cho mỗi yêu cầu mới.
- `expectedRevision` là số nguyên dương bằng `revision` của bản người dùng vừa xem.
- `reason` luôn phải có mặt. Gửi `null` nếu không nêu lý do. Máy chủ từ chối ký tự điều khiển ngay trên chuỗi gốc, kể cả tab ở đầu và xuống dòng ở cuối. Sau đó máy chủ bỏ khoảng trắng ở hai đầu. Phần còn lại phải có từ 1 đến 500 giá trị vô hướng Unicode (Unicode scalar). Chuỗi rỗng, toàn khoảng trắng, chứa ký tự điều khiển (kể cả NUL) hoặc có UTF-16 lỗi đều không hợp lệ.

Chỉ dùng lý do giả. API không trả lý do trong kết quả hay thông báo. Không ghi lý do hoặc toàn bộ body vào nhật ký.

## Kết quả và trạng thái xác nhận

GET và POST thành công trả HTTP 200 với đúng sáu khóa. Ví dụ khi chỉ khách đã phản đối bản 1

```json
{
  "contractId": "4c91dbff-440d-4a6e-8057-803de96c7fd7",
  "proposalId": "02be8db2-5fee-4be8-ad50-443407d04c7a",
  "revision": 1,
  "landlordObjected": false,
  "tenantObjected": true,
  "sampleOnly": true
}
```

Lần đầu mỗi bên phản đối một bản, máy chủ ghi một phản đối cùng thời điểm UTC. `sampleOnly` luôn là `true`.

Khi một trong hai cờ phản đối là `true`, Web tắt thao tác [xác nhận](sample-deposit-confirmations.md) cho cả hai bên trên bản đó. GET `confirmations` vẫn trả hai cờ lịch sử `landlordConfirmed` và `tenantConfirmed`. POST `confirmations`, kể cả phát lại yêu cầu từng thành công, trả 409 `contract_confirmation_unavailable`. Bản mới bắt đầu với cả bốn cờ bằng `false`.

Phản đối không phát sinh chi và không thay đổi trạng thái cọc hay hợp đồng. HTTP chưa hỗ trợ rút phản đối, xử lý qua Admin hay tranh chấp hóa đơn.

## Phản đối khi lệnh mẫu đang chờ kết quả

Chủ và khách vẫn có thể POST phản đối bản hiện hành khi [GET `review`](sample-proposal-review.md) có `inFlight.status` là `Pending` hoặc `Unknown`. Kết quả `objections` vẫn chỉ có sáu khóa. Phản đối chuyển `responseStatus` trong `review` sang `Disputed`, giữ nguyên lệnh đang chờ và số đã nhận. Không tự đảo hay gửi lại lệnh. HTTP mẫu không cho ghi, duyệt hoặc tra cứu kết quả lệnh.

Trong [ca bản 6](sample-payout-cases.md), chủ phản đối khi lệnh 250.000 đồng ở trạng thái `Unknown`. Cả hai bên vẫn thấy chủ còn được nhận 6.500.000 đồng, gồm cả khoản đang chờ.

Khi có `inFlight`, POST [đề xuất](sample-deposit-proposals.md) với `requestId` mới trả 409 `contract_proposal_unavailable` trước khi xét mức tối thiểu, kể cả khi giữ nguyên nội dung. Phát lại đúng yêu cầu đề xuất đã lưu với mã cũ vẫn trả 200 và bản gốc.

## Sau khi ghi lệnh cuối

Từ lúc ghi lệnh cuối, GET đề xuất trả `contractStatus` là `Completed`. Khi cọc còn `Held`, hai bên vẫn có thể phản đối bản hiện hành. Nếu lệnh cuối `Failed`, chủ chỉ được sửa đề xuất khi bản hiện hành đã bị phản đối và không còn `inFlight`. Sau khi sửa, hợp đồng vẫn ở `Completed`.

Khi được phép sửa, máy chủ giữ nguyên bản hiện hành nếu chủ gửi lại cùng số tiền và cùng tham chiếu chứng cứ, kể cả với mã yêu cầu mới. Phản đối vẫn có hiệu lực. Chỉ khi nội dung thay đổi mới có bản mới và hai bên cần xem xét lại.

Khi cọc đã `Settled`, GET `objections` vẫn trả trạng thái của bản hiện hành. POST chỉ trả HTTP 200 cho chính bên đã phản đối nếu dùng lại `requestId` đã ghi cho đúng `proposalId`, `expectedRevision` và cùng lý do sau khi bỏ khoảng trắng ở hai đầu (hoặc cùng `null`). Mọi `requestId` mới đều trả HTTP 409 `contract_objection_unavailable`, kể cả khi lý do giống hệt.

## Thông báo Q15

Bộ thử đăng ký thêm `SampleProposalTargets` cho `INotificationTargetAccess`. Khi gọi `resolve`, bộ kiểm tra này xác minh quyền đọc đề xuất hiện hành. Web vẫn cần kiểm tra đúng phiên bản khi tải phản đối.

Mỗi phản đối mới tạo [thông báo](notifications.md) cho cả chủ và khách với `kind` là `deposit-objected`. Phát lại không gửi thêm thông báo. Khi mở thông báo, kể cả từ bản cũ, Web thực hiện theo thứ tự sau.

1. Gọi `resolve`. Với `hint.type` là `deposit`, `hint.id` là UUID hợp đồng.
2. Theo `workspace` trả về, gọi `GET /api/contracts/{hint.id}/sample-deposit-proposals` cho `tenant` hoặc `GET /api/landlord/contracts/{hint.id}/sample-deposit-proposals` cho `landlord`.
3. GET `objections` theo `proposalId` hiện hành trên đúng đường dẫn của vai đó. Chỉ gọi `confirm-opened` với nguyên `hint` sau khi mở và hiển thị thành công.

## Thử lại và xử lý lỗi

Nếu mất phản hồi, gửi lại cùng đường dẫn và cả ba giá trị ban đầu. Khi cọc còn `Held`, cùng bên, cùng bản hiện hành và cùng lý do sau khi bỏ khoảng trắng ở hai đầu được tính là phát lại, kể cả với `requestId` mới. Máy chủ giữ nguyên phản đối và thời điểm ban đầu.

Máy chủ kiểm lại chứng từ cọc gốc trước mỗi lần đọc hoặc ghi. Khi thiếu chứng từ, GET trả 404 và POST hợp lệ trả 409 kể cả khi phát lại đúng khóa. Hãy tải lại đề xuất theo đúng vai. Nếu vẫn gặp 404, dừng thao tác và giữ nguyên trạng thái đọc của thông báo. Không suy ra các cờ là `false`, tự tạo bản mới hoặc đổi khóa để gửi lại.

| HTTP | `code` | Cách xử lý trên Web |
|---|---|---|
| 400 | `contract_invalid_objection_request` | Bỏ query. Với POST, kiểm tra kiểu nội dung, ba khóa JSON và từng giá trị. |
| 401 | `contract_sign_in_required` | Đăng nhập lại. |
| 403 | `contract_action_forbidden` | Kiểm tra quyền theo đường dẫn. |
| 404 | `contract_not_found` | Hợp đồng ngoài phạm vi truy cập hoặc GET dùng bản cũ. Đọc lại đề xuất, dừng nếu không còn quyền. |
| 409 | `contract_objection_unavailable` | POST dùng khóa mới sau `Settled`, sai `proposalId` hoặc `expectedRevision`, cùng bên dùng lại `requestId` cho bản khác hoặc đổi lý do đã gửi. Đọc lại đề xuất và trạng thái phản đối. |
| 429 | `auth_rate_limited` | Chờ theo `Retry-After` nếu có rồi thử lại cùng yêu cầu. |

Không tự chuyển phản đối sang bản mới. Chỉ gửi POST với `proposalId`, `expectedRevision` của bản mới và `requestId` mới khi người dùng chủ động phản đối bản đó.
