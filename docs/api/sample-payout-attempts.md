# Đối soát các khoản chi cọc trong bộ thử

Các ca này chỉ dùng dữ liệu giả trong `Testing`, trên `TestServer` riêng hoặc Kestrel tại `127.0.0.1` với cổng tạm. Không dùng DEV, tiền thật hay chữ ký thật.

Hai bên đã xác nhận bản chia cọc. Bộ thử cấp thêm dữ liệu giả cho từng phần được hai bên đồng ý chi riêng và đã được duyệt. Dữ liệu này chỉ áp dụng cho đúng hợp đồng, phiên bản, người nhận, mã phần và số tiền. Hai xác nhận bản chia cọc không tự tạo quyền chi riêng. Bộ thử không có phụ lục.

## Quy tắc ghi và tra cứu

- Dưới khóa hợp đồng, kiểm tra chứng từ cọc gốc, số đã nhận, các xác nhận, phản đối, hạn mức và mọi kỳ hóa đơn trước lần ghi đầu tiên và mỗi lần thử lại. Chặn nếu còn nợ, thiếu kỳ hoặc đang sửa hóa đơn. Mỗi lệnh chỉ được chi trong phạm vi còn lại của đúng người nhận.
- Trên `TestServer` có đăng ký `ISampleInvoiceDisputes`, [tranh chấp hóa đơn mẫu](sample-invoice-disputes.md) đang mở chỉ chặn lệnh mới và lần thử lại của hợp đồng liên quan. Vẫn tra cứu được lệnh đã ghi. Không tự đảo hay gửi lại lệnh.
- Lưu mỗi lần thử trên PostgreSQL trong schema kiểm thử. Cùng mã và nội dung chỉ trả lại kết quả đã ghi. Trạng thái `Pending` hoặc `Unknown` giữ khoản đó để tra cứu. Không tạo lệnh mới hoặc thay đổi đề xuất khi chưa có kết luận.
- Sau phản đối vẫn tra cứu lệnh cũ. Chỉ khi nguồn mô phỏng độc lập xác nhận `Failed` mới có thể xét thử lại với mã khác và kiểm tra lại điều kiện. Khi `Succeeded`, cập nhật lần thử và lưu chứng từ trong cùng giao dịch. Phí là chi phí riêng của Tronee. Không trừ phí khỏi số người nhận được.
- [GET review](sample-proposal-review.md) phản ánh cả lịch sử đã nhận và phần đang chờ. Không gửi mã lệnh, tài khoản, phí hay chứng từ qua API. Khi khởi động lại `TestServer`, phải cấp lại quyết định và kết quả tra cứu mẫu độc lập.

## Chi đủ bản 1 trên Kestrel

