# Đề xuất chia cọc mẫu

Ba route chỉ mở khi bộ thử chạy `TestServer` riêng trong môi trường `Testing` và đăng ký `ISampleProposalStore` qua DI. Cấu hình mặc định và DEV không mở các route này. Web chỉ dùng dữ liệu giả trong bộ thử cô lập.

## Quyền và phạm vi

Gửi `Authorization: Bearer <token>`. Dùng UUID hợp đồng làm `id`. Không gửi query.

| Phương thức và đường dẫn | Người có quyền |
|---|---|
| `POST /api/landlord/contracts/{id:guid}/sample-deposit-proposals` | Chủ trọ có quyền `Landlord` đang quản lý nơi thuê |
| `GET /api/landlord/contracts/{id:guid}/sample-deposit-proposals` | Cùng chủ trọ có quyền quản lý |
| `GET /api/contracts/{id:guid}/sample-deposit-proposals` | Người thuê có quyền `Tenant` đang đứng tên hợp đồng (`Current`) |

Khách cũ (`Former`) không được xem đề xuất. Chỉ dùng hợp đồng mẫu có một chủ, một khách, không có phụ lục và chưa có dòng chi. Cọc phải ở trạng thái `Held` với chứng cứ gốc. Hợp đồng phải có [mốc trả phòng](sample-return.md) và đã phát hành đầy đủ hóa đơn, kể cả hóa đơn cuối. Phát hành hóa đơn không đồng nghĩa với đã thu tiền.

## Chủ gửi đề xuất

Gửi POST với `Content-Type: application/json`. Body là một đối tượng JSON có đúng bốn khóa dưới đây, đúng chữ hoa, chữ thường, không lặp khóa.

```json
{
  "requestId": "9ddf62ec-421a-42fa-a0b4-c6a128abfa8d",
  "expectedRevision": 0,
  "landlordAmount": 250000,
  "evidenceReference": "fixture/repair-001"
}
```

| Khóa | Quy tắc |
|---|---|
| `requestId` | UUID khác UUID toàn số 0. Tạo một lần cho mỗi yêu cầu mới và giữ lại để thử lại. |
| `expectedRevision` | Số nguyên từ 0. Gửi 0 khi lập bản đầu tiên. Khi sửa, gửi đúng `revision` của bản đã đọc. |
| `landlordAmount` | Số thập phân không âm, tối đa hai chữ số sau dấu thập phân. Phần của chủ không được vượt số cọc đang giữ. Máy chủ tính `tenantAmount` bằng cọc đang giữ trừ phần của chủ. |
| `evidenceReference` | Khi phần của chủ bằng 0, bắt buộc gửi `null`. Khi lớn hơn 0, gửi tiền tố chính xác `fixture/` rồi 1–80 ký tự ASCII thuộc `A-Z`, `a-z`, `0-9`, `_` hoặc `-`. |

Không gửi chứng từ thật, thông tin cá nhân, mã người nhận hay phần tiền của khách. Ví dụ sửa bản 1 để đề xuất trả toàn bộ cọc cho khách

```json
{
  "requestId": "412ad006-7031-45d1-a2e4-cc828c359b17",
  "expectedRevision": 1,
  "landlordAmount": 0,
  "evidenceReference": null
}
```

## Đọc kết quả và thử lại

POST và cả hai GET trả HTTP 200 với đúng chín khóa. Ví dụ kết quả của yêu cầu đầu tiên khi đang giữ 2.000.000 đồng

```json
{
  "proposalId": "02be8db2-5fee-4be8-ad50-443407d04c7a",
  "contractId": "4c91dbff-440d-4a6e-8057-803de96c7fd7",
  "revision": 1,
  "landlordAmount": 250000,
  "tenantAmount": 1750000,
  "evidenceReference": "fixture/repair-001",
  "createdAt": "2027-03-01T04:00:00+00:00",
  "contractStatus": "AwaitingSettlement",
  "sampleOnly": true
}
```

