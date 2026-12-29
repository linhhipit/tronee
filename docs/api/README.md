# API Web | Từ yêu cầu thuê tới hóa đơn

Dùng Bearer token. Các ví dụ phản hồi chỉ trích trường dùng cho màn hình. GET không có body. POST, PUT có dữ liệu dùng application/json. Ngày theo lịch Việt Nam, tiền VND, mã đối tượng UUID. Các danh sách dùng offset từ 0 và trả items, total, offset, limit. Không gửi danh tính người thao tác trong JSON. Chỉ hiện chi tiết trong phạm vi tài khoản. Với lỗi 401 đăng nhập lại, 403 ẩn thao tác, 404 quay về danh sách, 409 tải lại trước khi người dùng quyết định. Không tự gửi lại thao tác thay đổi tiền.

## 1. Yêu cầu thuê

Ký hiệu T là `/api/rental-requests` cho Tenant, L là `/api/landlord/rental-requests` cho Landlord quản lý nơi thuê. Thay T hoặc L bằng đường dẫn đầy đủ.

| Route | Dữ liệu và kết quả | Lỗi nghiệp vụ chính |
|---|---|---|
| GET T/terms?roomId={id} | Chọn đúng một roomId hoặc propertyId cho nguyên căn. 200 trả place, prices theo occupants, minimumMonths, maximumMonths, paymentDay, rulesText, earliestStartDate, acceptsRequests, isOwner, hasCurrentKyc | 400 rental_invalid_target, 404 rental_place_not_found |
| POST T | KYC còn hạn. Gửi mẫu bên dưới đúng giá đã xem. 201 trả yêu cầu Pending và Location | 400 rental_invalid_request, rental_invalid_terms. 409 rental_kyc_required, rental_terms_changed, rental_unavailable |
| GET T hoặc GET L | Lọc status và offset. 200 danh sách yêu cầu đã gửi hoặc đã nhận | 400 rental_invalid_filter |
| GET T/{id} hoặc GET L/{id} | 200 chi tiết. Tenant nhận canWithdraw, chủ nhận canDecide và applicantDisplayName | 404 rental_request_not_found |
| POST L/{id}/accept | Không body. 200 Accepted và deposit có hạn đóng | 409 rental_period_unavailable, rental_contract_data_missing |
| POST L/{id}/reject | Ví dụ `{"reason":"Phòng chưa sẵn sàng"}`, tối đa 1.000 ký tự. 200 Rejected | 400 rental_reason_required |
| POST T/{id}/withdraw | Không body. 200 Cancelled | 409 rental_withdrawal_blocked |
| GET T/{id}/deposit | [Trạng thái, số tiền, hạn và hành động](rental-deposit.md) | 404 rental_request_not_found |

Ví dụ đơn giá từ GET T/terms

```json
{"prices":[{"occupants":2,"monthlyRent":4000000,"depositAmount":8000000}],"paymentDay":5,"rulesText":null,"acceptsRequests":true}
```

Ví dụ POST T

```json
{"roomId":"8403bdb5-9f09-41fd-afe0-47e986858623","startDate":"2027-02-01","endDate":"2027-05-01","occupants":2,"seenTerms":{"monthlyRent":4000000,"depositAmount":8000000,"paymentDay":5,"rulesText":null}}
```

Ví dụ chi tiết sau khi duyệt

```json
{"id":"fee1abe5-3eca-45de-aec8-16d817a57c12","status":"Accepted","canWithdraw":true,"deposit":{"status":"PendingPayment","paymentDeadlineAt":"2027-01-05T02:00:00Z"}}
```

Trạng thái gồm Pending, Accepted, Rejected, Cancelled, Expired. Thao tác có thể nhận 409 rental_request_expired hoặc rental_state_conflict. Quyền hoặc loại dữ liệu không hợp lệ trả rental_sign_in_required, rental_action_forbidden, rental_invalid_content_type tương ứng 401, 403, 415.

## 2. Hợp đồng

T là `/api/contracts`, L là `/api/landlord/contracts`. Cả hai đọc theo quyền của mình. Mỗi đường dẫn G dưới đây có thể dùng với T hoặc L.

| Route | Dữ liệu và kết quả | Lỗi chính |
|---|---|---|
| GET G | status, offset. 200 danh sách | 400 contract_invalid_filter |
| GET G/{id} | 200 thông tin, điều khoản và trạng thái | 404 contract_not_found |
| GET G/{id}/signing | 200 tiến độ phiên gốc của bên có quyền, không ký qua GET | 404 contract_not_found |
| GET G/{id}/documents/{documentId} | 200 tệp PDF | 404 contract_document_not_found, 503 contract_document_unavailable |
| GET G/{id}/appendices và GET G/{id}/appendices/{aid} | 200 danh sách có offset hoặc chi tiết theo quyền | 404 contract_not_found hoặc appendix_not_found |
| POST L/{id}/appendices | 201 Draft hoặc 200 khi gửi lại đúng nội dung | 400 appendix_invalid, appendix_early_end_unavailable. 409 appendix_id_conflict |
| POST L/{id}/appendices/{aid}/cancel | Không body. 200 Cancelled | 404 appendix_not_found |

