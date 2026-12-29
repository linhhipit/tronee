# Kế hoạch kiểm thử giữ cọc mẫu và tạo hợp đồng

**Chưa có API xác nhận tiền vào.** [Mở yêu cầu cọc mẫu](rental-deposit.md) hiện dừng ở `PendingPayment` với `AwaitResolution`. Các bước từ đối soát đến tạo hợp đồng dưới đây là tiêu chí nghiệm thu cho phần sắp làm. Web chỉ dùng các route đã có. Không hiển thị nút “Tôi đã chuyển tiền” để đổi trạng thái.

## Phân quyền và dữ liệu thử

- Dùng máy chủ `Testing` riêng có đúng một `SampleDepositFund`, một kết nối mẫu, đồng hồ điều khiển được, tài liệu ký mẫu và PostgreSQL 17 cô lập. Bộ chạy kiểm thử tạo dữ liệu mới cho từng ca. Không dùng DEV, tiền thật, khóa nhà cung cấp hoặc chữ ký thật.
- Tạo một khách có KYC hợp lệ, một chủ quản lý phòng, một khách khác và một phòng trống. Dùng Bearer token của từng người. Ví dụ tiền thuê 4.000.000 đồng, cọc 8.000.000 đồng, hai người ở, thuê từ 01/02 đến trước 01/05/2027. Chủ chấp nhận lúc `2027-01-04T02:00:00Z`.
- Chỉ bộ chạy kiểm thử được đưa chứng cứ ngân hàng mẫu vào dịch vụ nội bộ. Nguồn mẫu độc lập xác nhận mã giao dịch, kết nối, tài khoản nhận, mã tham chiếu, chiều tiền vào, số tiền, tiền tệ và thời điểm. Đối chiếu với yêu cầu đã lưu. Không để khách, chủ hoặc JavaScript truyền các giá trị này để xác nhận. Không cấp thêm quyền ghi hợp đồng cho tài khoản runtime mặc định.
- `DepositDue` nhắc đóng cọc. `DepositReconciled` dùng chung cho đang kiểm tra, đã giữ, hết hạn và ngoại lệ. Nhận một trong các thông báo này chỉ làm Web đọc lại khoản cọc. Ngay cả dòng ngân hàng có `Review = Candidate` cũng cần đối soát. Nếu thông báo đến muộn, trùng hoặc bị mất, kết quả đọc và số lần ghi tiền phải giữ nguyên.

## Ca thành công từ HTTP đến PostgreSQL

