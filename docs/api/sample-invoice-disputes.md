# Tranh chấp hóa đơn mẫu

Khách đứng tên hóa đơn có thể mở tranh chấp kèm lý do. Admin chỉ xem danh sách hồ sơ. Đây là luồng riêng với [phản đối đề xuất chia cọc](sample-deposit-objections.md).

Hai đường dẫn chỉ dùng trên `TestServer` trong môi trường `Testing` có đăng ký `ISampleInvoiceDisputes` qua DI. Hồ sơ mẫu dùng schema riêng. Chỉ dùng dữ liệu giả, kể cả lý do. Không dùng DEV, tiền thật hay chữ ký thật. Gửi `Authorization: Bearer <token>` cho cả hai yêu cầu.

## Khách mở tranh chấp

`POST /api/invoices/{id:guid}/sample-disputes`

Người gửi phải có quyền `Tenant` và có ID trùng `BillToUserId` của hóa đơn. Lấy `id` và `revision` từ [chi tiết hóa đơn](invoices.md) qua `GET /api/invoices/{id}`. Cho phép gửi khi hóa đơn còn hiệu lực ở trạng thái `Unpaid`, `Paid` hoặc `NoPaymentRequired`.

Không gửi query. Gửi đúng hai trường, mỗi trường một lần. Dùng `Content-Type: application/json`. Máy chủ cũng nhận kiểu nội dung có hậu tố `+json`, ví dụ `application/vnd.tronee+json`.

```json
{
  "revision": 2,
  "reason": "  Chỉ số điện cuối kỳ khác số trên biên bản.  "
}
```

- `revision` là số nguyên dương của bản khách vừa xem.
- `reason` là chuỗi bắt buộc, không được chứa surrogate đơn lẻ hoặc ký tự điều khiển. Máy chủ kiểm tra chuỗi gốc nên tab hay xuống dòng ở cả đầu lẫn cuối đều bị từ chối. Sau khi loại khoảng trắng hai đầu bằng `.NET String.Trim()`, lý do phải có từ 1 đến 500 giá trị vô hướng Unicode (Unicode scalar).

Trên Web, `String.prototype.trim()` của JavaScript loại cả `U+FEFF` ở hai đầu, còn `.NET String.Trim()` giữ lại và tính mỗi ký tự này là một giá trị vô hướng. Gửi chuỗi gốc để tránh thay đổi lý do. Khi đếm trên Web, chỉ dùng `Array.from(...).length` sau khi kiểm tra Unicode và loại khoảng trắng theo quy tắc của máy chủ.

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

Cần vai trò `Admin`, xác thực đa yếu tố (MFA) và quyền `Disputes` ở phạm vi `Global`. Chỉ gửi `offset` là số nguyên từ 0 đến 10000, tính cả hai đầu. Máy chủ xếp theo `createdAt` giảm dần, nếu trùng thời điểm thì theo `disputeId` tăng dần. Sau đó máy chủ bỏ qua `offset` hồ sơ và lấy tối đa 20 hồ sơ tiếp theo. Mỗi mục chỉ thêm `reason` đã bỏ khoảng trắng ở hai đầu vào năm trường của kết quả POST.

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

Trước khi trả trang, máy chủ phải ghi một sự kiện vào `AdminAuditEvents` cho từng hồ sơ trong `items`, cùng giao dịch với việc đọc trang. Mỗi sự kiện có `action` là `sample-invoice-dispute-viewed`, loại đối tượng là `SampleInvoiceDispute` và ID đối tượng là `disputeId` của hồ sơ đó. Máy chủ lấy danh tính Admin từ phiên đã xác thực và dùng lý do cố định. Không ghi lý do tranh chấp hay nội dung khác do khách cung cấp vào nhật ký.

Nếu ghi bất kỳ sự kiện nào thất bại, máy chủ phải hoàn tác toàn bộ giao dịch, kể cả các lượt xem đã ghi cho trang đó, và trả HTTP 500 mà không tiết lộ dữ liệu trang. Yêu cầu bị từ chối do xác thực hoặc phân quyền và trang rỗng đều không phát sinh lượt xem.

API mẫu không có thao tác duyệt hoặc đóng hồ sơ. Web không giả định việc hủy hay thay thế hóa đơn sẽ xử lý tranh chấp.

## Xử lý lỗi

| HTTP | `code` | Cách xử lý trên Web |
|---|---|---|
| 400 | `invoice_invalid_request` | Kiểm tra query và hai trường của POST. |
| 400 | `invoice_invalid_filter` | Kiểm tra `offset` của GET. |
| 401 | `invoice_sign_in_required` | Đăng nhập lại để tiếp tục. |
| 403 | `invoice_action_forbidden` | Kiểm tra quyền truy cập. Với GET, kiểm tra thêm MFA của phiên và quyền `Disputes` toàn hệ thống. |
| 404 | `invoice_not_found` | Dừng gửi nếu không tìm thấy hóa đơn hoặc hóa đơn ngoài phạm vi của khách. |
| 409 | `invoice_dispute_unavailable` | Phiên bản đã cũ, hóa đơn đã hủy hoặc hồ sơ đã có với nội dung khác. Tải lại chi tiết và để khách xem lại. |
| 415 | `invoice_invalid_content_type` | Gửi POST với `Content-Type: application/json`. |
| 429 | `auth_rate_limited` | POST dùng chung hạn mức ghi theo IP (40 yêu cầu mỗi phút). Chờ trước khi thử lại, theo số giây trong `Retry-After` nếu có. |

