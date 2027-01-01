# API Web | Từ yêu cầu thuê tới đề xuất chia cọc mẫu

Dùng Bearer token. Các ví dụ phản hồi chỉ hiển thị một số trường cần cho màn hình. GET không có body. POST, PUT có dữ liệu dùng application/json. Ngày theo lịch Việt Nam, tiền VND, mã đối tượng UUID. Các danh sách thuê và hóa đơn dùng offset từ 0, mỗi trang tối đa 20 mục. [Hộp thư thông báo](notifications.md) dùng cursor và cho phép tối đa 100 mục. Gửi status đúng chữ hoa và chữ thường như trong phản hồi. Ngày endDate và periodEnd là mốc kết thúc, không tính ngày này vào kỳ thuê. Không gửi danh tính người thao tác trong JSON. Chỉ hiện chi tiết trong phạm vi tài khoản. Với lỗi 401 đăng nhập lại, 403 ẩn thao tác, 404 quay về danh sách, 409 tải lại trước khi người dùng quyết định. Không tự gửi lại thao tác thay đổi tiền.

Ví dụ trang trống cho danh sách dùng offset. Khi có dữ liệu, mỗi phần tử trong items có dạng mô tả ở từng mục.

```json
{"items":[],"total":0,"offset":0,"limit":20}
```

Khi gửi yêu cầu thuê, tạo hoặc hủy phụ lục, phát hành hoặc thay đổi hóa đơn, nếu gặp 429 auth_rate_limited hãy chờ theo Retry-After khi có.

## 1. Yêu cầu thuê

