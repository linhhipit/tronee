# PAY-13 B2 · Ca kiểm thử chia cọc từ chi một phần đến tất toán

Các ca kiểm theo D57-190 ngày 29/12/2026 và [hướng dẫn tất toán cọc](deposit-settlement.md) chỉ dùng dữ liệu giả. [GET review](sample-proposal-review.md) trả `NotStarted` khi chưa có chứng từ chi thành công, `PartiallyPaid` khi mới chi một phần và `Paid` khi đã đối soát đủ cọc mẫu. Bộ thử hiện kiểm mức tối thiểu, số dư, phát lại và đổi bản. Các ca liên quan đến phụ lục, lệnh chi thật, quyết định có hiệu lực và duyệt của Admin là yêu cầu cho các bước sau.

## Tất toán bản 1 trên Kestrel loopback

Tiếp tục [ca trả phòng mẫu](sample-return.md) trên cùng máy chủ Kestrel `Testing` tại `127.0.0.1` với cổng tạm. Giữ nguyên hợp đồng và khoản cọc `Held` 8.000.000 đồng. Không khởi động lại máy chủ hay chuyển sang TestServer.

1. Chủ lập đề xuất bản 1 qua HTTP với tổng quyền hưởng của chủ là 3.000.000 đồng và của khách là 5.000.000 đồng. Khách và chủ xác nhận cùng bản 1 qua HTTP.
2. Với từng phần chi, bộ thử cung cấp bằng chứng đồng ý của hai bên và phê duyệt mẫu riêng. Dịch vụ nội bộ ghi và đối soát lần lượt hai lệnh với nguồn mô phỏng. Lệnh cho chủ thành công với phí 0 đồng, trạng thái chi là `PartiallyPaid`. Lệnh cho khách thành công với phí 0 đồng, trạng thái chi chuyển sang `Paid`. Cả hai bên còn nhận 0 đồng, cọc chuyển sang `Settled` và hợp đồng ở `Completed`.
3. [Kiểm tra hộp thư của chủ và khách](notifications.md#kiểm-tra-hộp-thư-trên-kestrel-loopback) bằng GET danh sách và GET `resolve`. Giữ cả hai thông báo tất toán ở trạng thái chưa đọc.

Không mở API duyệt hay chi tiền, không kết nối nhà cung cấp, không ký hay chuyển tiền thật.

## Ca kiểm trên TestServer với cọc 8.000.000 đồng

### Ba ca độc lập trên bản 1

Mỗi ca dùng một cọc mẫu 8.000.000 đồng và sổ chi trống trong `Testing`, không nạp sẵn lệnh hay chứng từ. Chủ lập đề xuất bản 1 qua HTTP. Khách xác nhận trước, sau đó chủ xác nhận, kể cả khi một bên hưởng 0 đồng.

| Ca TestServer | Chủ hưởng (đồng) | Khách hưởng (đồng) | Lệnh cần đối soát |
|---|---:|---:|---|
| `CleanSplitPaysBothParties` | 3.000.000 | 5.000.000 | Hai lệnh lần lượt, mỗi bên một lệnh |
| `CleanRefundPaysOnlyTenant` | 0 | 8.000.000 | Một lệnh cho khách |
| `CleanAllocationPaysOnlyLandlord` | 8.000.000 | 0 | Một lệnh cho chủ |

Chỉ lập lệnh cho phần dương. Mỗi phần cần bằng chứng đồng ý riêng của cả hai bên và phê duyệt mẫu riêng. Bộ thử ghi và tra cứu lệnh bằng dịch vụ nội bộ. Nguồn mô phỏng độc lập trả `Succeeded` và ghi rõ phí 0 đồng cho từng lệnh. Không có HTTP duyệt, ghi lệnh hay tra cứu kết quả lệnh, không chuyển tiền thật.

Kiểm tra [GET `review` của cả hai bên](sample-proposal-review.md#bản-1-với-sổ-chi-ban-đầu-trống). Lệnh đầu còn chờ thì vẫn là `NotStarted` kèm `inFlight`. Chỉ ca chia cho cả hai bên đi qua `PartiallyPaid`. Khi chứng từ thành công đủ 8.000.000 đồng, cả ba ca đều kết thúc ở `Paid` và mỗi bên còn nhận 0 đồng.

### Phản đối hai bản chia khi lệnh cuối đang xử lý

Trong `CompletedDisputesPreserveBothFinalOutcomes`, dùng cùng một hợp đồng và cọc mẫu 8.000.000 đồng. Hai bên xác nhận bản 1 chia cho chủ 3.000.000 đồng và khách 5.000.000 đồng. Mỗi phần chi cần hai đồng ý riêng và phê duyệt mẫu riêng. Chỉ bộ thử ghi và đối soát lệnh qua dịch vụ nội bộ.

| Bản chia | Người nhận | Số tiền (đồng) | Bên phản đối khi lệnh còn `Pending` | Trạng thái lệnh | Phí (đồng) |
|---|---|---:|---|---|---:|
| 1 | Chủ | 3.000.000 | Không | `Pending` → `Succeeded` | 0 |
| 1 | Khách | 5.000.000 | Chỉ chủ | `Pending` → `Unknown` → `Failed` | 300 |
| 2 | Chủ | 1.000.000 | Không | `Pending` → `Succeeded` | 0 |
| 2 | Khách | 4.000.000 | Chỉ khách | `Pending` → `Unknown` → `Succeeded` | 400 |

Từ lúc ghi lệnh cuối của bản 1, hợp đồng phải giữ `Completed`. Khi có phản đối, dừng lệnh mới và tiếp tục tra cứu đúng lệnh đang xử lý. Trong lúc kết quả chưa rõ, không đổi bản, tự đảo hay gửi lại. Cọc vẫn `Held`, trạng thái chi vẫn `PartiallyPaid`.

1. Sau `Failed`, khách đã nhận 0 đồng và còn nhận 5.000.000 đồng. Không ghi chứng từ cho lệnh thất bại hoặc gửi thông báo tất toán. Phản đối của chủ vẫn chặn thử lại trên bản 1.
2. Chủ lập bản 2 chia đều 4.000.000 đồng mỗi bên. Hai bên xác nhận lại và bộ thử cấp phê duyệt mới. Trừ đúng một lần 3.000.000 đồng chủ đã nhận trên bản 1 nên chỉ chi thêm 1.000.000 đồng cho chủ.
3. Chỉ sau khi đối soát thành công lệnh cuối của bản 2, cọc mới chuyển sang `Settled` và trạng thái chi sang `Paid`. GET `review` vẫn trả `responseStatus = Disputed` do khách phản đối. Mỗi bên đã nhận 4.000.000 đồng và còn nhận 0 đồng. Kiểm tra ba chứng từ cộng đủ 8.000.000 đồng, phí tính riêng và mỗi bên chỉ nhận một thông báo tất toán kể cả khi tra cứu lại.

### Phản đối bản 4 và đổi sang bản 5

[Bộ thử xuyên suốt](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.ReceiptFloors.cs) dùng dữ liệu giả trong `Testing`, không có phụ lục hay dòng ngân hàng đi. Kiểm phản đối trên bản 4 khi bản này còn hiện hành.

1. Cả hai bên đã xác nhận. Khách hưởng 6.000.000 đồng, đã nhận 1.000.000, còn 5.000.000. Chủ hưởng 2.000.000 đồng, đã nhận 500.000, còn 1.500.000.
2. Một bên phản đối bản 4. GET `review` của cả hai bên phải ghi đúng bên phản đối, chuyển `responseStatus` từ `Confirmed` sang `Disputed`, giữ `payoutStatus` là `PartiallyPaid` và giữ nguyên bốn số trong `amounts`.
3. GET `confirmations` vẫn trả hai cờ xác nhận là `true`. POST `confirmations` của mỗi bên trên bản 4 phải trả 409 `contract_confirmation_unavailable` với cả yêu cầu mới và yêu cầu phát lại.
4. Khi chủ đổi phân bổ ở bản 5, tính lại số còn phải chi từ cùng số đã nhận. Bản mới không kế thừa xác nhận hay phản đối.

### Nhật ký lệnh trên TestServer

Nhật ký nội bộ không có route HTTP. Chỉ các lệnh khởi tạo trong bộ thử có nhật ký riêng. Ba chứng từ mẫu nạp trước vẫn tính vào số đã nhận nhưng không tạo nhật ký.

Với từng lệnh, kiểm tra thứ tự và thời điểm của từng trạng thái từ `Pending`, có thể qua `Unknown`, đến `Failed` hoặc `Succeeded`. Đối chiếu phí riêng của từng lệnh và chứng từ riêng khi thành công. Mỗi mục nhật ký được ghi trong cùng giao dịch với thay đổi của lệnh. Phát lại không thêm mục, hủy giao dịch không để lại mục của lần ghi đó.

### Bản 6 với lệnh mẫu cho chủ

[Bộ thử lệnh](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.Attempts.cs) ghi và tra cứu lệnh bằng dịch vụ nội bộ trong `Testing`. HTTP không mở thao tác ghi lệnh, duyệt hay tra cứu kết quả lệnh. [GET `review` của hai bên](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.AttemptRead.cs) có 11 trường nền và hai trường tùy chọn độc lập. Bản 6 luôn có `amounts` vì đã chi một phần. Chỉ khi có `inFlight` thì số trường tăng từ 12 lên 13.

1. Khách đã nhận đủ 1.000.000 đồng. Chủ đã nhận 500.000 trong 7.000.000 đồng. Lệnh 250.000 đồng cho chủ ở trạng thái `Pending` vẫn nằm trong 6.500.000 đồng còn lại. Khi tra cứu xác minh thất bại, `inFlight` biến mất và số dư không đổi.
2. Lần thử tiếp theo có kết quả `Unknown`. Hai bên có quyền phản đối bản hiện hành ở cả `Pending` và `Unknown`. Ca này kiểm chủ phản đối ở `Unknown`. POST `objections` trả 200. Sau khi khởi động lại, `review` vẫn trả `Disputed`, giữ hai cờ xác nhận, `PartiallyPaid`, bốn số trong `amounts` và lệnh `Unknown`.
3. Khi tra cứu muộn xác minh thành công, dù tra cứu lặp, chủ chỉ được ghi nhận thêm 250.000 đồng một lần. Chủ đã nhận 750.000, còn 6.250.000. Không còn `inFlight`, phản đối vẫn có hiệu lực.

Trong cả hai trạng thái có `inFlight`, POST [đề xuất](sample-deposit-proposals.md) với `requestId` mới trả 409 `contract_proposal_unavailable` trước khi xét mức tối thiểu, kể cả khi nội dung không đổi hoặc phân bổ dưới mức đã nhận. Phát lại đúng yêu cầu đề xuất đã lưu với mã cũ vẫn trả 200 và bản gốc.

### Hai khoản chi đầu trên bản 8

Tiếp nối [nhánh `Failed` của #238](sample-failed-attempt.md), lệnh trên bản 6 không tạo chứng từ. Chủ lập bản 7 với phần của mình bằng mức tối thiểu 500.000 đồng, rồi lập bản 8 với 3.000.000 đồng cho chủ và 5.000.000 đồng cho khách. Hai bên xác nhận bản 8. Mỗi phần chi có đủ bằng chứng đồng ý và duyệt riêng trong bộ thử.

Kiểm tra `amounts` trong GET `review` của cả hai bên theo bảng sau. Đơn vị là đồng.

| Thời điểm trên bản 8 | Chủ đã nhận | Chủ còn nhận | Khách đã nhận | Khách còn nhận |
|---|---:|---:|---:|---:|
| Trước khi chi | 500.000 | 2.500.000 | 1.000.000 | 4.000.000 |
| Chủ nhận thêm 250.000, Tronee chịu phí 100 | 750.000 | 2.250.000 | 1.000.000 | 4.000.000 |
| Khách nhận thêm 500.000, Tronee chịu phí 200 | 750.000 | 2.250.000 | 1.500.000 | 3.500.000 |

1. Khi lệnh cho chủ còn chờ, thử ghi lệnh cho khách và kiểm tra hệ thống từ chối. Mỗi cọc chỉ có một lệnh chờ. Khoản trong `inFlight` vẫn thuộc số còn nhận cho đến khi tra cứu xác nhận `Succeeded`.
2. Khi chủ đã nhận thêm 250.000 đồng, thử lại cùng phần chi với mã mới phải bị từ chối. Ghi lệnh cho khách và tra cứu đến khi thành công. Kiểm tra cùng quy tắc chống chi lặp cho phần của khách.
3. Khởi động lại host với cùng sổ kiểm thử, cấp lại lịch sử, quyết định duyệt và kết quả mẫu độc lập. [Tra cứu lại từng lệnh](sample-payout-attempts.md) không làm tăng số chứng từ hoặc phí. Cả hai bên vẫn thấy số liệu ở dòng cuối, `payoutStatus = PartiallyPaid` và không còn `inFlight`.

Kiểm tra thêm hai trường hợp trên bản 8 trong `Testing`.

- Nếu lần xác nhận cuối của hai bên muộn hơn thời điểm duyệt đúng một microsecond, hệ thống từ chối ghi lệnh.
- Khi khôi phục, đổi người nhận trong quyết định duyệt, bằng chứng đồng ý của cả hai bên và kết quả mẫu sang cùng một người khác. Hệ thống vẫn từ chối khôi phục vì người nhận không khớp với lệnh đã lưu.

### Đối soát 5.750.000 đồng còn lại trên bản 8

[Bộ thử tất toán](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.Settlement.cs) tiếp tục trên cùng bản 8 trong `Testing`. Mỗi khoản sau có xác nhận chi riêng của hai bên và phê duyệt mẫu riêng. Bộ thử ghi và tra cứu lệnh nội bộ.

1. Đối soát thành công thêm 2.250.000 đồng cho chủ, phí 0 đồng. Chủ đã nhận đủ 3.000.000 đồng. Hợp đồng vẫn ở `AwaitingSettlement`, cọc ở `Held`.
2. Đăng ký đồng thời hai mã lần thử cho cùng phần cuối của khách. Chỉ một mã được ghi vào `SampleSettlements`. Hợp đồng chuyển sang `Completed`, cọc vẫn `Held`. [GET `review` của hai bên](sample-proposal-review.md#tất-toán-bản-8) trả 13 trường, gồm `PartiallyPaid` và `inFlight` cho khách ở `Pending`. Khách đã nhận 1.500.000 đồng, còn 3.500.000 đồng.
3. [Gây lỗi khi chuyển cọc sang `Settled`](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.FinalRollback.cs). Sau khi giao dịch bị hủy, lệnh vẫn `Pending`, chưa có phí, chứng từ hay thời điểm tất toán.
4. Tra cứu đồng thời hai lần cùng lệnh cuối. Cả hai lần đều thành công nhưng chỉ ghi một chứng từ 3.500.000 đồng và phí 400 đồng. Hợp đồng vẫn `Completed`, cọc chuyển sang `Settled`. GET `review` trả 12 trường, giữ `Confirmed`, `Clear` và `sampleOnly = true`, chuyển sang `Paid` và bỏ `inFlight`. Khách đã nhận đủ 5.000.000 đồng. Cả hai bên còn 0 đồng.

Khi khởi động lại mà thiếu báo cáo độc lập của lệnh cuối, tra cứu nội bộ thất bại. GET đề xuất và GET `review` của cả hai bên trả 404 `contract_not_found`. Cấp lại đủ bằng chứng rồi tra cứu lại và đăng ký lại đúng lệnh cũ phải thành công. Đổi mã lần thử bị từ chối. [Các POST mới sau tất toán](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.FinalDeny.cs) trả 409 với `contract_proposal_unavailable`, `contract_confirmation_unavailable` hoặc `contract_objection_unavailable` tương ứng với lập đề xuất, xác nhận hoặc phản đối.

[Đối chiếu sổ cuối](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.FinalLedger.cs) phải có 5 lần thử gồm 1 lần thất bại trên bản 6 và 4 lần thành công trên bản 8. Tổng phí Tronee chịu là 1.000 đồng, kể cả 300 đồng của lần thất bại. Tính cả chứng từ từ các bản trước, có đúng 7 chứng từ tổng cộng 8.000.000 đồng và không có dòng ngân hàng đi.

### Chia lại ở bản 9 sau khi khách phản đối

Ca `FinalRetryCanResplitAfterTenantObjection` chỉ chạy trong `Testing`. Tách nhánh ngay sau bước 1 của ca tất toán bản 8, khi chủ đã nhận 3.000.000 đồng và khách đã nhận 1.500.000 đồng.

1. Lệnh cuối A cho khách 3.500.000 đồng được xác minh `Failed`. Thử lại bằng mã B cho cùng phần chi. Khi B còn `Pending`, [kiểm tra liên kết lệnh cuối](sample-payout-attempts.md#thử-lại-lệnh-cuối-và-chia-lại-ở-bản-9) rồi cho khách phản đối bản 8. Dừng lệnh mới và tiếp tục tra cứu B.
2. Khi B cũng `Failed`, cả hai lần thử đều không tạo chứng từ. Hợp đồng giữ `Completed` từ lúc ghi A, cọc vẫn `Held`. Khách còn nhận 3.500.000 đồng theo bản 8.
3. Chủ [POST lại nguyên nội dung bản 8](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.Resplit.cs) với `expectedRevision = 8` và `requestId` mới. Kiểm tra HTTP 200, cùng `proposalId` và bản 8. GET `review` của khách vẫn trả `Disputed`, `tenantObjected = true` và không còn `inFlight`.
4. Chủ đổi phân bổ thành 4.000.000 đồng mỗi bên ở bản 9. Chủ và khách lần lượt xác nhận lại. GET `review` của hai bên trả `Confirmed`, `PartiallyPaid` và cả hai cờ phản đối đều là `false`.
5. Cấp bằng chứng đồng ý và duyệt mẫu riêng cho từng phần chi. Đối soát thành công thêm 1.000.000 đồng cho chủ rồi 2.500.000 đồng cho khách. Mỗi bên còn 0 đồng. Kiểm tra đúng 8 chứng từ tổng cộng 8.000.000 đồng, `payoutStatus = Paid`, cọc `Settled` và hợp đồng vẫn `Completed`.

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
