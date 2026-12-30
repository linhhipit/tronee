# Giữ chỗ cho yêu cầu thanh toán QR mẫu

`POST /api/invoices/{id:guid}/sample-qr`

Máy chủ chỉ đăng ký route trong môi trường `Testing` khi bộ kiểm thử đăng ký `ISampleInvoiceQr` qua DI. Ngoài `Testing`, route luôn ẩn kể cả khi có dịch vụ này. Chỉ dùng dữ liệu giả. Thao tác này chỉ giữ chỗ trong sổ mẫu, không tạo ảnh QR, không thu tiền và không chuyển hóa đơn sang `Paid`.

## Yêu cầu

Chỉ tài khoản có quyền `Tenant` đứng tên hóa đơn (`BillToUserId`) được gửi yêu cầu. Lấy `id` và `revision` từ [chi tiết hóa đơn](invoices.md) qua `GET /api/invoices/{id}`.

Gửi `Authorization: Bearer <token>` và `Content-Type: application/json`. Không gửi query. Body phải là một đối tượng JSON chỉ có một khóa `revision`, xuất hiện đúng một lần và có giá trị là số nguyên dương. Không gửi số tiền.

```json
{"revision":2}
```

## Phản hồi và gửi lại

Khi giữ chỗ thành công, HTTP 200 trả đúng sáu trường. Ví dụ với dữ liệu giả

```json
{
  "sampleOnly": true,
  "invoiceId": "8ac069cc-f3e2-4477-a1ea-59c7b59571ec",
  "revision": 2,
  "total": 4015000,
  "paymentRequestId": "6fe9761a-869d-4a51-af44-5acd3b73139f",
  "status": "Reserved"
}
```

`total` là tổng tiền của phiên bản hóa đơn, tính bằng số nguyên đồng Việt Nam (VND). `Reserved` là trạng thái của yêu cầu thanh toán mẫu. Phản hồi không chứa mã tham chiếu (`reference`), thông tin ngân hàng hay ảnh QR.

Nếu mất phản hồi, khách đứng tên gửi lại đúng mã hóa đơn và phiên bản đã giữ chỗ. Máy chủ trả HTTP 200 với cùng `paymentRequestId`, không tạo thêm yêu cầu. Trong thời gian giữ chỗ, máy chủ chặn sửa hóa đơn, hủy hóa đơn và [xác nhận thu tiền mặt mẫu](sample-cash.md).

Trong [ca chuyển khoản mẫu](sample-invoice-transfer.md), báo có ở mức `Candidate` chưa được xác minh và không có giá trị biên nhận. Hóa đơn vẫn là `Unpaid` và `paidAt` vẫn là `null`. Khi xác minh khớp và lưu thành công, hóa đơn chuyển sang `Paid`. `PaidAt` ghi thời điểm ghi có, còn thông báo `PaymentResult` ghi thời điểm xác minh, có thể muộn hơn.

## Phạm vi kiểm thử trên Kestrel loopback

Trong ca [SampleCheckoutAndSignaturesShareOneLoopbackHost](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.LoopbackSigning.cs), dùng cùng máy chủ Kestrel `Testing` tại `127.0.0.1` trên cổng tạm từ bước mở cọc và ký mẫu. Với hóa đơn kỳ đầu, khách đứng tên (`Tenant`) phải gửi hai lần `POST /api/invoices/{id}/sample-qr` qua HTTP đã xác thực với cùng `id` và `revision`. Cả hai lần phải trả HTTP 200, trạng thái `Reserved` và cùng `paymentRequestId`.

Bộ kiểm thử [chốt khoản chuyển mẫu nội bộ sau khi xác minh](sample-invoice-transfer.md). Chủ xác nhận [tiền mặt mẫu](sample-cash.md) cho các kỳ sau. Ca kiểm tra chuyển khoản trên `TestServer` chạy riêng.

## Lỗi

| HTTP | Khi nào |
|---|---|
| 400 | Có query, thiếu body, JSON sai, khóa thừa hoặc trùng, thiếu `revision` hoặc giá trị không phải số nguyên dương. |
| 401 | Thiếu thông tin đăng nhập hợp lệ. |
| 403 | Tài khoản thiếu quyền `Tenant`, ví dụ Admin. |
| 404 | Không tìm thấy hóa đơn hoặc người gọi không đứng tên hóa đơn, kể cả chủ có quyền `Tenant`. |
| 409 | `invoice_qr_unavailable` khi sai phiên bản, hóa đơn đang sửa hoặc không đủ điều kiện giữ chỗ, chẳng hạn tổng bằng 0. Đọc lại hóa đơn trước khi thử lại. |
| 415 | Kiểu nội dung không phù hợp. Gửi `application/json`. |
| 429 | Vượt giới hạn yêu cầu. Chờ theo `Retry-After` nếu có. |
