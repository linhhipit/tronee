# Ghi nhận trả phòng mẫu

Chỉ máy chủ `Testing` có đăng ký rõ ràng `ContractHandoverService` trong bộ kiểm thử mới mở POST này. Cấu hình mặc định và DEV không mở route. Chỉ dùng dữ liệu giả trong môi trường thử cô lập.

## Đọc chi tiết trước khi xác nhận

Gửi `Authorization: Bearer <token>` theo đúng vai trò. Dùng UUID hợp đồng (cũng là mã yêu cầu thuê) làm `id`.

| Route | Ai được xem giờ trả phòng |
|---|---|
| `GET /api/landlord/contracts/{id:guid}` | Chủ trọ có quyền `Landlord` đang quản lý nơi thuê |
| `GET /api/contracts/{id:guid}` | Người thuê có quyền `Tenant` đang đứng tên hợp đồng (`relationship` là `Current`) |

Cả hai GET chi tiết trả trường `returnedAt` ở cấp ngoài cùng, kiểu thời điểm UTC hoặc `null`. Sau chuyển giao, khách cũ (`Former`) chỉ xem được phần lịch sử được phép, `returnedAt` luôn là `null`. Với khách cũ, `updatedAt` ở danh sách và chi tiết giữ mốc tạo hợp đồng để tránh tiết lộ thời điểm cập nhật sau chuyển giao. Web phải ẩn giờ trả cho khách cũ và không dùng giá trị này để suy ra phòng chưa trả.

Ví dụ trích từ chi tiết của chủ trước khi nhận lại phòng

```json
{"status":"AwaitingHandover","returnedAt":null}
```

Trong bộ thử, chỉ ghi nhận thời điểm chủ đã nhận lại phòng khi hợp đồng đang `AwaitingHandover` và `returnedAt` là `null`. Web không thêm nút hoàn tất bàn giao riêng. Máy chủ kiểm tra phiên ký đã `Completed`, áp dụng phụ lục đến hạn và kiểm tra trạng thái hợp đồng theo giờ Việt Nam (UTC+07).

## Ghi nhận và gửi lại

`POST /api/landlord/contracts/{id:guid}/sample-return`

Dùng token của chủ như trên và `Content-Type: application/json`. Không gửi query. Body là một đối tượng JSON có đúng một khóa `evidenceReference`, không lặp khóa. Sau tiền tố chính xác `fixture/` phải có từ 1 đến 80 ký tự thuộc `A-Z`, `a-z`, `0-9`, `_` hoặc `-`. Không gửi chứng từ thật, thông tin cá nhân, giờ trả hay mã người xác nhận.

```json
{"evidenceReference":"fixture/keys-001"}
```

Ví dụ HTTP 200 khi nhận lại phòng lần đầu

```json
{
  "contractId": "4c91dbff-440d-4a6e-8057-803de96c7fd7",
  "contractStatus": "AwaitingHandover",
  "returnedAt": "2027-03-01T03:00:00+00:00",
  "sampleOnly": true
}
```

Máy chủ ghi giờ UTC. Trong trạng thái `AwaitingHandover`, phòng vẫn được giữ kể cả khi đã có `returnedAt`. Chủ chưa thể chấp nhận yêu cầu hoặc mở cọc cho lượt thuê bắt đầu hôm nay. POST trả phòng chỉ ghi bằng chứng nhận lại phòng. Thao tác này chưa hoàn cọc, chưa hoàn tất hợp đồng và không tự tính tiền cho khoảng trễ sau 00 giờ ngày `endDate` theo giờ Việt Nam. Cả POST và hai GET đều không trả tham chiếu bằng chứng.

Sau khi ghi nhận trả phòng và phát hành đủ hóa đơn, kể cả kỳ cuối, chủ có thể gửi [đề xuất chia cọc mẫu](sample-deposit-proposals.md) nếu bộ thử đã đăng ký riêng dịch vụ này. Khi lưu đề xuất đầu tiên, hợp đồng chuyển sang `AwaitingSettlement` và ngừng giữ phòng. Khả dụng của phòng còn phụ thuộc vào các lượt thuê khác. Cọc vẫn ở `Held`.

Khi tải lại, Web dùng `returnedAt` để hiển thị “Đã nhận lại phòng” cho người có quyền xem, và vẫn hiển thị “Chờ bàn giao” nếu hồ sơ còn ở `AwaitingHandover`. Ví dụ trích từ GET của khách đang đứng tên

```json
{"relationship":"Current","status":"AwaitingHandover","returnedAt":"2027-03-01T03:00:00+00:00"}
```

Nếu mất phản hồi, đọc lại chi tiết bằng tài khoản chủ. Nếu cần gửi lại, dùng đúng hợp đồng và tham chiếu ban đầu. Khi chủ vẫn đủ quyền, cùng tham chiếu trả HTTP 200 với giờ trả ban đầu và trạng thái hợp đồng hiện tại, không ghi nhận lần hai. Tham chiếu khác trả HTTP 409 và không ghi đè bằng chứng. Không tạo mã mới để thử lại.

## Lỗi và giới hạn POST

| HTTP | `code` | Cách xử lý trên Web |
|---|---|---|
| 400 | `contract_invalid_return_request` | Bỏ query, kiểm tra Content-Type, cú pháp JSON, tên khóa, khóa thừa hoặc trùng và định dạng tham chiếu. |
| 401 | `contract_sign_in_required` | Đăng nhập lại. |
| 403 | `contract_action_forbidden` | Kiểm tra quyền chủ trọ. Người thuê không thể xác nhận. |
| 404 | `contract_not_found` | Kiểm tra mã hợp đồng, phạm vi quản lý và việc bật route mẫu. |
| 409 | `contract_return_unavailable` | Đọc lại chi tiết. Có thể chưa ký xong, chưa đến lúc bàn giao hoặc đã ghi nhận với tham chiếu khác. |
| 429 | `auth_rate_limited` | Chờ số giây trong `Retry-After` nếu có trước khi thử lại. |

POST dùng chung giới hạn ghi theo IP với POST đề xuất chia cọc mẫu, tối đa 40 yêu cầu trong mỗi cửa sổ cố định một phút, không xếp hàng. Yêu cầu gửi lại cũng tính vào giới hạn.

## Ghi chú migration

Migration `RecordPhysicalReturn` thêm hai cột cho phép `NULL` vào `RentalContracts`, gồm `ReturnedAt` và `ReturnEvidenceReference`. Ràng buộc CHECK `CK_RentalContracts_PhysicalReturn` yêu cầu cả hai cùng trống hoặc cùng có giá trị. Khi có bằng chứng, tham chiếu dài 1–128 ký tự và không chỉ gồm khoảng trắng, thời điểm phải hữu hạn, ngày trả theo UTC+07 từ `EndDate` trở đi và trạng thái phải là `AwaitingHandover`, `AwaitingSettlement` hoặc `Completed`. Quy tắc đầu vào của POST mẫu vẫn chặt hơn. `Down` từ chối hạ phiên bản khi đã có bằng chứng trả phòng.