Trong [ca bản 1](sample-payout-cases.md#tất-toán-bản-1-trên-kestrel-loopback), bộ thử giữ nguyên máy chủ, không đăng ký `ISampleInvoiceDisputes`. Dịch vụ nội bộ ghi và đối soát lần lượt 3.000.000 đồng cho chủ và 5.000.000 đồng cho khách. Sau lệnh đầu, `payoutStatus` là `PartiallyPaid`. Sau lệnh cuối thành công, cọc chuyển sang `Settled` và GET `review` của cả hai bên phải trả `Paid` mà không có `inFlight`.

Các ca kiểm tra khởi động lại và lỗi đối soát chạy riêng trên `TestServer`, gồm các nhánh từ bản 6 đến bản 9 dưới đây.

## Ca kiểm trên bản 6

Trong 8 triệu đồng, chủ hưởng 7 triệu và đã nhận 500.000 đồng. Khách hưởng 1 triệu và đã nhận đủ. Một phần 250.000 đồng cho chủ được cấp sẵn bằng chứng duyệt mẫu. Lần đầu thất bại. Lần tiếp theo chưa rõ kết quả. Chủ phản đối và hệ thống vẫn phải tra cứu. Khi xác minh thành công, chủ đã nhận 750.000 đồng, còn 6.250.000 đồng. Giữ nguyên phản đối, cọc đang giữ và hồ sơ chờ tất toán.

Đây là phép thử nội bộ. Chưa có HTTP cho duyệt, tạo lệnh hoặc tra cứu. Chưa kết nối ngân hàng, xử lý ngoại lệ, phê duyệt thật, giải quyết tranh chấp hóa đơn. Không áp dụng schema này cho DEV.

Bản 7 chỉ lập được khi phần chủ đạt tối thiểu 750.000 đồng. Phát lại đúng lần đã ghi trên bản 6 không tạo khoản mới. Khi có kết quả tra cứu mà sổ thiếu lệnh tương ứng, hệ thống chặn đọc số dư và chặn lần thử mới. Kết quả cuối của nguồn mẫu phải ghi rõ phí, kể cả khi phí bằng 0. Nếu thiếu phí, lệnh tiếp tục chờ tra cứu. Bộ thử chưa hỗ trợ sửa phí sau khi chốt.

## Khách phản đối khi lệnh còn chờ trên bản 6

Trong [ca lệnh thất bại sau khi khách phản đối](sample-failed-attempt.md), khách phản đối bản 6 khi lệnh chi 250.000 đồng cho chủ còn ở `Pending`. Vẫn tra cứu lệnh cũ nhưng chưa được lập bản 7. Khi nguồn mẫu xác nhận `Failed` với phí 300 đồng, khoản này hết chờ và không phát sinh chứng từ chi. Tronee chịu phí. Theo bản 6, số tiền chủ đã nhận vẫn là 500.000 đồng, còn lại 6.500.000 đồng.

Phản đối vẫn chặn thử lại trên bản 6, kể cả với mã mới. Lúc này chủ có thể lập bản 7 với phần của chủ tối thiểu 500.000 đồng. Hai bên phải xác nhận lại bản mới.

## Hai phần chi trên bản 8 sau nhánh `Failed` của #238

Sau khi lập bản 7 ở mức tối thiểu 500.000 đồng cho chủ, chủ lập bản 8 chia 3.000.000 đồng cho chủ và 5.000.000 đồng cho khách. Chủ đã nhận 500.000 đồng, khách đã nhận 1.000.000 đồng. Hai bên xác nhận bản 8. Bộ thử cấp riêng bằng chứng đồng ý và duyệt cho từng phần chi trên bản này.

Mỗi cọc chỉ có một lệnh đang chờ. Khi lệnh 250.000 đồng cho chủ còn `Pending` hoặc `Unknown`, chặn cả lệnh cho khách. Trong [ca kiểm bản 8](sample-payout-cases.md), chỉ sau khi tra cứu xác nhận `Succeeded` cho chủ (phí 100 đồng) mới ghi lệnh 500.000 đồng cho khách (phí 200 đồng khi thành công). Tronee chịu cả hai khoản phí. Chủ còn nhận 2.250.000 đồng và khách còn nhận 3.500.000 đồng.

Không được tạo lệnh mới cho phần đã thành công, kể cả khi đổi mã lần thử. Sau khi khởi động lại `TestServer`, cấp lại dữ liệu mẫu và tra cứu từng lệnh cũ theo mã. Tra cứu lặp không thêm chứng từ hoặc tính lại phí. Không có thao tác chi qua HTTP.

## Tất toán bản 8 sau hai khoản trên

Trên `TestServer` riêng trong `Testing`, tiếp tục nhánh `Failed` với dữ liệu giả. Bộ thử cấp riêng bằng chứng đồng ý và phê duyệt cho mỗi khoản còn lại. Không tự duyệt từ hai xác nhận bản 8.

1. Ghi lệnh 2.250.000 đồng cho chủ. Nguồn mẫu xác nhận `Succeeded` với phí 0 đồng. Chủ đã nhận đủ 3.000.000 đồng. Khách đã nhận 1.500.000 đồng.
2. Khi đủ điều kiện, ghi lệnh cuối 3.500.000 đồng cho khách. Ngay khi đăng ký lệnh, hợp đồng chuyển sang `Completed`, cọc vẫn `Held`. [GET review](sample-proposal-review.md#tất-toán-bản-8) vẫn trả `PartiallyPaid` kèm `inFlight` cho khách.
3. Khi đối soát lệnh cuối thành công (`Succeeded`, phí 400 đồng do Tronee chịu), khách đã nhận đủ 5.000.000 đồng. Hợp đồng giữ `Completed`, cọc chuyển sang `Settled`. Cả hai bên còn 0 đồng, không lập lệnh 0 đồng.

Ca này chỉ mô phỏng đối soát, không dùng tiền thật hay chữ ký thật.

## Thử lại lệnh cuối và chia lại ở bản 9

Trong nhánh riêng `FinalRetryCanResplitAfterTenantObjection` trên `TestServer` của `Testing`, chủ đã nhận 3.000.000 đồng và khách đã nhận 1.500.000 đồng trên bản 8. Ghi lệnh cuối A cho khách 3.500.000 đồng. Hợp đồng chuyển sang `Completed` và giữ trạng thái này đến hết ca.

Sau khi nguồn mẫu xác nhận A `Failed`, kiểm lại điều kiện rồi ghi B với cùng `PartId` và `AttemptId` mới. Khi B còn `Pending`, `SampleSettlements.AttemptId` phải trỏ đến B. [Cố ý đổi liên kết về A trong schema thử riêng](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.RetryLink.cs) phải khiến hệ thống từ chối phát lại và chặn đọc đề xuất cùng `review` của cả hai bên. Khôi phục liên kết về B rồi kiểm tra phát lại thành công.

Khách phản đối khi B còn `Pending`. Tiếp tục tra cứu B đến khi xác minh `Failed`. Cọc vẫn `Held`, không có chứng từ cho A hoặc B. POST cùng nội dung bản 8 với `requestId` mới vẫn giữ phản đối và chặn thử lại trên bản 8.

[Chia lại ở bản 9](sample-payout-cases.md#chia-lại-ở-bản-9-sau-khi-khách-phản-đối) thành 4.000.000 đồng mỗi bên. Sau hai xác nhận mới và duyệt riêng từng phần, đối soát thêm 1.000.000 đồng cho chủ rồi 2.500.000 đồng cho khách. Lệnh cuối trên bản 9 thành công mới chuyển cọc sang `Settled`. Tổng cộng có 8 chứng từ cho 8.000.000 đồng.

## Thông báo tất toán mẫu

Trên cả `TestServer` và Kestrel trong `Testing`, khi giao dịch đối soát lệnh cuối thành công và cọc chuyển từ `Held` sang `Settled`, mỗi bên nhận đúng một thông báo `DepositSettled` (`kind` là `deposit-settled`). Chủ nhận trong `landlord`, khách nhận trong `tenant`. Tra cứu lại hoặc phát lại cùng kết quả không tạo thêm thông báo.

Trong [ca Q15 trên Kestrel](notifications.md#kiểm-tra-hộp-thư-trên-kestrel-loopback), chủ và khách dùng token riêng để GET danh sách thông báo và GET `resolve`. Mỗi bên theo `hint.type = deposit` để đọc lại đề xuất bản 1 và `review` qua GET. Ca này không gọi `confirm-opened`. Sau khi đọc lại, cả hai thông báo vẫn có `readAt = null`.

Trên `TestServer`, các ca lỗi kiểm tra thời điểm phát thông báo. Hợp đồng chuyển sang `Completed` chưa đủ để phát thông báo. Không phát khi lệnh cuối còn `Pending` hoặc `Unknown`, khi lệnh `Failed` hoặc khi giao dịch bị hoàn tác. Trong nhánh chia lại, chỉ lần tất toán thành công ở bản 9 mới tạo cặp thông báo.

Trong luồng [mở thông báo](notifications.md#q15--mở-đề-xuất-chia-cọc-và-bàn-giao-mẫu) có bước xác nhận trên `TestServer`, dùng `hint.type` là `deposit` để đọc đề xuất hiện hành theo đúng vai trò, rồi đọc `review` của bản đó. Chỉ xác nhận đã mở sau khi hiển thị kết quả `Paid`. Cả `resolve` và `confirm-opened` đều kiểm tra lại quyền và dữ liệu sổ cọc. Nếu kiểm tra thất bại, máy chủ trả lỗi và không đánh dấu đã đọc.