Dùng mẫu dữ liệu ở [Yêu cầu thuê](README.md#1-yêu-cầu-thuê). Lấy `id` từ phản hồi thật. Lưu hạn trả về và so sánh theo cùng thời điểm UTC. Đọc lại bằng phiên DB mới sau mỗi bước đã commit.

| Bước | Thao tác | Khẳng định |
|---|---|---|
| 1 | Khách gọi `GET /api/rental-requests/terms?roomId={roomId}` rồi `POST /api/rental-requests` với điều khoản vừa đọc | 200 rồi 201, yêu cầu `Pending` |
| 2 | Chủ gọi `POST /api/landlord/rental-requests/{id}/accept` không body. Khách gọi `GET /api/rental-requests/{id}/deposit` | Cả hai 200. Yêu cầu `Accepted`, cọc `PendingPayment`, hành động `PaymentUnavailable` |
| 3 | Khách gửi song song hai `POST /api/rental-requests/{id}/deposit/sample-checkout` với JSON `{}`, sau đó GET khoản cọc | Hai phản hồi 200 cùng `paymentRequestId`, `sampleOnly = true`. GET trả mẫu chờ bên dưới. Một yêu cầu thanh toán, chưa có giao dịch hay hợp đồng |
| 4 | Bộ chạy ghi nhận một giao dịch mẫu đúng mã, đúng tài khoản và đủ 8.000.000 VND sau khi mở, trước hạn. Dừng trước bước chấp nhận giao dịch | Một dòng ngân hàng gắn với `paymentRequestId`. GET vẫn trả mẫu chờ. Không có hợp đồng |
| 5 | Bộ chạy đối soát độc lập và chấp nhận đúng giao dịch một lần. Trong ca này tài liệu mẫu sẵn sàng | Sau commit, GET trả mẫu đã giữ. Một chứng từ được chấp nhận, một hợp đồng `PendingSignatures`, một bản gốc và một phiên `AwaitingSignatures` |
| 6 | Khách gọi `GET /api/contracts/{id}` và `GET /api/contracts/{id}/signing`. Chủ đọc cùng hai đường dẫn dưới `/api/landlord/contracts` | Đều 200, trùng ID hợp đồng, cùng phiên ký, chưa có chữ ký. Chuyển sang [ca ký mẫu](sample-signing.md) |
| 7 | Trước khi ký, khởi động lại máy chủ thử với cùng DB, phát lại cùng giao dịch và chạy lại đối soát hai lần song song | Kết quả bước 5 và 6 giữ nguyên, kể cả ID giao dịch và phiên. Không phát sinh khoản thu, hợp đồng hoặc thông báo giữ cọc thứ hai |

Phản hồi 200 của `GET /api/rental-requests/{id}/deposit` ở bước 3 và 4

```json
{
  "rentalRequestId": "fee1abe5-3eca-45de-aec8-16d817a57c12",
  "requestStatus": "Accepted",
  "status": "PendingPayment",
  "amount": 8000000,
  "currency": "VND",
  "paymentDeadlineAt": "2027-01-05T02:00:00+00:00",
  "nextAction": "AwaitResolution"
}
```

Phản hồi 200 mong đợi ở bước 5 và 7

```json
{
  "rentalRequestId": "fee1abe5-3eca-45de-aec8-16d817a57c12",
  "requestStatus": "Accepted",
  "status": "Held",
  "amount": 8000000,
  "currency": "VND",
  "paymentDeadlineAt": "2027-01-05T02:00:00+00:00",
  "nextAction": "ViewContract"
}
```

## Đối chiếu độc lập trong schema thử

Đặt `search_path` vào đúng schema thử của ca này. Chạy đoạn sau trong psql với biến `rental_id` bằng ID ở bước 1. Chỉ đọc các bảng hiện có. Phải trả đúng một dòng, kể cả khi chưa có hợp đồng.

```sql
WITH payment AS (
    SELECT "Id" FROM "PaymentRequests" WHERE "RentalDepositId" = :'rental_id'::uuid
), originals AS (
    SELECT "Id" FROM "ContractFiles"
    WHERE "RentalContractId" = :'rental_id'::uuid AND "FileKind" = 'SigningOriginal'
)
SELECT r."Status" AS request_status, d."Status" AS deposit_status,
       r."DepositAmountSnapshot", d."PaymentDeadlineAt", c."Status" AS contract_status,
       (SELECT count(*) FROM payment) AS openings,
       (SELECT count(*) FROM "BankTransactions" b JOIN payment p ON b."PaymentRequestId" = p."Id") AS observations,
       (SELECT count(*) FROM originals) AS originals_count,
       (SELECT count(*) FROM "ContractSigningSessions" s
        JOIN originals f ON s."SigningOriginalFileId" = f."Id") AS sessions
FROM "RentalRequests" r
JOIN "RentalDeposits" d ON d."RentalRequestId" = r."Id"
LEFT JOIN "RentalContracts" c ON c."RentalRequestId" = r."Id"
WHERE r."Id" = :'rental_id'::uuid;
```

Bốn cột đếm theo thứ tự trên phải là `0/0/0/0` ở bước 2, `1/0/0/0` ở bước 3, `1/1/0/0` ở bước 4 và `1/1/1/1` ở bước 5 đến 7. Đối chiếu trạng thái, tiền và hạn với GET. Hợp đồng dùng khóa chính là ID yêu cầu thuê. Khi có nơi lưu kết quả đối soát, bổ sung kiểm chứng từ gắn đúng ID giao dịch và ID cọc, mỗi ID chỉ được chấp nhận một lần. Không suy ra điều đó từ số dòng ngân hàng.

## Ca phải chặn

| Dữ liệu thay đổi trên bản thử riêng | Kết quả cần kiểm |
|---|---|
| Chưa đăng nhập, khách khác, chủ thử mở thay khách, khách gửi thêm `amount` hoặc `paid` | Lần lượt 401 `rental_sign_in_required`, 404 `rental_request_not_found` cho hai tài khoản ngoài phạm vi, 400 `rental_invalid_request` cho body thừa. Không phát sinh yêu cầu thanh toán |
| Mở lần đầu đúng hạn hoặc sau hạn | 409 `rental_sample_checkout_unavailable`. GET trả `DeadlineReached` khi vẫn `PendingPayment` và chưa có tín hiệu |
| Có yêu cầu thanh toán nhưng chưa có kết luận khi tới hạn | GET vẫn trả `AwaitResolution` khi cọc còn `PendingPayment`. Không nhắc trả lần nữa, không báo quá hạn |
| Sai tài khoản, sai tham chiếu, thiếu một đồng, sai chiều hoặc tiền đến sau hạn | Mỗi ca đều không có `Held` hay hợp đồng mới. Giữ chứng cứ để xử lý riêng. Không cộng gộp để tự chấp nhận |
| Cùng kết nối và mã giao dịch nhưng đổi số tiền trước khi đối soát | Giữ bản gốc và dấu vết mâu thuẫn. Chặn tự ghi nhận. Không chọn bản đến sau |
| Gây lỗi ghi DB sau khi chấp nhận và trước khi lưu hợp đồng ở bước 5 | Rollback về bước 4, giao dịch gốc vẫn còn, không có thông báo đã giữ. Bỏ lỗi và chạy lại bước 5 thành công đúng một lần |
| Thiếu đăng ký mẫu hoặc chạy ngoài Testing | Không có route checkout mẫu. Dịch vụ mặc định vẫn từ chối ghi `Held` và tạo hợp đồng từ cọc |

### Phạm vi kiểm thử hiện có

- Bộ thử PostgreSQL đối chiếu giao dịch gốc đã lưu với chứng cứ mẫu độc lập, kể cả phần thời gian nhỏ hơn một micro giây. Thiếu lịch sử, sai mã giao dịch hoặc có báo mâu thuẫn đều không đủ căn cứ. Sau phép đối chiếu, GET vẫn trả `PendingPayment` và `AwaitResolution`.
- Ca tạo hợp đồng dùng cọc `Held` có sẵn. Khi giao dịch tạo phiên bị hủy sau khi lưu, không còn hợp đồng, phiên, tài liệu hay thông báo mới. Thử lại thành công rồi phát lại phải giữ nguyên phiên.
- Hai ca chạy riêng. Kiểm thử xuyên suốt bước 5 đến 7 còn cần lưu liên kết giữa cọc và giao dịch được nhận, rồi kiểm tra lại liên kết đó khi khởi động lại. Web tiếp tục đọc trạng thái từ GET.
