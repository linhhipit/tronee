# Người ở cùng và khoảng cư trú cho Web

## Hợp đồng HTTP cho lời mời và khoảng cư trú

Dùng `Authorization: Bearer <token>`. Mọi phản hồi, kể cả lỗi, đều có `Cache-Control: no-store`. Các ID trong ví dụ là GUID giả.

| Phương thức và đường dẫn | Ai được dùng | Thành công |
|---|---|---|
| `POST /api/contracts/{id}/occupancy-invitations` | Tenant là người thuê chính hiện tại của hợp đồng | 202, không có body |
| `POST /api/landlord/contracts/{id}/occupancy-invitations` | Landlord là chủ trọ quản lý hợp đồng | 202, không có body |
| `GET /api/contracts/occupancy-invitations/{invitationId}` | Tenant được mời, khi lời mời còn hợp lệ | 200, đúng bốn trường của lời mời |
| `POST /api/contracts/occupancy-invitations/{invitationId}/confirm` | Tenant được mời | 200, khoảng cư trú |
| `GET /api/contracts/occupancies/{occupancyId}` | Tenant xem khoảng cư trú của chính mình | 200, kể cả khi khoảng ở đã đóng |

### Gửi lời mời

Hai route POST gửi lời mời dùng `{id}` của hợp đồng và `Content-Type: application/json`. Không gửi query string. Body chỉ gồm hai trường bắt buộc, đúng tên và không lặp. `userId` là GUID khác giá trị toàn số 0 của tài khoản được mời. `moveInDate` là ngày vào theo định dạng `yyyy-MM-dd`.

```json
{
  "userId": "ea79fe02-4444-4939-a36a-99d316440e58",
  "moveInDate": "2027-04-01"
}
```

Khi người gửi có quyền, hợp đồng sẵn sàng và dữ liệu hợp lệ, Web luôn nhận **202 trống**, kể cả khi gửi lặp, tài khoản không tồn tại, không phù hợp hoặc người gửi tự mời mình. Web có thể hiển thị “Đã tiếp nhận yêu cầu”. Phản hồi này không cho biết tài khoản có tồn tại hay lời mời có được tạo.

### Xem lời mời

