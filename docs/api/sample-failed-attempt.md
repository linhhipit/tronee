# Khách phản đối khi khoản chi mẫu cho chủ đang chờ kết quả

Ca PAY-13/PAY-27 này dùng [bộ đối soát nội bộ](sample-payout-attempts.md) trên TestServer riêng trong môi trường `Testing`. Chỉ dùng dữ liệu giả và schema PostgreSQL kiểm thử. Không dùng DEV, ngân hàng, tiền hay chữ ký thật. Không có HTTP duyệt, ghi lệnh chi hoặc tra cứu kết quả lệnh.

## Bản 6 trước khi tra cứu

Cọc 8.000.000 đồng ở trạng thái `Held`, hồ sơ ở `AwaitingSettlement`. Ba chứng từ thành công trước đó gồm hai khoản cho khách (400.000 và 600.000 đồng) và một khoản cho chủ (500.000 đồng). Theo PAY-13, mỗi chứng từ chỉ tính một lần.

| Bên | Quyền hưởng (đồng) | Đã nhận và cũng là mức tối thiểu cho bản sau (đồng) | Còn nhận (đồng) |
|---|---:|---:|---:|
| Chủ | 7.000.000 | 500.000 | 6.500.000 |
| Khách | 1.000.000 | 1.000.000 | 0 |

Hai bên đã xác nhận bản 6, hóa đơn đủ kỳ và `Clear`. Bộ thử cấp riêng sự đồng ý của cả hai bên và quyết định duyệt đúng phần 250.000 đồng cho chủ trên bản này. Hai xác nhận đề xuất không tự cấp quyền chi.

Khi lần thử đang `Pending`, chỉ khách phản đối bản 6. Theo PAY-27, dừng lệnh mới và giữ quyền tra cứu lệnh cũ. Trong [GET review](sample-proposal-review.md) của cả hai bên, `inFlight` là `{"side":"Landlord","amount":250000,"status":"Pending"}`. Khoản này đã nằm trong 6.500.000 đồng còn nhận của chủ.

## Quyền trong lúc có phản đối

| Người gọi | GET review bản 6 | Ghi lại đúng lần thử hoặc tra cứu nội bộ | Thử lại với mã mới |
|---|---|---|---|
| Chủ đang quản lý nơi thuê | 200 qua đường dẫn chủ | Được với đúng danh tính chủ và dữ liệu mẫu khớp | Chặn cả trước và sau khi xác minh thất bại |
| Khách hiện tại đứng tên hợp đồng | 200 qua đường dẫn khách | Từ chối cả hai thao tác | Từ chối |
| Người ngoài hợp đồng | 404 nếu đúng quyền theo đường dẫn | Từ chối | Từ chối |

GET review trả 401 nếu chưa đăng nhập, 403 nếu thiếu quyền theo đường dẫn. Chỉ bộ thử gọi `RegisterAsync` và `ReconcileAsync` dưới khóa hợp đồng. Đọc review không kích hoạt tra cứu.

## Kết quả cần kiểm

1. Nguồn mô phỏng độc lập trả `Failed` cho đúng lần thử, phí 300 đồng, không có mã chứng từ. Nếu thiếu phí hoặc gắn mã chứng từ vào kết quả thất bại, từ chối cập nhật và giữ `Pending`.
2. Để kiểm tra rollback, gây lỗi khi commit cập nhật `SamplePayoutAttempts`. Sau rollback, dòng cũ vẫn là `Pending`, `Fee` và `ReceiptId` đều `NULL`, review vẫn có `inFlight`. Phản đối đã ghi và ba chứng từ cũ còn nguyên.
3. Bỏ lỗi và tra cứu lại cùng mã. Khi commit thành công, dòng chuyển sang `Failed`, `Fee = 300`, `ReceiptId IS NULL`. Tronee chịu phí riêng. Không thêm chứng từ thứ tư, không đổi số đã nhận, số còn lại hoặc mức tối thiểu trong bảng. Cọc vẫn `Held`, hồ sơ vẫn `AwaitingSettlement`.
4. Phát lại đúng lần đăng ký hoặc tra cứu lại cùng kết quả chỉ trả lại bản ghi cũ. Không cộng phí lần nữa. Phản đối của khách vẫn chặn thử lại với mã mới, không sinh dòng `Pending`. Không tự đảo hay gửi lại lệnh.
5. Khởi động lại host với cùng sổ kiểm thử, cấp lại lịch sử chứng từ, quyết định duyệt và kết quả độc lập khớp cả phí 300 đồng. Kiểm tra lại review và phát lại như trên. Nếu thiếu hoặc sai kết quả đã chốt, chặn đọc số dư và ghi lần thử mới. Không tự sửa phí.

Sau khi chốt, [GET review](sample-proposal-review.md) trả 12 trường cho mỗi bên và **bỏ hẳn** `inFlight`. Hai cờ xác nhận vẫn là `true`, `tenantObjected = true`, `landlordObjected = false`, `responseStatus = Disputed`, `invoiceStatus = Clear`. `payoutStatus` vẫn là `PartiallyPaid` với bốn số trong `amounts` như bảng trên. API không trả phí, mã lệnh, chứng từ, tài khoản hay lý do phản đối.
