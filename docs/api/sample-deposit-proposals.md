# Đề xuất chia cọc mẫu

Các đường dẫn này chỉ mở trong môi trường `Testing` khi fixture đăng ký `ISampleProposalStore` qua DI. Chỉ dùng dữ liệu giả trong fixture cô lập trên `TestServer` riêng hoặc Kestrel tại `127.0.0.1` trên cổng tạm. Cấu hình mặc định và DEV không mở các đường dẫn này. Không dùng tiền thật hoặc chữ ký thật.

Trong ca [ký mẫu](sample-signing.md) qua Kestrel, dùng cùng một máy chủ từ lúc mở cọc đến sau [trả phòng](sample-return.md). Khi fixture đăng ký thêm `ISampleConfirmationStore` và `ISampleObjectionStore`, chủ lập đề xuất bản 1 cho khoản cọc 8.000.000 đồng. Chủ hưởng 3.000.000 đồng và khách hưởng 5.000.000 đồng. Hai bên [xác nhận](sample-deposit-confirmations.md) cùng bản và đọc [kết quả chi mẫu](sample-proposal-review.md#bản-1-với-sổ-chi-ban-đầu-trống) trên máy chủ đó.

## Quyền và phạm vi

Gửi `Authorization: Bearer <token>`. Dùng UUID hợp đồng làm `id`. Không gửi query.

| Phương thức và đường dẫn | Người có quyền |
|---|---|
| `POST /api/landlord/contracts/{id:guid}/sample-deposit-proposals` | Chủ trọ có quyền `Landlord` đang quản lý nơi thuê |
| `GET /api/landlord/contracts/{id:guid}/sample-deposit-proposals` | Cùng chủ trọ có quyền quản lý |
| `GET /api/contracts/{id:guid}/sample-deposit-proposals` | Người thuê có quyền `Tenant` đang đứng tên hợp đồng (`Current`) |

Khách cũ (`Former`) không được xem đề xuất. Chỉ dùng hợp đồng mẫu có một chủ, một khách, không có phụ lục và không có dòng ngân hàng đi. Cọc phải có chứng cứ gốc. Chỉ lập hoặc sửa đề xuất khi cọc còn `Held`. Hợp đồng phải có [mốc trả phòng](sample-return.md) và đã phát hành đầy đủ hóa đơn, kể cả hóa đơn cuối. Phát hành hóa đơn không đồng nghĩa với đã thu tiền.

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
| `landlordAmount` | Số JSON không âm, tối đa hai chữ số sau dấu thập phân. Dạng số mũ có `e` hoặc `E` bị từ chối với HTTP 400 trước khi kiểm mức tối thiểu. Gửi tổng quyền hưởng của chủ, tối đa bằng cọc gốc. Máy chủ tính `tenantAmount` bằng cọc gốc trừ `landlordAmount`. |
| `evidenceReference` | Khi phần của chủ bằng 0, bắt buộc gửi `null`. Khi lớn hơn 0, gửi tiền tố chính xác `fixture/` rồi 1–80 ký tự ASCII thuộc `A-Z`, `a-z`, `0-9`, `_` hoặc `-`. |

Không gửi chứng từ thật, thông tin cá nhân, mã người nhận hay phần tiền của khách. Ví dụ dưới đây sửa bản 1 để đề xuất trả toàn bộ cọc cho khách khi chủ chưa nhận khoản nào.

```json
{
  "requestId": "412ad006-7031-45d1-a2e4-cc828c359b17",
  "expectedRevision": 1,
  "landlordAmount": 0,
  "evidenceReference": null
}
```

## Đọc kết quả và thử lại

POST và cả hai GET trả HTTP 200 với đúng chín khóa. Ví dụ kết quả của yêu cầu đầu tiên với cọc gốc 2.000.000 đồng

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
- Khi được phép sửa, POST với nội dung thay đổi và phiên bản khớp tạo bản mới, tăng `revision`. Web ghi rõ đây là đề xuất mẫu. Thao tác này giữ nguyên thanh toán và cọc `Held`, không phê duyệt, khấu trừ, hoàn hay chi tiền.
- Nếu mất phản hồi, gửi lại đúng hợp đồng và cả bốn giá trị ban đầu. Phát lại đúng `requestId`, `expectedRevision`, số tiền và tham chiếu trả lại bản gốc, kể cả khi đã có bản mới hơn hoặc mức tối thiểu đã thay đổi. Không tạo bản hay gửi thông báo lần nữa. Dùng GET để tránh ghi đè bản mới trên màn hình bằng kết quả phát lại.
- Khi được phép sửa và chủ dùng `requestId` mới, nếu `expectedRevision` khớp bản mới nhất và cả số tiền lẫn tham chiếu đều giống bản đó, POST trả bản hiện hành, không tăng phiên bản và không phát lại thông báo.

## Trạng thái hợp đồng và quyền sửa

Cả hai GET trả `contractStatus` hiện hành của hợp đồng. Trước khi ghi [lệnh chi cuối](sample-payout-attempts.md), giá trị là `AwaitingSettlement` (“Chờ tất toán”). Ngay khi ghi lệnh cuối, giá trị chuyển sang `Completed`, dù cọc vẫn `Held`. Web dùng [GET `review`](sample-proposal-review.md) để hiển thị số đã nhận và số còn phải chi.

- Khi hợp đồng đã `Completed` và lệnh cuối có kết quả `Failed`, chủ chỉ được sửa nếu bản hiện hành đã bị ít nhất một bên phản đối và không còn lệnh chờ kết quả. Bản mới vẫn phải đáp ứng mức tối thiểu của từng bên. Hợp đồng giữ nguyên `Completed`.
- Khi lệnh cuối thành công và cọc đã `Settled`, cả hai bên vẫn đọc được đề xuất. POST với mọi `requestId` mới trả HTTP 409 `contract_proposal_unavailable`, kể cả khi giữ nguyên nội dung. Chủ vẫn có thể phát lại đúng yêu cầu đã lưu.

## Khi có lệnh chưa rõ kết quả

Chỉ GET [`review` của bản hiện hành](sample-proposal-review.md) trả thêm `inFlight` khi lệnh ở trạng thái `Pending` hoặc `Unknown`. Kết quả đề xuất vẫn có chín khóa.

- POST đề xuất với mọi `requestId` mới đều trả HTTP 409 `contract_proposal_unavailable`, kể cả khi gửi đúng phiên bản và giữ nguyên nội dung hoặc khi phân bổ dưới mức tối thiểu.
- Phát lại đúng yêu cầu đề xuất đã lưu với `requestId` cũ vẫn trả HTTP 200 và bản gốc. Hai bên vẫn có thể [phản đối bản hiện hành](sample-deposit-objections.md).
- Web hiển thị riêng số tiền của lệnh trong số còn phải chi. Ở ví dụ bản 6, chủ còn được nhận 6.500.000 đồng, bao gồm 250.000 đồng đang chờ kết quả. Dịch vụ nội bộ `Testing` chỉ mô phỏng lệnh cho phần đã duyệt sẵn. Không có HTTP ghi lệnh, duyệt hoặc tra cứu lệnh và không giải ngân thật.

## Sửa đề xuất khi đã nhận một phần

Trong `Testing`, POST đề xuất dùng `ISampleProposalStore` để kiểm mức tối thiểu. Để mở thêm GET `review`, bộ thử cần đăng ký cả `ISampleConfirmationStore` và `ISampleObjectionStore`. Sổ trong schema thử chỉ tính những chứng từ mẫu thành công đã ghim và đối chiếu. Không có HTTP tạo chứng từ, duyệt hay chi tiền. Xem [các ca PAY-13](sample-payout-cases.md) để đối chiếu cách tính. Bộ thử này không hỗ trợ phụ lục, rút phản đối hay ngoại lệ theo quyết định của tòa.

Mỗi bản mới phải chia đủ **cọc gốc**. Phần của từng bên phải lớn hơn hoặc bằng số bên đó đã nhận. Ví dụ với bản 1 ở trên, chủ đã nhận 100.000 đồng và khách đã nhận 600.000 đồng. Dù còn giữ 1.300.000 đồng, tổng đề xuất vẫn là 2.000.000 đồng. Chủ có thể nhập từ 100.000 đến 1.400.000 đồng, kể cả hai đầu mút.

Nếu chủ gửi yêu cầu mới đúng phiên bản nhưng đề nghị phần mình là 1.500.000 đồng, khách chỉ được 500.000 đồng. POST trả HTTP 409 và không tạo bản mới. Ví dụ các trường liên quan trong `ProblemDetails` (lời văn của `title` chỉ để minh họa)

```json
{
  "status": 409,
  "code": "contract_proposal_below_minimum",
  "title": "Phần chủ tối thiểu 100000 đồng, phần khách tối thiểu 600000 đồng.",
  "landlordMinimum": 100000,
  "tenantMinimum": 600000
}
```

`title` nêu cả hai mức tối thiểu. Web dùng hai trường số để hiển thị giới hạn, không tách số từ tiêu đề. Tải lại đề xuất và [trạng thái cùng bản](sample-proposal-review.md), giữ nội dung đang sửa để chủ xem lại. Khi chủ sửa và gửi lại, dùng `requestId` mới và `expectedRevision` hiện hành. Không tự điều chỉnh phân bổ, thu hồi hoặc bù trừ.

## Mở từ thông báo Q15

Mỗi bản mới tạo một thông báo `DepositProposed` cho chủ trọ và một cho khách đang đứng tên. Khi mở [thông báo](notifications.md), dùng `workspace` từ `resolve` để chọn GET tương ứng ở trên. Với `kind` là `deposit-proposed` và `hint.type` là `deposit`, dùng `hint.id` làm mã hợp đồng. GET luôn đọc bản mới nhất, kể cả khi thông báo được tạo cho bản trước. Chỉ gửi `confirm-opened` sau khi GET thành công và đã hiển thị đề xuất.

Khi bật thêm `ISampleConfirmationStore`, mỗi bên có thể [xác nhận riêng](sample-deposit-confirmations.md) theo `proposalId` và `revision`. Nếu đăng ký thêm cả `ISampleObjectionStore`, mỗi bên còn có thể [phản đối bản hiện hành](sample-deposit-objections.md), kể cả sau khi cả hai đã xác nhận, miễn là cọc vẫn `Held`.

Sau phản đối đầu tiên, GET `confirmations` giữ lịch sử xác nhận. POST `confirmations` bị chặn cho cả hai bên, kể cả khi phát lại. Khi chủ lập bản mới, cả hai cờ xác nhận và hai cờ phản đối đều trở về `false`. Không tự gửi lại ý kiến của bản cũ. Các thao tác này không phát sinh chi. Việc sửa đề xuất giữ nguyên trạng thái hợp đồng và cọc.

## Lỗi và giới hạn

| HTTP | `code` | Cách xử lý trên Web |
|---|---|---|
| 400 | `contract_invalid_proposal_request` | Kiểm tra JSON, kiểu dữ liệu, đủ bốn khóa và điều kiện về chứng cứ. |
| 401 | `contract_sign_in_required` | Đăng nhập lại. |
| 403 | `contract_action_forbidden` | Kiểm tra quyền theo route. Chỉ chủ được gửi đề xuất. |
| 404 | `contract_not_found` | Hợp đồng ngoài phạm vi. GET cũng trả 404 khi chưa có đề xuất hoặc khi mất chứng từ thu cọc gốc, kể cả khi đã có đề xuất. Không dùng 404 để suy ra quyền tạo bản đầu tiên. |
| 409 | `contract_proposal_below_minimum` | Phần của chủ hoặc khách thấp hơn số đã nhận. Hiển thị cả `landlordMinimum` và `tenantMinimum`. |
| 409 | `contract_proposal_unavailable` | Yêu cầu mới khi có lệnh chưa rõ kết quả, cọc đã `Settled` hoặc không đủ điều kiện sửa. Các trường hợp khác gồm chứng từ không khớp, dùng lại `requestId` với nội dung hoặc `expectedRevision` khác, hoặc yêu cầu mới sai phiên bản. Các lỗi này vẫn trả mã này dù số tiền dưới mức tối thiểu. Đọc lại bản mới nhất và để chủ xem lại trước khi gửi yêu cầu mới. |
| 429 | `auth_rate_limited` | Chờ số giây trong `Retry-After` nếu có rồi thử lại với cùng yêu cầu. |

POST dùng chung giới hạn ghi theo IP với thao tác trả phòng mẫu, tối đa 40 yêu cầu trong mỗi cửa sổ cố định một phút, không xếp hàng. Lần thử lại cũng tính vào giới hạn.
