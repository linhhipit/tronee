# Người ở cùng và khoảng cư trú cho Web

**Chưa có route HTTP để mời, xác nhận hoặc liệt kê người ở cùng.** Các thao tác này mới có trong `OccupancyService` nội bộ. Web chưa thể gọi các thao tác này. Trường `occupants` của dự thảo phụ lục chỉ là tổng số người theo thỏa thuận. Lưu dự thảo không thêm tài khoản hay kết thúc khoảng ở.

## Quy tắc trong miền hợp đồng

- Chủ trọ hoặc người thuê chính hiện tại có thể mời khi hợp đồng ở trạng thái `Signed` hoặc `Active` và chưa đến ngày kết thúc. Ngày vào phải thuộc thời hạn hợp đồng. Không mời chủ trọ hoặc người thuê chính hiện tại.
- Chỉ tài khoản được mời mới có thể xác nhận. Lời mời chưa tạo liên kết. Mời lại cùng tài khoản, cùng ngày vào trên cùng hợp đồng hoặc xác nhận lại cùng lời mời không tạo bản ghi trùng.
- Chủ trọ và người thuê chính hiện tại xem được các liên kết của hợp đồng. Tài khoản khác chỉ thấy khoảng ở của mình. `ContractOccupants` lưu người ở cùng đã xác nhận, có cả lịch sử. Danh sách này không cho biết tổng số người thực tế.
- Tính từ `MoveInDate` đến trước `MoveOutDate`. Ngày ra để trống khi khoảng ở còn mở. Cùng tài khoản không được ở chồng khoảng trên một hợp đồng. Phụ lục giảm người đóng khoảng ở được chỉ định từ ngày hiệu lực. Khi hợp đồng kết thúc, đóng các khoảng còn mở kể cả khi bàn giao muộn.
- Khi xác nhận, kiểm tra từng giai đoạn từ ngày vào đến hết thời hạn thuê. Mỗi giai đoạn dành một chỗ cho người thuê chính, người ở cùng đồng thời tối đa là `OccupantCount - 1`. Nếu có giai đoạn hết chỗ hoặc người được mời đứng tên thanh toán trong giai đoạn đó, từ chối liên kết. Khi tính phí theo đầu người, hệ thống dùng số người trên hợp đồng từng giai đoạn và kiểm tra sức chứa phòng.

Khi xác nhận lần đầu, hệ thống dùng cùng một thời điểm để kiểm hạn và ghi nhận. Từ 00 giờ ngày kết thúc theo giờ Việt Nam, hệ thống từ chối xác nhận mới. Gửi lại xác nhận đã thành công trả về khoảng ở đã ghi.

Trước khi lưu, miền kiểm tra các phụ lục đã ký theo thứ tự hiệu lực. Nếu phụ lục giảm tổng xuống một người từ ngày 05/01, một khoảng ở mới kéo dài qua ngày đó bị từ chối. Nếu B sẽ trở thành người thuê chính từ 05/01, B có thể xác nhận khoảng ở bắt đầu trước 05/01 khi còn chỗ. Khoảng ở đó chỉ đóng khi áp dụng chuyển giao. B không thể xác nhận khoảng ở cùng mới bắt đầu từ 05/01 trở đi.

## Quyền tài chính (D57-151, D57-190)

Cư trú không tự cấp quyền xem thông tin tài chính, ký hay xác nhận thanh toán. Với [API hóa đơn](invoices.md), người thuê chỉ xem hóa đơn mang `BillToUserId` của mình, kể cả sau khi rời đi. Chủ trọ chỉ xem trong phạm vi quản lý.

Khi chuyển giao có hiệu lực, người đứng hợp đồng vào ngày cuối thuộc kỳ trả cả kỳ. Ví dụ, nếu B thay A từ 10/06 thì tháng 5 vẫn thuộc A dù phát hành sau chuyển giao, tháng 6 thuộc B. B không kế thừa nợ hay quyền xem hóa đơn của A.

## Đối chiếu kiểm thử

- [ContractLifecycleTests](../../tests/Tronee.UnitTests/Contracts/ContractLifecycleTests.cs) kiểm tra xác nhận đúng tài khoản, gửi lặp, quyền đọc hóa đơn và ngày đóng khoảng ở.
- [OccupancyBillingTests](../../tests/Tronee.UnitTests/Billing/OccupancyBillingTests.cs) kiểm tra thay đổi số người trong tháng, thiếu dữ liệu và vượt sức chứa.
