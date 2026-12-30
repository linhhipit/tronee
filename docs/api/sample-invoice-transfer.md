# Xác minh chuyển khoản mẫu cho hóa đơn

## Kỳ đầu trên Kestrel loopback

Trong ca [SampleCheckoutAndSignaturesShareOneLoopbackHost](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.LoopbackSigning.cs), dùng một máy chủ Kestrel `Testing` tại `127.0.0.1` trên cổng tạm và chỉ dùng dữ liệu giả. Khách đứng tên gửi hai lần [yêu cầu QR mẫu](sample-invoice-qr.md) cho cùng phiên bản hóa đơn kỳ đầu và phải nhận cùng `paymentRequestId`.

Chỉ bộ kiểm thử ghi nhận báo có mẫu và cung cấp kết quả tra cứu độc lập qua dịch vụ nội bộ. Hóa đơn phải giữ trạng thái `Unpaid` khi báo có còn ở mức `Candidate`. Chỉ sau khi xác minh khớp và lưu thành công, hóa đơn mới chuyển sang `Paid`. Không mở route HTTP để báo có hoặc chốt tiền, không kết nối ngân hàng hay chuyển tiền thật. Các kỳ sau dùng [tiền mặt mẫu](sample-cash.md).

## Ca riêng trên TestServer

Ca `SampleInvoiceTransferSettlesOnlyAfterVerification` tiếp nối bước [giữ chỗ QR mẫu](sample-invoice-qr.md) trên `TestServer` trong môi trường `Testing`. Ca này chỉ dùng dữ liệu và tiền giả, không có giao diện và không mở thêm route công khai. Bộ kiểm thử gọi trực tiếp các bước ghi nhận và xác minh.

### Đọc hóa đơn trước và sau xác minh

Sau khi khách đứng tên nhận `Reserved`, bộ kiểm thử gửi một báo có mẫu cho `PaymentStore.ObserveAsync`. Bước này chỉ ghi nhận giao dịch ở mức `Candidate`. Khách đứng tên gọi `GET /api/invoices/{id}`, còn chủ hiện tại gọi `GET /api/landlord/invoices/{id}`.

Cả hai [GET chi tiết](invoices.md) trả cùng `id`, `revision` và `total` của hóa đơn trong suốt ca thử. Đối chiếu hai trường sau ở mỗi lần đọc.

| Thời điểm đọc | `status` | `paidAt` |
|---|---|---|
| Đã ghi nhận `Candidate`, chưa xác minh | `Unpaid` | `null` |
| Đã xác minh khớp và lưu thành công | `Paid` | Thời điểm ghi có |
| Phát lại cùng giao dịch đã chốt | `Paid` | Giữ nguyên thời điểm ghi có ban đầu |

### Hóa đơn đã qua hạn khi chờ xác minh

Với cả khách đứng tên và chủ, GET chi tiết và danh sách giữ nguyên `status=Unpaid` và `dueDate` gốc trong khi chờ. Cả hai danh sách lọc theo `isOverdue` trước khi tính `total` và phân trang. Bảng dưới đây áp dụng từ 00:00 ngày sau hạn theo giờ Việt Nam.

| Tình huống sau hạn | `isOverdue` | Bộ lọc chọn hóa đơn |
|---|---|---|
| Chỉ giữ chỗ QR (`Reserved`), chưa có báo có | `true` | `overdue=true` |
| Báo có chỉ nêu ID yêu cầu, không có khóa ngoại liên kết | `true` | `overdue=true` |
| Giao dịch hoặc biến thể có khóa ngoại `PaymentRequestId` trỏ tới đúng `PaymentRequest` của hóa đơn, chưa có kết luận | `false` | `overdue=false` |

Sau 24 giờ chưa có kết luận, hệ thống vẫn ẩn dấu quá hạn. Theo PAY-20 và PAY-21, quá mốc này cần tạo việc P0 cho Admin. Mẫu chưa có quy trình tạo việc P0 hoặc kết luận khách trả thiếu để kết thúc chờ.

### Điều kiện và kết quả chốt

Bộ kiểm thử tra cứu nội bộ độc lập theo đúng kết nối nhận tiền và mã giao dịch. Kết quả phải là tiền vào (`Incoming`) bằng VND, khớp mã tham chiếu và đúng toàn bộ số tiền của yêu cầu QR cho phiên bản hóa đơn đó. Các mốc thời gian phải thỏa mãn thứ tự sau.

**Mở yêu cầu QR ≤ ghi có ≤ xác minh ≤ tiếp nhận kết quả xác minh tại hệ thống.**

Khi đủ điều kiện, hệ thống lưu ba thay đổi trong cùng một giao dịch cơ sở dữ liệu.

1. Chuyển hóa đơn sang `Paid` và đặt `PaidAt` bằng giờ ghi có, kể cả khi xác minh muộn hơn.
2. Ghi một biên nhận vào `SampleInvoiceReceipts`.
3. Tạo hai thông báo `PaymentResult`, một cho khách đứng tên và một cho chủ.

Nếu một bước ghi lỗi, hệ thống hoàn tác cả ba thay đổi. Hóa đơn vẫn là `Unpaid`, `paidAt` vẫn là `null` và không có biên nhận hay thông báo mới. Sau khi chốt thành công, phát lại cùng giao dịch vẫn chỉ có một biên nhận và hai thông báo.

Ca này chỉ xét một khoản chuyển khớp đủ tiền. Ca chưa xử lý các tình huống đối soát theo PAY-20 và PAY-21 như trùng mã sự kiện gây mâu thuẫn, thời gian không hợp lệ, thiếu hoặc thừa tiền và chuyển việc cho Admin.