Thông báo trong ứng dụng `OccupantInvited` dành cho người được mời ở workspace `Tenant`. Sau khi [kiểm tra quyền mở thông báo](notifications.md#mở-lời-mời-ở-cùng), dùng `hint.id` làm `invitationId` trong GET khi `hint.type` là `occupancy-invitation` và workspace là `tenant`. Luồng này không gửi email và không yêu cầu thêm bước KYC.

Ví dụ `GET /api/contracts/occupancy-invitations/ff9fddea-60e7-47cb-a237-1c799096cbcf` không có body. Phản hồi 200 chỉ gồm các trường sau, với `createdAt` theo UTC.

```json
{
  "invitationId": "ff9fddea-60e7-47cb-a237-1c799096cbcf",
  "contractId": "fee1abe5-3eca-45de-aec8-16d817a57c12",
  "moveInDate": "2027-04-01",
  "createdAt": "2027-03-28T08:30:00Z"
}
```

### Xác nhận và xem khoảng cư trú

Khi người được mời đồng ý, gọi `POST /api/contracts/occupancy-invitations/{invitationId}/confirm` **không có query string và không có body**, kể cả `{}` hay một dấu cách. Máy chủ kiểm tra lại quyền và sức chứa khi giữ khóa. Xem được lời mời không có nghĩa là đã giữ chỗ.

Lần xác nhận đầu tiên thành công tạo một khoảng ở và một [thông báo OccupantChanged](notifications.md#mở-khoảng-cư-trú) cho chính người xác nhận. GET lời mời lúc này trả 404 `contract_not_found`. Dùng `occupancyId` (bằng `invitationId`) để xem lại qua `GET /api/contracts/occupancies/{occupancyId}`. Người gửi lời mời không được xem khoảng ở của người khác qua API này.

POST xác nhận và GET chi tiết đều trả 200 với đúng năm trường. Ví dụ cho lời mời ở trên, `createdAt` là thời điểm xác nhận lần đầu theo UTC. Các ngày dùng định dạng `yyyy-MM-dd`. Khi khoảng ở còn mở, `moveOutDate` có giá trị `null`.

```json
{
  "occupancyId": "ff9fddea-60e7-47cb-a237-1c799096cbcf",
  "contractId": "fee1abe5-3eca-45de-aec8-16d817a57c12",
  "moveInDate": "2027-04-01",
  "moveOutDate": null,
  "createdAt": "2027-03-28T09:00:00Z"
}
```

Nếu mất phản hồi, người được mời có thể gửi lại cùng POST xác nhận. Hai lần xác nhận cùng một lời mời, kể cả đồng thời, chỉ tạo một khoảng ở và một thông báo. Sau khi khoảng ở đóng, cả POST gửi lại và GET chi tiết vẫn trả 200 với ngày ra đã lưu (ví dụ `"moveOutDate": "2027-04-02"`) và `createdAt` ban đầu. Gửi lại không mở lại khoảng ở.

### Mã lỗi

| HTTP | Mã | Khi nào |
|---|---|---|
| 400 | `contract_invalid_occupancy_invitation` | POST gửi lời mời có query string, thiếu kiểu nội dung JSON, sai cấu trúc JSON, thiếu hoặc thừa trường, GUID không hợp lệ hoặc ngày sai định dạng hay không tồn tại. |
| 400 | `contract_invalid_occupancy_confirmation` | POST xác nhận có query string hoặc body không rỗng. |
| 401 | `contract_sign_in_required` | Cần đăng nhập lại. |
| 403 | `contract_action_forbidden` | Tài khoản không có quyền vào workspace của tuyến đã gọi. |
| 404 | `contract_not_found` | Gửi lời mời cho hợp đồng không tồn tại hoặc ngoài phạm vi của người gửi. GET lời mời, POST xác nhận hoặc GET khoảng ở với ID không tồn tại hoặc thuộc người khác. GET lời mời đã xác nhận. GET hoặc xác nhận lần đầu với lời mời hết hạn hoặc người mời mất quyền. |
| 409 | `contract_occupancy_unavailable` | POST gửi lời mời khi hợp đồng chưa sẵn sàng hoặc ngày vào hợp lệ nhưng trước ngày bắt đầu hay từ ngày kết thúc hợp đồng trở đi. POST xác nhận khi xung đột sức chứa hoặc trùng khoảng ở. Nếu hai người cùng xác nhận cho chỗ cuối, một người nhận 200, người kia nhận 409 mà không thấy thông tin của người được nhận. |

### Quyền theo từng đợt đứng tên

Web phải kiểm tra lại bằng GET mỗi lần mở, kể cả khi đã có mã lời mời. Ví dụ trong fixture, A mời C, chuyển giao cho B rồi nhận lại hợp đồng từ B. C không thể mở lời mời của A từ đợt đầu. Cả GET lời mời và POST xác nhận lần đầu đều trả 404 `contract_not_found` khi A đã quay lại, kể cả nếu còn chỗ. Nếu A gửi lại cho C cùng ngày vào, POST gửi lời mời hợp lệ vẫn trả 202 trống và không tạo lời mời hay thông báo mới. A có thể mời người khác trong đợt mới. Lời mời riêng của chủ trọ cho D vẫn được xét độc lập nếu chủ còn quản lý hợp đồng và D còn đủ điều kiện.

Trong lúc phụ lục chuyển giao đã ký tới ngày hiệu lực nhưng chưa áp dụng, POST gửi lời mời của người thuê chính trả 404 `contract_not_found`, POST của chủ quản lý trả 409 `contract_occupancy_unavailable` và cả GET lời mời lẫn POST xác nhận lần đầu đều trả 404. Chuyển giao trong ví dụ chỉ được dựng trong fixture kiểm thử.

Khi kiểm thử luồng này, cần kiểm tra cả GET và hai lần kiểm tra đích ở [hộp thư](notifications.md#mở-lời-mời-ở-cùng). Sau khi khóa đối tượng thuê và yêu cầu thuê, máy chủ phải đối chiếu lịch sử chuyển giao, hạn ký và quyền Tenant hiện tại của người nhận. Cả ba lần đọc đều phải giữ nguyên hợp đồng, không gọi `SaveAsync` trên hợp đồng. Không dùng kết quả kiểm tra trước khi chờ khóa để cấp quyền.

## Phạm vi nội bộ

Liệt kê người ở cùng và đóng khoảng ở là thao tác nội bộ, chưa có route HTTP. Quyền xem danh sách nội bộ không mở rộng quyền GET chi tiết cá nhân.

Trường `occupants` của dự thảo phụ lục chỉ là tổng số người theo thỏa thuận. Lưu dự thảo không thêm tài khoản hay kết thúc khoảng ở.

### Ghi ngày ra trong fixture

Trong fixture kiểm thử, luồng nội bộ `ApplyDueAsync` áp dụng phụ lục đã ký đến ngày hiệu lực hoặc xử lý hợp đồng hết hạn. Web không tự đặt ngày ra và không nên suy ra khoảng ở đã đóng chỉ vì đã đến hạn. Chưa có tác vụ chạy theo lịch cho luồng này trong môi trường thực. Trong CI, `tronee_runtime` không có quyền `UPDATE` trên `ContractOccupants` để ghi ngày ra.

Khi lưu một khoảng đã có, hệ thống chỉ cho phép ghi ngày ra sau ngày vào và sớm hơn ngày ra cũ nếu đã có. Mỗi thay đổi ngày ra được lưu tạo một [thông báo đóng khoảng ở](notifications.md#mở-khoảng-cư-trú) trong ứng dụng cho chính người ở cùng. Xử lý lại cùng `occupancyId` và cùng ngày ra giữ nguyên ID các thông báo.

Ví dụ, [fixture hết hạn hợp đồng](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.OccupancyEnd.cs) xử lý muộn một ngày. Hợp đồng chuyển sang `AwaitingHandover`, còn `moveOutDate` là ngày kết thúc hợp đồng. Web dùng [GET chi tiết](#xác-nhận-và-xem-khoảng-cư-trú) với cùng `occupancyId` để đọc ngày này.

Nếu [ghi thông báo đóng thất bại](../../tests/Tronee.IntegrationTests/Contracts/ContractPostgresTests.OccupancyEndRollback.cs), toàn bộ giao dịch bị hoàn tác. Trong ví dụ hết hạn, hợp đồng giữ trạng thái cũ, `moveOutDate` vẫn là `null` và hộp thư giữ nguyên thông báo xác nhận. Khi xử lý lại thành công, hệ thống ghi ngày ra và thêm đúng một thông báo đóng chưa đọc.

## Lưu lời mời và bảo toàn lịch sử

Migration thứ 22 (`20261230010800_AddOccupancyInvitations`) tạo bảng `ContractOccupancyInvitations`. Trong CI, vai trò `tronee_runtime` chỉ có quyền `SELECT` và `INSERT` trên cả `ContractOccupancyInvitations` và `ContractOccupants`.

Mỗi lời mời chỉ được ghi một lần cho cùng hợp đồng, tài khoản được mời và ngày vào. Khi tải lại hợp đồng, lời mời giữ nguyên ID, người mời (`IssuerId`), thời điểm tạo (`CreatedAt` theo UTC) và ngày vào (`MoveInDate`). Khi xác nhận, khoảng ở trong `ContractOccupants` dùng cùng ID với lời mời. Các khoảng ở cũ không có lời mời vẫn được giữ nguyên.

Khi chạy `Down`, migration lấy khóa `ACCESS EXCLUSIVE` trên bảng lời mời rồi kiểm tra dữ liệu với ảnh chụp mới ở `READ COMMITTED`. Migration dừng trước khi xóa bảng nếu mức cô lập là `REPEATABLE READ` hoặc `SERIALIZABLE`, hoặc nếu còn bất kỳ lời mời nào.

Khi giữ khóa đối tượng thuê và yêu cầu thuê, dịch vụ đối chiếu hạn ký đã lưu trên hợp đồng với hạn của phiên ký được khôi phục. Nếu không khớp, dịch vụ từ chối mời và xác nhận, đồng thời trả danh sách rỗng khi truy vấn. Thao tác xem danh sách không bao giờ ghi lại hợp đồng.

## Quy tắc trong miền hợp đồng

- Chủ trọ hoặc người thuê chính hiện tại có thể mời khi hợp đồng ở trạng thái `Signed` hoặc `Active` và chưa đến ngày kết thúc. Ngày vào phải thuộc thời hạn hợp đồng. Không mời chủ trọ hoặc người thuê chính hiện tại.
- Chỉ tài khoản được mời mới có thể xác nhận. Lời mời chưa tạo liên kết. Mời lại cùng tài khoản, cùng ngày vào trên cùng hợp đồng hoặc xác nhận lại cùng lời mời không tạo bản ghi trùng.
- Trong danh sách nội bộ, chủ trọ và người thuê chính hiện tại xem được các liên kết của hợp đồng. Tài khoản khác chỉ thấy khoảng ở của mình. `ContractOccupants` lưu người ở cùng đã xác nhận, có cả lịch sử. Danh sách này không cho biết tổng số người thực tế.
- Tính từ `MoveInDate` đến trước `MoveOutDate`. Ngày ra để trống khi khoảng ở còn mở. Cùng tài khoản không được ở chồng khoảng trên một hợp đồng. Phụ lục giảm người đóng khoảng ở được chỉ định từ ngày hiệu lực. Khi hợp đồng kết thúc, đóng các khoảng còn mở kể cả khi bàn giao muộn.

## Kiểm tra khi xác nhận

Từ 00 giờ ngày kết thúc theo giờ Việt Nam, hệ thống từ chối xác nhận mới. Lần xác nhận đầu dùng cùng một thời điểm để kiểm tra hạn và ghi nhận. Xác nhận lại trả về khoảng ở đã ghi.

1. **Theo lịch sử hợp đồng đã áp dụng**, hệ thống kiểm tra từng giai đoạn từ ngày vào đến trước ngày kết thúc. Mỗi giai đoạn dành một chỗ cho người thuê chính, tối đa `OccupantCount - 1` người ở cùng. Nếu có giai đoạn hết chỗ hoặc người được mời (B) đã đứng tên thanh toán trong bất kỳ giai đoạn nào, hệ thống từ chối xác nhận.
2. **Với các phụ lục chưa áp dụng**, hệ thống chỉ dự phóng các bản `Signed` theo thứ tự ngày hiệu lực. Phụ lục tăng số người chỉ mở thêm chỗ khi chuyển sang `Applied`. Nếu B sắp nhận chuyển giao từ 05/01, B chỉ có thể xác nhận khi còn chỗ và ngày vào trước 05/01. Chỉ khi áp dụng chuyển giao, hệ thống mới đóng khoảng ở của B với ngày ra là 05/01.

Theo [APPX-03](../business-flow.md#6-hợp-đồng-chữ-ký-phụ-lục-và-cư-trú), nếu giá trị cũ không còn khớp, hệ thống bỏ qua toàn bộ phụ lục khi dự phóng và tiếp tục xét các bản sau. Ví dụ, bản đầu đổi giá thuê từ 3 lên 4 triệu đồng. Bản thứ hai cũng lấy giá cũ 3 triệu để đổi lên 5 triệu và giảm từ hai người xuống một. Vì giá đã là 4 triệu, cả hai thay đổi của bản thứ hai đều bị bỏ qua. Nếu bản thứ ba chỉ giảm từ hai người xuống một, hệ thống vẫn từ chối khoảng ở mới trùng với thời gian áp dụng giới hạn một người.

**Vào đúng ngày kết thúc hợp đồng hiện hành**, chỉ phụ lục kéo dài thời hạn hợp đồng mới có thể có hiệu lực. Hệ thống xét lần lượt theo ngày hiệu lực, thời điểm tạo rồi mã phụ lục. Ví dụ, hợp đồng hết hạn ngày 01/05. Bản gia hạn trước đó chuyển sang `Conflict` khi áp dụng vì giá thuê cũ không còn khớp, nên ngày kết thúc vẫn là 01/05. Khi dự phóng, hệ thống bỏ qua bản chỉ đổi số người từ 01/05 nhưng vẫn xét bản gia hạn hợp lệ tiếp theo có cùng ngày hiệu lực.

Hệ thống dự phóng hai lịch cư trú, một lịch không có người mới và một lịch có thêm người mới. Nếu phụ lục đã xung đột ở lịch thứ nhất, hệ thống bỏ qua bản đó ở cả hai lịch và vẫn xét các giới hạn hợp lệ về sau. Nếu phụ lục hợp lệ ở lịch thứ nhất nhưng thêm người mới khiến phụ lục không thể áp dụng, hệ thống từ chối xác nhận. Phép so sánh này không kiểm tra chính sách tài chính hay các điều kiện khác ngoài miền cư trú.

Ví dụ, hợp đồng cho phép 4 người, hiện có người thuê chính, B và C. Hai phụ lục đã ký giảm giới hạn xuống 3 người từ 01/04 rồi 2 người từ 15/04. Cả hai cùng chỉ định kết thúc một khoảng ở của C. Ngày 31/03, D vẫn có thể xác nhận vào ở mà không làm đóng sớm khoảng ở của C. Khi áp dụng bản đầu ngày 01/04, hệ thống mới đóng khoảng đó. Đến 15/04, bản sau chuyển sang `Conflict` vì khoảng ở của C đã đóng. Hợp đồng vẫn cho phép 3 người.

Phụ lục `AwaitingDocument` còn chờ tệp cuối nên chưa hoàn tất và chưa giữ chỗ. Sau khi có tệp cuối và phụ lục chuyển sang `Signed`, hệ thống kiểm tra lại các khoảng ở lúc áp dụng. Nếu khoảng ở vừa xác nhận khiến số người vượt giới hạn mới, phụ lục chuyển sang `Conflict`.

## Lời mời khi chuyển giao

Từ 00 giờ Việt Nam ngày chuyển giao, nếu cả ba bên đã ký nhưng phụ lục còn chờ tệp cuối (`AwaitingDocument`) hoặc đang chờ áp dụng (`Signed`), chỉ chủ xem được toàn bộ danh sách. Các tài khoản khác chỉ thấy khoảng ở của chính mình. Hệ thống tạm chặn mời và xác nhận mới. Sau khi áp dụng, người thuê mới xem được danh sách. Lời mời của chủ trọ vẫn được xét theo các điều kiện xác nhận ở trên.

Lời mời đang chờ của A trước khi chuyển giao cho B mất hiệu lực, kể cả khi B chuyển giao lại cho A. Gửi lại cùng tài khoản và ngày vào bị từ chối để giữ nguyên người mời ban đầu. Chủ trọ và B cũng không thể thay người mời bằng cách gửi lại cho cùng tài khoản và ngày vào. Chưa có luồng cấp lại lời mời này.

Với mỗi phụ lục đã áp dụng chuyển quyền thuê chính từ A sang người khác, hệ thống lấy mốc muộn hơn giữa 00 giờ ngày hiệu lực theo giờ Việt Nam và thời điểm có chữ ký cuối. Lời mời của A phải được tạo sau tất cả các mốc này. Nếu thời điểm tạo rơi vào cùng một microsecond với một mốc theo độ chính xác của PostgreSQL, hệ thống từ chối lời mời.

## Quyền tài chính

Khi tính phí theo đầu người, hệ thống dùng số người trên hợp đồng từng giai đoạn và kiểm tra sức chứa phòng.

Cư trú không tự cấp quyền xem thông tin tài chính, ký hay xác nhận thanh toán. Qua [API hóa đơn](invoices.md), người thuê chỉ [được xem hóa đơn](../business-flow.md#quyền-xem-và-lịch-sử-hóa-đơn) mang `BillToUserId` của mình, kể cả sau khi rời đi. Chủ trọ chỉ xem trong phạm vi quản lý.

Theo [Q11 về phát hành hóa đơn](../business-flow.md#tạo-và-phát-hành), người đứng tên hợp đồng vào ngày cuối thuộc kỳ trả cả kỳ. Ví dụ, nếu B thay A từ 10/06 thì tháng 5 vẫn thuộc A dù phát hành sau chuyển giao, tháng 6 thuộc B. B không kế thừa nợ hay quyền xem hóa đơn của A.

## Đối chiếu kiểm thử

- [ContractLifecycleTests](../../tests/Tronee.UnitTests/Contracts/ContractLifecycleTests.cs) kiểm tra xác nhận đúng tài khoản, gửi lặp, quyền đọc hóa đơn và ngày đóng khoảng ở.
- [ContractLifecycleTests.OccupancyIssuer](../../tests/Tronee.UnitTests/Contracts/ContractLifecycleTests.OccupancyIssuer.cs) kiểm tra lời mời của chủ trọ và người thuê chính khi chuyển giao và khi người thuê cũ quay lại, kể cả khi tệp cuối đến muộn.
- [OccupancyBillingTests](../../tests/Tronee.UnitTests/Billing/OccupancyBillingTests.cs) kiểm tra thay đổi số người trong tháng, thiếu dữ liệu và vượt sức chứa.
