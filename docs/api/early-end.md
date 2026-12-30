# Q16 | Thỏa thuận kết thúc hợp đồng sớm

**Dự thảo cho Web.** [Quy tắc Q16](../business-flow.md) hiện chỉ chạy trong miền hợp đồng với dữ liệu mẫu. Chưa đăng ký các route HTTP và chưa bật lưu bền lịch sử đề nghị cùng ngày kết thúc mới. Các mã HTTP, mã lỗi và JSON dưới đây là ví dụ dự kiến. Web chưa thể gọi các route này.

## Điều kiện và quyền trong miền hợp đồng

- **Hợp đồng gốc.** Khi lập đề nghị, xác nhận hoặc khôi phục lịch sử Q16, phiên ký phải hoàn tất và có tài liệu cuối. Phải có đúng hai chữ ký, một của chủ và một của người thuê gốc, đúng vai trò và mã tài khoản. Mỗi chữ ký phải nằm trong một cửa sổ ký hợp lệ, kể cả đúng lúc mở và đúng hạn chót. Đề nghị có thể lập từ lúc ký đủ, kể cả sau hạn ký nếu các chữ ký hợp lệ.
- **Điều khoản hiện hành.** Khi lập và xác nhận, hợp đồng phải đang hoạt động, chưa bàn giao trả phòng và không có phụ lục ở trạng thái `Draft`, `PendingSignatures`, `AwaitingDocument`, `Signed` hoặc `Conflict`. Với từng phụ lục đã áp dụng, thời điểm lập đề nghị phải từ mốc muộn hơn giữa 00:00 ngày hiệu lực tại Việt Nam (UTC+7) và thời điểm ký đủ. Nếu có người ở cùng đã xác nhận vào ở từ ngày kết thúc mới trở đi, hệ thống chặn cả việc lập lẫn xác nhận đề nghị.
- **Hai bên hiện tại.** Chủ hoặc người thuê chính hiện tại được lập đề nghị. Chỉ hai bên hiện tại mới được đọc và quyết định trên đề nghị ghi đúng hai bên đó. Khi áp dụng phụ lục, đề nghị đang chờ chuyển sang `Superseded`. Sau chuyển giao, người thuê cũ mất quyền, người thuê mới không được đọc hoặc quyết định trên đề nghị cũ. Chủ và người thuê mới có thể lập đề nghị khác từ khi phụ lục chuyển giao đã áp dụng và đủ các điều kiện trên. Khi kiểm chữ ký hợp đồng gốc, hệ thống vẫn đối chiếu với người thuê gốc.

Ví dụ trong test chuyển giao giữ toàn bộ cọc và không chuyển nợ, phụ lục đã ký đủ trước ngày 01/02/2027. Người thuê mới có thể lập đề nghị ngay khi phụ lục được áp dụng lúc 00:00 ngày 01/02/2027 giờ Việt Nam (17:00 UTC ngày 31/01/2027). Lịch sử ghi đề nghị sớm hơn mốc đó bị từ chối khi khôi phục.

## Trình tự quyết định

1. Đề nghị mới có trạng thái `Pending`. Việc lập đề nghị không tính là xác nhận. Mỗi bên tự xác nhận cùng mã, ngày kết thúc, phương án thanh toán và xử lý cọc. Điều khoản và số phụ lục đã áp dụng phải giữ nguyên.
2. Quyết định mới không được sớm hơn lúc lập hoặc lần xác nhận đã ghi nhận. Hai bên có thể xác nhận cùng thời điểm, nhưng cả hai lần xác nhận phải trước 00:00 ngày kết thúc mới theo giờ Việt Nam. Xác nhận lặp của cùng một bên không tính thêm lần. Chỉ khi đủ hai xác nhận, đề nghị chuyển sang `Agreed` và ngày kết thúc mới được áp dụng.
3. Khi còn `Pending`, một trong hai bên có thể từ chối, kể cả sau một xác nhận. `Declined` giữ nguyên ngày kết thúc. Có thể lập đề nghị thay thế với mã mới ngay đúng thời điểm từ chối. Hai đề nghị không được chồng thời gian.