[Chạy ca tự động từ yêu cầu thuê đến đề xuất chia cọc mẫu trên PostgreSQL riêng](sample-deposit-confirmation.md#chạy-lại-trên-máy-thử).

Ký hiệu T là `/api/rental-requests` cho Tenant, L là `/api/landlord/rental-requests` cho Landlord quản lý nơi thuê. Thay T hoặc L bằng đường dẫn đầy đủ.

| Route | Dữ liệu và kết quả | Lỗi nghiệp vụ chính |
|---|---|---|
| GET T/terms?roomId={id} | Chọn đúng một roomId hoặc propertyId cho nguyên căn. 200 trả place, prices theo occupants, maxOccupants, minimumMonths, maximumMonths, paymentDay, rulesText, earliestStartDate, acceptsRequests, isOwner, hasCurrentKyc | 400 rental_invalid_target, 404 rental_place_not_found |
| POST T | KYC còn hạn. Gửi mẫu bên dưới đúng giá đã xem. 201 trả yêu cầu Pending và Location | 400 rental_invalid_target, rental_invalid_request, rental_invalid_terms. 409 rental_kyc_required, rental_terms_changed, rental_unavailable |
| GET T hoặc GET L | Lọc status và offset. 200 danh sách yêu cầu đã gửi hoặc đã nhận | 400 rental_invalid_filter |
| GET T/{id} hoặc GET L/{id} | 200 chi tiết. Tenant nhận canWithdraw, chủ nhận canDecide và applicantDisplayName | 404 rental_request_not_found |
| POST L/{id}/accept | Không body. 200 Accepted và deposit có hạn đóng | 409 rental_period_unavailable, rental_contract_data_missing |
| POST L/{id}/reject | Ví dụ `{"reason":"Phòng chưa sẵn sàng"}`, tối đa 1.000 ký tự. 200 Rejected | 400 rental_reason_required |
| POST T/{id}/withdraw | Không body. 200 Cancelled | 409 rental_withdrawal_blocked |
| GET T/{id}/deposit | [Trạng thái, số tiền, hạn và hành động](rental-deposit.md) | 404 rental_request_not_found |
| POST T/{id}/deposit/sample-checkout | [Yêu cầu đóng cọc mẫu trên máy kiểm thử](rental-deposit.md) | 409 rental_sample_checkout_unavailable |

Ví dụ đơn giá từ GET T/terms

```json
{"prices":[{"occupants":2,"monthlyRent":4000000,"depositAmount":8000000}],"paymentDay":5,"rulesText":null,"acceptsRequests":true}
```

Ví dụ POST T

```json
{"roomId":"8403bdb5-9f09-41fd-afe0-47e986858623","startDate":"2027-02-01","endDate":"2027-05-01","occupants":2,"seenTerms":{"monthlyRent":4000000,"depositAmount":8000000,"paymentDay":5,"rulesText":null}}
```

POST T trả cùng dạng với GET T/{id}. Danh sách hai bên dùng cùng cấu trúc với chi tiết của từng bên. Trường terms chứa startDate, endDate, occupants và các giá trị đã chốt từ seenTerms.

```json
{"id":"fee1abe5-3eca-45de-aec8-16d817a57c12","status":"Pending","deposit":null,"canWithdraw":true}
```

Ví dụ chủ xem danh sách rồi chấp nhận. POST accept và reject đều trả chi tiết cho chủ.

```json
{"items":[{"id":"fee1abe5-3eca-45de-aec8-16d817a57c12","status":"Pending","applicantDisplayName":"An","canDecide":true}],"total":1,"offset":0,"limit":20}
```
```json
{"id":"fee1abe5-3eca-45de-aec8-16d817a57c12","status":"Accepted","canDecide":false,"deposit":{"status":"PendingPayment","paymentDeadlineAt":"2027-01-05T02:00:00Z"}}
```

Ví dụ khách đọc lại sau khi duyệt

```json
{"id":"fee1abe5-3eca-45de-aec8-16d817a57c12","status":"Accepted","canWithdraw":true,"deposit":{"status":"PendingPayment","paymentDeadlineAt":"2027-01-05T02:00:00Z"}}
```

Hai kết quả khác nhau khi chủ từ chối hoặc khách rút yêu cầu đang chờ

```json
{"status":"Rejected","rejectedReason":"Phòng chưa sẵn sàng","canDecide":false,"deposit":null}
```
```json
{"status":"Cancelled","canWithdraw":false,"deposit":null}
```

Khi duyệt, từ chối hoặc rút, mã không tồn tại hoặc ngoài phạm vi trả 404 rental_request_not_found. Trạng thái gồm Pending, Accepted, Rejected, Cancelled, Expired. Thao tác có thể nhận 409 rental_request_expired hoặc rental_state_conflict. Quyền hoặc loại dữ liệu không hợp lệ trả rental_sign_in_required, rental_action_forbidden, rental_invalid_content_type tương ứng 401, 403, 415.

## 2. Hợp đồng

[Gửi và xem lời mời ở cùng](occupancy.md). Xác nhận và xem danh sách cư trú vẫn là thao tác nội bộ.

T là `/api/contracts`, L là `/api/landlord/contracts`. Landlord đọc theo nơi đang quản lý. Tenant đọc hợp đồng mình gửi yêu cầu hoặc đang đứng tên. relationship nhận Current hoặc Former. Người nhận chuyển giao không phải người gửi yêu cầu có signing bằng null và documents rỗng, không đọc được phiên ký hoặc tệp gốc. Mỗi đường dẫn G dưới đây có thể dùng với T hoặc L.

| Route | Dữ liệu và kết quả | Lỗi chính |
|---|---|---|
| GET G | status, offset. 200 danh sách có startDate, endDate, monthlyRent ở cấp ngoài | 400 contract_invalid_filter |
| GET G/{id} | 200 thông tin, terms, depositAmount, signing và documents | 404 contract_not_found |
| GET G/{id}/signing | 200 tiến độ phiên gốc của bên có quyền, không ký qua GET | 404 contract_not_found |
| POST G/{id}/signing/{sessionId}/sign | [Xác nhận trong phiên ký mẫu trên máy kiểm thử](sample-signing.md) | 409 contract_signing_unavailable |
| GET G/{id}/documents/{documentId} | 200 application/pdf, dùng documents[].id của chi tiết hợp đồng | 404 contract_document_not_found, 503 contract_document_unavailable |
| GET G/{id}/early-ends/{proposalId} | 200 [đề nghị kết thúc sớm Q16](early-end.md), 7 trường, `Cache-Control: no-store`. Chỉ Tenant chính hoặc chủ khi hai bên hiện tại khớp đề nghị | 404 early_end_not_found nếu thiếu bản ghi, ngoài quyền, chuyển giao Signed tới hạn chưa áp dụng hoặc không khôi phục được lịch sử |
| POST G/{id}/early-ends | [Q16 trong Testing](early-end.md#post-trong-testing). Gửi proposalId, endDate, paymentPlan, depositPlan. 201 Pending, gửi lại đúng đề nghị 200 | 400 early_end_invalid, 404 early_end_not_found, 409 early_end_conflict |
| POST G/{id}/early-ends/{proposalId}/confirm | Testing, không body. 200 Pending hoặc Agreed khi đủ hai bên | 400 early_end_invalid, 404 early_end_not_found, 409 early_end_conflict |
| POST G/{id}/early-ends/{proposalId}/decline | Testing, không body. 200 Declined, giữ nguyên ngày kết thúc | 400 early_end_invalid, 404 early_end_not_found, 409 early_end_conflict |
| GET G/{id}/appendices | offset. 200 danh sách chi tiết phụ lục | 400 contract_invalid_filter, 404 contract_not_found |
| GET G/{id}/appendices/{aid} | 200 chi tiết, aid là id phụ lục | 404 contract_not_found hoặc appendix_not_found |
| POST L/{id}/appendices | 201 Draft hoặc 200 khi gửi lại đúng nội dung | 400 appendix_invalid, appendix_early_end_unavailable. 404 contract_not_found. 409 appendix_id_conflict, appendix_contract_not_active, appendix_capacity_exceeded, appendix_period_unavailable |
| POST L/{id}/appendices/{aid}/cancel | Không body. 200 Cancelled | 404 contract_not_found hoặc appendix_not_found. 409 appendix_not_draft |

Ví dụ danh sách, chi tiết và tiến độ ký

```json
{"items":[{"id":"fee1abe5-3eca-45de-aec8-16d817a57c12","status":"Active","startDate":"2027-02-01","endDate":"2027-05-01","monthlyRent":4000000}],"total":1,"offset":0,"limit":20}
```
```json
{"id":"fee1abe5-3eca-45de-aec8-16d817a57c12","status":"Active","terms":{"startDate":"2027-02-01","endDate":"2027-05-01","monthlyRent":4000000,"paymentDay":5,"occupants":2,"rulesText":null},"depositAmount":8000000,"signing":{"stage":"Completed"},"documents":[{"id":"a85da330-cd35-41d7-80ae-42ae53c60b73","kind":"FullySigned"}]}
```
```json
{"stage":"Completed","tenantSignedAt":"2027-01-04T03:00:00Z","landlordSignedAt":"2027-01-04T04:00:00Z","recoveryActions":[]}
```

stage nhận DocumentRecovery, AwaitingSignatures, VerifyingSignatures, Finalizing, OperationalReview, Completed hoặc Expired. Hiển thị message và recoveryActions khi có. Tải tệp thành công trả dữ liệu PDF trực tiếp. Ví dụ lỗi tải tệp

```json
{"status":404,"code":"contract_document_not_found","title":"Không tìm thấy tài liệu hợp đồng."}
```

Chỉ chủ tạo và hủy bản nháp. Tenant chỉ thấy phụ lục đã có phiên ký gắn với bản gốc của phụ lục và có tên mình là bên thuê hoặc bên nhận chuyển giao, trừ Draft và Cancelled. Xem [quyền đọc phụ lục chuyển giao Q11, phân trang và hai lỗi 404](transfer.md). Mọi route phụ lục có thể trả 409 appendix_history_inconsistent, cần liên hệ hỗ trợ.

Ví dụ tạo phụ lục đổi giá. changes chỉ nhận monthlyRent, paymentDay (2–28), endDate (gia hạn), occupants và rulesText. Chỉ gửi trường có thay đổi.

```json
{"id":"fbe56848-7349-41d7-bd4b-0b2fd82fdea7","effectiveDate":"2027-03-01","changes":{"monthlyRent":4200000}}
```

Phản hồi tạo và GET chi tiết dùng changes dạng mảng. Ví dụ sau khi tạo và sau khi hủy

```json
{"id":"fbe56848-7349-41d7-bd4b-0b2fd82fdea7","status":"Draft","effectiveDate":"2027-03-01","changes":[{"key":"MonthlyRent","old":4000000,"new":4200000}],"signatures":[]}
```
```json
{"id":"fbe56848-7349-41d7-bd4b-0b2fd82fdea7","status":"Cancelled"}
```

Các trạng thái phụ lục gồm Draft, PendingSignatures, AwaitingDocument, Signed, Applied, Cancelled, Withdrawn, Declined, Expired và Conflict. Sai định dạng nội dung có thể trả 415 contract_invalid_content_type.

Với [phụ lục chuyển giao](transfer.md#hạn-ký-chuyển-giao), D là ngày hiệu lực. Từ 00:00 ngày D+1 theo giờ Việt Nam, GET danh sách và chi tiết trả `Expired` nếu phụ lục đang chờ ký còn thiếu chữ ký, kể cả khi chưa quét. Người thuê cũ vẫn đứng tên và các bên không được ký bù. Nếu đã ký đủ đúng hạn và chỉ còn chờ tệp cuối, trạng thái vẫn là `AwaitingDocument`.

Vòng đời hợp đồng gồm Preparing, PendingSignatures, Signed, Active, AwaitingHandover, AwaitingSettlement, Completed và SigningExpired. 401 contract_sign_in_required, 403 contract_action_forbidden.

GET chi tiết Q16 luôn được đăng ký. Ba POST cho mỗi vai chỉ có trong `Testing` khi bộ thử đăng ký riêng `ContractEarlyEndService`. Cả ba không nhận query, trả cùng 7 trường như GET khi thành công và dùng `Cache-Control: no-store` cả khi lỗi. Nếu đã có phụ lục `Applied`, thao tác đúng quyền bị chặn với 409. Khi gặp 429 `auth_rate_limited`, chờ theo `Retry-After` nếu có. Chỉ dùng dữ liệu mẫu, chưa mở ghi Q16 cho vận hành thật.

Web mở [thông báo Q16](notifications.md#mở-đề-nghị-kết-thúc-sớm-q16) từ hộp thư. Hệ thống không gửi email. Gọi `resolve` trước, dùng `hint.type = early-end`, `hint.id` (mã hợp đồng) và `hint.proposalId` để GET đúng đề nghị theo `workspace`. Chỉ gọi `confirm-opened` với nguyên `hint` sau khi hiển thị đúng đề nghị. Xem [cách xử lý lỗi ghi thông báo và gửi lại](early-end.md#thông-báo-và-thử-lại).

Trong môi trường `Testing`, bộ thử có thể đăng ký riêng dịch vụ ký mẫu, [ghi nhận giờ trả phòng mẫu](sample-return.md) và [đề xuất chia cọc mẫu](sample-deposit-proposals.md). Chủ gửi đề xuất, chủ và khách đang đứng tên đọc bản mới nhất. Khi bật [xác nhận đề xuất mẫu](sample-deposit-confirmations.md), mỗi bên được xác nhận bản hiện hành nếu chưa có phản đối.

Chỉ trên `TestServer` riêng trong `Testing` có đủ `ISampleProposalStore`, `ISampleConfirmationStore` và `ISampleObjectionStore` qua DI, hai bên mới có thể [đọc và gửi phản đối mẫu](sample-deposit-objections.md) và [xem tổng hợp phản hồi cùng tình trạng hóa đơn](sample-proposal-review.md). Sau phản đối đầu tiên, cả hai bên vẫn xem được lịch sử xác nhận của bản đó nhưng không thể xác nhận thêm hoặc phát lại xác nhận. Chưa mở ký thật, chuyển giao hay chi cọc qua HTTP.

## 3. Hóa đơn

Xem [10 API hóa đơn, quyền, dữ liệu và mã lỗi](invoices.md).

Riêng trên `TestServer` trong `Testing` có đăng ký `ISampleInvoiceDisputes`, khách đứng tên có thể [mở tranh chấp hóa đơn mẫu](sample-invoice-disputes.md) và Admin có quyền chỉ xem danh sách. Chỉ dùng dữ liệu giả.

Máy chủ thử riêng còn có [POST L/{id}/sample-cash](sample-cash.md) để kiểm xác nhận toàn bộ tiền mặt mẫu theo phiên bản. Ứng dụng mặc định không mở route này.

Trong `Testing`, khi bộ thử đăng ký `ISampleInvoiceQr` qua DI trên `TestServer` hoặc Kestrel loopback, khách đứng tên có thể [giữ chỗ cho yêu cầu QR mẫu](sample-invoice-qr.md) trong sổ PostgreSQL thử. Thao tác này không tạo mã QR, không thu tiền và không chuyển hóa đơn sang `Paid`.

Trong ca Kestrel loopback, hai lần gọi `sample-qr` cho hóa đơn kỳ đầu trả cùng `paymentRequestId`. Bộ thử [xác minh nội bộ một khoản chuyển mẫu](sample-invoice-transfer.md) cho kỳ đầu và dùng tiền mặt mẫu cho các kỳ sau.

T là `/api/invoices` cho người đứng tên, L là `/api/landlord/invoices` cho chủ quản lý. Chỉ chủ có quyền ghi.

| Route | Dữ liệu và kết quả | Lỗi chính |
|---|---|---|
| GET T hoặc GET L | status, contractId, billingMonth (yyyy-MM), overdue, offset. 200 danh sách không kèm các dòng tiền | 400 invoice_invalid_filter |
| GET T/{id} hoặc GET L/{id} | 200 chi tiết kèm items | 404 invoice_not_found |
| POST L/preview | Body như phát hành, chưa cần id. 200 dự tính và canIssue. Khi xem trước bản sửa gửi invoiceId, revision, editToken, readings, adjustments | 404 invoice_contract_not_found, 409 invoice_contract_not_billable, invoice_period_unavailable |
| POST L | id ổn định cho một lần phát hành. 201 hoặc 200 khi gửi lại | 409 invoice_too_early, invoice_already_issued, invoice_terms_changed, invoice_request_conflict, invoice_reading_conflict. 422 invoice_incomplete |
| POST L/{id}/edit | `{"revision":1}`. 200 trả phiên sửa cho chủ | 409 invoice_locked, invoice_revision_conflict |
| PUT L/{id} | Gửi bản sửa theo mẫu. 200 chi tiết sau sửa | 409 invoice_edit_conflict, invoice_not_being_edited |
| DELETE L/{id}/edit?revision=1&editToken={token} | Mã hóa URL cho token. 200 bỏ phiên, trả chi tiết | 409 invoice_edit_conflict |
| POST L/{id}/cancel | `{"revision":1,"reason":"Sai kỳ"}`, kèm editToken khi đang sửa. 200 Cancelled | 400 invoice_invalid_request, 409 invoice_locked |

GET chi tiết và các thao tác trên hóa đơn cụ thể trả 404 invoice_not_found khi không tìm thấy hoặc ngoài phạm vi. Khi thay đổi hoặc xem trước bản sửa, dùng revision hiện tại. Khi phát hành cũng có thể gặp các lỗi hợp đồng và kỳ của bước xem trước. Các lỗi 409 gồm invoice_revision_conflict, invoice_locked, invoice_terms_changed và invoice_edit_conflict khi phiên không khớp. Hủy cần reason từ 1 đến 1.000 ký tự.

Ví dụ danh sách hóa đơn. items ở cấp trang chứa hóa đơn. Khi đọc chi tiết, items bên trong hóa đơn chứa từng dòng tiền.

```json
{"items":[{"id":"8ac069cc-f3e2-4477-a1ea-59c7b59571ec","billingMonth":"2027-02","status":"Unpaid","revision":1,"total":4015000}],"total":1,"offset":0,"limit":20}
```

Ví dụ xem trước kỳ mới và kết quả. Khi canIssue là false, xem issues, meters và issuableFrom. periodEnd là ngày đầu tiên sau kỳ.

```json
{"contractId":"fee1abe5-3eca-45de-aec8-16d817a57c12","billingMonth":"2027-02","readings":[{"serviceTypeId":"875cb238-3436-48d9-9321-c37d04897485","startReading":"10","endReading":"15"}],"adjustments":[]}
```
```json
{"canIssue":true,"periodStart":"2027-02-01","periodEnd":"2027-03-01","issuableFrom":"2027-03-01","total":4015000,"issues":[]}
```

Ví dụ phát hành và kết quả. Gửi chỉ số dạng chuỗi. Mỗi mảng tối đa 100 dòng. Ví dụ một phần tử adjustments là `{"type":"Deduction","description":"Giảm giá","amount":50000}`. Dùng Surcharge cho phụ thu. Gửi số nguyên đồng dương trong cả hai trường hợp.

```json
{"id":"8ac069cc-f3e2-4477-a1ea-59c7b59571ec","contractId":"fee1abe5-3eca-45de-aec8-16d817a57c12","billingMonth":"2027-02","readings":[{"serviceTypeId":"875cb238-3436-48d9-9321-c37d04897485","startReading":"10","endReading":"15"}],"adjustments":[]}
```
```json
{"id":"8ac069cc-f3e2-4477-a1ea-59c7b59571ec","billingMonth":"2027-02","status":"Unpaid","revision":1,"total":4015000,"isBeingEdited":false}
```

Ví dụ kết quả POST edit, sau đó gửi POST preview cho bản sửa. Giữ editToken cho phiên này. Phản hồi xem trước có thêm currentDueDate nếu hóa đơn có hạn cũ.

```json
{"id":"8ac069cc-f3e2-4477-a1ea-59c7b59571ec","revision":1,"isBeingEdited":true,"editToken":"<token>"}
```
```json
{"invoiceId":"8ac069cc-f3e2-4477-a1ea-59c7b59571ec","revision":1,"editToken":"<token>","readings":[{"serviceTypeId":"875cb238-3436-48d9-9321-c37d04897485","startReading":"10","endReading":"16"}],"adjustments":[]}
```

Ví dụ PUT và phản hồi chi tiết. GET chi tiết, phát hành, lưu, bỏ phiên và hủy đều trả chi tiết. Mỗi dòng trong items có type là Rent, Service, Surcharge hoặc Deduction.

```json
{"revision":1,"editToken":"<token>","readings":[{"serviceTypeId":"875cb238-3436-48d9-9321-c37d04897485","startReading":"10","endReading":"16"}],"adjustments":[]}
```
```json
{"id":"8ac069cc-f3e2-4477-a1ea-59c7b59571ec","billingMonth":"2027-02","status":"Unpaid","total":4018000,"revision":2,"isBeingEdited":false,"isOverdue":false}
```

Ví dụ một dòng trong items của chi tiết, kết quả bỏ phiên bằng DELETE trước khi lưu và kết quả hủy hóa đơn

```json
{"type":"Service","startReading":"10","endReading":"16","unitPrice":3000,"amount":18000}
```
```json
{"revision":1,"status":"Unpaid","isBeingEdited":false,"total":4015000}
```
```json
{"status":"Cancelled","cancellationReason":"Sai kỳ","isBeingEdited":false}
```

Ví dụ lỗi. Khi phát hành hoặc lưu bản sửa thiếu dữ liệu, 422 invoice_incomplete có thể kèm issues để chỉ rõ lỗi theo serviceTypeId hoặc adjustmentIndex.

```json
{"status":409,"code":"invoice_revision_conflict","title":"Phiên bản hóa đơn đã thay đổi. Vui lòng tải lại."}
```

Trạng thái Unpaid, NoPaymentRequired, Cancelled, Paid. Schema PostgreSQL mặc định chưa cho ghi Paid. Bộ thử dùng schema riêng để [xác nhận tiền mặt mẫu](sample-cash.md). Các mã 401 invoice_sign_in_required, 403 invoice_action_forbidden, 415 invoice_invalid_content_type và 400 invoice_invalid_request dùng chung. Chưa mở API thu tiền thật, biên nhận và hoàn tiền. Không dùng trạng thái giao diện làm bằng chứng thanh toán.

## Trả phòng

Xem [ghi nhận bàn giao mẫu](sample-return.md) để đọc `returnedAt` theo quyền của mỗi bên và kiểm tra phản hồi khi chủ xác nhận lại. Thời điểm trả phòng và trạng thái quyết toán cọc được theo dõi riêng.

Xem [các trạng thái bàn giao và trả cọc](deposit-settlement.md) để phân biệt hồ sơ hoàn tất với khoản chi đã được đối soát.
