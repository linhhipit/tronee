# Q16 | Thỏa thuận kết thúc hợp đồng sớm

**Phạm vi hiện tại.** Hai GET chi tiết [Q16](../business-flow.md) luôn được đăng ký. [Các POST lập, xác nhận và từ chối](#post-trong-testing) chỉ có trong môi trường kiểm thử cô lập `Testing` khi đăng ký riêng `ContractEarlyEndService`. Chỉ dùng dữ liệu mẫu. Chưa mở ghi Q16 cho vận hành thật, ký thật hay thanh toán thật.

## Đọc chi tiết đề nghị Q16

| Route hiện có | Người được đọc |
|---|---|
| `GET /api/contracts/{id}/early-ends/{proposalId}` | Tài khoản có quyền Tenant đang là người thuê chính |
| `GET /api/landlord/contracts/{id}/early-ends/{proposalId}` | Tài khoản có quyền Landlord đang quản lý nơi cho thuê và là chủ trên đề nghị |

Cả hai [route](../../src/Tronee.Api/Features/Contracts/ContractEndpoints.cs) dùng UUID của hợp đồng (`id`, cũng là mã yêu cầu thuê) và UUID của đề nghị (`proposalId`), không gửi body. **Cả chủ và người thuê chính hiện tại phải khớp với hai bên ghi trên đề nghị.** Sau chuyển giao, cả chủ, người thuê cũ lẫn người thuê mới đều không đọc được đề nghị của cặp cũ, kể cả khi người thuê cũ vẫn xem được hợp đồng gốc.

Đầu mỗi yêu cầu, hệ thống xác thực phiên đăng nhập và kiểm tra quyền theo vai của route. [Truy vấn](../../src/Tronee.Api/Features/Contracts/ContractQueries.EarlyEnd.cs) kiểm tra lại trạng thái xác minh (`VerifiedAt` khác `null`) và quyền theo vai của người gọi, đối chiếu hai bên, khôi phục lịch sử và đọc đề nghị trong cùng một snapshot PostgreSQL (`RepeatableRead`). GET không ghi dữ liệu, không áp dụng phụ lục và không xác nhận thay cho bên nào. Cả phản hồi thành công và lỗi dưới đây đều có `Cache-Control: no-store`.

**200 OK** trả đúng 7 trường. Ví dụ sau khi chủ xác nhận lần đầu

```json
{
  "proposalId": "ba2210a0-014c-4add-8f2f-62450dc83307",
  "status": "Pending",
  "endDate": "2027-03-15",
  "paymentPlan": "Thanh toán hóa đơn kỳ cuối theo chỉ số bàn giao.",
  "depositPlan": "Chốt cọc sau khi thanh toán đủ hóa đơn.",
  "landlordConfirmedAt": "2027-03-10T02:00:00.0000001+00:00",
  "tenantConfirmedAt": null
}
```

- `proposalId` là mã đề nghị. `status` nhận `Pending`, `Agreed`, `Declined` hoặc `Superseded`.
- `endDate` là ngày kết thúc đề xuất theo giờ Việt Nam, định dạng `YYYY-MM-DD`. Chỉ `Agreed` mới thay đổi ngày kết thúc hợp đồng.
- `paymentPlan` và `depositPlan` giữ nguyên văn phương án thanh toán và xử lý cọc.
- `landlordConfirmedAt` và `tenantConfirmedAt` là thời điểm xác nhận của từng bên theo ISO 8601, giữ chính xác đến tick. Trường của bên chưa xác nhận vẫn có mặt với giá trị `null`.

| HTTP | code | Khi nào |
|---|---|---|
| 401 | `contract_sign_in_required` | Khi xác thực đầu yêu cầu, người gọi chưa đăng nhập, phiên không hợp lệ hoặc tài khoản chưa được xác minh |
| 403 | `contract_action_forbidden` | Xác thực thành công nhưng thiếu quyền theo vai của route ngay đầu yêu cầu |
| 404 | `early_end_not_found` | Đã qua kiểm tra đầu yêu cầu nhưng trong snapshot, tài khoản người gọi không còn được xác minh hoặc không còn quyền theo vai của route. Cũng trả 404 nếu thiếu hợp đồng hoặc đề nghị tương ứng, ngoài phạm vi được xem, hai bên không khớp hoặc đề nghị bị ẩn |

Hệ thống trả cùng lỗi 404 cho cả hai bên nếu không khôi phục được lịch sử, kể cả khi dữ liệu phụ lục không đọc được, sai người ký, chữ ký quá hạn hoặc trạng thái hợp đồng mâu thuẫn với phiên ký. Phụ lục chuyển giao ở trạng thái `Signed` chưa áp dụng cũng khiến đề nghị bị ẩn từ 00:00 ngày hiệu lực theo giờ Việt Nam (UTC+7). Xem kiểm thử HTTP về [quyền đọc và mốc xác nhận](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndReads.cs) và [lỗi lịch sử ký](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndHidden.cs).

Hai bên cũng nhận 404 nếu hạn ký lưu trên hợp đồng lệch với phiên gốc, nếu không tính được hạn 48 giờ từ thời điểm mở phiên hoặc nếu có phiên ký gắn với phụ lục nháp hay đã hủy. Sau khi dữ liệu hợp lệ trở lại, hai bên có thể đọc lại đề nghị. Xem [kiểm thử phụ lục đã hủy](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndCancelled.cs).

## POST trong Testing

[ContractEndpoints](../../src/Tronee.Api/Features/Contracts/ContractEndpoints.cs) chỉ đăng ký sáu route sau khi môi trường là `Testing` **và** bộ thử đăng ký rõ ràng `ContractEarlyEndService` (ví dụ `builder.Services.AddScoped<ContractEarlyEndService>()`). [Kiểm thử đăng ký route](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndGate.cs) xác minh thiếu dịch vụ trong `Testing` hoặc có dịch vụ trong `Development` hay `Production` đều không mở POST.

| Thao tác | Tenant chính hiện tại | Landlord đang quản lý và đứng tên hợp đồng |
|---|---|---|
| Lập | `POST /api/contracts/{id}/early-ends` | `POST /api/landlord/contracts/{id}/early-ends` |
| Xác nhận | `POST /api/contracts/{id}/early-ends/{proposalId}/confirm` | `POST /api/landlord/contracts/{id}/early-ends/{proposalId}/confirm` |
| Từ chối | `POST /api/contracts/{id}/early-ends/{proposalId}/decline` | `POST /api/landlord/contracts/{id}/early-ends/{proposalId}/decline` |

Dùng Bearer token của chính bên thao tác. Hệ thống kiểm quyền theo vai của route, quyền truy cập không gian làm việc và tư cách trên hợp đồng. Khi quyết định, hai bên hiện tại còn phải khớp đề nghị. Dùng UUID trên đường dẫn như GET. [Cả ba thao tác](../../src/Tronee.Api/Features/Contracts/ContractEarlyEndEndpoints.cs) không nhận query và trả `Cache-Control: no-store` cả khi thành công lẫn khi lỗi.

**Lập đề nghị.** Gửi `Content-Type: application/json` với đúng bốn trường chuỗi như sau. Tên trường phân biệt hoa thường, không thêm, thiếu hay lặp trường.

```json
{
  "proposalId": "ba2210a0-014c-4add-8f2f-62450dc83307",
  "endDate": "2027-03-15",
  "paymentPlan": "Thanh toán hóa đơn kỳ cuối theo chỉ số bàn giao.",
  "depositPlan": "Chốt cọc sau khi thanh toán đủ hóa đơn."
}
```

Chọn UUID mới khác UUID toàn số 0. Ngày `endDate` phải đúng dạng `yyyy-MM-dd`, sau hôm nay theo giờ Việt Nam và trước ngày kết thúc hiện hành. Kỳ thuê không tính ngày này. Nếu kết thúc ngày 01/03, tháng cuối là tháng 02. Trả phòng và quyết toán vẫn theo quy trình bàn giao chung.

**Độ dài phương án.** [API](../../src/Tronee.Api/Features/Property/PropertySubmission.cs) kiểm riêng `paymentPlan` và `depositPlan`. Sau khi bỏ khoảng trắng hai đầu bằng `String.Trim()`, mỗi chuỗi phải có từ 1 đến 1.000 điểm mã Unicode và không chứa NUL. Trên Web, `😀` tính là 1 dù `length` của chuỗi là 2. [Hệ thống lưu nguyên văn](../../src/Tronee.Api/Features/Contracts/Persistence/EarlyEndPersistence.cs). Khi gửi lại cùng `proposalId`, hãy giữ cả khoảng trắng hai đầu để tránh lỗi 409.

**Xác nhận hoặc từ chối.** Gửi yêu cầu không có body, kể cả `{}` cũng bị từ chối. Mọi POST thành công trả đúng bảy trường như GET. [Kiểm thử hai vai và gửi lại](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndPost.cs) đối chiếu kết quả với GET của cả hai bên.

| Thao tác | Lần đầu | Gửi lại khi vẫn đủ quyền và qua các kiểm tra của route |
|---|---|---|
| Lập | 201 `Pending`, hai mốc xác nhận đều `null` | Cùng người lập, cùng mã và nguyên nội dung trả 200 với trạng thái hiện tại. Đổi người lập hoặc nội dung cùng mã trả 409 |
| Xác nhận | 200 `Pending` sau bên đầu, 200 `Agreed` sau bên thứ hai | Bên đã xác nhận nhận 200 khi còn `Pending` hoặc đã `Agreed`, giữ nguyên mốc cũ. Xác nhận sau từ chối trả 409 |
| Từ chối | 200 `Declined`, giữ mốc xác nhận đã có và ngày kết thúc cũ | Chính bên đã từ chối nhận 200 `Declined`. Bên còn lại từ chối tiếp hoặc từ chối sau `Agreed` nhận 409 |

Ví dụ phản hồi 200 sau xác nhận thứ hai

```json
{
  "proposalId": "ba2210a0-014c-4add-8f2f-62450dc83307",
  "status": "Agreed",
  "endDate": "2027-03-15",
  "paymentPlan": "Thanh toán hóa đơn kỳ cuối theo chỉ số bàn giao.",
  "depositPlan": "Chốt cọc sau khi thanh toán đủ hóa đơn.",
  "landlordConfirmedAt": "2027-03-10T02:00:00.0000001+00:00",
  "tenantConfirmedAt": "2027-03-10T03:00:00+00:00"
}
```

**Chuyển giao đến hạn trong lúc chờ.** Cả ba POST đều kiểm tra [phụ lục chuyển giao `Signed` chưa áp dụng](../../src/Tronee.Api/Features/Contracts/RentalContractOccupancy.cs) sau khi kiểm tra quyền truy cập không gian làm việc và ngay trước khi xử lý thao tác, kể cả khi gửi lại. Nếu đến 00:00 ngày hiệu lực (UTC+7) trong lúc chờ kiểm tra quyền hoặc truy vấn hóa đơn (nếu có), API trả `404 early_end_not_found` và không ghi thay đổi Q16.

**Phụ lục đã áp dụng.** Sau khi kiểm tra phạm vi truy cập, [dịch vụ](../../src/Tronee.Api/Features/Contracts/ContractEarlyEnd.cs) chặn cả ba POST với 409 trước khi xử lý yêu cầu lặp nếu có bất kỳ phụ lục `Applied`. Phần hóa đơn chưa dựng lại kỳ rút ngắn qua phụ lục đã áp dụng. [Ca chỉ đổi giá thuê](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndApplied.cs) cho thấy cả hai vai đều không thể lập đề nghị dù hai bên không đổi. GET vẫn theo quy tắc đọc ở trên.

| HTTP | code | Khi nào |
|---|---|---|
| 400 | `early_end_invalid` | [Query, body, mã trong JSON, ngày hoặc phương án không hợp lệ](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndInvalid.cs) |
| 401 | `contract_sign_in_required` | Thiếu phiên hoặc phiên không hợp lệ |
| 403 | `contract_action_forbidden` | Thiếu quyền theo vai của route |
| 404 | `early_end_not_found` | Không tìm thấy hợp đồng hoặc đề nghị cần quyết định, [ngoài phạm vi của vai](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndAccess.cs), chuyển giao đến hạn chưa áp dụng hoặc không khôi phục được lịch sử |
| 409 | `early_end_conflict` | Xung đột mã hoặc quyết định, đã có đề nghị đang chờ, vướng phụ lục, không đủ điều kiện lập hay xác nhận, quá hạn xác nhận, cắt kỳ đã phát hành hoặc xung đột cập nhật khi quyết định |
| 429 | `auth_rate_limited` | Vượt giới hạn ghi. Chờ theo `Retry-After` nếu có |

Khi gặp 409, tải lại hợp đồng và đề nghị đã có trước khi quyết định. Ví dụ các trường chính của lỗi

```json
{"status":409,"code":"early_end_conflict","title":"Không thể xác nhận đề nghị này. Vui lòng tải lại hợp đồng."}
```

## Thông báo và thử lại

Hệ thống chỉ gửi [thông báo Q16](notifications.md#mở-đề-nghị-kết-thúc-sớm-q16) trong ứng dụng, không gửi email. Lập đề nghị báo cho bên còn lại. Xác nhận lần đầu báo cho bên chưa xác nhận. Khi đạt `Agreed` hoặc `Declined`, mỗi bên nhận một mục riêng. [Luồng đạt thỏa thuận](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndInbox.cs) có tổng cộng bốn mục dù gửi mỗi POST hai lần. [Gửi lại từ chối](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndDeclinedInbox.cs) cũng không tạo thêm mục. Khi lập đề nghị mới, thông báo cũ vẫn trỏ tới đúng cặp `contractId` và `proposalId` ban đầu.

**Nếu ghi thông báo thất bại.** Quyết định và thông báo được ghi trong cùng giao dịch. Trong [ca lỗi ghi thông báo cho chủ](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.EarlyEndNoticeRollback.cs), POST xác nhận thứ hai trả 500. Hệ thống hoàn tác xác nhận thứ hai, thay đổi ngày kết thúc và cả hai thông báo `early-end-agreed`. Đề nghị vẫn `Pending`, giữ mốc xác nhận đầu, ngày kết thúc hợp đồng cũ và các thông báo trước đó. Web tải lại GET để kiểm tra trạng thái. Khi lỗi đã được xử lý, bên thứ hai xác nhận lại thành công thì ngày mới có hiệu lực và mỗi bên nhận đúng một thông báo kết quả. Gửi lại cùng xác nhận không tạo thêm mục.

## Điều kiện và quyền trong miền hợp đồng

- **Hợp đồng gốc.** Khi lập đề nghị, xác nhận hoặc khôi phục lịch sử Q16, phiên ký phải hoàn tất và có tài liệu cuối. Phải có đúng hai chữ ký, một của chủ và một của người thuê gốc, đúng vai trò và mã tài khoản. Mỗi chữ ký phải nằm trong một cửa sổ ký hợp lệ, kể cả đúng lúc mở và đúng hạn chót. Đề nghị có thể lập từ lúc ký đủ, kể cả sau hạn ký nếu các chữ ký hợp lệ.
- **Điều khoản hiện hành.** Khi lập và xác nhận, hợp đồng phải đang hoạt động, chưa bàn giao trả phòng và không có phụ lục ở trạng thái `Draft`, `PendingSignatures`, `AwaitingDocument`, `Signed` hoặc `Conflict`. Với từng phụ lục đã áp dụng, thời điểm lập đề nghị phải từ mốc muộn hơn giữa 00:00 ngày hiệu lực tại Việt Nam (UTC+7) và thời điểm ký đủ. Nếu có người ở cùng đã xác nhận vào ở từ ngày kết thúc mới trở đi, hệ thống chặn cả việc lập lẫn xác nhận đề nghị.
- **Hai bên hiện tại.** Chủ hoặc người thuê chính hiện tại được lập đề nghị. Chỉ hai bên hiện tại mới được đọc và quyết định trên đề nghị ghi đúng hai bên đó. Khi áp dụng phụ lục, đề nghị đang chờ chuyển sang `Superseded`. Sau chuyển giao, người thuê cũ mất quyền, người thuê mới không được đọc hoặc quyết định trên đề nghị cũ. Trong miền hợp đồng, chủ và người thuê mới có thể lập đề nghị khác từ khi phụ lục chuyển giao đã áp dụng và đủ các điều kiện trên. Khi kiểm chữ ký hợp đồng gốc, hệ thống vẫn đối chiếu với người thuê gốc.

Ví dụ trong kiểm thử miền gọi trực tiếp, không qua POST vì đã có phụ lục `Applied`. Trong ca chuyển giao giữ toàn bộ cọc và không chuyển nợ, phụ lục đã ký đủ trước ngày 01/02/2027. Người thuê mới có thể lập đề nghị ngay khi phụ lục được áp dụng lúc 00:00 ngày 01/02/2027 giờ Việt Nam (17:00 UTC ngày 31/01/2027). Lịch sử ghi đề nghị sớm hơn mốc đó bị từ chối khi khôi phục.

## Trình tự quyết định

1. Đề nghị mới có trạng thái `Pending`. Việc lập đề nghị không tính là xác nhận. Mỗi bên tự xác nhận cùng mã, ngày kết thúc, phương án thanh toán và xử lý cọc. Điều khoản và số phụ lục đã áp dụng phải giữ nguyên.
2. Quyết định mới không được sớm hơn lúc lập hoặc lần xác nhận đã ghi nhận. Hai bên có thể xác nhận cùng thời điểm, nhưng cả hai lần xác nhận phải trước 00:00 ngày kết thúc mới theo giờ Việt Nam. Xác nhận lặp của cùng một bên không tính thêm lần. Chỉ khi đủ hai xác nhận, đề nghị chuyển sang `Agreed` và ngày kết thúc mới được áp dụng.
3. Khi còn `Pending`, một trong hai bên có thể từ chối, kể cả sau một xác nhận. `Declined` giữ nguyên ngày kết thúc. Có thể lập đề nghị thay thế với mã mới ngay đúng thời điểm từ chối. Hai đề nghị không được chồng thời gian.

Việc lập và xác nhận không chuyển tiền. Theo Q16, yêu cầu đơn phương hoặc tranh chấp giữ mốc cũ và chuyển cho vận hành xử lý.

## Lưu bền nội bộ trong PostgreSQL

Mỗi đề nghị có một dòng trong `ContractEarlyEnds`, khóa chính gồm `RentalContractId` và `ProposalId`. Dòng này lưu người lập, hai bên, điều khoản tại lúc lập, `AppliedCount`, ngày đề xuất và nguyên văn hai phương án xử lý tiền. Hệ thống suy ra trạng thái từ các quyết định trên dòng đó. Mỗi hợp đồng có tối đa một đề nghị chưa bị từ chối hoặc thay thế, kể cả khi đã `Agreed`.

| Thao tác | Ghi vào `ContractEarlyEnds` | Ghi vào `RentalContracts` |
|---|---|---|
| Lập đề nghị | Thêm dòng `Pending` với `ProposedAt`, cả hai mốc xác nhận còn trống | Không ghi |
| Bên đầu tiên xác nhận | Chỉ ghi mốc của chính bên đó, `LandlordConfirmedAt` hoặc `TenantConfirmedAt`, cùng phần dư tick tương ứng | Không ghi |
| Bên còn lại xác nhận | Chỉ bổ sung mốc và phần dư của bên còn lại, giữ nguyên lần đầu | Cùng giao dịch, chỉ cập nhật `EndDate` và `UpdatedAt` khi chuyển từ `Pending` sang `Agreed` |

Xác nhận không sửa nội dung đề nghị, người lập, hai bên hay mã phụ lục thay thế. Từ chối ghi `DeclinedBy`, `DeclinedAt` và phần dư. Khi áp dụng phụ lục thay thế đề nghị đang chờ, hệ thống ghi `SupersededByAppendixId`. Không xóa lịch sử hoặc sửa quyết định đã chốt. Các ngày dự kiến trên yêu cầu thuê gốc không đổi.

**Độ chính xác thời gian.** Với thời điểm lập, từng lần xác nhận và thời điểm từ chối, hệ thống lưu mốc UTC đến microgiây nguyên và phần dư từ 0 đến 9 tick trong cột tương ứng có hậu tố `Ticks` (1 tick bằng 100 ns). Mốc tùy chọn và phần dư phải cùng có giá trị hoặc cùng trống. PostgreSQL so sánh cả cặp khi kiểm tra thứ tự, còn khi đọc, hệ thống cộng lại phần dư. Đề nghị thay thế sớm hơn lúc từ chối một tick vẫn bị chặn dù cùng microgiây. Đúng tick từ chối thì được phép lập lại.

PostgreSQL chỉ lưu thời điểm tạo phụ lục và bản ghi cư trú của người ở cùng đến microgiây, không lưu phần dư tick. Khi khôi phục, hệ thống vẫn so sánh các mốc Q16 với nhau đến từng tick.

**Ghi đồng thời và thử lại.** Giao dịch khóa đối tượng thuê rồi khóa yêu cầu thuê trước khi đọc hợp đồng. Hai xác nhận đồng thời được xử lý lần lượt và chỉ rút ngắn kỳ một lần. Lặp đúng đề nghị của cùng người lập hoặc xác nhận đã ghi khi còn `Pending` hay đã `Agreed` trả lại kết quả hiện có, giữ nguyên các mốc và phiên bản dòng.

**Chặn dữ liệu lệch.** Hạn ký lưu trên hợp đồng phải khớp với phiên ký khi đọc và ghi Q16. Trước khi rút ngắn kỳ, ngày cũ phải khớp với điều khoản lúc lập, ngày mới phải sớm hơn và không được kèm thay đổi khác trên hợp đồng, phiên ký hay chữ ký. Mỗi lệnh cập nhật phải khớp đúng một dòng với dữ liệu đã đọc, kể cả phần dư thời gian trên đề nghị. Nếu dữ liệu lệch, hệ thống dừng thao tác. Nếu giao dịch xác nhận cuối thất bại khi commit, cả lần xác nhận cuối lẫn thay đổi ngày đều được hoàn tác. Lần xác nhận đầu và ngày cũ vẫn còn để hai bên có thể thử lại.

## Kiểm tra kỳ đã phát hành

Khi lập đề nghị mới và trước **từng xác nhận mới** trên đề nghị `Pending`, dịch vụ Q16 kiểm tra hóa đơn trong cùng giao dịch, dưới cùng khóa đối tượng thuê và yêu cầu thuê như khi phát hành. Gọi `D` là ngày kết thúc đề xuất. [Truy vấn nội bộ](../../src/Tronee.Api/Features/Billing/Persistence/EarlyEndInvoices.cs) chỉ xét hóa đơn của cùng hợp đồng, bỏ qua `Cancelled`. Chỉ cần một trong hai điều kiện sau để chặn thao tác hợp lệ về mặt ngày và nội dung với kết quả nội bộ `Conflict`.

- Hóa đơn có `BillingMonth >= D`, kể cả khi không có dòng nào.
- Có ít nhất một dòng cùng `InvoiceId` và cùng `Revision` với bản hiện hành của hóa đơn có `PeriodStart >= D` hoặc `PeriodEnd > D`. Dòng của bản cũ không tham gia. Dòng bắt đầu trước `D` và kết thúc đúng `D` vẫn nằm trọn trong thời gian thuê.

Hai ca kiểm thử sau phát hành hóa đơn tháng 04/2027 qua HTTP rồi lùi đồng hồ riêng của fixture để ngày đề xuất vẫn ở tương lai. Các thao tác Q16 gọi dịch vụ nội bộ.

- [Khi lập đề nghị](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.EarlyEndOverlap.cs), kỳ từ 01/04 đến trước 01/05 chặn ngày 25/04. Hệ thống không lưu đề nghị, giữ nguyên hợp đồng, hóa đơn, phiên bản, các dòng và thông báo. Dùng lại mã chưa lưu với ngày 15/05 thì lập được đề nghị `Pending`.
- [Khi phát hành giữa hai xác nhận](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.EarlyEndConfirmBoundary.cs), chủ đã xác nhận ngày kết thúc 25/04. Xác nhận mới của người thuê bị chặn, đề nghị vẫn `Pending` và hợp đồng vẫn kết thúc ngày 01/06. Chủ xác nhận lại nhận `Found` với mốc cũ. Người thuê vẫn có thể từ chối để chuyển sang `Declined`. Dịch vụ không kiểm lại kỳ khi lặp đúng đề nghị đã lưu, lặp xác nhận đã ghi hoặc từ chối.

## Kỳ hóa đơn sau quyết định Q16

Trong fixture không có phụ lục đã áp dụng, `Pending` (kể cả khi một bên đã xác nhận) và `Declined` giữ nguyên lịch tính tiền và nhắc phát hành. Chỉ `Agreed` có lịch sử hợp lệ mới rút ngắn kỳ. Ngày kết thúc mới phải khớp với hợp đồng và là thay đổi duy nhất so với điều khoản gốc. Người thuê đứng tên hóa đơn và giá thuê vẫn giữ nguyên.

Ví dụ, hai bên đổi ngày kết thúc từ 01/06/2027 sang 15/04/2027. Kỳ cuối tính đến hết 14/04. Từ 00:00 ngày 15/04 (UTC+7), chủ hiện tại thấy việc phát hành nếu kỳ này chưa có hóa đơn còn hiệu lực. Hai xác nhận không tự phát hành hóa đơn. Xem [ví dụ xem trước, phát hành và sửa hóa đơn](invoices.md#kỳ-cuối-theo-thỏa-thuận-q16).

**QR tháng trước.** Trong [ca kiểm thử giữ chỗ QR mẫu](../../tests/Tronee.IntegrationTests/Billing/InvoicePostgresTests.EarlyEndReservation.cs), kỳ tháng 04 kết thúc trước ngày đề xuất 15/05. Sau `Agreed`, hóa đơn vẫn `Unpaid`, mã yêu cầu QR và báo có `Candidate` không đổi. Khi báo có còn chờ xử lý, ghi nhận tiền mặt mẫu vẫn bị chặn với `409 invoice_locked`.

## Lịch thuê tiếp theo và cọc mẫu (HAND-04)

**Trước ngày kết thúc mới.** Khi đề nghị còn `Pending`, kể cả đã có một xác nhận, lịch cũ vẫn giữ chỗ. Sau `Agreed`, hệ thống xét lịch theo `EndDate` của hợp đồng đã ký đủ. `DesiredStartDate` và `ExpectedEndDate` trên yêu cầu thuê gốc không đổi. Ví dụ, nếu hạn mới là 15/04, lượt bắt đầu ngày 14/04 vẫn chồng lịch, còn lượt bắt đầu ngày 15/04 có thể gửi và được chấp nhận trước ngày đó nếu đủ điều kiện.

**Từ 00:00 ngày 15/04 giờ Việt Nam (UTC+7).** Nếu bên trước chưa bàn giao, phòng vẫn là `Occupied`. Hệ thống chặn gửi mới và chấp nhận lượt bắt đầu hôm nay, kể cả khi đã ghi `ReturnedAt` nhưng hợp đồng còn `AwaitingHandover`. Chủ nhận `409 rental_period_unavailable` khi chấp nhận, yêu cầu vẫn `Pending`. Lượt bắt đầu ngày mai vẫn có thể gửi nếu không chồng lịch. Khi hợp đồng trước chuyển sang `AwaitingSettlement`, hệ thống gỡ chặn bàn giao, vẫn kiểm tra quyền, lịch khác, ngày bắt đầu, sức chứa và dữ liệu hợp đồng.

**API Web cho lượt thuê tiếp theo.** Người thuê có quyền Tenant và KYC hợp lệ gửi `POST /api/rental-requests`. Chủ có quyền Landlord chấp nhận qua `POST /api/landlord/rental-requests/{id}/accept`. Người gửi đọc [khoản cọc của lượt mới](rental-deposit.md) qua `GET /api/rental-requests/{id}/deposit`.

**Mở cọc và gọi lại.** Chỉ trong `Testing` có cấu hình quỹ mẫu, chính người gửi có quyền Tenant mới dùng `POST /api/rental-requests/{id}/deposit/sample-checkout`. Với lượt đã `Accepted`, cọc `PendingPayment`, hệ thống kiểm tra bàn giao sau khi lấy khóa tài khoản. Nếu chờ qua nửa đêm đến ngày nhận phòng mà bên trước chưa bàn giao, cả mở mới và gọi lại đều bị chặn (`409 rental_sample_checkout_unavailable`). Hai trạng thái vẫn giữ nguyên. Sau khi gỡ chặn, nếu còn hạn, quỹ mẫu hợp lệ, đủ dữ liệu hợp đồng và không có tín hiệu giao dịch cản trở, có thể mở mới hoặc nhận lại đúng mã và giờ tạo của yêu cầu thanh toán đã có. Thao tác này không thu tiền.

## Các mục cần nghiệm thu trước khi mở POST Q16 cho vận hành thật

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
- **Mã phụ lục duy nhất.** Trước khi xếp thứ tự, hệ thống từ chối khôi phục nếu một mã xuất hiện nhiều lần trong danh sách phụ lục của hợp đồng, kể cả khi hai bản khác ngày hiệu lực hoặc trạng thái. Các lần đổi điều khoản lặp lại vẫn hợp lệ nếu từng phụ lục có mã riêng và thỏa các điều kiện áp dụng.
- **Nhiều phụ lục cùng ngày hiệu lực.** Khi khôi phục lịch sử Q16, phải tìm được thứ tự dùng hết các phụ lục `Applied` của ngày đó, mỗi bản đúng một lần. Với mỗi bản, giá trị cũ của từng điều khoản được sửa và các bên phải khớp với hợp đồng ngay trước bước đó. Các thay đổi độc lập đã ký với người thuê cũ phải hoàn tất trước khi chuyển giao. Nếu chọn một bản khớp trước mắt khiến các bước sau không còn phù hợp, phải xét thứ tự khác trong cùng ngày.
- **Đề nghị bị thay thế.** Với `Superseded`, ngay sau `AppliedCount` lần áp dụng, phụ lục kế tiếp bắt buộc có đúng mã `SupersededByAppendixId`. Bản này vẫn phải khớp giá trị cũ và các bên. Không được bỏ qua mã để chọn bản khác hoặc đảo thứ tự giữa các ngày hiệu lực.
- **Đối chiếu toàn bộ lịch sử.** Thứ tự được chấp nhận phải khớp với từng đề nghị tại mốc `AppliedCount` tương ứng. Sau khi dựng lại toàn bộ lịch sử, người thuê chính và các điều khoản có lưu trên hợp đồng, kể cả ngày thanh toán và ngày kết thúc, phải khớp với dữ kiện cuối. Nếu không có thứ tự nào thỏa tất cả điều kiện, phải từ chối khôi phục. Nếu nhiều thứ tự đều phù hợp, chỉ các dữ kiện này không đủ để xác định thứ tự áp dụng thực tế.
- **Ví dụ cùng ngày.** Ngày 31/01/2027, chủ từ chối đề nghị của người thuê muốn kết thúc ngày 15/03/2027. Đề nghị giữ trạng thái `Declined`, `AppliedCount = 0` và không có mã thay thế. Ba phụ lục A, B, C được tạo theo thứ tự đó, cùng hiệu lực ngày 01/02/2027. Ngày thanh toán ban đầu là 5. Nếu áp dụng A (5 → 15) trước, cả B (5 → 10) và C (10 → 5) đều không khớp giá trị 15. Thứ tự **B, C, A** cho chuỗi **5 → 10 → 5 → 15**. Dù các bản ghi được đưa vào theo thứ tự nào, kết quả cần giữ nguyên người thuê, trạng thái `Declined` và ngày kết thúc 01/05/2027, với ngày thanh toán là 15.
- **Mốc lập và từng lần xác nhận.** Tại mỗi mốc, hệ thống kiểm các phụ lục đang mở, đang xung đột hoặc được áp dụng sau bước đó, cùng các bản ghi cư trú có ngày vào ở từ ngày kết thúc đề xuất trở đi. Khi khôi phục từ PostgreSQL, hệ thống chỉ coi trở ngại đã có trước và bác lịch sử nếu microgiây tạo trở ngại sớm hơn microgiây chứa mốc Q16 đang xét. Trong cùng microgiây, dữ liệu lưu không đủ để xác định thứ tự. Khi ghi, trở ngại đang có vẫn chặn việc lập và xác nhận, kể cả trong cùng microgiây. Một bên vẫn có thể từ chối đề nghị sau khi phát sinh trở ngại.
- **Phụ lục về sau bị rút hoặc bị từ chối.** Với mỗi phụ lục `Withdrawn` hoặc `Declined` được tạo trong một microgiây sớm hơn mốc đang xét, hệ thống vẫn kiểm phiên ký và các chữ ký. Nếu phiên mở hoặc có chữ ký sau mốc đó, phụ lục khi ấy vẫn còn mở và lịch sử bị từ chối. Nếu thiếu thời điểm đóng, không suy diễn phụ lục còn mở chỉ từ thời điểm tạo và trạng thái cuối.
- **Ví dụ cùng microgiây.** Bên đầu tiên xác nhận khi phần dư là 7 tick, sau đó chủ tạo nháp phụ lục khi phần dư là 8 tick trong cùng microgiây. Khi đọc lại từ PostgreSQL, đề nghị vẫn là `Pending` và giữ nguyên lần xác nhận đầu. Khi phụ lục đó được áp dụng, đề nghị chuyển sang `Superseded`. Đọc lại lịch sử phải thấy `SupersededByAppendixId` đúng bằng mã phụ lục vừa áp dụng.
- Sau `Agreed`, ngày mới là mốc để kiểm phụ lục tiếp theo. Phụ lục gia hạn phải ký đủ trước 00:00 giờ Việt Nam ngày kết thúc đang có hiệu lực. Người ở cùng xác nhận sau khi gia hạn được kiểm theo hạn mới.

Nếu thiếu chứng từ, lịch sử mâu thuẫn hoặc ngày kết thúc hay người thuê chính dựng lại không khớp với hợp đồng, quá trình khôi phục dừng.
