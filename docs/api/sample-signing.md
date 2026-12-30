# T06 | Xác nhận ký mẫu

Chỉ chạy trên máy chủ Testing có đăng ký dịch vụ ký mẫu trong mã kiểm thử. Máy chủ mặc định, Development và Production không mở hai POST này. Dữ liệu mẫu cần yêu cầu Accepted, cọc Held và phiên đã có bản gốc. HTTP không tạo cọc, tạo phiên, chuyển tiền, nhận chứng từ hay ký thật.

| POST | Bearer token và phạm vi |
|---|---|
| `/api/contracts/{id}/signing/{sessionId}/sign` | Quyền Tenant, chính người gửi yêu cầu thuê ban đầu |
| `/api/landlord/contracts/{id}/signing/{sessionId}/sign` | Quyền Landlord, chính chủ cho thuê của hợp đồng |

Dùng UUID hợp đồng (mã yêu cầu thuê) và UUID phiên từ GET cùng đường dẫn bỏ phần `/{sessionId}/sign`. Gửi `Content-Type: application/json`, không có query. Body duy nhất

```json
{}
```

Hệ thống lấy người ký từ token và giờ UTC từ máy chủ. Ví dụ 200 sau khi người thuê ký trước

```json
{"sessionId":"29b6142a-59cc-4132-a6cd-62646d993c31","stage":"AwaitingSignatures","deadlineAt":"2027-01-03T00:00:00Z","tenantSignedAt":"2027-01-01T01:00:00Z","landlordSignedAt":null,"message":null,"recoveryActions":[]}
```

Hai bên có thể ký theo bất kỳ thứ tự nào, đến hết deadlineAt. Gửi lại cùng phiên khi đang chờ hoặc đang hoàn tất trả tiến độ hiện tại, giữ nguyên giờ ký. Hai xác nhận đưa phiên sang Finalizing, hợp đồng vẫn PendingSignatures. Chỉ đối soát nội bộ có bản cuối hợp lệ mới đưa phiên sang Completed. GET trả message và recoveryActions khi cần hỗ trợ. Khi phiên chuyển sang VerifyingSignatures, DocumentRecovery, OperationalReview, Completed hoặc Expired, chỉ đọc tiến độ.

| HTTP | code |
|---|---|
| 400 | contract_invalid_signature_request khi có query hoặc JSON khác {}. contract_invalid_filter khi thiếu body hoặc JSON sai cú pháp |
| 401 | contract_sign_in_required |
| 403 | contract_action_forbidden |
| 404 | contract_not_found khi sai bên, hợp đồng hoặc phiên không tìm thấy, hoặc phiên không hiển thị |
| 409 | contract_signing_unavailable khi quá hạn, hạn lưu trên hợp đồng khác hạn của phiên ký, sai trạng thái hoặc không còn đủ điều kiện. Đọc lại tiến độ |
| 415 | contract_invalid_content_type |
| 429 | auth_rate_limited. Chờ theo Retry-After trước khi thử lại |

Ví dụ lỗi (trích)

```json
{"status":404,"code":"contract_not_found","title":"Không tìm thấy hợp đồng."}
```

### Kiểm thử hoàn tất phiên

Trong ca `SampleSigningCompletesOnceWithFixtureEvidenceAndBothPartiesReadCompleted`, Web chỉ gửi hai yêu cầu ký với body `{}`. Khi cả hai đã ký, GET của chủ và người thuê đều phải chờ ở `Finalizing` cho tới khi bộ thử đối soát đủ hai chữ ký mẫu và tài liệu cuối đúng phiên. Gửi thêm `stage` hoặc `finalDocumentId` trong POST bị từ chối với HTTP 400. Sau đối soát, đọc lại tiến độ bằng GET với token của từng bên. Cả hai đều thấy `Completed`. Đối soát lại cùng bằng chứng giữ nguyên kết quả.

Bộ thử này bắt đầu từ cọc đã giữ sẵn. Không dùng nó để kết luận rằng thao tác mở yêu cầu cọc đã tạo được hợp đồng.

### Từ mở cọc đến hoàn tất phiên trên loopback

