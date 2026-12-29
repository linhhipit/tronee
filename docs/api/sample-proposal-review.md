# Xem trạng thái đề xuất chia cọc mẫu

Web dùng GET `review` để đọc phản hồi của hai bên và tình trạng hóa đơn của cùng một bản đề xuất. Máy chủ đọc trong một giao dịch dưới khóa hợp đồng. Thao tác này không cấp phép chi.

Các đường dẫn này chỉ mở trong môi trường `Testing` khi fixture đăng ký `ISampleProposalStore`, `ISampleConfirmationStore` và `ISampleObjectionStore` qua DI. Chỉ dùng dữ liệu giả trong fixture cô lập trên `TestServer` riêng hoặc Kestrel tại `127.0.0.1` trên cổng tạm. Cấu hình mặc định và DEV không mở các đường dẫn này. Không dùng tiền thật hoặc chữ ký thật.

## Yêu cầu

Gửi `Authorization: Bearer <token>`. Không gửi query hoặc body. Không có POST cho `review`.

| Người có quyền | Phương thức và đường dẫn |
|---|---|
| Khách có quyền `Tenant` đang đứng tên hợp đồng (`Current`) | `GET /api/contracts/{id:guid}/sample-deposit-proposals/{proposalId:guid}/review` |
| Chủ có quyền `Landlord` đang quản lý nơi thuê | `GET /api/landlord/contracts/{id:guid}/sample-deposit-proposals/{proposalId:guid}/review` |

