# Giữ cọc mẫu và tạo hợp đồng

**Web không có API xác nhận tiền vào.** [Mở yêu cầu cọc mẫu](rental-deposit.md) chỉ dùng trong Testing. Sau khi mở, khách đọc `GET /api/rental-requests/{id}/deposit`. Với `PendingPayment` và `AwaitResolution`, tiếp tục chờ, không nhắc đóng cọc lần nữa. Chỉ chuyển sang xem hợp đồng khi GET trả `Held` và `ViewContract`. Không có nút “Tôi đã chuyển tiền”.

- `DepositDue` nhắc đóng cọc. `DepositReconciled` có thể là đang kiểm tra, đã giữ, hết hạn hoặc ngoại lệ. Khi nhận thông báo, Web đọc lại GET. Dòng ngân hàng `Candidate` cũng chưa xác nhận cọc.
- Chỉ bộ thử được đưa chứng cứ mẫu độc lập vào dịch vụ nội bộ. Khách, chủ và JavaScript không được cung cấp chứng cứ để đổi trạng thái. Không cấp thêm quyền ghi hợp đồng cho tài khoản runtime mặc định.
- Mỗi ca dùng PostgreSQL 17 cô lập, máy chủ `Testing`, một `SampleDepositFund`, kết nối và tài liệu mẫu, đồng hồ điều khiển được. Không dùng DEV, tiền thật, khóa nhà cung cấp hay chữ ký thật.

## Luồng dự kiến và cách bộ thử gọi

Ca [SampleAcceptanceCommitsWithContractAndReplaysAfterRestart](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.Acceptance.cs) dùng Bearer token riêng của khách và chủ. Bảng mô tả các điều kiện cần kiểm, không phải kết quả chạy. `{id}` là ID yêu cầu thuê, cũng là ID cọc và hợp đồng.