- GET trả một đối tượng là bản mới nhất. Khi tải lại, dùng `revision` của bản này cho lần sửa tiếp theo. `createdAt` là thời điểm tạo bản theo UTC.
- POST với nội dung thay đổi và phiên bản khớp tạo bản mới, tăng `revision`. Web hiển thị “Chờ tất toán” và ghi rõ đây là đề xuất mẫu. Thao tác này giữ nguyên thanh toán và cọc `Held`, không phê duyệt, khấu trừ, hoàn hay chi tiền.
- Nếu mất phản hồi, gửi lại đúng hợp đồng và cả bốn giá trị ban đầu. Cùng `requestId` và cùng nội dung trả lại bản gốc, kể cả khi đã có bản mới hơn. Không tạo bản hay gửi thông báo lần nữa. Dùng GET để tránh ghi đè bản mới trên màn hình bằng kết quả phát lại.
- Với `requestId` mới, nếu `expectedRevision` khớp bản mới nhất và cả số tiền lẫn tham chiếu đều giống bản đó, POST trả bản hiện hành, không tăng phiên bản và không phát lại thông báo.

## Mở từ thông báo Q15

Mỗi bản mới tạo một thông báo `DepositProposed` cho chủ trọ và một cho khách đang đứng tên. Khi mở [thông báo](notifications.md), dùng `workspace` từ `resolve` để chọn GET tương ứng ở trên. Với `kind` là `deposit-proposed` và `hint.type` là `deposit`, dùng `hint.id` làm mã hợp đồng. GET luôn đọc bản mới nhất, kể cả khi thông báo được tạo cho bản trước. Chỉ gửi `confirm-opened` sau khi GET thành công và đã hiển thị đề xuất.

Khi bật thêm `ISampleConfirmationStore`, mỗi bên có thể [xác nhận riêng](sample-deposit-confirmations.md) theo `proposalId` và `revision`. Nếu đăng ký thêm cả `ISampleObjectionStore`, mỗi bên còn có thể [phản đối bản hiện hành](sample-deposit-objections.md), kể cả sau khi cả hai đã xác nhận.

Sau phản đối đầu tiên, GET `confirmations` giữ lịch sử xác nhận. POST `confirmations` bị chặn cho cả hai bên, kể cả khi phát lại. Khi chủ lập bản mới, cả hai cờ xác nhận và hai cờ phản đối đều trở về `false`. Không tự gửi lại ý kiến của bản cũ. Các thao tác này không phát sinh chi. Cọc vẫn ở `Held`, hợp đồng vẫn ở `AwaitingSettlement`.

## Lỗi và giới hạn

| HTTP | `code` | Cách xử lý trên Web |
|---|---|---|
| 400 | `contract_invalid_proposal_request` | Kiểm tra JSON, kiểu dữ liệu, đủ bốn khóa và điều kiện về chứng cứ. |
| 401 | `contract_sign_in_required` | Đăng nhập lại. |
| 403 | `contract_action_forbidden` | Kiểm tra quyền theo route. Chỉ chủ được gửi đề xuất. |
| 404 | `contract_not_found` | Hợp đồng ngoài phạm vi. GET cũng trả 404 khi chưa có đề xuất hoặc khi mất chứng từ thu cọc gốc, kể cả khi đã có đề xuất. Không dùng 404 để suy ra quyền tạo bản đầu tiên. |
| 409 | `contract_proposal_unavailable` | Kiểm tra điều kiện lập đề xuất, việc dùng lại `requestId` với nội dung khác hoặc `expectedRevision` đã cũ cho yêu cầu mới. Đọc lại bản mới nhất và để chủ xem lại trước khi gửi yêu cầu mới. |
| 429 | `auth_rate_limited` | Chờ số giây trong `Retry-After` nếu có rồi thử lại với cùng yêu cầu. |

POST dùng chung giới hạn ghi theo IP với thao tác trả phòng mẫu, tối đa 40 yêu cầu trong mỗi cửa sổ cố định một phút, không xếp hàng. Lần thử lại cũng tính vào giới hạn.
