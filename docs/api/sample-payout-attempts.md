# Đối soát một phần cọc trong bộ thử

Trên TestServer riêng, hai bên đã xác nhận bản chia cọc. Bộ thử cấp thêm dữ liệu giả cho một phần được hai bên đồng ý chi riêng và đã được duyệt. Dữ liệu này chỉ áp dụng cho đúng hợp đồng, phiên bản, người nhận, mã phần và số tiền. Hai xác nhận bản chia cọc không tự tạo quyền chi riêng. Bộ thử không có phụ lục.

## Quy tắc ghi và tra cứu

- Dưới khóa hợp đồng, kiểm tra chứng từ cọc gốc, số đã nhận, các xác nhận, phản đối, hạn mức và mọi kỳ hóa đơn trước lần ghi đầu tiên và mỗi lần thử lại. Chặn nếu còn nợ, thiếu kỳ hoặc đang sửa hóa đơn. Khoản thử nhỏ hơn tổng số còn giữ. Không xử lý tất toán toàn bộ ở đây.
- [Tranh chấp hóa đơn mẫu](sample-invoice-disputes.md) đang mở chỉ chặn lệnh mới và lần thử lại của hợp đồng liên quan. Vẫn tra cứu được lệnh đã ghi. Không tự đảo hay gửi lại lệnh.
- Lưu mỗi lần thử trên PostgreSQL trong schema kiểm thử. Cùng mã và nội dung chỉ trả lại kết quả đã ghi. Trạng thái `Pending` hoặc `Unknown` giữ khoản đó để tra cứu. Không tạo lệnh mới hoặc thay đổi đề xuất khi chưa có kết luận.
- Sau phản đối vẫn tra cứu lệnh cũ. Chỉ khi nguồn mô phỏng độc lập xác nhận `Failed` mới có thể xét thử lại với mã khác và kiểm tra lại điều kiện. Khi `Succeeded`, cập nhật lần thử và lưu chứng từ trong cùng giao dịch. Phí là chi phí riêng của Tronee. Không trừ phí khỏi số người nhận được.
- [GET review](sample-proposal-review.md) phản ánh cả lịch sử đã nhận và phần đang chờ. Không gửi mã lệnh, tài khoản, phí hay chứng từ qua API. Khi mở lại host thử phải cấp lại quyết định và kết quả tra cứu mẫu độc lập.

## Ca kiểm trên bản 6

Trong 8 triệu đồng, chủ hưởng 7 triệu và đã nhận 500.000 đồng. Khách hưởng 1 triệu và đã nhận đủ. Một phần 250.000 đồng cho chủ được cấp sẵn bằng chứng duyệt mẫu. Lần đầu thất bại. Lần tiếp theo chưa rõ kết quả. Chủ phản đối và hệ thống vẫn phải tra cứu. Khi xác minh thành công, chủ đã nhận 750.000 đồng, còn 6.250.000 đồng. Giữ nguyên phản đối, cọc đang giữ và hồ sơ chờ tất toán.

Đây là phép thử nội bộ. Chưa có HTTP cho duyệt, tạo lệnh hoặc tra cứu. Chưa kết nối ngân hàng, xử lý ngoại lệ, phê duyệt thật, giải quyết tranh chấp hóa đơn hay đóng hồ sơ. Không áp dụng schema này cho DEV.

Bản 7 chỉ lập được khi phần chủ đạt tối thiểu 750.000 đồng. Phát lại đúng lần đã ghi trên bản 6 không tạo khoản mới. Khi có kết quả tra cứu mà sổ thiếu lệnh tương ứng, hệ thống chặn đọc số dư và chặn lần thử mới. Kết quả cuối của nguồn mẫu phải ghi rõ phí, kể cả khi phí bằng 0. Nếu thiếu phí, lệnh tiếp tục chờ tra cứu. Bộ thử chưa hỗ trợ sửa phí sau khi chốt.

## Khách phản đối khi lệnh còn chờ trên bản 6

Trong [ca lệnh thất bại sau khi khách phản đối](sample-failed-attempt.md), khách phản đối bản 6 khi lệnh chi 250.000 đồng cho chủ còn ở `Pending`. Vẫn tra cứu lệnh cũ nhưng chưa được lập bản 7. Khi nguồn mẫu xác nhận `Failed` với phí 300 đồng, khoản này hết chờ và không phát sinh chứng từ chi. Tronee chịu phí. Theo bản 6, số tiền chủ đã nhận vẫn là 500.000 đồng, còn lại 6.500.000 đồng.

Phản đối vẫn chặn thử lại trên bản 6, kể cả với mã mới. Lúc này chủ có thể lập bản 7 với phần của chủ tối thiểu 500.000 đồng. Hai bên phải xác nhận lại bản mới.