| Bước | Luồng dự kiến | Cách ca xuyên suốt thực hiện |
|---|---|---|
| 1 | Khách đọc `GET /api/rental-requests/terms?roomId={roomId}` rồi [gửi yêu cầu thuê](README.md#1-yêu-cầu-thuê) | Lấy giá cho hai người, số tiền cọc, ngày thanh toán và nội quy từ GET để gửi trong `seenTerms`. `POST /api/rental-requests` phải trả 201, lấy `id` từ phản hồi |
| 2 | Chủ gọi `POST /api/landlord/rental-requests/{id}/accept` không body. Khách đọc cọc, dự kiến `PendingPayment` và `PaymentUnavailable` | Bộ thử gửi POST không body và kiểm tra 200, `Accepted`. Khách kiểm trạng thái, hành động và số tiền cọc từ GET |
| 3 | Khách mở `POST /api/rental-requests/{id}/deposit/sample-checkout` với JSON `{}`, không query | Bộ thử dừng POST đầu trước khi ghi, kiểm tra POST sau đang chờ khóa PostgreSQL rồi cho tiếp tục. Hai POST phải trả 200 cùng `paymentRequestId`, đúng số tiền và `sampleOnly = true`. GET tiếp theo trả `AwaitResolution` |
| 4 | Ghi nhận tiền vào đúng mã và tài khoản trước hạn, cọc vẫn chờ | `PaymentStore.ObserveAsync` lưu riêng giao dịch 8.000.000 VND, kiểm tra `Recorded` và `Candidate`. Không gọi HTTP xác nhận |
| 5 | Đối soát, giữ cọc và tạo hợp đồng trong cùng giao dịch DB | Gọi nội bộ `ApplyReconciledTransactionAsync` qua `SampleAcceptanceRepository`. Thử sai chứng cứ, gây lỗi sau khi lưu phiên ký rồi thử lại như mô tả dưới đây |
| 6 | Khách đọc lại cọc. Khách và chủ đọc hợp đồng và phiên ký | Kiểm tra GET 200 cho `/api/contracts/{id}`, `/api/contracts/{id}/signing` và hai đường dẫn tương ứng dưới `/api/landlord/contracts`. Cùng ID hợp đồng `PendingSignatures` và cùng phiên `AwaitingSignatures` |
| 7 | Phát lại sau khi khởi động lại, không ghi trùng | Bộ thử giữ DB và cấp lại lịch sử chứng cứ mẫu. Máy chủ mới nhận lại cùng báo có với kết quả `Replay`, đối soát hai lần song song rồi phục vụ GET ở bước 6 |

### Điều kiện đối soát và thử lại

- Sai `EvidenceId` phải trả `ReconciliationUnavailable` nội bộ. Khi bộ thử ném lỗi sau khi lưu phiên ký nhưng trước commit, GET phải trả `PendingPayment`. Yêu cầu thanh toán và giao dịch gốc vẫn còn. Không có liên kết nhận tiền, hợp đồng, tệp, phiên, `DepositReconciled` hay `ContractReady`.
- Hai lần giữ cọc đồng thời với chứng cứ đúng và mỗi lần đối soát sau khởi động lại phải trả `Held`. Chỉ có một liên kết, một hợp đồng, một tệp, một phiên, một thông báo `DepositReconciled` và hai `ContractReady`. ID yêu cầu thanh toán, giao dịch và phiên ký phải giữ nguyên. Sau rollback chưa có email sẵn sàng ký trong hàng đợi. Sau khi giữ cọc và phát lại, mỗi bên có một email trong hàng đợi. Bộ thử không gửi thư.
- Sau phát lại, bộ thử dùng chính phiên đó cho [hai POST ký mẫu](sample-signing.md). Khi chưa có bản cuối, phiên vẫn ở `Finalizing`. Sau đối soát với hai xác nhận và bản cuối mẫu, cả hai bên phải đọc được `Completed`. Cuối ca, bộ thử loại bỏ liên kết mẫu trong schema riêng. Chỉ còn trạng thái `Held` thì đối soát phải dừng, không được tự tạo lại liên kết.

## Ví dụ GET khoản cọc

Các ngày giờ chỉ để minh họa. Với chủ chấp nhận lúc `2027-01-04T02:00:00Z`, phản hồi 200 dự kiến ở bước 3 và 4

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

Đặt `search_path` vào đúng schema thử của ca này. Chạy đoạn sau trong psql với biến `rental_id` bằng ID ở bước 1. Chỉ đọc các bảng hiện có. Từ bước 2, truy vấn phải trả đúng một dòng, kể cả khi chưa có hợp đồng.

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

Bốn cột đếm theo thứ tự trên phải là `0/0/0/0` ở bước 2, `1/0/0/0` ở bước 3, `1/1/0/0` ở bước 4 và `1/1/1/1` ở bước 5 đến 7. Đối chiếu trạng thái, tiền và hạn với GET.

Riêng ca xuyên suốt tạo bảng `"SampleAccepted"` trong schema thử sau bước 4. Kiểm tra thêm `"RentalRequestId"` (khóa chính) và `"TransactionId"` (duy nhất) trong bảng này. Sau rollback phải có 0 dòng, sau commit và phát lại phải có đúng 1 dòng nối cọc với giao dịch gốc. Bảng này không thuộc schema mặc định.

## Các tình huống cần kiểm tra riêng

Chỉ người gửi yêu cầu có quyền Tenant được mở cọc mẫu. Thiếu quyền Tenant trả 403 `rental_action_forbidden`. Ca chủ mở thay khách dưới đây dùng tài khoản qua được bước kiểm tra quyền nhưng không sở hữu yêu cầu.

| Dữ liệu thay đổi trên bản thử riêng | Kết quả cần kiểm |
|---|---|
| Chưa đăng nhập, khách khác, chủ thử mở thay khách, khách gửi thêm `amount` hoặc `paid` | Lần lượt 401 `rental_sign_in_required`, 404 `rental_request_not_found` cho hai tài khoản ngoài phạm vi, 400 `rental_invalid_request` cho body thừa. Không phát sinh yêu cầu thanh toán |
| Mở lần đầu đúng hạn hoặc sau hạn | 409 `rental_sample_checkout_unavailable`. GET trả `DeadlineReached` khi vẫn `PendingPayment` và chưa có tín hiệu |
| Có yêu cầu thanh toán nhưng chưa có kết luận khi tới hạn | GET vẫn trả `AwaitResolution` khi cọc còn `PendingPayment`. Không nhắc trả lần nữa, không báo quá hạn |
| Sai tài khoản, sai tham chiếu, thiếu một đồng, sai chiều hoặc tiền đến sau hạn | Mỗi ca đều không có `Held` hay hợp đồng mới. Giữ chứng cứ để xử lý riêng. Không cộng gộp để tự chấp nhận |
| Cùng kết nối và mã giao dịch nhưng đổi số tiền trước khi đối soát | Giữ bản gốc và dấu vết mâu thuẫn. Chặn tự ghi nhận. Không chọn bản đến sau |
| Thiếu đăng ký mẫu hoặc chạy ngoài Testing | Không có route checkout mẫu. Dịch vụ mặc định vẫn từ chối ghi `Held` và tạo hợp đồng từ cọc |

Ca kiểm tra chứng cứ riêng đối chiếu cả phần thời gian nhỏ hơn một micro giây. Thiếu lịch sử, sai mã giao dịch hoặc có báo mâu thuẫn đều không đủ căn cứ. Chỉ đối chiếu chứng cứ không làm thay đổi `PendingPayment` và `AwaitResolution`.


## Chạy lại trên máy thử

Chạy mười ca trong môi trường thử cô lập với dữ liệu tổng hợp. Hai ca dùng Kestrel trên loopback, tám ca còn lại dùng TestServer trong tiến trình.

- [Ca HTTP qua Kestrel](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.Loopback.cs) tự cấp tài khoản, phòng và tài khoản nhận cọc mẫu. Máy chủ chỉ nghe tại `127.0.0.1` trên cổng tạm trong lúc chạy. Bộ thử đăng nhập qua HTTP, thực hiện các bước 1–3, kiểm 401 khi thiếu đăng nhập, 403 với Admin, 404 với khách khác và 400 khi gửi thêm `approved`. Hai lần mở hợp lệ phải dùng lại một mã. Khi kết thúc vẫn là `PendingPayment` và `AwaitResolution`, chưa có giao dịch ngân hàng hay hợp đồng.
- Ca [SampleCheckoutAndSignaturesShareOneLoopbackHost](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.LoopbackSigning.cs) dùng một máy chủ Kestrel duy nhất tại `127.0.0.1` trên cổng tạm từ lúc đăng nhập và mở cọc đến khi cả hai bên kiểm tra thông báo tất toán mẫu. Chỉ fixture cung cấp chứng cứ tiền vào và tài liệu cuối qua dịch vụ nội bộ. Hai lần đối soát khoản thu đều phải trả `Held`. Khách và chủ ký qua HTTP rồi đọc lại cùng `sessionId`, từ `AwaitingSignatures` đến `Completed`.
  - [Sau khi ký](sample-signing.md#sau-khi-ký-trên-cùng-máy-chủ-kestrel), hợp đồng phải chuyển sang `Active` đúng 00:00 ngày bắt đầu theo giờ Việt Nam. Với hóa đơn kỳ đầu do chủ phát hành, người thuê gửi hai lần yêu cầu [giữ chỗ `sample-qr`](sample-invoice-qr.md) cho cùng `revision` và nhận cùng `paymentRequestId`. Fixture ghi nhận báo có mẫu qua dịch vụ nội bộ. Ở mức `Candidate`, hóa đơn vẫn là `Unpaid`. Chỉ sau khi [xác minh khớp](sample-invoice-transfer.md), fixture mới gọi dịch vụ nội bộ để chốt khoản thu và chuyển hóa đơn sang `Paid`. Từ kỳ thứ hai đến hết kỳ cuối, chủ phát hành từng hóa đơn và [xác nhận thu tiền mặt mẫu](sample-cash.md) qua HTTP.
  - Chủ ghi nhận trả phòng rồi gửi lại cùng chứng cứ mẫu. Cả hai lần và GET chi tiết của chủ và khách phải cho cùng `returnedAt`. Hợp đồng vẫn ở `AwaitingHandover`, cọc vẫn ở `Held`.
  - Trên cùng máy chủ, chủ đề xuất chia 3.000.000 đồng cho chủ và 5.000.000 đồng cho khách. Khách và chủ lần lượt xác nhận cùng bản qua HTTP. Fixture dùng dịch vụ nội bộ của máy chủ này để lập và đối soát lần lượt hai lệnh chi mẫu. Không có API HTTP để cung cấp chứng từ, phê duyệt, ghi lệnh hay gửi kết quả chi. Không chuyển tiền thật.
  - Sau khi đối soát đủ 8.000.000 đồng, [GET `review` và kiểm tra thông báo Q15](sample-signing.md#sau-khi-ký-trên-cùng-máy-chủ-kestrel) theo từng vai. Cả hai bên phải thấy `payoutStatus` là `Paid`. Sau `resolve`, thông báo tất toán của mỗi bên vẫn có `readAt` là `null`.
- Ca xuyên suốt dùng TestServer trong tiến trình. Sau bước 7, bộ thử hoàn tất ký mẫu, kích hoạt hợp đồng, phát hành [hóa đơn kỳ đầu và thử hai cách thanh toán](invoices.md#kiểm-thử-thanh-toán-mẫu-sau-khi-phát-hành). Mỗi biên nhận chỉ có trong bộ mô phỏng tương ứng. Sau khi kiểm cả hai GET vẫn trả `Unpaid`, bộ thử chuyển sang bước [xác nhận tiền mặt mẫu qua HTTP](sample-cash.md) trên cùng hóa đơn và schema riêng. Chủ gửi hai lần cùng phiên bản. Chủ và khách phải đọc được `Paid` và cùng `paidAt`. Mỗi bên nhận đúng một thông báo kết quả trên hóa đơn này sau cả hai lần gửi. Trong hai cách thử trên, chỉ bước HTTP ghi trạng thái đã trả trong cơ sở dữ liệu thử.
- Từ tháng tiếp theo, bộ thử dùng cùng hợp đồng và hai tài khoản để phát hành rồi thanh toán từng hóa đơn còn lại. Với kỳ cuối, tháng tính tiền là tháng chứa ngày ngay trước `endDate`. Trước 00:00 giờ Việt Nam ngày `endDate` một giây, chủ chưa thể phát hành hóa đơn kỳ cuối. Từ đúng mốc đó, chủ có thể phát hành nếu dữ liệu đã đủ. Bộ thử chạy bước cập nhật vòng đời và đọc lại PostgreSQL để kiểm tra hợp đồng chuyển từ `Active` sang `AwaitingHandover`. Đây là trạng thái chờ bàn giao.
- Bộ thử đối chiếu các hóa đơn dưới khóa của hợp đồng trước và sau khi thu kỳ cuối. Các kỳ trước phải là `Paid`, kỳ cuối chuyển từ `Outstanding` sang `Paid` trong dữ liệu đối chiếu nội bộ. Trên API, trạng thái tương ứng của hóa đơn là `Unpaid` và `Paid`. Tiền cọc vẫn ở `Held`. Thanh toán xong các hóa đơn chưa chứng minh đã trả phòng hoặc hoàn cọc.
- Ca xuyên suốt thứ hai `SampleDepositCheckoutTests.TenantObjectionStillBlocksRetryAfterFailedPayout` kiểm tra [lệnh chi thất bại](sample-failed-attempt.md). Khách phản đối bản 6 khi lệnh còn `Pending`. Sau khi tra cứu được `Failed` với phí 300 đồng do Tronee chịu, phản đối vẫn chặn thử lại trên bản 6. Chủ có thể lập bản 7 theo số tiền thực nhận, không tính lệnh thất bại hay phí vào số đã chi.
- Cũng trong ca thứ hai, [bản 8 chia cọc và đối soát đến khoản cuối](sample-payout-cases.md#đối-soát-5750000-đồng-còn-lại-trên-bản-8). Khi bộ thử ghi lệnh cuối cho khách, GET chi tiết hợp đồng trả `Completed` nhưng cọc trong schema thử vẫn `Held`. GET `review` trả `PartiallyPaid`, khách còn 3.500.000 đồng ở lệnh `Pending`. Chỉ sau khi đối soát thành công, cọc mới sang `Settled` và `review` trả `Paid` với `sampleOnly = true`, không còn `inFlight`. Chủ đã nhận 3.000.000 đồng, khách đã nhận 5.000.000 đồng trong sổ mẫu. Chỉ fixture trong `Testing` ghi và đối soát lệnh. Không có API HTTP thực hiện hai thao tác này, dòng ngân hàng đi hay chuyển tiền thật.
- Ca xuyên suốt thứ ba `SampleDepositCheckoutTests.FinalRetryCanResplitAfterTenantObjection` kiểm tra nhánh khác trên bản 8. Lần chi 3.500.000 đồng cuối cho khách trả về `Failed`. Khách phản đối khi lần thử thứ hai còn `Pending`. Sau khi đối soát lần này cũng cho kết quả `Failed`, chủ gửi lại cùng nội dung thì bản 8 vẫn là `Disputed`. Chủ lập bản 9 chia đều 4.000.000 đồng mỗi bên. Sau khi hai bên xác nhận lại, bộ thử trừ số đã nhận (chủ 3.000.000 đồng, khách 1.500.000 đồng) và chỉ chi tiếp 1.000.000 đồng cho chủ, 2.500.000 đồng cho khách. Đối soát thành công cả hai khoản, GET `review` trả `Paid`. Hợp đồng vẫn `Completed` từ lúc ghi lệnh cuối lần đầu trên bản 8.
- Ca xuyên suốt thứ tư `SampleDepositCheckoutTests.InvoiceDisputeAfterPendingAllowsLookupAndBlocksRetryAfterFailure` kiểm tra trường hợp khách chỉ [phản đối hóa đơn](sample-invoice-disputes.md) khi lệnh chi cho chủ đang `Pending`. Không bên nào phản đối đề xuất chia cọc bản 6. [GET `review`](sample-proposal-review.md) của cả hai bên phải trả `invoiceStatus = Disputed`, `responseStatus = Confirmed` và cả hai cờ `landlordConfirmed`, `tenantConfirmed` vẫn là `true`. Bộ thử vẫn tra cứu được [lệnh đã ghi](sample-payout-attempts.md). Sau khi lệnh chuyển sang `Failed`, tranh chấp hóa đơn còn mở vẫn chặn thử lại với mã mới.

Trong các ca TestServer, khi bước sang kỳ mới, bộ thử đăng nhập riêng cho chủ và khách. Khi kiểm tra việc trả phòng và phản đối trong cùng kỳ cuối, bộ thử dùng lại phiên còn hiệu lực của từng bên. Hạn mức yêu cầu HTTP và các bước kiểm tra JWT vẫn giữ nguyên.

Ba [ca chi cọc mẫu](sample-payout-cases.md) chạy độc lập trên TestServer để kiểm tra việc đọc lại sau khi khởi động lại máy chủ. Ca Kestrel giữ nguyên máy chủ suốt luồng. Mỗi ca bắt đầu với sổ chi trống và đề xuất bản 1 cho khoản cọc 8.000.000 đồng. Chủ và khách đều phải xác nhận bản 1, kể cả bên được chia 0 đồng. Sau đó, bộ thử chỉ lập và đối soát lệnh cho từng phần dương. Bên nhận 0 đồng không có lệnh chi.

| Ca kiểm thử | Chủ nhận (đồng) | Khách nhận (đồng) | Số lệnh chi mẫu |
|---|---:|---:|---:|
| `CleanSplitPaysBothParties` | 3.000.000 | 5.000.000 | 2 |
| `CleanRefundPaysOnlyTenant` | 0 | 8.000.000 | 1 |
| `CleanAllocationPaysOnlyLandlord` | 8.000.000 | 0 | 1 |

Ca thứ mười dùng TestServer. `CompletedDisputesPreserveBothFinalOutcomes` kiểm tra [hai lệnh cuối trên hai bản chia](sample-payout-cases.md#phản-đối-hai-bản-chia-khi-lệnh-cuối-đang-xử-lý). Ở bản 1, chủ nhận 3.000.000 đồng rồi phản đối khi lệnh trả khách 5.000.000 đồng còn `Pending`. Lệnh chuyển qua `Unknown` rồi `Failed` với phí 300 đồng. Ở bản 2, chủ nhận thêm 1.000.000 đồng. Khách phản đối khi lệnh trả khách 4.000.000 đồng còn `Pending`. Lệnh chuyển qua `Unknown` rồi `Succeeded` với phí 400 đồng. Cả hai lệnh cho chủ đều thành công với phí 0 đồng.

Không có địa chỉ máy chủ thường trực cho trình duyệt. Mười ca kiểm tra API, chưa kiểm giao diện Web. Kiểm tra kết quả TRX để phát hiện trường hợp bộ chạy bỏ qua fixture.

Chạy từ thư mục gốc repo bằng Bash, Python 3 và .NET SDK 10.0.405 (`global.json` tắt roll-forward), có nguồn gói theo lockfile. Máy thử phải cấp riêng biến `TroneeFixtures__IdentityPostgres` qua môi trường cho DB trống dùng một lần, đã xác minh đích, không có dữ liệu thật. Không ghi chuỗi kết nối vào lệnh, log hoặc repo. Tên biến và việc đặt Testing **không kiểm được đích DB**. Nếu chưa xác minh cô lập thì dừng. Chỉ cần role thử có CONNECT, CREATE trên DB đó để sở hữu schema tạm và chạy migration trong đó. Không dùng superuser cho test, không nới quyền runtime ở môi trường khác.

```bash
(
  set -eu
  umask 077
  : "${TroneeFixtures__IdentityPostgres:?Missing isolated PostgreSQL 17 fixture}"
  export DOTNET_ENVIRONMENT=Testing ASPNETCORE_ENVIRONMENT=Testing
  export TRONEE_RUN_PROPERTY_POSTGRES_FIXTURE=1
  results=$(mktemp -d)
  printf 'TRX %s/journey.trx\n' "$results"
  git rev-parse HEAD
  dotnet restore Tronee.slnx --locked-mode
  dotnet test tests/Tronee.IntegrationTests/Tronee.IntegrationTests.csproj \
    -c Release --no-restore -m:1 -p:UseSharedCompilation=false \
    --filter 'FullyQualifiedName=Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests.SampleAcceptanceCommitsWithContractAndReplaysAfterRestart|FullyQualifiedName=Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests.SampleCheckoutOverLoopbackUsesOnlyAuthenticatedHttp|FullyQualifiedName=Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests.SampleCheckoutAndSignaturesShareOneLoopbackHost|FullyQualifiedName=Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests.TenantObjectionStillBlocksRetryAfterFailedPayout|FullyQualifiedName=Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests.FinalRetryCanResplitAfterTenantObjection|FullyQualifiedName=Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests.InvoiceDisputeAfterPendingAllowsLookupAndBlocksRetryAfterFailure|FullyQualifiedName=Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests.CleanSplitPaysBothParties|FullyQualifiedName=Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests.CleanRefundPaysOnlyTenant|FullyQualifiedName=Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests.CleanAllocationPaysOnlyLandlord|FullyQualifiedName=Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests.CompletedDisputesPreserveBothFinalOutcomes' \
    --results-directory "$results" --logger 'trx;LogFileName=journey.trx'
  python3 - "$results/journey.trx" <<'PYTHON'
import sys
from xml.etree import ElementTree

prefix = "Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests."
names = [
    prefix + "SampleAcceptanceCommitsWithContractAndReplaysAfterRestart",
    prefix + "SampleCheckoutOverLoopbackUsesOnlyAuthenticatedHttp",
    prefix + "SampleCheckoutAndSignaturesShareOneLoopbackHost",
    prefix + "TenantObjectionStillBlocksRetryAfterFailedPayout",
    prefix + "FinalRetryCanResplitAfterTenantObjection",
    prefix + "InvoiceDisputeAfterPendingAllowsLookupAndBlocksRetryAfterFailure",
    prefix + "CleanSplitPaysBothParties",
    prefix + "CleanRefundPaysOnlyTenant",
    prefix + "CleanAllocationPaysOnlyLandlord",
    prefix + "CompletedDisputesPreserveBothFinalOutcomes",
]
root = ElementTree.parse(sys.argv[1])
rows = root.findall("./{*}Results/{*}UnitTestResult")
counts = root.find("./{*}ResultSummary/{*}Counters")
if sorted((row.get("testName"), row.get("outcome")) for row in rows) != sorted((n, "Passed") for n in names):
    sys.exit("Expected all ten tests to pass once")
if [counts.get(k) for k in ("total", "executed", "passed", "failed", "notExecuted")] != ["10", "10", "10", "0", "0"]:
    sys.exit("Unexpected TRX counts")
print("PASS", *names)
PYTHON
)
```

Giữ TRX trên máy thử vì tệp có thể chứa nhật ký nội bộ. Khi báo kết quả, chỉ cần SHA và số ca đạt, trượt hoặc bị bỏ qua.

## Sau hóa đơn cuối

Trong ca xuyên suốt dùng TestServer, chủ thử [xác nhận đã nhận lại phòng](sample-return.md). Khi giao dịch bị hủy ở bước commit, hợp đồng vẫn giữ phòng và hộp thư chưa có kết quả bàn giao. Hai yêu cầu đồng thời với cùng chứng cứ phải trả về một thời điểm. Chủ và người thuê đọc lại được thời điểm đó. Phòng vẫn được giữ trong `AwaitingHandover`.

Tiếp theo, bộ thử dùng TestServer riêng với cùng schema PostgreSQL của fixture để kiểm tra [đề xuất chia cọc mẫu](sample-deposit-proposals.md). Chủ gửi bản 1 đề xuất trả toàn bộ cọc cho khách, rồi gửi bản 2 có phần khấu trừ cho chủ. Từ bản 1, hợp đồng phải chuyển sang `AwaitingSettlement` và ngừng giữ phòng. Cọc vẫn ở `Held`.

Sau khi khởi động lại TestServer, khách phải đọc được bản 2. Khi chủ gửi lại đúng yêu cầu tạo bản 1, POST phải trả bản 1 và cả hai bên vẫn phải đọc được bản 2 qua GET. Bộ thử kiểm tra lại trạng thái hợp đồng, việc giữ phòng và cọc trong cùng schema. Ca này không chi tiền. Trong bộ thử, [khách và chủ xác nhận riêng](sample-deposit-confirmations.md) bản 2, khách trước và chủ sau.

Bộ thử tiếp tục gửi đồng thời hai yêu cầu giống nhau để lập bản 3. Hai cờ xác nhận đều trở về false. Bộ thử từ chối khóa cũ và kiểm tra hai lần xác nhận đồng thời của chủ chỉ ghi một dòng. Chủ và khách đều mở được đề xuất mới nhất từ thông báo của từng bản, kể cả thông báo bản 1. Nếu mất quyền xem giữa lúc mở và lúc xác nhận, máy chủ từ chối đánh dấu đã đọc. Khi thiếu chứng từ thu cọc gốc, cả hai GET đề xuất trả 404 và POST trả 409. Ba bản đã ghi vẫn còn nguyên, cọc vẫn ở `Held`.

Trong [ca phản đối mẫu](../../tests/Tronee.IntegrationTests/Rentals/SampleDepositCheckoutTests.Objections.cs), cả hai bên đã xác nhận bản 3. Khách gửi đồng thời hai [yêu cầu phản đối](sample-deposit-objections.md) giống nhau. Sau khi khởi động lại, gửi lại cùng lý do đã bỏ khoảng trắng hai đầu với khóa mới vẫn chỉ ghi một phản đối của khách. Chủ có thể phản đối riêng với `reason` bằng `null`. Chỉ dùng lý do giả và không ghi lý do vào nhật ký.

Ngay từ phản đối đầu tiên, GET `confirmations` phải giữ cả hai cờ bằng `true`. POST `confirmations` của cả hai bên phải trả 409 `contract_confirmation_unavailable` với cả khóa cũ lẫn khóa mới. Hợp đồng vẫn ở `AwaitingSettlement`, cọc vẫn ở `Held` và không phát sinh chi.