Việc lập và xác nhận không chuyển tiền. Theo Q16, yêu cầu đơn phương hoặc tranh chấp giữ mốc cũ và chuyển cho vận hành xử lý.

## API dự kiến cho Web

| Route dự kiến | Quyền | Dữ liệu | Kết quả |
|---|---|---|---|
| POST /api/contracts/{id}/early-ends | Một trong hai bên | JSON bên dưới, mã UUID mới | 201 Pending, trùng đúng yêu cầu 200 |
| GET /api/contracts/{id}/early-ends/{proposalId} | Một trong hai bên | Không body | 200 trả nội dung, trạng thái, thời điểm hai bên xác nhận |
| POST /api/contracts/{id}/early-ends/{proposalId}/confirm | Từng bên tự xác nhận | Không body, lấy danh tính từ phiên | 200 Pending hoặc Agreed, gọi lặp không tạo thêm lần xác nhận |
| POST /api/contracts/{id}/early-ends/{proposalId}/decline | Một trong hai bên | Không body | 200 Declined, giữ nguyên ngày kết thúc |

Ví dụ tạo đề nghị

```json
{"proposalId":"ba2210a0-014c-4add-8f2f-62450dc83307","endDate":"2027-03-15","paymentPlan":"Thanh toán hóa đơn kỳ cuối theo chỉ số bàn giao.","depositPlan":"Chốt cọc sau khi thanh toán đủ hóa đơn."}
```

Ví dụ sau xác nhận thứ hai

```json
{"proposalId":"ba2210a0-014c-4add-8f2f-62450dc83307","status":"Agreed","endDate":"2027-03-15","paymentPlan":"Thanh toán hóa đơn kỳ cuối theo chỉ số bàn giao.","depositPlan":"Chốt cọc sau khi thanh toán đủ hóa đơn.","landlordConfirmedAt":"2027-03-10T02:00:00Z","tenantConfirmedAt":"2027-03-10T03:00:00Z"}
```

Mỗi phần hướng dẫn xử lý tiền bắt buộc có nội dung, tối đa 1.000 ký tự. Ngày mới phải sau ngày hiện tại theo giờ Việt Nam và trước ngày kết thúc hiện hành. Ngày kết thúc là cận không tính tiền. Chờ bàn giao từ 00:00 ngày 15 thì tính đến hết ngày 14. Khi ngày mới là 01/03, tháng cuối là tháng 02. Việc trả phòng thực tế và quyết toán tiếp tục theo quy trình bàn giao chung.

| HTTP | code | Ý nghĩa |
|---|---|---|
| 400 | early_end_invalid | Thiếu nội dung, mã hoặc ngày không hợp lệ |
| 401 | early_end_sign_in_required | Cần đăng nhập |
| 404 | early_end_not_found | Không tìm thấy hoặc không được xem |
| 409 | early_end_conflict | Trùng mã khác nội dung, đã có đề xuất chờ, trạng thái thay đổi, quá ngày hoặc có phụ lục chưa xử lý |

```json
{"status":409,"code":"early_end_conflict","title":"Không thể xác nhận đề nghị này. Vui lòng tải lại hợp đồng."}
```

## Nghiệm thu trước khi mở API

- Kiểm tra lưu bền chứng từ, hóa đơn đã phát hành, quyền quản lý hiện tại, phạm vi giữ chỗ và các lần thanh toán đang chờ.
- Xác nhận lần lượt và đồng thời, lặp cùng người, sai mã, sai tài khoản, thay nội dung cùng mã. Chỉ đúng hai bên trên một tài liệu mới thay ngày.
- Hợp đồng chưa hoạt động, đề nghị bị từ chối, xác nhận quá mốc hoặc khi điều khoản thay đổi đều không rút ngắn kỳ.
- Từ chối nếu người ở cùng đã xác nhận vào ở đúng ngày kết thúc mới hoặc sau đó, kể cả khi họ xác nhận trong lúc đề nghị còn chờ.
- Kiểm trước và đúng 00:00 giờ Việt Nam, ngày đầu tháng, ngày giữa tháng, hóa đơn cũ còn nợ, không tự đóng cọc hoặc giải phóng phòng.
- Kiểm thêm sau khởi động lại, giao dịch ghi dở, tranh chấp và lỗi nhà cung cấp mẫu trước khi kết nối Web.

