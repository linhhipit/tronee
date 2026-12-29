# PAY-13 B2 · Ca kiểm thử chia cọc sau khi đã chi một phần

Các ca kiểm theo D57-190 ngày 29/12/2026 và [hướng dẫn tất toán cọc](deposit-settlement.md) chỉ dùng dữ liệu giả. [GET review](sample-proposal-review.md) trả `NotStarted` khi sổ mẫu chưa có khoản chi và `PartiallyPaid` khi đã đối chiếu được chứng từ chi một phần. Bộ thử hiện kiểm mức tối thiểu, số dư, phát lại và đổi bản. Các ca liên quan đến phụ lục, lệnh chi, quyết định có hiệu lực và duyệt của Admin là yêu cầu cho các bước sau.

## Ca kiểm trên TestServer với cọc 8.000.000 đồng

[Bộ thử xuyên suốt](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.ReceiptFloors.cs) dùng dữ liệu giả trong `Testing`, không có phụ lục hay dòng ngân hàng đi. Kiểm phản đối trên bản 4 khi bản này còn hiện hành.

1. Cả hai bên đã xác nhận. Khách hưởng 6.000.000 đồng, đã nhận 1.000.000, còn 5.000.000. Chủ hưởng 2.000.000 đồng, đã nhận 500.000, còn 1.500.000.
2. Một bên phản đối bản 4. GET `review` của cả hai bên phải ghi đúng bên phản đối, chuyển `responseStatus` từ `Confirmed` sang `Disputed`, giữ `payoutStatus` là `PartiallyPaid` và giữ nguyên bốn số trong `amounts`.
3. GET `confirmations` vẫn trả hai cờ xác nhận là `true`. POST `confirmations` của mỗi bên trên bản 4 phải trả 409 `contract_confirmation_unavailable` với cả yêu cầu mới và yêu cầu phát lại.
4. Khi chủ đổi phân bổ ở bản 5, tính lại số còn phải chi từ cùng số đã nhận. Bản mới không kế thừa xác nhận hay phản đối.

Các bước này chỉ kiểm API mẫu, không xác lập quyền chi hay kiểm giao diện.

## Ví dụ nghiệp vụ độc lập với cọc 5.000.000 đồng

Các ca B2-01 đến B2-14 dưới đây mô tả yêu cầu nghiệp vụ cho hồ sơ đã trả phòng. Đơn vị là đồng. Ba chứng từ khác nhau đã được đối soát thành công. K1 hoàn theo phụ lục cho khách 400.000, K2 chi riêng cho khách 600.000 và C1 chi riêng cho chủ 500.000. Còn giữ **3.500.000**.

| Người nhận | Tổng quyền hưởng đề xuất | Đã nhận (mức tối thiểu) | Còn phải chi |
|---|---:|---:|---:|
| Khách | 3.000.000 | 1.000.000 | 2.000.000 |
| Chủ | 2.000.000 | 500.000 | 1.500.000 |
| Tổng | 5.000.000 | 1.500.000 | 3.500.000 |

Hai bên xác nhận **tổng quyền hưởng**. Với từng người, lấy tổng đó trừ các khoản đã xác minh thành công đúng một lần. Phần tranh chấp và phần dành cho lệnh chưa rõ kết quả vẫn nằm trong số còn phải chi. Hiển thị riêng từng phần để tránh chi trùng.

### Kiểm ngay khi lập đề xuất

Mỗi cặp số theo thứ tự **khách / chủ**. Giả định có đủ căn cứ khấu trừ tương ứng với phần của chủ.