## Ảnh hưởng đến chi cọc mẫu

Khi đã có đủ hóa đơn cho mọi kỳ, kể cả kỳ cuối, [GET review](sample-proposal-review.md) ưu tiên `invoiceStatus` theo thứ tự `Disputed`, `Editing`, `Outstanding`, `Clear`. Nếu có hồ sơ tranh chấp hóa đơn đang mở, hiển thị `invoiceStatus: "Disputed"` riêng với `responseStatus` của đề xuất chia cọc.

Hồ sơ đang mở chặn cả lần chi mới và lần thử chi lại cho hợp đồng liên quan. Nếu khách mở tranh chấp sau khi lệnh chi đã vào trạng thái `Pending`, hệ thống vẫn được tra cứu kết quả của lệnh đó. Nếu kết quả tra cứu là `Failed`, hệ thống vẫn không được tạo lệnh mới khi tranh chấp còn mở, kể cả khi cả hai bên đã xác nhận đề xuất và hóa đơn đã `Paid`. Không tự đảo lệnh, gửi lại lệnh hay hiển thị phần chưa chi là đã tất toán.

## Kiểm thử trong fixture cô lập

Chạy hai ca Billing từ thư mục gốc repo bằng Bash và .NET SDK 10.0.405. Chỉ tiếp tục khi đã xác minh biến môi trường `TroneeFixtures__IdentityPostgres` trỏ đến PostgreSQL 17 riêng với cơ sở dữ liệu trống dùng một lần. Tên biến và môi trường `Testing` không xác minh được đích kết nối. Dùng tài khoản thử có quyền `CONNECT`, `CREATE` trên cơ sở dữ liệu đó để tạo schema tạm, không dùng superuser. Không ghi chuỗi kết nối vào lệnh, log hay repo. Chỉ dùng dữ liệu giả, không dùng DEV, tiền thật hay chữ ký thật.

```bash
(
  set -eu
  umask 077
  : "${TroneeFixtures__IdentityPostgres:?Missing isolated PostgreSQL 17 fixture}"
  export DOTNET_ENVIRONMENT=Testing ASPNETCORE_ENVIRONMENT=Testing
  export TRONEE_RUN_PROPERTY_POSTGRES_FIXTURE=1
  results=$(mktemp -d)
  printf 'TRX %s/disputes.trx\n' "$results"
  dotnet restore Tronee.slnx --locked-mode
  dotnet test tests/Tronee.IntegrationTests/Tronee.IntegrationTests.csproj \
    -c Release --no-restore -m:1 -p:UseSharedCompilation=false \
    --filter 'FullyQualifiedName=Tronee.IntegrationTests.Billing.InvoicePostgresTests.SampleDisputesPageAcrossTwoContracts|FullyQualifiedName=Tronee.IntegrationTests.Billing.InvoicePostgresTests.ZeroInvoiceCanBeDisputedByItsPayer' \
    --results-directory "$results" --logger 'trx;LogFileName=disputes.trx'
)
```

Mở tệp TRX theo đường dẫn đã in. Chỉ tính là đạt khi có đủ hai ca dưới đây và cả hai đều có kết quả `Passed`. Nếu thiếu ca hoặc fixture bị bỏ qua, kiểm tra lại bản mã và cấu hình fixture.

- `SampleDisputesPageAcrossTwoContracts` dùng 21 hóa đơn thuộc hai hợp đồng. Khách mở một hồ sơ qua HTTP. Fixture thêm 20 hồ sơ qua SQL trong schema riêng, mỗi hồ sơ ứng với một hóa đơn khác. Admin phải thấy `total = 21`, với 20 hồ sơ ở `offset=0`, một hồ sơ ở `offset=20` và trang rỗng ở `offset=21`. Kiểm tra thứ tự cả khi nhiều hồ sơ trùng `createdAt`.
- `ZeroInvoiceCanBeDisputedByItsPayer` dùng hóa đơn 0 đồng ở trạng thái `NoPaymentRequired`. Khách khác phải nhận HTTP 404. Khách đứng tên hóa đơn phải mở được hồ sơ và khi gửi lại cùng yêu cầu phải nhận HTTP 200 với cùng `disputeId` và `createdAt`.

Kiểm tra riêng hóa đơn `Unpaid` khi không có phiên sửa đang mở trên `TestServer` của [luồng cọc mẫu](sample-deposit-confirmation.md). Khách đứng tên phải mở được tranh chấp. Chạy theo hướng dẫn của luồng cọc vì bộ lọc Billing ở trên chỉ chọn hai ca trong `InvoicePostgresTests`.