Ví dụ chi tiết, tiến độ và body tạo phụ lục đổi giá

```json
{"id":"fee1abe5-3eca-45de-aec8-16d817a57c12","status":"Active","startDate":"2027-02-01","endDate":"2027-05-01","monthlyRent":4000000}
```
```json
{"stage":"Completed","tenantSignedAt":"2027-01-04T03:00:00Z","landlordSignedAt":"2027-01-04T04:00:00Z","recoveryActions":[]}
```
```json
{"id":"fbe56848-7349-41d7-bd4b-0b2fd82fdea7","effectiveDate":"2027-03-01","changes":{"monthlyRent":4200000}}
```

Vòng đời gồm Preparing, PendingSignatures, Signed, Active, AwaitingHandover, AwaitingSettlement, Completed và SigningExpired. 401 contract_sign_in_required, 403 contract_action_forbidden. [Q16 kết thúc sớm](early-end.md) có tài liệu riêng. Chưa mở xác nhận ký, chuyển giao hoặc ghi bàn giao trên HTTP.

## 3. Hóa đơn

T là `/api/invoices` cho người đứng tên, L là `/api/landlord/invoices` cho chủ quản lý. Chỉ chủ có quyền ghi.

| Route | Dữ liệu và kết quả | Lỗi chính |
|---|---|---|
| GET T hoặc GET L | status, contractId, billingMonth (yyyy-MM), overdue, offset. 200 danh sách | 400 invoice_invalid_filter |
| GET T/{id} hoặc GET L/{id} | 200 chi tiết kèm items | 404 invoice_not_found |
| POST L/preview | Body như phát hành, chưa cần id. 200 dự tính và canIssue. Khi xem trước bản sửa gửi invoiceId, revision, editToken, readings, adjustments | 404 invoice_contract_not_found, 409 invoice_contract_not_billable, invoice_period_unavailable |
| POST L | id ổn định cho một lần phát hành. 201 hoặc 200 khi gửi lại | 409 invoice_too_early, invoice_already_issued, invoice_terms_changed. 422 invoice_incomplete |
| POST L/{id}/edit | `{"revision":1}`. 200 trả phiên sửa cho chủ | 409 invoice_locked, invoice_revision_conflict |
| PUT L/{id} | Gửi bản sửa theo mẫu. 200 chi tiết sau sửa | 409 invoice_edit_conflict, invoice_not_being_edited |
| DELETE L/{id}/edit?revision=1&editToken={token} | Mã hóa URL cho token. 200 bỏ phiên, trả chi tiết | 409 invoice_edit_conflict |
| POST L/{id}/cancel | `{"revision":1,"reason":"Sai kỳ"}`, kèm editToken khi đang sửa. 200 Cancelled | 400 invoice_invalid_request, 409 invoice_locked |

Ví dụ phát hành với dịch vụ đồng hồ, sửa, đọc và lỗi

```json
{"id":"8ac069cc-f3e2-4477-a1ea-59c7b59571ec","contractId":"fee1abe5-3eca-45de-aec8-16d817a57c12","billingMonth":"2027-02","readings":[{"serviceTypeId":"875cb238-3436-48d9-9321-c37d04897485","startReading":"10","endReading":"15"}],"adjustments":[]}
```
```json
{"revision":1,"editToken":"<token>","readings":[{"serviceTypeId":"875cb238-3436-48d9-9321-c37d04897485","startReading":"10","endReading":"16"}],"adjustments":[]}
```
```json
{"id":"8ac069cc-f3e2-4477-a1ea-59c7b59571ec","billingMonth":"2027-02","status":"Unpaid","total":4018000,"revision":2,"isBeingEdited":false,"isOverdue":false}
```
```json
{"status":409,"code":"invoice_revision_conflict","title":"Phiên bản hóa đơn đã thay đổi."}
```

Trạng thái Unpaid, NoPaymentRequired, Cancelled, Paid. Paid chưa mở ghi ở PostgreSQL. Các mã 401 invoice_sign_in_required, 403 invoice_action_forbidden, 415 invoice_invalid_content_type và 400 invoice_invalid_request dùng chung. Chưa công bố API thu, biên nhận và hoàn tiền. Không dùng trạng thái giao diện làm bằng chứng thanh toán.