Bộ thử chỉ hỗ trợ hợp đồng một chủ, một khách, không có phụ lục và không có dòng ngân hàng đi. Hợp đồng phải có mốc trả phòng, có đủ hóa đơn đã phát hành cho mọi kỳ, kể cả kỳ cuối. Cọc phải còn chứng từ gốc. Trước khi đăng ký lệnh cuối, hợp đồng ở `AwaitingSettlement` và cọc ở `Held`. Xem [trạng thái khi tất toán bản 8](#tất-toán-bản-8).

## Kết quả

Khi chưa có chứng từ chi mẫu và không có lệnh đang chờ kết quả, HTTP 200 trả đúng 11 trường với `payoutStatus` là `NotStarted` và bỏ hẳn `amounts`. Ví dụ dưới đây cho thấy khách phản đối sau khi cả hai bên đã xác nhận bản 1.

```json
{
  "contractId": "4c91dbff-440d-4a6e-8057-803de96c7fd7",
  "proposalId": "02be8db2-5fee-4be8-ad50-443407d04c7a",
  "revision": 1,
  "landlordConfirmed": true,
  "tenantConfirmed": true,
  "landlordObjected": false,
  "tenantObjected": true,
  "responseStatus": "Disputed",
  "invoiceStatus": "Clear",
  "payoutStatus": "NotStarted",
  "sampleOnly": true
}
```

Khi đã có chứng từ chi một phần và không có lệnh đang chờ kết quả, HTTP 200 giữ 11 trường trên, đổi `payoutStatus` thành `PartiallyPaid` và thêm đúng một trường `amounts` gồm bốn số. Ví dụ độc lập với cùng phân bổ của [đề xuất mẫu](sample-deposit-proposals.md), chủ hưởng 250.000 đồng và khách hưởng 1.750.000 đồng.

```json
{
  "contractId": "4c91dbff-440d-4a6e-8057-803de96c7fd7",
  "proposalId": "02be8db2-5fee-4be8-ad50-443407d04c7a",
  "revision": 1,
  "landlordConfirmed": true,
  "tenantConfirmed": true,
  "landlordObjected": false,
  "tenantObjected": false,
  "responseStatus": "Confirmed",
  "invoiceStatus": "Clear",
  "payoutStatus": "PartiallyPaid",
  "sampleOnly": true,
  "amounts": {
    "landlordReceived": 100000,
    "tenantReceived": 600000,
    "landlordRemaining": 150000,
    "tenantRemaining": 1150000
  }
}
```

Sổ trong schema thử chỉ tính mỗi chứng từ mẫu thành công đã ghim và đối chiếu một lần, kể cả khi đổi phiên bản. Xem [các ca tính số còn lại](sample-payout-cases.md). Bộ thử không hỗ trợ phụ lục, rút phản đối hay quyết định của tòa.

### Bản 1 với sổ chi ban đầu trống

Trong ca [ký mẫu qua Kestrel](sample-signing.md), sau khi trả phòng, hai bên xác nhận bản 1 trên cùng máy chủ. Fixture mô phỏng và đối soát từng khoản chi qua dịch vụ nội bộ. Sau khi chủ nhận 3.000.000 đồng và khách nhận 5.000.000 đồng, GET `review` của cả hai bên phải trả `payoutStatus = Paid` và bỏ `inFlight`. Trong `amounts`, cả `landlordRemaining` và `tenantRemaining` đều phải bằng 0.

Trong [ba ca TestServer độc lập](sample-payout-cases.md#ba-ca-độc-lập-trên-bản-1), khách xác nhận trước nên `tenantConfirmed = true`, `landlordConfirmed = false` và `responseStatus = AwaitingConfirmations`. Khi chủ xác nhận, cả hai cờ đều là `true` và `responseStatus` chuyển sang `Confirmed`. GET `review` của hai bên trả cùng trạng thái chi cho cọc mẫu 8.000.000 đồng.

| Thời điểm | `payoutStatus` | `amounts` | `inFlight` |
|---|---|---|---|
| Chưa lập lệnh | `NotStarted` | Bỏ | Bỏ |
| Lệnh đầu đang chờ, chưa có chứng từ | `NotStarted` | Bỏ | Lệnh đầu ở `Pending` |
| Đã đối soát một phần, lệnh thứ hai đang chờ | `PartiallyPaid` | Chỉ tính chứng từ đầu | Lệnh thứ hai ở `Pending` |
| Đã đối soát đủ 8.000.000 đồng | `Paid` | Cả hai số còn lại bằng 0 | Bỏ |

`CleanSplitPaysBothParties` cần hai chứng từ, chủ nhận 3.000.000 đồng và khách nhận 5.000.000 đồng. Với `CleanRefundPaysOnlyTenant` (khách nhận toàn bộ) và `CleanAllocationPaysOnlyLandlord` (chủ nhận toàn bộ), một chứng từ đủ để chuyển thẳng từ `NotStarted` sang `Paid`. Bên hưởng 0 đồng không có lệnh và có cả số đã nhận lẫn số còn lại bằng 0 trong `amounts`.

### Bản 6 có lệnh chưa rõ kết quả

Với cọc gốc 8.000.000 đồng, ở bản 4 chủ đã nhận 500.000 đồng và khách đã nhận 1.000.000 đồng. Đến bản 6, chủ hưởng 7.000.000 đồng, khách hưởng 1.000.000 đồng. Trong ví dụ này, hai bên đã xác nhận lại bản 6. Dịch vụ nội bộ trong `Testing` mô phỏng lệnh 250.000 đồng cho phần đã được duyệt sẵn của chủ.

```json
{
  "contractId": "b24b9848-a9cd-4e33-aeed-36d43effd254",
  "proposalId": "2168f851-22ef-4db3-a131-8479182ddfa2",
  "revision": 6,
  "landlordConfirmed": true,
  "tenantConfirmed": true,
  "landlordObjected": false,
  "tenantObjected": false,
  "responseStatus": "Confirmed",
  "invoiceStatus": "Clear",
  "payoutStatus": "PartiallyPaid",
  "sampleOnly": true,
  "amounts": {
    "landlordReceived": 500000,
    "tenantReceived": 1000000,
    "landlordRemaining": 6500000,
    "tenantRemaining": 0
  },
  "inFlight": {
    "side": "Landlord",
    "amount": 250000,
    "status": "Unknown"
  }
}
```

GET `review` của cả hai bên chỉ thêm `inFlight` khi có lệnh chưa rõ kết quả. Nếu không có, bỏ hẳn trường này. Đối tượng có đúng ba trường, không có ID.

| Trường | Giá trị |
|---|---|
| `side` | Bên nhận, `Landlord` hoặc `Tenant`. |
| `amount` | Số tiền của lệnh, tính bằng đồng. |
| `status` | `Pending` (đang xử lý) hoặc `Unknown` (chưa xác định được kết quả). |

`payoutStatus` và `amounts` vẫn chỉ tính khoản đã nhận theo chứng từ thành công. Hiển thị lệnh riêng, không trừ `inFlight.amount` khỏi số còn lại. Trong 6.500.000 đồng chủ còn được nhận đã có 250.000 đồng của lệnh này.

Khi có `inFlight`, Web dừng gửi [đề xuất mới](sample-deposit-proposals.md). Hai bên vẫn có thể phản đối bản hiện hành. Khi có phản đối, `responseStatus` chuyển thành `Disputed`. Không tự đảo hay gửi lại lệnh. Không có HTTP ghi lệnh, duyệt hoặc tra cứu kết quả lệnh. Không giải ngân thật.

### Tất toán bản 8

Tiếp theo [hai khoản chi trên bản 8 sau nhánh `Failed`](sample-payout-attempts.md), chủ nhận thêm 2.250.000 đồng sau đối soát. Khi đăng ký lệnh cuối đủ điều kiện cho khách, hợp đồng chuyển sang `Completed` nhưng cọc vẫn `Held`. GET `review` của cả hai bên vẫn trả `payoutStatus` là `PartiallyPaid`. Chủ đã nhận 3.000.000 đồng, còn 0 đồng. Khách đã nhận 1.500.000 đồng, còn nguyên 3.500.000 đồng, kể cả khi có `inFlight` như sau.

```json
{ "side": "Tenant", "amount": 3500000, "status": "Pending" }
```

Sau khi đối soát lệnh cuối thành công, hợp đồng vẫn `Completed`, cọc chuyển sang `Settled`. GET `review` trả HTTP 200 với 12 trường, giữ `sampleOnly: true` và bỏ hẳn `inFlight`. Dưới đây là hai trường thể hiện kết quả chi mẫu.

```json
{
  "payoutStatus": "Paid",
  "amounts": {
    "landlordReceived": 3000000,
    "tenantReceived": 5000000,
    "landlordRemaining": 0,
    "tenantRemaining": 0
  }
}
```

### Trạng thái phản hồi và hóa đơn

Máy chủ xét từng nhóm từ trên xuống và trả giá trị đầu tiên thỏa điều kiện.

| Trường | Giá trị | Điều kiện |
|---|---|---|
| `responseStatus` | `Disputed` | Ít nhất một bên đã [phản đối đề xuất](sample-deposit-objections.md), kể cả khi cả hai cờ xác nhận vẫn là `true`. |
| | `Confirmed` | Không có phản đối và cả hai bên đã xác nhận. |
| | `AwaitingConfirmations` | Không có phản đối và còn thiếu xác nhận của một hoặc cả hai bên. |
| `invoiceStatus` | `Disputed` | Đã đủ hóa đơn cho mọi kỳ, kể cả kỳ cuối, và có [tranh chấp hóa đơn](sample-invoice-disputes.md) đang mở. |
| | `Editing` | Có hóa đơn còn hiệu lực đang sửa, kể cả khi cùng lúc có hóa đơn chưa thanh toán. |
| | `Outstanding` | Không có hóa đơn đang sửa và có hóa đơn còn hiệu lực ở trạng thái `Unpaid`. |
| | `Clear` | Đủ kỳ và mọi hóa đơn còn hiệu lực đều là `Paid` hoặc `ValidZero`. |

`sampleOnly` luôn là `true`. API không trả lý do phản đối hay chi tiết hóa đơn. Tranh chấp hóa đơn không đổi `responseStatus`. Khi tranh chấp đang mở, chỉ chặn lệnh chi mới và lần thử lại, vẫn tra cứu được lệnh đã ghi trong bộ thử. Không có HTTP tạo chứng từ, duyệt hay chi tiền.

## Hiển thị trên Web

1. GET [đề xuất hiện hành](sample-deposit-proposals.md) theo đúng vai. Dùng `contractId` làm `id` và `proposalId` vừa nhận để GET `review`.
2. Chỉ hiển thị kết quả khi `contractId`, `proposalId` và `revision` đều khớp bản đang xem. Nếu bản đã đổi, bỏ kết quả cũ và tải lại từ bước 1. Không chuyển ý kiến sang bản mới.
3. Khi `responseStatus` là `Disputed`, hiển thị hai cờ xác nhận như lịch sử và tắt [xác nhận](sample-deposit-confirmations.md) cho cả hai bên. Không suy ra trạng thái cọc từ trạng thái phản hồi.
4. Hiển thị tình trạng hóa đơn riêng. `Outstanding` không cho biết khoản thanh toán có đang chờ đối soát hay không. Chỉ với thông tin này, Web không thể kết luận khách cần trả thêm hay đã quá hạn. Theo PAY-20, trong lúc chờ đối soát, Web không yêu cầu khách thanh toán lại và không báo quá hạn.
5. Với `NotStarted`, xóa số liệu chi của lần xem trước và vẫn hiển thị lệnh chờ nếu có `inFlight`. Với `PartiallyPaid` hoặc `Paid`, hiển thị riêng tổng quyền hưởng, đã nhận và còn lại của từng bên. Chủ còn `landlordAmount - landlordReceived` (`landlordRemaining`), khách còn `tenantAmount - tenantReceived` (`tenantRemaining`). Dùng trực tiếp số còn lại, không trừ lần nữa. Một bên còn 0 không có nghĩa cả hai đã nhận đủ.
6. Với `Paid`, xóa lệnh đang chờ khỏi màn hình và ghi rõ hai bên đã nhận đủ trong bộ thử. Không suy ra quyền chi từ kết quả `review`. Kể cả khi nhận cả `Confirmed` và `Clear`, không bật thao tác chi hoặc hiển thị “Đã chuyển”. Xem [quy tắc tất toán cọc](deposit-settlement.md).

## Lỗi

| HTTP | `code` | Cách xử lý trên Web |
|---|---|---|
| 400 | `contract_invalid_review_request` | Bỏ toàn bộ query. |
| 401 | `contract_sign_in_required` | Đăng nhập lại. |
| 403 | `contract_action_forbidden` | Kiểm tra quyền theo đường dẫn. |
| 404 | `contract_not_found` | Hợp đồng ngoài phạm vi, sai bản, thiếu kỳ hóa đơn, mất chứng từ gốc hoặc không đủ điều kiện của bộ thử. Tải lại đề xuất hiện hành. Nếu vẫn gặp 404, dừng và không tự đặt các cờ thành `false` hay hóa đơn thành `Clear`. |