Ca `SampleCheckoutAndSignaturesShareOneLoopbackHost` dùng một máy chủ Kestrel `Testing` tại `127.0.0.1` trên cổng tạm từ lúc đăng nhập và [mở yêu cầu cọc mẫu](rental-deposit.md#kiểm-thử-qua-kestrel-trên-loopback) đến khi hai bên kiểm tra thông báo tất toán cọc mẫu. Bộ thử không khởi động thêm ứng dụng hay TestServer cho ca này. Sau khi fixture ghi nhận và đối soát khoản thu mẫu nội bộ, hai bên kiểm tra phiên ký của hợp đồng vừa tạo.

1. Người thuê gọi `GET /api/contracts/{id}/signing`, chủ gọi `GET /api/landlord/contracts/{id}/signing`. Hai phản hồi phải có cùng `sessionId`.
2. Mỗi bên dùng token riêng gửi một POST theo vai trong bảng trên với cùng `sessionId` và body `{}`. Sau xác nhận thứ hai, phiên ở `Finalizing`.
3. Fixture cung cấp tài liệu cuối mẫu và đối soát hai chữ ký mẫu đúng phiên qua dịch vụ nội bộ. Không gửi tài liệu cuối hay kết quả đối soát qua HTTP.
4. Hai bên gọi lại GET theo vai. Cả hai phản hồi phải giữ nguyên `sessionId` ở bước 1 và trả `stage` là `Completed`.

### Sau khi ký trên cùng máy chủ Kestrel

1. Fixture chỉnh đồng hồ thử và chạy cập nhật vòng đời nội bộ. Một giây trước 00:00 ngày `startDate` theo giờ Việt Nam (UTC+07), hợp đồng phải còn `Signed`. Đúng 00:00, hợp đồng phải chuyển sang `Active`.
2. Chủ phát hành từng hóa đơn qua HTTP. Kỳ cuối chỉ được phát hành từ 00:00 ngày `endDate` theo giờ Việt Nam. Chủ và người thuê đọc lại từng hóa đơn theo vai để kiểm tra `Paid`.
   - **Kỳ đầu** — Người thuê gửi hai lần `POST /api/invoices/{id}/sample-qr` với cùng `revision`. Cả hai lần [giữ chỗ QR mẫu](sample-invoice-qr.md) đều trả `Reserved` với cùng `paymentRequestId`. Fixture ghi nhận báo có mẫu ở mức `Candidate`. Hóa đơn vẫn là `Unpaid`, `paidAt` vẫn là `null`. Chỉ sau khi [xác minh khớp và chốt chuyển khoản mẫu](sample-invoice-transfer.md) thành công, hóa đơn mới chuyển sang `Paid` với `paidAt` là thời điểm ghi có. Fixture thực hiện các bước từ báo có đến chốt qua dịch vụ nội bộ, không qua HTTP.
   - **Các kỳ sau** — Chủ [xác nhận thu tiền mặt mẫu](sample-cash.md) qua HTTP theo phiên bản của từng hóa đơn đến hết kỳ cuối.
3. Khi hợp đồng ở `AwaitingHandover`, chủ gọi [POST ghi nhận trả phòng mẫu](sample-return.md) rồi gửi lại cùng `evidenceReference`. Lần phát lại phải trả đúng `returnedAt` của lần đầu.
4. Chủ gọi `GET /api/landlord/contracts/{id}`, người thuê gọi `GET /api/contracts/{id}`. Cả hai phải thấy cùng `returnedAt` như trong POST và `status` là `AwaitingHandover`. Fixture kiểm tra cọc vẫn ở `Held` trong schema thử.
5. Chủ gửi [đề xuất chia cọc](sample-deposit-proposals.md) bản 1 qua HTTP, dành 3.000.000 đồng cho chủ và 5.000.000 đồng cho người thuê. Người thuê [xác nhận](sample-deposit-confirmations.md) trước, sau đó chủ xác nhận cùng bản bằng token của mình.
6. Fixture gọi dịch vụ nội bộ trong cùng máy chủ Kestrel để lập và đối soát thành công lệnh mẫu cho chủ trước khi lập và đối soát lệnh mẫu cho người thuê. Mỗi phần có phê duyệt mẫu riêng. Không có API HTTP để cung cấp chứng từ, phê duyệt, lập lệnh hay gửi kết quả chi.
7. Mỗi bên gọi [GET `review`](sample-proposal-review.md) theo vai cho bản 1. Sau khi đối soát đủ hai khoản, cả hai phản hồi phải có `payoutStatus` là `Paid`, `sampleOnly` là `true`, số còn phải chi cho mỗi bên bằng 0 và không có `inFlight`.
8. Trong [hộp thư Q15](notifications.md), mỗi bên dùng token của mình gọi `GET /api/notifications/{noticeId}/resolve` cho thông báo `deposit-settled`. Kiểm tra `workspace` đúng vai, `hint.type` là `deposit` và `hint.id` là mã hợp đồng ở bước 4. Sau khi nhận `hint`, đọc lại đề xuất, trạng thái chi và danh sách thông báo. Giá trị `readAt` của từng bên phải vẫn là `null`. Ca này không gọi `confirm-opened`.

`Completed` ở bước ký chỉ áp dụng cho phiên ký. Ghi nhận trả phòng chưa hoàn tất hợp đồng hay tất toán cọc. Ca này chỉ dùng dữ liệu tổng hợp, không thu tiền, chi tiền hay ký thật. Các [ca kiểm tra sau khi khởi động lại](sample-payout-cases.md) dùng TestServer riêng.
