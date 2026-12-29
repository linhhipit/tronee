# Q16 | Thỏa thuận kết thúc hợp đồng sớm

**Dự thảo cho Web.** Đã có quy tắc tại [Q16](../business-flow.md). Các route dưới đây chưa đăng ký HTTP. Chỉ thử logic trên dữ liệu mẫu. Cần lưu bền chứng từ, kiểm tra hóa đơn đã phát hành, quyền quản lý hiện tại, phạm vi giữ chỗ và các lần thanh toán đang chờ trước khi mở API.

## Nội dung và quyền

Chủ hoặc người thuê chính hiện tại được đề xuất trên hợp đồng đang hoạt động. Đề xuất ghi ngày kết thúc mới, cách xử lý nghĩa vụ thanh toán và tiền cọc. Hai bên phải xác nhận riêng đúng mã đề nghị và nội dung bất biến. Chỉ tạo đề nghị chưa được tính là xác nhận. Khi muốn thay đổi nội dung, đóng đề nghị cũ và dùng mã mới. Không chuyển tiền khi đề nghị hoặc xác nhận. Đơn phương hoặc tranh chấp giữ mốc cũ và chuyển vận hành.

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

Mỗi phần hướng dẫn xử lý tiền bắt buộc có nội dung, tối đa 1.000 ký tự. Ngày mới sau ngày hiện tại tại Việt Nam và trước mốc cũ. Ngày kết thúc là cận không tính tiền. Chờ bàn giao từ 00:00 ngày 15 thì tính đến hết ngày 14. Khi ngày mới là 01/03, tháng cuối là tháng 02. Việc trả phòng thực tế và quyết toán tiếp tục theo quy trình bàn giao chung.

| HTTP | code | Ý nghĩa |
|---|---|---|
| 400 | early_end_invalid | Thiếu nội dung, mã hoặc ngày không hợp lệ |
| 401 | early_end_sign_in_required | Cần đăng nhập |
| 404 | early_end_not_found | Không tìm thấy hoặc không được xem |
| 409 | early_end_conflict | Trùng mã khác nội dung, đã có đề xuất chờ, trạng thái thay đổi, quá ngày hoặc có phụ lục chưa xử lý |

```json
{"status":409,"code":"early_end_conflict","title":"Không thể xác nhận đề nghị này. Vui lòng tải lại hợp đồng."}
```

## Nghiệm thu trước khi mở

- Xác nhận lần lượt và đồng thời, lặp cùng người, sai mã, sai tài khoản, thay nội dung cùng mã. Chỉ đúng hai bên trên một tài liệu mới thay ngày.
- Hợp đồng chưa hoạt động, đề nghị bị từ chối, xác nhận quá mốc hoặc khi điều khoản thay đổi đều không rút ngắn kỳ.
- Từ chối nếu người ở cùng đã xác nhận vào ở đúng ngày kết thúc mới hoặc sau đó, kể cả khi họ xác nhận trong lúc đề nghị còn chờ.
- Kiểm trước và đúng 00:00 giờ Việt Nam, ngày đầu tháng, ngày giữa tháng, hóa đơn cũ còn nợ, không tự đóng cọc hoặc giải phóng phòng.
- Kiểm thêm sau khởi động lại, giao dịch ghi dở, tranh chấp và lỗi nhà cung cấp mẫu trước khi kết nối Web.

Khi một phụ lục có hiệu lực trong lúc đề nghị Q16 còn chờ, đề nghị cũ chuyển sang Superseded. Phải lập đề nghị khác theo điều khoản hiện hành. Người thuê mới không đọc hoặc xác nhận được nội dung của người cũ. Trường hợp thử chuyển giao giữ toàn bộ cọc và không chuyển nợ phải cho phép hai bên mới lập đề nghị, giữ nguyên ngày kết thúc cho đến khi cả hai xác nhận.

## Kiểm tra khi khôi phục hợp đồng mẫu

Khi dựng lại hợp đồng, hệ thống đối chiếu từng đề nghị với mã hợp đồng, hai bên và điều khoản tại thời điểm đã áp dụng đúng số phụ lục. Đề nghị chỉ có một xác nhận hoặc đã bị từ chối giữ nguyên ngày kết thúc. Khi cả hai xác nhận trước ngày mới, ngày đó phải khớp với hợp đồng sau khi tính cả các phụ lục đã áp dụng tiếp theo. Nếu thiếu chứng từ hoặc dữ liệu mâu thuẫn, quá trình khôi phục dừng. Phần này mới được triển khai trong miền hợp đồng. Chưa có nguồn lưu bền cho đề nghị Q16.

Lúc khôi phục, các đề nghị được xếp theo thời điểm lập. Có thể lập đề nghị mới ngay khi đề nghị trước bị từ chối. Người thuê mới chỉ được lập đề nghị từ khi chuyển giao có hiệu lực và đã ký đủ. Phụ lục chỉ được gia hạn nếu ký đủ trước ngày kết thúc đang có hiệu lực. Người ở cùng xác nhận sau khi gia hạn được đối chiếu với hạn mới.