## Kiểm tra khi khôi phục hợp đồng mẫu

Miền hợp đồng dựng lại điều khoản và người thuê từ hợp đồng gốc, lần lượt áp dụng các phụ lục. Tại mỗi bước, hệ thống kiểm các đề nghị có đúng số phụ lục đã áp dụng (`AppliedCount`), đối chiếu mã hợp đồng, hai bên, người lập và điều khoản tại bước đó.

- Trong cùng một nhóm, hệ thống xếp theo thời điểm lập, rồi theo thời điểm từ chối nếu trùng lúc lập. Đề nghị bị từ chối đứng trước đề nghị chưa bị từ chối khi cùng lúc lập. Thứ tự bản ghi đầu vào không làm thay đổi mốc cho phép lập lại.
- Hệ thống kiểm thời điểm từng xác nhận và từ chối. Đề nghị chưa đủ hai xác nhận không rút ngắn kỳ.
- **Nhiều phụ lục cùng ngày hiệu lực.** Thứ tự tạo có thể khác thứ tự áp dụng. Phải áp dụng các thay đổi điều khoản độc lập đã ký với người thuê cũ trước khi chuyển giao cho người thuê mới. Ví dụ, nếu cùng ngày có phụ lục đổi giá, đổi ngày thanh toán và chuyển giao, hai thay đổi của người thuê cũ phải hoàn tất trước khi đổi người thuê.
- **Đề nghị bị thay thế.** `SupersededByAppendixId` phải trỏ đến phụ lục áp dụng ngay sau đề nghị. Phụ lục đó phải khớp với điều khoản và các bên tại bước này. Mã thay thế không cho phép đảo thứ tự giữa các ngày hiệu lực. Nếu hai phụ lục cùng ngày có thể đổi chỗ mà vẫn khớp mọi điều khoản và các bên, lịch sử không có bằng chứng độc lập để xác minh bản nào thực sự áp dụng trước.
- **Mốc lập và từng lần xác nhận.** Tại mỗi mốc, phải kiểm cả phụ lục đang mở, phụ lục xung đột và mọi phụ lục áp dụng sau bước đó. Nếu một trong các bản này đã được tạo trước mốc đang xét, lịch sử bị từ chối. Hai thời điểm trùng nhau chưa đủ để kết luận do độ chính xác của thời gian lưu. Một bên vẫn có thể từ chối đề nghị sau khi phát sinh trở ngại.
- **Phụ lục về sau bị rút hoặc bị từ chối.** Với mỗi phụ lục `Withdrawn` hoặc `Declined` đã tạo trước mốc đang xét, phải bác lịch sử nếu thời điểm mở phiên ký hoặc chữ ký sau mốc đó chứng minh phụ lục khi ấy vẫn còn mở. Nếu thiếu thời điểm đóng, không suy diễn phụ lục còn mở chỉ từ thời điểm tạo và trạng thái cuối.
- Sau `Agreed`, ngày mới là mốc để kiểm phụ lục tiếp theo. Phụ lục gia hạn phải ký đủ trước 00:00 giờ Việt Nam ngày kết thúc đang có hiệu lực. Người ở cùng xác nhận sau khi gia hạn được kiểm theo hạn mới.

Nếu thiếu chứng từ, lịch sử mâu thuẫn hoặc ngày kết thúc hay người thuê chính dựng lại không khớp với hợp đồng, quá trình khôi phục dừng.