| Ca | Tổng quyền hưởng đề nghị | Kết quả cần kiểm |
|---|---|---|
| B2-01 | 900.000 / 4.100.000 | Từ chối ngay, báo khách tối thiểu 1.000.000 dù tổng vẫn đủ. |
| B2-02 | 4.600.000 / 400.000 | Từ chối ngay, báo chủ tối thiểu 500.000. |
| B2-03 | 1.000.000 / 4.000.000 | Đạt mức tối thiểu của khách. Còn 0 / 3.500.000. Chỉ chủ còn khoản phải chi. |
| B2-04 | 4.500.000 / 500.000 | Đạt mức tối thiểu của chủ. Còn 3.500.000 / 0. Chỉ khách còn khoản phải chi. |
| B2-05 | 3.200.000 / 1.800.000 thay bản ở bảng trên | Lưu cả hai phiên bản. Còn 2.200.000 / 1.300.000. Yêu cầu xác nhận lại nội dung mới, trừ phần có quyết định ràng buộc. |
| B2-06 | Như B2-01, có bản án hoặc quyết định có hiệu lực của cơ quan có thẩm quyền về khoản này | Chỉ khi có căn cứ đó mới chuyển ngoại lệ cho Admin. Admin không tự chia cọc. Không tự thu hồi hay bù trừ 100.000. |

### Kiểm trước khi chi và khi đối soát

Dùng lại phân bổ 3.000.000 / 2.000.000. Trừ điều kiện được thay đổi trong từng ca, giả định đủ hóa đơn, xác nhận và phê duyệt cần thiết. Đối chiếu chứng từ với đúng cọc, phiên bản gốc, mã phần chi, lần thử thành công, người nhận và số tiền.

| Ca | Thao tác hoặc điều kiện | Kết quả cần kiểm |
|---|---|---|
| B2-07 | Hai bên cùng xác nhận chi riêng 2.000.000 cho khách, còn 1.500.000 tranh chấp | Thiếu một xác nhận, lệch người nhận hoặc số tiền, hoặc thiếu duyệt của Admin có quyền đều chặn chi. Khi đủ điều kiện và đối soát thành công, còn 0 / 1.500.000. Tiếp tục giữ phần tranh chấp. |
| B2-08 | Thiếu hóa đơn cuối hoặc đã hủy mà chưa phát hành lại | Chặn chi, giữ 3.500.000. Phải có hóa đơn cuối hợp lệ trước khi xét lại. |
| B2-09 | Sau khi duyệt, một hóa đơn kỳ trước còn nợ hoặc khách phản đối hóa đơn của mình kèm lý do | Kiểm lại mọi hóa đơn còn hiệu lực ngay trước khi chi riêng. Chặn chi khi còn nợ hoặc tranh chấp, đưa phản đối vào danh sách Admin xem xét. Chỉ chấp nhận hóa đơn đã trả hoặc không cần thanh toán. Không lộ chi tiết hóa đơn khách cũ cho khách mới. |
| B2-10 | Đọc lại K1, K2 và C1 ở bản mới, nhận lặp C1 | Vẫn còn 2.000.000 / 1.500.000. Cùng mã nhưng sai người nhận, số tiền hoặc lần thử thì không công nhận chứng từ sai, giữ bản gốc. |
| B2-11 | Đã gửi lệnh K3 cho khách 2.000.000, kết quả chưa rõ | Đã nhận vẫn là 1.000.000 / 500.000. Giữ riêng 2.000.000 trong 3.500.000 còn phải chi. Tra cứu K3, không gửi lại hay ghi “Đã chuyển”. |
| B2-12 | Từ tình huống K3 chưa rõ, lần lượt thử chủ và khách phản đối khi đang xử lý | Ghi bên phản đối, lý do và thời điểm. Dừng lệnh mới liên quan, kể cả phần chủ chưa gửi. Tra cứu K3 trước, không tự đảo. Nếu xác minh thất bại, vẫn còn 3.500.000. Chỉ xét thử lại khi đã rõ thất bại và đủ điều kiện chi. |
| B2-13 | Tra cứu K3 sau phản đối xác minh thành công, nhận lại cùng chứng từ lần hai | Ghi tăng đúng 2.000.000 một lần cho khách. Còn 0 / 1.500.000. Chỉ phần khách đã chuyển đủ, chưa tất toán toàn bộ. |
| B2-14 | K3 và lệnh C2 cho chủ 1.500.000 đều đã gửi hợp lệ và đối soát thành công, xét lại hồ sơ đủ điều kiện | Tổng đã nhận là 3.000.000 / 2.000.000, còn 0 / 0. Đóng hồ sơ, không tạo lệnh 0 đồng hoặc chi lại khi kiểm tra lặp. |
