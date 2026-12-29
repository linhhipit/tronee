# Luồng nghiệp vụ MVP Tronee

Đặc tả đích cho BA, FE, BE và QA. Tiến độ triển khai từng ca được theo dõi riêng. Dùng mã case để gắn tiêu chí nghiệm thu với task. [Schema database MVP](database/tronee-mvp-schema.md) là tài liệu tra cứu field và quan hệ. Tài liệu này quy định hành vi theo những quyết định hiện có. Mục [Cần chốt](#cần-chốt) ghi các nhánh còn thiếu quy tắc và gói công việc bị ảnh hưởng. Chỉ triển khai hành vi đã rõ. Gói chứa quyết định mở có thể làm các phần độc lập và dừng tại nhánh bị chặn.

## 1. Actor và quyền

| Actor | Phạm vi |
| --- | --- |
| Khách | Xem và tìm tài sản/phòng được công khai. |
| Tenant | Tài khoản mặc định của người đăng ký. Tìm, lưu, liên hệ chủ trọ và thực hiện giao dịch thuê theo điều kiện của từng bước. Có thể nộp hồ sơ tài sản đầu tiên để trở thành Landlord (D57-146). |
| Landlord | Có toàn bộ khả năng thuê như Tenant. Quản lý tài sản, phòng và giao dịch của mình. Khi Landlord đi thuê, quyền của họ trong giao dịch đó là quyền bên thuê. |
| Admin | Được cấp quyền riêng cho từng nhóm thao tác và phạm vi theo D57-149. |
| Người thuê chính | Đứng tên, ký, nhận hóa đơn và chịu trách nhiệm theo hợp đồng. Quyền này gắn với hợp đồng hoặc hóa đơn cụ thể. |
| Người ở cùng | Cư trú theo hợp đồng. Nếu có tài khoản và đủ điều kiện thì có thể đánh giá và được lấy vào danh sách lúc tạo nhanh nhóm chat. Quyền cư trú tự nó không cấp quyền ký hoặc xác nhận thanh toán. |
| Hệ thống và hệ thống tích hợp | Thực hiện tác vụ tự động. BE xác thực callback, kiểm tra chủ thể, đối tượng và trạng thái trước khi công nhận kết quả. |

API kiểm tra quyền dựa trên actor và quan hệ với bản ghi ở mỗi thao tác, kể cả khi mở từ thông báo, chat hoặc URL trực tiếp. UI hiển thị trạng thái và hành động theo dữ liệu BE trả về. Quyết định về giá, khả dụng, chữ ký và tiền nằm ở BE. Sự kiện bên ngoài có thể đến lặp, đến muộn hoặc sai thứ tự. Phải kiểm tra trạng thái hiện hành và tránh tạo thêm nghĩa vụ, giao dịch hay chứng cứ khi xử lý lặp.

**Cổng quản trị và quyền Admin (D57-149).** MVP có cổng quản trị Web responsive. Web phục vụ Người thuê, Chủ trọ và Admin. Android và iOS phục vụ Người thuê và Chủ trọ. Admin có thể dùng trình duyệt di động được hỗ trợ với cùng yêu cầu bảo mật. App Admin native triển khai sau MVP.

- Cấp quyền theo đặc quyền tối thiểu cho quản lý tài khoản, xác minh hồ sơ chủ trọ, duyệt tài sản, quản lý danh mục và dữ liệu tham chiếu, hỗ trợ khách hàng, xử lý tranh chấp, đối soát tài chính, duyệt ngoại lệ tài chính và duyệt lệnh chi (D57-149).
- Bắt buộc MFA cho Admin. BE kiểm tra quyền thao tác và phạm vi trên từng bản ghi, hồ sơ. Giấy tờ định danh, tài liệu riêng tư và dữ liệu tài chính chỉ truy cập khi có quyền rõ ràng cho mục đích tương ứng. Áp dụng tách nhiệm vụ khi luồng yêu cầu. Mọi thao tác quản trị có audit, truy vết được người thực hiện, thời điểm, đối tượng và căn cứ quyết định, gồm phê duyệt ngoại lệ. Giữ giới hạn tiền thật, kích hoạt provider và triển khai thương mại hiện hành (D57-149).

| Case | Given | When | Then |
| --- | --- | --- | --- |
| ADMIN-01 | Admin hỗ trợ có quyền trên một hồ sơ và đã hoàn thành MFA | Mở hồ sơ được phép rồi thử mở giấy tờ định danh hoặc duyệt lệnh chi ngoài quyền | BE cho phép thao tác trong phạm vi hồ sơ, ghi audit và từ chối các thao tác ngoài quyền, kể cả khi gọi API trực tiếp. Phiên chưa hoàn thành MFA bị chặn vào cổng (D57-149). |

## 2. Tài khoản, đăng nhập và KYC

1. Luồng tài khoản đích gồm đăng ký, xác minh/gửi lại email, đăng nhập, làm mới phiên, đăng xuất, xem tài khoản và đăng nhập/liên kết Google. Người dùng đặt mật khẩu trên form đăng ký và mở link để xác minh email trước khi đăng nhập bằng mật khẩu. Nếu Google trả email đã có tài khoản Tronee, người dùng đăng nhập theo phương thức cũ rồi liên kết Google. Email trùng không tự gộp tài khoản. Tài khoản mới luôn là Tenant, kể cả tạo qua Google. Dùng định danh bên cung cấp để nhận diện liên kết đăng nhập ngoài. Facebook là hướng mở rộng.
2. Giữ một kết quả xác minh danh tính hiện hành. Nếu provider yêu cầu làm lại một bước, người dùng tiếp tục tại bước đó theo khả năng của phiên. Tronee lưu kết quả và thông tin cần cho nghiệp vụ, giấy tờ KYC gốc do provider xử lý. Tên pháp lý đã xác minh không có chức năng tự sửa.
3. Một giấy tờ chỉ gắn với một tài khoản, kể cả khi tài khoản thay giấy tờ để xác minh lại. Số giấy tờ hiện hành được mã hóa. Tra trùng bằng mã HMAC từ nước cấp, loại và số đã chuẩn hóa. Phát hiện cùng người dùng CCCD và hộ chiếu trên hai tài khoản vẫn cần quyết định và kiểm tra provider.
4. Người dùng phải có KYC còn hiệu lực khi **gửi yêu cầu thuê** hoặc **nộp hồ sơ đăng ký trở thành chủ trọ**. Khi giấy tờ hết hạn, yêu cầu xác minh lại trước hai thao tác này. Tài khoản giữ role hiện tại và quyền đối với hợp đồng hiện có. Khi kết quả mới hợp lệ, cập nhật danh tính hiện hành. Nếu tên pháp lý mới khác tên cũ, chuyển xử lý sai lệch trước khi cập nhật tên. Trường hợp đang chờ ký áp dụng quy tắc tại mục 6.
5. Khi Admin có quyền duyệt hồ sơ tài sản đầu tiên, tài khoản Tenant chuyển sang Landlord trong cùng quyết định duyệt. Tài khoản có thể dùng cả workspace Người thuê và Chủ trọ theo quyền hiện hành. Khi nhận kết quả duyệt, giữ workspace và thao tác đang dùng. Thông báo duyệt mở kết quả đăng ký trong ngữ cảnh Người thuê. Người dùng chọn hành động **Chuyển sang Chủ trọ** để sang workspace Chủ trọ. Hồ sơ bị từ chối không đổi role (D57-146, D57-149).
6. **Quy tắc Google đã chốt, chờ triển khai.** Khi tạo tài khoản mới qua Google, Tronee xác minh email ngay nếu ID token hợp lệ thỏa cả hai điều kiện. Claim `email_verified` là `true`, đồng thời địa chỉ có đuôi `@gmail.com` hoặc token có claim `hd` của Google Workspace. Với email bên thứ ba như Outlook, Tronee gửi link xác minh riêng và chỉ ghi `AuthUsers.VerifiedAt` sau khi người dùng mở link hợp lệ. Đăng nhập/liên kết tiếp tục nhận diện tài khoản Google theo `sub`. [Tài liệu Google](https://developers.google.com/identity/gsi/web/reference/html-reference#credential).
7. **Yêu cầu phối hợp phiên giữa các tab.** Các thao tác đăng nhập bằng mật khẩu hoặc Google, làm mới phiên và đăng xuất được xếp lượt giữa các tab cùng origin. Trình duyệt dùng Web Locks khi có và dùng IndexedDB khi Web Locks thiếu. Nếu cơ chế dự phòng cũng không khả dụng, FE báo chưa thể đồng bộ phiên để người dùng thử lại.

8. Người dùng có thể chủ động chuyển giữa các workspace được phép bất cứ lúc nào. Ghi nhớ workspace được chọn rõ gần nhất theo cặp thiết bị và tài khoản. Lần đăng nhập sau khôi phục lựa chọn nếu quyền còn hiệu lực. Thiết bị mới mặc định Người thuê. Nếu lựa chọn cũ mất quyền, về workspace còn được phép (D57-146).
9. Với hồ sơ đăng ký chủ trọ bị từ chối, người nộp mở **Tài khoản → Đăng ký chủ trọ** để xem lý do và thông tin đã nộp, sửa rồi gửi lại. BE kiểm tra chủ hồ sơ và điều kiện KYC hiện hành trước khi chuyển Rejected → Pending (D57-146).

| Case | Given | When | Then |
| --- | --- | --- | --- |
| AUTH-01 | Người dùng chưa có tài khoản | Hoàn tất luồng tạo tài khoản qua mật khẩu hoặc Google | Tài khoản mới có role Tenant. |
| AUTH-02 | Một giấy tờ đã được tài khoản A xác minh | Tài khoản B dùng lại giấy tờ đó | B không được xác minh bằng giấy tờ này. |
| AUTH-03 | Người dùng chưa có KYC hợp lệ hoặc giấy tờ đã hết hạn | Gửi yêu cầu thuê hoặc nộp hồ sơ đăng ký trở thành chủ trọ | BE chặn nộp. Tronee hướng dẫn xác minh hoặc xác minh lại rồi tiếp tục. |
| AUTH-04 | Tenant sở hữu hồ sơ tài sản đầu tiên đang Pending | Admin duyệt hồ sơ | Tài sản thành Hidden và tài khoản thành Landlord, vẫn gửi yêu cầu thuê được khi đủ điều kiện. Workspace và thao tác đang dùng giữ nguyên. Người dùng có thể chọn **Chuyển sang Chủ trọ** từ thông báo duyệt (D57-146). |
| AUTH-05 | Email đã gắn với tài khoản Tronee chưa liên kết Google | Người dùng đăng nhập lần đầu bằng Google cùng email | Yêu cầu đăng nhập bằng phương thức hiện có rồi liên kết Google. |
| AUTH-06 | ID token hợp lệ của tài khoản Google mới có `email_verified=true` và email Gmail hoặc claim `hd` | Tạo tài khoản qua Google | Tronee ghi nhận email đã xác minh ngay. Chờ triển khai. |
| AUTH-07 | Tài khoản Google mới dùng email bên thứ ba và có `email_verified=true` | Tạo tài khoản qua Google, sau đó mở link xác minh hợp lệ do Tronee gửi | Tronee chỉ ghi `VerifiedAt` sau khi xác minh link. Chờ triển khai. |
| AUTH-08 | Web Locks thiếu, IndexedDB khả dụng và một tab đang làm mới phiên | Người dùng đăng nhập ở tab thứ hai | Tab thứ hai đợi thao tác đang chạy kết thúc rồi mới gửi yêu cầu đăng nhập. Cần kiểm thử E2E khi triển khai. |
| AUTH-09 | A đã chọn Chủ trọ trên thiết bị X, chưa chọn trên thiết bị Y | A đăng nhập lại trên X và Y, hoặc B đăng nhập trên X | X khôi phục lựa chọn của A nếu còn quyền, Y mặc định Người thuê. B dùng lựa chọn riêng. Khi quyền Chủ trọ của A bị thu hồi, X về workspace A còn được phép (D57-146). |
| AUTH-10 | Hồ sơ đăng ký chủ trọ của A bị từ chối | A mở Tài khoản → Đăng ký chủ trọ, xem lý do và dữ liệu đã nộp, sửa rồi gửi lại | Hồ sơ chuyển Rejected → Pending khi A còn đủ điều kiện. Tài khoản khác không mở được hồ sơ của A. Nếu KYC hết hạn, hướng dẫn xác minh lại trước khi nộp (D57-146). |

## 3. Đăng ký và vận hành tài sản

### Hồ sơ, duyệt và công khai

- Admin quản lý loại tài sản và dữ liệu địa giới. Loại Khu trọ dùng mô hình theo phòng. Loại Nhà nguyên căn cho thuê toàn bộ. Loại tài sản mở rộng dùng cùng quy tắc xác minh quyền sở hữu hoặc quyền cho thuê. Tỉnh và xã/phường lấy từ catalog. Ghim tọa độ trên bản đồ để người xem hình dung vị trí. Tìm theo bán kính là khả năng mở rộng.
- Người nộp điền dữ liệu tài sản, mô tả, địa chỉ, tọa độ và tải chứng cứ quyền sở hữu hoặc quyền cho thuê. Giấy tờ pháp lý của tài sản lưu riêng tư. Lớp 1 dùng provider quét tín hiệu giả mạo. Lớp 2 do Admin đối chiếu quyền cho thuê và ra quyết định. Lượt quét chưa đủ làm căn cứ tự công khai tài sản. Giữ nguyên file đã dùng để duyệt. Xử lý lỗi và cảnh báo theo Q03. Danh mục giấy tờ và khả năng của provider cần kiểm thử trên mẫu thật.
- Vòng đời tài sản là Pending → Hidden nếu Admin có quyền duyệt, hoặc Pending → Rejected nếu từ chối. Sau khi sửa, chủ hồ sơ có thể gửi lại về Pending. Với hồ sơ đăng ký chủ trọ bị từ chối, người nộp tiếp tục từ Tài khoản → Đăng ký chủ trọ theo AUTH-10 (D57-146, D57-149). Sau duyệt, Landlord đổi Hidden ↔ Published. Hidden chặn công khai và nhận yêu cầu mới cho tài sản và phòng con. Tài sản không có trạng thái bảo trì riêng.
- Landlord không sửa địa chỉ hoặc tọa độ đã duyệt. Cập nhật catalog hệ thống được phép đổi cách hiển thị hoặc ánh xạ mã đã xác nhận, giữ quyết định duyệt. Ánh xạ mơ hồ cần xử lý trước khi chuyển mã. Bản hợp đồng đã phát hành giữ nguyên địa chỉ đã in.
- Chỉ tài sản và phòng dùng xóa mềm. Chặn xóa khi còn giữ khoảng thuê hoặc nghĩa vụ thuê đang hiệu lực. Xóa mềm tài sản chặn công khai, tạo phòng và yêu cầu mới cho khu, giữ lịch sử các giao dịch cũ.

### Phòng, giá, tiện ích và tương tác

- Landlord tạo phòng trong tài sản theo phòng. Người thuê xem diện tích, tầng và giá. Chế độ giá cố định dùng giá phòng. Chế độ theo số người dùng bậc giá. BE áp giá từ cấu hình phù hợp với số người trong yêu cầu, không nhận giá do FE tự quyết.
- Phòng tách cờ hiển thị công khai (`IsPublished`, mặc định ẩn khi tạo mới) khỏi trạng thái vận hành (`Available`, `Reserved`, `Occupied`, `Maintenance`) theo D57-159. Chủ trọ ẩn hoặc hiện phòng ở mọi trạng thái vận hành; công khai cần đủ điều kiện theo Q04, còn ẩn luôn được phép. Khi ẩn, trạng thái `Reserved`, `Occupied`, `Maintenance` và các cam kết thuê hiện có giữ nguyên. Phòng ẩn không xuất hiện trên kênh công khai và chặn yêu cầu thuê mới. Hệ thống điều khiển `Reserved` và `Occupied` theo giao dịch và hợp đồng; Landlord điều khiển `Maintenance` theo điều kiện vận hành. Phòng `Maintenance` đang công khai vẫn có thể xem và lưu nếu khu cha công khai, nhưng chặn yêu cầu mới. Khả dụng thuê phải xét cả khoảng ngày với các cam kết hiện hành. Landlord có thể bật nhận yêu cầu thuê tương lai. Yêu cầu Pending vẫn được giữ khi ẩn hoặc bảo trì, BE kiểm tra lại khả dụng trước khi accept theo Q04 (D57-159).
- Admin cấu hình phạm vi tiện ích. Chủ trọ chỉ gắn tiện ích vào đối tượng được phép. Phòng thừa hưởng các tiện ích chung của khu và không thể sửa các liên kết kế thừa trên trang phòng. Chủ trọ cấu hình riêng tiện ích hợp lệ cho phòng. Icon lấy theo khóa object storage của catalog.
- Media có đúng một chủ thể là phòng hoặc tài sản. Chủ trọ được thay ảnh không qua duyệt, mỗi đối tượng có tối đa một ảnh cover. Image là loại dùng trước. Video và ảnh 360 là hướng mở rộng.
- Người dùng được yêu thích khu trọ, nhà nguyên căn hoặc phòng. Lưu/gỡ là hành động riêng và có thể thực hiện lặp. Nếu mục bị ẩn chỉ giữ liên kết, không lộ nội dung đã ẩn cho người xem công khai. Danh sách cho thuê phân biệt phòng trong khu và nhà cho thuê nguyên căn. Từ thẻ phòng, nhãn “Đánh giá khu trọ” dẫn đến trang khu và mở khu vực đánh giá.
- Đánh giá gắn với tài sản qua hợp đồng, kể cả người ở cùng có tài khoản đã bắt đầu ở. Mỗi người đánh giá tối đa một lần trên một hợp đồng. Dùng 1–5 sao, bình luận tùy chọn và cho tác giả sửa hoặc gỡ. Đánh giá lại qua hợp đồng khác cần cư trú thực tế theo Q05. Tính năng báo cáo nội dung và xem lịch sử xét duyệt tài sản thuộc phạm vi sau MVP. Audit thao tác quản trị vẫn bắt buộc trong MVP (D57-149).

| Case | Given | When | Then |
| --- | --- | --- | --- |
| PROP-01 | Hồ sơ Pending có giấy tờ đã qua bước kiểm tra phù hợp | Admin ra quyết định | Duyệt → Hidden. Từ chối → Rejected. Khách chưa thấy tài sản trong cả hai trường hợp. |
| PROP-02 | Tài sản đã duyệt | Landlord gửi thay địa chỉ/tọa độ | BE từ chối và giữ dữ liệu cũ. |
| PROP-03 | Ward đổi tên hoặc có ánh xạ 1–1 đã xác nhận | Hệ thống cập nhật catalog | Địa chỉ hiển thị mới, quyết định duyệt và file đã ký giữ nguyên. |
| PROP-04 | Khu có phòng công khai | Chủ trọ chuyển khu sang Hidden | Khu và phòng con ẩn khỏi kênh công khai và chặn yêu cầu mới. |
| PROP-05 | Phòng Available đang công khai (`IsPublished = true`) thuộc khu Published | Chủ trọ đưa phòng vào Maintenance | Phòng vẫn hiển thị và có thể lưu. Yêu cầu mới bị chặn. Phòng đang ẩn (`IsPublished = false`) chuyển sang Maintenance thì vẫn ẩn khỏi kênh công khai (D57-159). |
| PROP-06 | Khu có Wi-Fi chung, phòng có điều hòa riêng | Người dùng mở chi tiết phòng | Hiện cả hai. Thao tác sửa phòng chỉ sửa liên kết tiện ích riêng. |
| PROP-07 | Phòng đang được thuê | Chủ trọ yêu cầu xóa mềm phòng hoặc tài sản cha | Từ chối xóa. Giao dịch và hồ sơ đang hiệu lực vẫn truy cập theo quyền. |
| PROP-08 | Người có tài khoản là người ở cùng đã bắt đầu cư trú | Gửi đánh giá hợp lệ lần đầu theo hợp đồng | Đánh giá hiện trên tài sản. Lần gửi lặp không tạo đánh giá thứ hai. |
| PROP-09 | Người nộp hồ sơ đã KYC và nộp giấy chứng nhận thể hiện quyền đối với đúng tài sản | Provider sàng lọc và Admin kiểm tra hồ sơ | Admin có căn cứ xét duyệt theo nhánh chủ sở hữu. Kết quả quét không tự công khai tài sản. |
| PROP-10 | Giấy chứng nhận đứng tên người khác và văn bản ủy quyền thiếu quyền cho thuê tài sản đang đăng hoặc đã hết hạn | Admin xét hồ sơ của người được ủy quyền | Hồ sơ chưa được duyệt. Admin yêu cầu bổ sung căn cứ quyền cho thuê. |
| PROP-11 | Người nộp hồ sơ là bên thuê và có hợp đồng thuê gốc | Admin kiểm tra quyền cho thuê lại | Chỉ đủ bộ chứng cứ khi hợp đồng có điều khoản cho thuê lại hoặc kèm văn bản cho phép áp dụng đúng phần tài sản đăng và còn hiệu lực. |
| PROP-12 | Cùng một người đã đánh giá qua hợp đồng A rồi bắt đầu cư trú qua hợp đồng B tại cùng tài sản | Người đó gỡ đánh giá A rồi gửi lại cho A và B | A vẫn có tối đa một bản ghi. B có thể có một đánh giá riêng. |
| PROP-13 | Đánh giá công khai có nội dung vi phạm | Admin ẩn đánh giá với lý do | Đánh giá ngừng hiển thị công khai. Hệ thống lưu Admin thực hiện, thời điểm và lý do. |
| PROP-14 | Phòng đang ở trạng thái Reserved, Occupied hoặc Maintenance trong khu Published và đang hiển thị công khai | Chủ trọ tắt cờ công khai (ẩn phòng) | Phòng biến mất khỏi kênh công khai và chặn yêu cầu thuê mới. Trạng thái vận hành Reserved, Occupied hoặc Maintenance và các cam kết thuê hiện có giữ nguyên; yêu cầu Pending được giữ và BE kiểm lại khả dụng trước khi accept (D57-159). |

## 4. Cấu hình cho thuê

- Mỗi tài sản có một chính sách hiện hành. Landlord chọn tối thiểu số tháng thuê, tối đa nếu cần, hạn thanh toán tiền thuê hằng tháng và template hợp đồng bắt buộc. Hạn thanh toán là một ngày từ 2–28, mặc định 5, cho cả chính sách thuê và phụ lục. Yêu cầu đã gửi và hợp đồng đã ký với ngày 1 giữ nguyên điều khoản (D57-188). **Tiền thuê trả sau:** đây là hạn thanh toán cho kỳ đã kết thúc, tính theo mục 7. MVP không hỗ trợ trả trước (D57-187). Cọc bằng số tháng nguyên dương nhân giá thuê hoặc số tiền cố định dương. FE hỗ trợ nhập và xem trước. BE tính giá và cọc dựa trên đề nghị thực tế.
- Admin quản lý catalog template là file trống có vị trí điền dữ liệu. Các mẫu chỉ khác bố cục, cùng điều khoản nghiệp vụ. Landlord chọn mẫu trong chính sách. Trước khi mở cọc, Tronee kiểm tra đủ dữ liệu bắt buộc theo Q08. Khi tự tạo hợp đồng sau khi công nhận cọc, Tronee lấy file mẫu đang được cấu hình tại thời điểm sinh tài liệu và điền điều khoản đã chốt trong yêu cầu thuê.
- Nội quy tài sản lưu dưới dạng văn bản. Nội quy, giá tháng, số tiền cọc và hạn thanh toán tiền thuê được chụp ở lúc gửi yêu cầu thuê. Thay đổi cấu hình không cập nhật yêu cầu đã gửi, hợp đồng đã phát hành hay điều khoản đang áp dụng của hợp đồng đã ký.
- Admin quản lý danh mục dịch vụ, icon và đơn vị đồng hồ khi cần. Landlord chỉ khai cấu hình các dịch vụ thực sự thu tiền, theo đồng hồ, theo tháng hoặc theo người-tháng. Mỗi dịch vụ có tối đa một đơn giá hiệu lực ở một ngày trên cùng tài sản. Đổi giá bằng khoảng hiệu lực mới. Hóa đơn chụp đơn giá đã dùng. Thiếu dòng giá nghĩa là Tronee không tính khoản thu đó. Muốn quảng bá một dịch vụ miễn phí cần thông tin riêng xác nhận dịch vụ được cung cấp.

| Case | Given | When | Then |
| --- | --- | --- | --- |
| CFG-01 | Giá tháng được xác định là 4 triệu và chính sách cọc 2 tháng | Người thuê gửi yêu cầu hợp lệ | BE chụp cọc 8 triệu và giá thuê 4 triệu. |
| CFG-02 | Hai khoảng giá của cùng dịch vụ trên cùng tài sản trùng nhau | Landlord lưu giá mới | BE chặn cấu hình chồng lấn. |
| CFG-03 | Tài sản chỉ cấu hình thu điện | Tronee tính khoản dịch vụ | Chỉ điện được tính từ danh sách dịch vụ. Không yêu cầu nhập giá nước hoặc dịch vụ khác bằng 0. |
| CFG-04 | Giá đã công bố nhưng chưa tới ngày hiệu lực | Landlord sửa hoặc rút giá | BE cho phép và kiểm tra lại chồng lấn. Từ 0 giờ ngày hiệu lực theo giờ Việt Nam, BE từ chối (D57-184). |
| CFG-05 | Tài sản đủ điều kiện cấu hình chính sách | Landlord lưu hạn thanh toán tiền thuê là ngày 1, 2, 28 hoặc 29 | Nhận ngày 2 và 28. Từ chối ngày 1 và 29. Yêu cầu đã gửi giữ nguyên ngày đã chụp (D57-188). |

## 5. Lịch xem và hành trình thuê

### Lịch xem qua chat

Đối tượng là phòng cụ thể hoặc tài sản thuê nguyên căn. Người thuê trao đổi qua chat. Thiết kế đã chốt khi mở tính năng là Agent tạo hoặc sửa lịch sau khi nhận nội dung chốt với người thuê. Nếu chủ trọ bận, chủ trọ trao đổi trực tiếp để chốt giờ khác, Agent cập nhật lịch cũ. Cho phép cùng chủ trọ có nhiều lịch một giờ. Người thuê không có form tạo lịch. Agent triển khai sau nhóm chức năng cơ bản. MVP trao đổi lịch xem qua Chat. Luồng lịch có cấu trúc áp dụng khi mở tính năng theo Q06.

### Một hành trình, ba bước

| Bước | Luồng chính | FE cần thể hiện |
| --- | --- | --- |
| 1. Yêu cầu thuê | Người thuê chọn đúng phòng hoặc tài sản nguyên căn, đề xuất ngày và số người. BE kiểm tra điều kiện và khóa snapshot điều khoản khi gửi. Landlord xem Pending và quyết định Accepted hoặc Rejected. | Trạng thái xử lý và điều khoản của đúng yêu cầu. Accepted mở bước cọc. |
| 2. Thanh toán cọc | Cùng lúc accept, tạo một khoản cọc PendingPayment và giữ độc quyền khoảng thuê đã chọn. Hạn thanh toán tiền cọc là **24 giờ kể từ lúc accept**, lưu thành mốc tuyệt đối. Tronee xác nhận giao dịch đúng khoản và đúng hạn để chuyển Held và kích hoạt sinh hợp đồng. | Số tiền, hạn thanh toán tiền cọc, kết quả đối soát. Cọc hết hạn đi vào nhánh kết thúc hành trình. |
| 3. Ký hợp đồng | Tronee tự tạo hợp đồng ngay sau khi cọc được xác nhận. Hai bên xem bản bất biến và ký với cùng một hạn. Hoàn thành sau khi có đủ chữ ký và tài liệu ký hợp lệ. | Hiện từng chữ ký, hạn chung, trạng thái tạo tài liệu/đối soát và kết quả cuối. Nếu bước thất bại, hiện nguyên nhân và quyền tiếp theo trên hành trình cũ. |

- Landlord có thể chọn yêu cầu đến sau vì thời hạn thuê phù hợp hơn. Khóa theo đối tượng và khoảng thuê khi accept để tránh hai quyền thuê chồng lấn. Quyền giữ được suy từ yêu cầu Accepted, cọc và hợp đồng. Các yêu cầu cạnh tranh giữ ở `Pending` trong lúc chờ cọc và ký. Nếu giao dịch thất bại, giải phóng khoảng thuê để chủ trọ xét tiếp các yêu cầu còn hiệu lực. Khi hợp đồng hoàn tất ký, hệ thống chỉ tự chuyển sang `Rejected` các yêu cầu đang `Pending` của cùng phòng hoặc cùng nhà nguyên căn có khoảng thuê chồng lấn, với lý do khoảng thuê không còn khả dụng.
- Sau khi gửi, các trường điều khoản của yêu cầu bất biến. Chủ trọ sửa chính sách giữa lúc gửi và lúc accept thì vẫn accept theo request cũ. Nếu hai bên muốn điều khoản mới, kết thúc request cũ theo quy tắc và tạo request mới.
- Người thuê được rút khi còn `Pending`, kể cả khi một báo chuyển tiền mâu thuẫn nêu mã yêu cầu. Chủ có thể xét yêu cầu còn hiệu lực. Khi đã `Accepted`, chỉ chặn rút vì chờ xác minh nếu có giao dịch cọc liên quan đang được xác minh. Sau khi đã công nhận cọc, yêu cầu dừng đi theo quy trình xử lý cọc. Rút thành công chuyển sang `Cancelled`, giải phóng khoảng đã giữ và bảo toàn chứng cứ. Nếu xác minh có tiền thật sau khi rút, Admin hoàn theo PAY-07, không khôi phục yêu cầu.
- Yêu cầu `Pending` tự chuyển `Expired` khi đã qua ngày bắt đầu thuê dự kiến. Yêu cầu được chọn kết thúc vì hết hạn thanh toán tiền cọc hoặc hết hạn ký hợp lệ cũng chuyển `Expired`. Nếu đã nhận cọc, kết quả chi cọc vẫn theo dõi riêng.
- Người thuê có 24 giờ để chuyển cọc. Tại `PaymentDeadlineAt`, nếu xác nhận đã nhận đủ cọc đúng hạn thì tiếp tục tạo hợp đồng. Nếu xác định không có giao dịch hợp lệ đúng hạn thì kết thúc yêu cầu và giải phóng khoảng thuê ngay.
- Nếu giao dịch đang xử lý hoặc kết quả tra soát chưa chắc chắn tại mốc 24 giờ, Tronee giữ khoảng thuê thêm tối đa **2 giờ kể từ `PaymentDeadlineAt`** và hiển thị **Đang xác minh thanh toán**. Có kết quả sớm thì xử lý ngay. Hạn thanh toán tiền cọc vẫn là 24 giờ. Nếu đến hết cửa sổ mà vẫn chưa xác nhận được cọc hợp lệ, kết thúc yêu cầu và giải phóng khoảng thuê. Khoản tiền phát hiện sau khi đã giải phóng đi vào luồng Admin xử lý ngoại lệ ở mục 8. Yêu cầu đã hết hạn giữ nguyên.
- Trạng thái yêu cầu, cọc và ký có ý nghĩa riêng. FE ghép chúng theo ID yêu cầu trong cùng một màn hình. Accepted chỉ ghi nhận Landlord từng chọn yêu cầu. Trạng thái lỗi hoặc kết thúc của cả hành trình lấy từ bước dừng và quy tắc hết hạn, tránh diễn giải Accepted thành “đã thuê”.

| Case | Given | When | Then |
| --- | --- | --- | --- |
| RENT-01 | Có hai yêu cầu chồng lấn đang Pending | Landlord chọn yêu cầu đến sau | Yêu cầu đó được xét accept theo cùng điều kiện như yêu cầu đến trước. |
| RENT-02 | Hai thao tác accept nhắm cùng một khoảng bận | BE xử lý đồng thời | Chỉ một thao tác tạo quyền thuê độc quyền và nghĩa vụ cọc. |
| RENT-03 | Chính sách thay đổi khi yêu cầu đang Pending | Landlord accept | Người thuê tiếp tục với điều khoản đã hiển thị lúc gửi. |
| RENT-04 | Người thuê trả đủ cọc hợp lệ | Giao dịch được công nhận lần đầu rồi callback lặp | Một cọc Held và một hợp đồng được sinh. |
| RENT-05 | Đã qua 24 giờ kể từ lúc accept và đối soát xác định không có giao dịch cọc hợp lệ đúng hạn | Hệ thống kết thúc bước cọc | Giải phóng quyền giữ trước cọc. Không mở bước ký. Người thuê và chủ trọ đều nhận thông báo trong app (D57-184). |
| RENT-06 | Hai người đã chốt lịch cùng một giờ với một chủ trọ | Tác nhân được phép lưu cả hai lịch | Cả hai lịch được ghi. Case chỉ áp dụng khi mở tính năng lịch xem. |
| RENT-07 | Có các yêu cầu Pending trùng hoặc không trùng khoảng thuê của giao dịch đang giữ chỗ | Cọc được công nhận nhưng hợp đồng chưa hoàn tất ký | Các yêu cầu cạnh tranh vẫn Pending. |
| RENT-08 | Có các yêu cầu Pending cùng phòng hoặc nhà nguyên căn và các yêu cầu của phòng khác trong cùng khu | Hợp đồng hoàn tất ký | Chỉ các yêu cầu Pending cùng đối tượng và chồng lấn thời gian chuyển Rejected. |
| RENT-10 | Hết hạn thanh toán tiền cọc và giao dịch đang xử lý hoặc chưa có kết quả chắc chắn | Tra soát xác nhận nhận đủ tiền đúng hạn trong cửa sổ 2 giờ | Giữ khoảng thuê trong lúc tra soát và tạo hợp đồng ngay khi công nhận cọc. Hạn thanh toán tiền cọc giữ nguyên. |
| RENT-11 | Đang giữ khoảng thuê để tra soát | Xác định không có giao dịch hợp lệ đúng hạn hoặc hết 2 giờ mà vẫn chưa xác nhận được cọc hợp lệ | Kết thúc yêu cầu và giải phóng khoảng thuê tại thời điểm có kết luận hoặc chạm giới hạn 2 giờ. Không mở bước ký. |
| RENT-12 | Pending bị nêu trong hai báo mâu thuẫn, hoặc Accepted chưa nhận cọc và không có giao dịch cọc đang xác minh | Khách rút rồi mới xác minh có tiền thật | Cho rút, giữ lịch sử, giải phóng khoảng thuê nếu có. Admin hoàn theo PAY-07, trạng thái vẫn Cancelled. |
| RENT-13 | Yêu cầu Accepted có giao dịch cọc đang xác minh | Khách rút | Chặn rút. Nếu đã công nhận cọc, xử lý theo quy trình cọc. Báo không thuộc yêu cầu không tạo chặn. |
| RENT-14 | Yêu cầu Pending đã qua ngày bắt đầu thuê dự kiến, hoặc yêu cầu Accepted kết thúc vì hết hạn cọc/hạn ký hợp lệ | Hệ thống xử lý hết hạn | Yêu cầu chuyển Expired. Theo dõi hoàn hoặc chuyển cọc riêng nếu đã thu tiền. |

## 6. Hợp đồng, chữ ký, phụ lục và cư trú

1. Từ khoản cọc Held, hệ thống lấy file mẫu hiện hành trong chính sách của tài sản, điền dữ liệu từ snapshot thuê và lưu file private dưới dạng `SigningOriginal`. Kể từ lúc bản gốc được lưu hợp lệ, các lần xử lý lặp dùng lại chính bản đó. Chỉ mở ký khi bản tài liệu truy cập được và đúng nội dung yêu cầu. Người cho thuê không tự tạo hay sửa hợp đồng gốc trong luồng này.
2. Tenant và Landlord có cùng hạn ký **48 giờ kể từ lúc hợp đồng sẵn sàng để cả hai ký**. Bên nào cũng có quyền ký trước. FE hiển thị chưa ai ký, bên thuê đã ký, bên cho thuê đã ký, hoặc hai bên đã ký từ chữ ký đã xác thực. Nếu dịch vụ ký cung cấp bản xem trước hợp lệ từ cùng phiên, người ký sau có thể xem chữ ký đã có. Bằng chứng ký và file cuối phải khớp với phiên và bản gốc.
   - Nếu giấy tờ KYC hết hạn khi đang chờ ký, Tronee giữ phiên ký và hạn chung đã công bố khi dịch vụ ký vẫn xác thực được người ký. Nếu dịch vụ ký chặn vì giấy tờ hết hạn, chuyển xử lý ngoại lệ theo Q01 trước khi dùng kết quả quá hạn để quyết định cọc.
3. Khi xác nhận lỗi khiến một bên không thể ký, tạm dừng quyết định cọc theo quá hạn. Nếu khôi phục được phiên với đúng nội dung, giữ chữ ký đã xác thực. Nếu phải mở phiên mới, cả hai ký lại trên phiên mới. Hạn chung được đặt lại 48 giờ từ lúc cả hai có thể ký tiếp. MVP cho một lần khôi phục tự động, sau đó chuyển vận hành xử lý. Cả hai đã ký và file hoàn tất đã được kiểm chứng mới hoàn thành ký. Công nhận đầy đủ chữ ký là bước riêng với ngày bắt đầu hiệu lực thuê.
4. Khi hết hạn ký hợp lệ, nếu Landlord chưa ký thì hoàn toàn bộ cọc cho người thuê, kể cả khi cả hai đều chưa ký. Nếu chỉ người thuê chưa ký, chuyển cọc cho Landlord. Ngoại lệ do lỗi tài liệu và lỗi hệ thống ký xử lý theo bước 3. Tranh chấp xử lý theo mục 8.
5. Hợp đồng đang vận hành lưu giá trị hiện hành: người thuê chính, số người, giá, hạn thanh toán tiền thuê và các điều khoản có thể thay đổi. File đã ký lưu chứng cứ tại lần ký. Chỉnh điều khoản sau khi ký bằng phụ lục. BE ghi giá trị trước/sau theo danh sách ChangeKey được hỗ trợ, xem xét hiệu lực và xác định người phải ký từ nội dung. Phụ lục thường cần hai chữ ký. Chuyển giao cần người thuê cũ, người thuê mới và Landlord ký.
6. Chỉ áp dụng phụ lục khi đủ chữ ký và tới ngày hiệu lực. Trong cùng transaction, đối chiếu giá trị trước thay đổi, áp dụng dữ liệu hiện hành và ghi đã áp dụng. Nếu đã có thay đổi khác làm giá trị trước lệch, giữ hồ sơ ký và đưa xung đột vào xử lý; không ghi đè. Hết hạn kỹ thuật của phiên phụ lục không tự kích hoạt hậu quả xử lý cọc. Chuyển giao tuân thủ Q11 dưới đây.
7. ContractOccupants lưu người ở cùng đã liên kết tài khoản và khoảng thời gian cư trú. Tronee chỉ gắn danh tính khi chính người đó xác nhận hoặc có cơ chế đối soát đáng tin cậy. Nếu phụ lục thêm người chưa có tài khoản hoặc chưa xác nhận liên kết, tăng tổng số người ở theo phụ lục và chờ liên kết để cấp quyền gắn với tài khoản. Nếu phụ lục bớt người đã liên kết, kết thúc khoảng cư trú khi thay đổi có hiệu lực. Danh sách cư dân lấy thêm người thuê chính từ hợp đồng. Người ở cùng chấp nhận lời mời bằng chính tài khoản của họ. Thay đổi số người đã thỏa thuận và chuyển giao thực hiện theo Q11.

### Chuyển giao hợp đồng theo Q11

1. Phụ lục chuyển giao chỉ đổi người đứng hợp đồng. Ghi rõ ngày hiệu lực theo giờ Việt Nam. Trước 00:00 ngày này A chịu trách nhiệm, từ 00:00 là B nếu phụ lục hợp lệ. Giữ nguyên giá, ngày kết thúc, hạn thanh toán và điều khoản khác. Muốn đổi phải lập phụ lục riêng.
2. Khi tạo và ngay trước chữ ký cuối, kiểm tra lại dưới khóa cùng hợp đồng. Mỗi tháng thuê đã kết thúc phải có hóa đơn còn hiệu lực. Mọi hóa đơn còn hiệu lực phải là **Đã thanh toán** hoặc **Không cần thanh toán**. Còn sửa hoặc đối soát là chưa xong. Hóa đơn hủy chưa lập lại không lấp được kỳ trống. Thiếu điều kiện thì từ chối bước đang thực hiện và chỉ rõ kỳ chưa xong cho chủ trọ trong phạm vi quản lý và cho người thuê có nghĩa vụ ở kỳ đó. Nếu vướng kỳ của A, B chỉ thấy “Chưa đủ điều kiện chuyển giao”, không thấy kỳ nợ, số tiền hay chi tiết hóa đơn của A.
3. Chủ trọ, A và B ký đủ chậm nhất trong ngày hiệu lực. Nếu đến 00:00 ngày kế tiếp vẫn thiếu chữ ký, phụ lục hết hiệu lực, A vẫn đứng hợp đồng, phải lập phụ lục mới nếu muốn chuyển. Không áp dụng lùi ngày hoặc hồi sinh bằng chữ ký muộn. Phải lưu thời điểm ký thực tế.
4. Ba bên xác nhận ngày hiệu lực, kỳ cuối của A, kỳ đầu của B, việc B nhận quyền hưởng toàn bộ cọc đang giữ và khả năng nợ hóa đơn của A làm chậm trả cọc lúc kết thúc hợp đồng. Cọc giữ nguyên tại Tronee, chuyển quyền hưởng từ ngày hiệu lực, không hoàn A, không thu thêm B. Hai người tự thỏa thuận khoản tiền giữa họ. Tronee không tính, thu hộ hay xử lý tranh chấp khoản riêng đó.
5. Người đứng hợp đồng vào **ngày cuối cùng thuộc kỳ tính tiền** nhận và trả toàn bộ hóa đơn kỳ đó. Không chia theo người, không chuyển nợ. Hóa đơn tháng trước phát hành sau chuyển giao vẫn thuộc người chịu kỳ đó. Thay đổi, hủy và lập lại hóa đơn không được đổi người theo ngày thao tác. Áp dụng quyền xem ở mục 7.
6. Ví dụ ký đủ ngày 20/05, hiệu lực 01/06 thì A chịu trách nhiệm đến hết 31/05. Kỳ 05 thuộc A dù phát hành ngày 02/06. Hiệu lực 01/06 hoặc 10/06 thì kỳ 06 thuộc B. Nếu hiệu lực 10/05 thì cả kỳ 05 thuộc B. Hai lần kiểm bắt buộc ở bước 2 căn cứ vào các kỳ đã kết thúc tại thời điểm kiểm.

### Bàn giao và hoàn tất hợp đồng

1. Từ **00:00 ngày kết thúc hợp đồng theo giờ Việt Nam**, **hồ sơ hợp đồng cũ** chuyển **Chờ bàn giao**. Tài sản chưa tự động khả dụng ở mốc này.
2. Sau khi nhận lại phòng hoặc nhà, chủ trọ lập hóa đơn kỳ cuối và gửi đề xuất xử lý cọc trong cùng luồng bàn giao. Kỳ hóa đơn và phần tiền thuê, dịch vụ thông thường lấy theo ngày kết thúc hiện hành của hợp đồng, đã tính phụ lục có hiệu lực. Khi lập hóa đơn, chủ trọ có thể thêm phụ thu hoặc khấu trừ bằng các dòng điều chỉnh hiện có. Bàn giao trễ có thể phát sinh khoản chủ trọ thêm thủ công, kèm mô tả, số tiền và căn cứ để người thuê kiểm tra. Đề xuất cọc thể hiện số tiền mỗi bên nhận và căn cứ khấu trừ. Khi hóa đơn cuối đã phát hành và đề xuất cọc đã gửi, phần bàn giao của chủ trọ hoàn tất, hồ sơ cũ chuyển **Chờ tất toán** và Tronee đánh giá lại khả dụng. Hai thao tác nghiệp vụ này thay cho một nút xác nhận bàn giao riêng.
3. Nghĩa vụ thanh toán hoàn thành khi **toàn bộ hóa đơn đã phát hành và còn hiệu lực thuộc hợp đồng** đều `Paid` hoặc **Không cần thanh toán**. BE lấy danh sách theo `Invoices.RentalContractId`, áp dụng cho từng người có nghĩa vụ ghi trên hóa đơn. Hóa đơn `Cancelled` không phải khoản phải trả. Nếu hóa đơn kỳ cuối bị hủy để lập lại, vẫn cần phát hành bản thay thế theo bước 2. Khi nghĩa vụ thanh toán hoàn thành và đề xuất cọc hiện hành được các bên xác nhận hoặc có căn cứ thay thế hợp lệ cho phần liên quan theo mục 8, hồ sơ chuyển **Hoàn tất** và Tronee chỉ chi số còn phải trả. Tiến độ chi hiển thị riêng, **Đã chuyển** chỉ hiển thị sau khi đối soát xác nhận lệnh chi thành công.
4. Trước khi đủ điều kiện ở bước 3, hồ sơ vẫn **Chờ tất toán** nếu còn hóa đơn `Unpaid` hoặc phản đối phương án cọc chưa được giải quyết. Nếu hồ sơ đã **Hoàn tất** rồi mới có phản đối khi lệnh chi đang xử lý, hồ sơ giữ trạng thái **Hoàn tất**. Theo dõi riêng phần cọc chưa tất toán theo PAY-27. Phòng đã hoàn tất bàn giao có thể tiếp tục cho thuê nếu đủ điều kiện. Tiến độ hồ sơ cũ dùng `RentalContracts.Status`. Trạng thái hiện tại của phòng dùng `Rooms.Status`. Nợ hóa đơn của A vẫn có thể làm chậm trả cọc cho B. Không công bố chi tiết hóa đơn A cho B.

### Khả dụng của phòng sau bàn giao

Với phòng đủ điều kiện vận hành, Tronee áp dụng thứ tự sau khi đánh giá trạng thái ở mốc hoàn tất bàn giao và khi lịch thuê đến các mốc liên quan.

| Điều kiện | Trạng thái phòng |
| --- | --- |
| Hợp đồng tiếp theo đã có hiệu lực | **Đang thuê** (`Occupied`). Nếu bàn giao lượt cũ trễ qua ngày bắt đầu lượt mới, phòng vẫn Đang thuê xuyên suốt. |
| Hợp đồng hoặc khoảng thuê đã cam kết tiếp theo chưa bắt đầu và khoảng trống từ hiện tại đến cam kết đó ngắn hơn thời hạn thuê tối thiểu | **Đã giữ chỗ** (`Reserved`). Khi hợp đồng tiếp theo có hiệu lực, chuyển Đang thuê. |
| Chưa có cam kết tiếp theo, hoặc khoảng trống đủ thời hạn thuê tối thiểu của tài sản | **Trống** (`Available`). Có thể nhận yêu cầu thuê phù hợp trong khoảng trống. |

`Rooms.Status` mô tả hiện tại. Trạng thái Đã giữ chỗ được suy ra khi đọc từ các khoảng đã giữ, theo bảng trên. Khi gửi hoặc chấp nhận yêu cầu, BE vẫn kiểm tra toàn bộ khoảng ngày người thuê chọn với thời hạn thuê tối thiểu, lịch đã giữ và hợp đồng đã cam kết. Cam kết trong tương lai chỉ giữ khoảng thuê của chính giao dịch đó. Ví dụ, nếu thời hạn tối thiểu là một tháng, phòng bàn giao ngày 15 và có lượt mới bắt đầu ngày 17 cùng năm thì Đã giữ chỗ; nếu ngày 17 thuộc năm sau thì Trống và có thể cho thuê xen giữa đến trước mốc lượt kế tiếp bắt đầu.

### Bàn giao trễ và yêu cầu thuê chưa nhận cọc

Khi chủ trọ báo nguy cơ giao trễ, Tronee thông báo cho người thuê kế tiếp có lịch bị ảnh hưởng. Nếu đến ngày nhận mà lượt cũ vẫn **Chờ bàn giao**, Tronee chặn giao và không cho chủ trọ chấp nhận yêu cầu `Pending` hoặc mở bước đóng cọc cho yêu cầu `Accepted` trong khoảng bị ảnh hưởng. Nếu giao dịch đã được khởi tạo và còn cần xác minh, dùng luồng đối soát cọc hiện hành trước khi xác định nhánh tiếp theo. Nếu thỏa thuận ngày khác, người thuê gửi yêu cầu mới với khoảng thuê mới.

### Bàn giao trễ sau khi đã nhận cọc hoặc đã ký

Sau khi nhận cọc, lượt thuê tiếp theo tiếp tục theo luồng ký hoặc luồng hợp đồng đã ký hiện hành. Chủ trọ và người thuê mới tự trao đổi qua Chat về thời điểm giao chìa khóa và cách xử lý giao trễ. Tronee quản lý bàn giao của lượt cũ và kiểm tra các khoảng thuê đã cam kết. Việc giao trễ tự nó không làm tạm dừng phiên ký, đổi hạn ký, chấm dứt hợp đồng hoặc kích hoạt hoàn, chuyển cọc.

Nếu hai bên thống nhất giảm một lần, chủ trọ dùng dòng `Deduction` khi tạo hóa đơn kỳ đầu, ghi rõ mô tả và số tiền đã thống nhất. Sau phát hành, chỉ thêm khoản giảm theo quy tắc sửa hóa đơn Unpaid ở mục 7. Khoản giảm chỉ được tính một lần. Nếu hai bên thực sự đổi kỳ hạn hoặc điều khoản đã ký, dùng luồng phụ lục hiện hành.

| Case | Given | When | Then |
| --- | --- | --- | --- |
| SIGN-01 | Cọc hợp lệ và bản hợp đồng đã sẵn sàng cho cả hai ký | Landlord ký trước | Ghi chữ ký của Landlord. Tenant vẫn dùng hạn chung 48 giờ tính từ thời điểm sẵn sàng cho cả hai. |
| SIGN-02 | Chữ ký đã phát sinh nhưng bản ký cuối chưa hợp lệ | Callback thông báo thành công | Chưa hoàn thành ký. Đối soát tài liệu và phiên. |
| SIGN-03 | Hệ thống tạo sai bản hoặc dịch vụ ký gặp lỗi | Tác vụ quá hạn chạy | Dừng xử lý theo lỗi của người dùng. Giữ chứng cứ hiện có. |
| SIGN-04 | Hai bên có thể ký tới hết hạn, chỉ Tenant đã ký | Hết hạn hợp lệ | Quyết định hoàn cọc cho Tenant. |
| SIGN-05 | Hai bên có thể ký tới hết hạn, chỉ Landlord đã ký | Hết hạn hợp lệ | Quyết định chuyển cọc cho Landlord. |
| SIGN-06 | Hai bên có thể ký tới hết hạn và cả hai đều chưa ký | Hết hạn hợp lệ | Kết thúc bước ký và tạo quyết định hoàn toàn bộ cọc cho người thuê. Kết quả chi cập nhật theo đối soát. |
| SIGN-07 | Giấy tờ hết hạn giữa phiên ký và dịch vụ ký vẫn xác thực được người ký | Người đó ký trong hạn đã công bố | Tiếp tục với phiên và hạn chung hiện tại. |
| SIGN-08 | Đã xác nhận lỗi làm gián đoạn phiên ký | Luồng ký được khôi phục lần đầu | Hai bên có cùng 48 giờ từ lúc có thể ký tiếp. Giữ chữ ký cũ nếu dùng lại đúng phiên và nội dung. Phiên mới cần ký lại. |
| SIGN-09 | Yêu cầu được chấp nhận khi tài sản chọn bố cục A | Chủ trọ đổi chính sách sang bố cục B trước lúc Tronee tạo hợp đồng | Hợp đồng dùng bố cục B và giữ điều khoản đã chốt. Sau khi lưu `SigningOriginal`, việc đổi mẫu và thao tác xử lý lặp giữ nguyên bản gốc. |
| SIGN-10 | Provider đã chặn và Tronee đã ghi nhận sự cố ký | Sau 24 giờ vẫn chưa khôi phục được | Vận hành đối soát nguyên nhân và kết quả phiên trước khi xử lý cọc. Không chuyển cọc theo nhánh quá hạn ký khi lỗi đã được ghi nhận. |
| RENT-09 | Hợp đồng kết thúc ngày 15 và chủ trọ chưa hoàn tất bàn giao | Đến 00:00 ngày 15 theo giờ Việt Nam | Hồ sơ cũ chuyển Chờ bàn giao. Tài sản chưa được mở lại khả dụng. |
| HAND-01 | Ngày kết thúc hiện hành là 30/04 theo phụ lục đã có hiệu lực, chủ trọ nhận lại tài sản ngày 02/05 | Chủ trọ lập hóa đơn cuối và chọn thêm phụ thu bàn giao trễ | Hóa đơn vẫn thuộc kỳ 04, tiền thuê và dịch vụ thông thường tính đến mốc kết thúc 30/04. Phụ thu là dòng riêng có căn cứ. |
| HAND-02 | Chủ trọ đã phát hành hóa đơn cuối còn hiệu lực và gửi đề xuất trả cọc | Toàn bộ hóa đơn đã phát hành còn hiệu lực của hợp đồng đều Paid hoặc Không cần thanh toán, và các bên xác nhận đề xuất hiện hành hoặc có căn cứ thay thế hợp lệ cho phần liên quan theo mục 8 | Hồ sơ chuyển Hoàn tất và Tronee chỉ chi số còn phải trả. Tiến độ chi hiển thị riêng và cập nhật theo đối soát. |
| HAND-03 | Chủ trọ đã nhận bàn giao nhưng hóa đơn chưa được thanh toán hoặc người thuê phản đối đề xuất cọc | Hệ thống đánh giá hồ sơ và khả dụng của tài sản | Hồ sơ tiếp tục hiển thị bước còn chờ. Bàn giao vẫn có hiệu lực và tài sản có thể khả dụng nếu đủ điều kiện. |
| HAND-04 | Tài sản chưa được bàn giao lại và lượt thuê tiếp theo chưa nhận cọc | Chủ trọ thử chấp nhận hoặc mở bước đóng cọc cho khoảng thuê bị ảnh hưởng | BE chặn thao tác. Nếu hai bên chốt ngày khác, người thuê gửi yêu cầu mới. |
| HAND-05 | Lượt cũ kết thúc ngày 15, lượt mới đã ký và bắt đầu ngày 16 | Chủ trọ hoàn tất bàn giao lượt cũ ngày 17 | Hồ sơ cũ chuyển Chờ tất toán. Phòng vẫn Occupied, không đi qua Available. |
| HAND-06 | Lượt cũ bàn giao ngày 15, lượt mới đã ký bắt đầu ngày 17 cùng năm và thời hạn tối thiểu là một tháng | Tronee đánh giá phòng sau bàn giao rồi đến ngày bắt đầu lượt mới | Phòng Reserved sau bàn giao và chuyển Occupied khi hợp đồng mới có hiệu lực. |
| HAND-07 | Lượt cũ bàn giao ngày 15, lượt mới đã ký bắt đầu ngày 17 năm sau và thời hạn tối thiểu là một tháng | Tronee đánh giá phòng sau bàn giao và nhận yêu cầu thuê xen giữa | Phòng Available. Yêu cầu đủ thời hạn và không chồng lấn được xét theo luồng thường. Yêu cầu chồng lấn bị chặn. |
| HAND-08 | Lượt tiếp theo đã nhận cọc hoặc đã ký hợp đồng | Hai bên thỏa thuận giao chìa khóa muộn qua Chat | Phiên ký, hạn ký, hợp đồng và tiền cọc tiếp tục theo các luồng hiện hành. Giao trễ không tự kích hoạt thay đổi. |
| HAND-09 | Hợp đồng mới đã ký, hai bên thống nhất giảm một lần do giao trễ | Chủ trọ thêm dòng Deduction khi lập hóa đơn kỳ đầu | Hóa đơn giảm theo số đã thống nhất. Kỳ hạn hợp đồng và tiền cọc giữ nguyên. |
| HAND-10 | Hóa đơn kỳ cuối đã Paid, đề xuất trả cọc đã được các bên xác nhận hoặc có căn cứ thay thế hợp lệ cho phần liên quan theo mục 8, nhưng hóa đơn kỳ trước của cùng hợp đồng vẫn Unpaid | Tronee kiểm tra điều kiện hoàn tất | Hồ sơ vẫn Chờ tất toán, hiển thị hóa đơn chưa trả và chưa thực hiện khoản chi cọc theo đề xuất. |
| APPX-01 | Chuyển giao hiệu lực 10/06, đã có hai chữ ký và đủ điều kiện khác | Thử riêng chữ ký cuối ngay trước và đúng 00:00 ngày 11/06 giờ Việt Nam, kể cả khi phiên ký còn hạn | Nhận chữ ký ngay trước mốc dù thông báo đến sau. Từ đúng mốc, từ chối ký, phụ lục hết hiệu lực, A giữ hợp đồng và quyền cọc. Muốn chuyển phải lập mới. |
| APPX-02 | Phụ lục đủ chữ ký, tới ngày hiệu lực và old value vẫn khớp | Tác vụ áp dụng chạy | Cập nhật đúng điều khoản hiện hành đúng một lần, giữ file và lịch sử thay đổi. |
| APPX-03 | Hai phụ lục đụng cùng giá trị, một bản đã được áp dụng | Bản kia tới mốc áp dụng | Nếu giá trị trước không khớp, chuyển xử lý xung đột và giữ hợp đồng hiện hành. |
| APPX-04 | Hợp đồng đã ký với hạn thanh toán tiền thuê là ngày 1 | Landlord lập phụ lục chỉ đổi giá thuê, rồi lập phụ lục khác đổi hạn thanh toán | Phụ lục đổi giá giữ ngày 1. Phụ lục đổi hạn chỉ nhận ngày từ 2 đến 28 (D57-188). |
| APPX-05 | Tháng trước chưa có hóa đơn, chỉ có bản hủy, còn nợ, đang sửa hoặc đang đối soát | Lần lượt thử tạo và ký cuối, kể cả tháng vừa kết thúc giữa hai thao tác | Cả hai bước đều kiểm lại, từ chối nếu còn một kỳ chưa xong. Khi B ký cuối và A còn nợ, B chỉ nhận thông báo chung, không lộ kỳ nợ của A. |
| APPX-06 | Mọi kỳ đã kết thúc đều đủ hóa đơn Paid hoặc Không cần thanh toán. Ba bên ký đủ 20/05 cho 01/06 | Qua nửa đêm 31/05, thử áp dụng lại | A đến hết tháng 5, B từ 01/06. Chuyển quyền cọc đúng một lần, số dư không đổi, không có lệnh thu hoặc hoàn. |
| APPX-07 | Chuyển giao kèm đổi giá, hạn thanh toán, ngày kết thúc, chuyển nợ hay chia cọc | Tạo bản mới | Từ chối. Điều khoản khác lập riêng. Không sửa lịch sử. |
| APPX-08 | Thiếu ngày hiệu lực, thiếu một nội dung cần xác nhận hoặc ngày hiệu lực đã qua | Chuẩn bị ký | Không cho ký hoặc áp dụng lùi ngày. |

## 7. Hóa đơn tiền thuê và dịch vụ

### Tạo và phát hành

**Tronee thu tiền thuê trả sau, không hỗ trợ trả trước (D57-187).** Tiền thuê và dịch vụ của một kỳ nằm chung một hóa đơn và chỉ phát hành được khi kỳ đã kết thúc. Tiền cọc là nghĩa vụ riêng theo mục 5, không phải tiền thuê trả trước.

1. Hóa đơn tháng N tính tiền thuê và dịch vụ phát sinh trong phần thời gian thuê thuộc tháng N. Hiển thị kỳ theo MM/YYYY. Ví dụ, hợp đồng kết thúc ngày 15/04 thì hóa đơn kỳ 04/2027 có thể tính từ ngày 01/04 đến mốc kết thúc 15/04. Theo Q11, xác định người trả từ lịch sử hợp đồng tại ngày cuối thuộc kỳ, kể cả khi phát hành muộn. BillToUserId giữ người nhận của hóa đơn đã phát hành, kể cả sau khi chuyển giao hợp đồng.
2. Tronee tính tiền từ giá thuê hiệu lực, giá dịch vụ hiệu lực, chỉ số đồng hồ và số người tính phí. Hóa đơn chỉ lấy dịch vụ được cấu hình thu. Tiền theo đồng hồ dùng chênh lệch giữa chỉ số đầu và cuối của khoảng được tính. Trong ví dụ kỳ cuối, lấy chỉ số tại mốc kết thúc 15/04 thay vì chờ đến cuối tháng. Chủ trọ nhập chỉ số theo BILL-06. Tính phần tháng và làm tròn theo BILL-01. Giá dịch vụ mới có hiệu lực đầu tháng kế tiếp theo BILL-03.
3. Landlord có thể nhập 0 hoặc nhiều dòng phụ thu và khấu trừ trên biểu mẫu tạo hóa đơn. Khoản điều chỉnh cần mô tả, nằm trên dòng riêng và giữ nguyên dòng tiền thuê/giá dịch vụ. Chủ trọ có thể cập nhật dữ liệu trên biểu mẫu trước khi gửi.
4. Tiền thuê dùng nhãn “Giá thuê”. Dòng dịch vụ chụp tên từ BillingServiceTypes. Chi tiết mỗi dòng giữ quantity, unit, unitPrice, inputs. Chỉ dòng đồng hồ dùng startReading và endReading trong inputs. Dòng theo tháng và người-tháng dùng inputs rỗng, dòng điều chỉnh dùng unit rỗng. BE tính Amount và tổng. Chi tiết kỹ thuật có trong [schema hóa đơn và dòng hóa đơn](database/tronee-mvp-schema.md#7-hóa-đơn-định-kỳ).
5. Tạo và phát hành là một thao tác. Hóa đơn phát hành được từ 00:00 giờ Việt Nam của ngày kết thúc khoảng tính, ngày này không thuộc khoảng. Kỳ 04/2027 đủ tháng phát hành được từ 00:00 ngày 01/05/2027. Nếu hợp đồng kết thúc giữa tháng, phát hành được từ mốc kết thúc hợp đồng. Chuyển giao không kết thúc kỳ sớm. BE từ chối phát hành sớm hơn (D57-187). Từ mốc này, chủ trọ quyết định khi nào gửi biểu mẫu để phát hành hóa đơn. FE hiển thị hạn thanh toán dự kiến trước khi xác nhận. Khi phát hành, BE dùng ngày thực tế theo giờ Việt Nam và `PaymentDay` của hợp đồng để tính hạn. Nếu ngày phát hành trước `PaymentDay`, lấy ngày đó trong tháng phát hành. Nếu phát hành đúng hoặc sau `PaymentDay`, lấy ngày đó trong tháng kế tiếp, kể cả khi chuyển năm. Ví dụ, hóa đơn kỳ 04/2027 phát hành ngày 10/05/2027 với `PaymentDay = 5` đến hạn ngày 05/06/2027.
6. BE kiểm tra dữ liệu và tổng tiền trước khi tạo. Nếu thiếu dữ liệu bắt buộc hoặc tổng âm, biểu mẫu báo rõ phần cần sửa và hệ thống chưa tạo hóa đơn. Với dữ liệu hợp lệ, BE tạo hóa đơn và các dòng, cấp mã, ghi `IssuedAt` và phát hành trong cùng thao tác. Tổng dương bắt đầu ở `Unpaid` và có `DueDate`. Tổng bằng 0 bắt đầu ở **Không cần thanh toán**, không tạo mã thanh toán hay ghi nhận doanh thu. `BillingMonth` xác định kỳ tiền thuê và dịch vụ.

### Sau phát hành

| Trạng thái | Hành vi |
| --- | --- |
| Unpaid | Có thể thanh toán đủ, sửa theo điều kiện bên dưới, hoặc hủy nếu chưa công nhận tiền. Hiển thị quá hạn từ ngày sau `DueDate` theo giờ Việt Nam nếu không còn chờ đối soát. |
| Paid | Ghi PaidAt khi xác nhận trả đủ. Không chỉnh sửa và không hủy. Giữ chứng từ đã thanh toán. Quy trình điều chỉnh hóa đơn đã trả thuộc phạm vi sau MVP. |
| Không cần thanh toán | Chứng từ tổng bằng 0 đã phát hành. Nghĩa vụ hóa đơn đã hoàn thành, giữ nguyên chứng từ và không ghi PaidAt. |
| Cancelled | Giữ chứng từ đã phát hành, thời điểm và lý do hủy. Hóa đơn thay thế có mã mới. Giao dịch đến sau phải được đối soát riêng. |

Không hỗ trợ trả một phần. Trả thiếu hoặc thừa không tự đánh dấu đã thanh toán. Chỉ người có quyền trên hóa đơn mới xem, hủy hoặc xác nhận thu tiền. Hai đường ghi nhận tiền mặt và chuyển khoản dùng chung một điều kiện chuyển trạng thái, xử lý đồng thời với hủy hóa đơn. Mỗi hợp đồng chỉ có một hóa đơn còn hiệu lực cho một tháng.

### Quyền xem và lịch sử hóa đơn

- Người thuê chỉ xem hóa đơn đứng tên mình, kể cả khi đã rời phòng. Chủ trọ xem toàn bộ trong phạm vi quản lý. Áp dụng cho danh sách, chi tiết, chứng từ, thông báo và đường dẫn trực tiếp. Cư trú, nhận cọc hay tiếp nhận hợp đồng không cấp quyền xem hóa đơn của người khác.
- Phòng 101 chuyển A sang B ngày 10/06. A xem kỳ 05, B xem kỳ 06. Người ở cùng C không thấy hóa đơn của A hoặc B.
- Nhãn hiển thị theo ngữ cảnh được phép xem gồm **Hợp đồng hiện tại**, **Hợp đồng trước đây**, **Người thanh toán**, **Người ở cùng**, **Nghĩa vụ còn tồn đọng**, **Đã quyết toán**. Các nhãn đọc từ quan hệ và trạng thái nguồn, không cấp quyền truy cập (D57-151).

### Sửa hóa đơn Unpaid và khóa cấp QR

1. Chủ trọ chọn **Chỉnh sửa hóa đơn**. Nếu chưa cấp QR và chưa có giao dịch cần đối soát, BE cho sửa và chặn cấp QR mới trong lúc sửa. Hóa đơn vẫn ở `Unpaid`. Người thuê xem bản hiện hành và thấy **Hóa đơn đang được chỉnh sửa**. Nội dung đang sửa chỉ có hiệu lực khi chủ trọ phát hành bản sửa.
2. Nếu đã có QR còn khả năng nhận tiền hoặc lệnh cấp QR đang xử lý, BE chặn bắt đầu sửa và hủy hóa đơn. Để cho phép sửa hoặc hủy sau khi đã cấp QR, cần xác minh kênh thanh toán đã đóng mã cũ và đối soát không còn giao dịch đang xử lý. Với cấu hình chưa chứng minh đóng được mã, tiếp tục chặn sửa và hủy hóa đơn đã cấp QR.
3. Nếu xác nhận tiền đã vào hợp lệ trước khi mã cũ đóng, ghi `Paid` theo số tiền đã phát hành và dừng sửa. Giao dịch còn chưa rõ kết quả, tiền theo mã cũ hoặc chuyển ngoài luồng được đối soát. Trong lúc chưa có kết quả, Tronee tạm dừng yêu cầu người thuê trả lại. Hóa đơn đang sửa vẫn là nghĩa vụ chưa hoàn thành.
4. Khi phát hành bản sửa, BE tính lại hạn thanh toán theo ngày phát hành bản sửa và `PaymentDay`, cùng công thức ở bước 5 của phần Tạo và phát hành. Màn sửa hiện hạn cũ và hạn mới trước khi chủ trọ xác nhận. BE lưu người phát hành bản sửa, thời điểm và hạn cũ. Người thuê nhận thông báo trong app khi có bản sửa (D57-187). Nếu bản sửa đưa tổng về 0, hóa đơn chuyển sang **Không cần thanh toán** theo BILL-04 và không còn hạn thanh toán. Nếu tổng âm, BE từ chối và giữ nguyên bản đang có hiệu lực (D57-188).
5. BE dùng cùng một cơ chế kiểm tra trạng thái hóa đơn cho bắt đầu sửa và cấp QR, kể cả khi hai bên bấm đồng thời. Sau khi phát hành bản sửa hoặc bỏ chỉnh sửa, nếu đã hết chặn đối soát, người thuê bấm Thanh toán để nhận mã hợp lệ theo số tiền có hiệu lực. Mã đã đóng không được cấp lại. Nếu phụ lục đổi giá có hiệu lực khi đang sửa, chủ được bỏ phiên sửa dở, giữ nguyên hóa đơn và mọi chặn thanh toán.

| Case | Given | When | Then |
| --- | --- | --- | --- |
| INV-01 | Hợp đồng kỳ tháng 04/2027 | Lập hóa đơn | Tiền thuê và dịch vụ cùng kỳ tháng 04/2027. |
| INV-02 | Landlord lập hóa đơn với 0, 1 hoặc nhiều dòng điều chỉnh hợp lệ | Chủ trọ bấm Tạo và phát hành | Các khoản điều chỉnh thành dòng riêng, được tính vào tổng và hóa đơn phát hành ngay khi dữ liệu hợp lệ. |
| INV-03 | Hóa đơn đã phát hành | Admin đổi tên dịch vụ hoặc Landlord đổi giá | Mô tả, đơn giá và số tiền trên hóa đơn giữ nguyên. |
| INV-04 | Hóa đơn Unpaid chưa công nhận tiền và không còn vướng đối soát theo PAY-07B, PAY-20 và PAY-28 | Landlord có quyền hủy với lý do | Hóa đơn chuyển Cancelled và giữ chứng từ cũ. |
| INV-05 | Hóa đơn Paid | Người dùng yêu cầu chỉnh sửa hoặc hủy | Từ chối thao tác. Chứng từ và PaidAt giữ nguyên. |
| INV-06 | Hóa đơn lệch số tiền phải trả | Callback thông báo giao dịch | Giao dịch đi vào đối soát, hóa đơn chưa được công nhận Paid. |
| INV-07 | Hợp đồng kết thúc tại mốc 15/04 và có chỉ số cần dùng tại mốc này | Chủ trọ lập hóa đơn cuối kỳ 04/2027 | Khoảng tính dừng ở mốc kết thúc. Không yêu cầu chỉ số cuối tháng. |
| INV-08 | Hóa đơn kỳ 04/2027 có đủ dữ liệu và PaymentDay là 5 | Chủ trọ phát hành ngày 02/05, 05/05 hoặc 10/05/2027 | Hạn tương ứng là 05/05, 05/06 và 05/06/2027. Ghi DueDate cùng IssuedAt và giữ kỳ 04/2027 trong cả ba trường hợp. |
| INV-09 | Hóa đơn có DueDate là 05/06 và vẫn Unpaid, không chờ đối soát | Người thuê xem hóa đơn ngày 05/06 rồi ngày 06/06 theo giờ Việt Nam | Ngày 05/06 còn trong hạn, ngày 06/06 hiển thị quá hạn. |
| INV-10 | Hóa đơn cuối có tổng bằng 0 sau khấu trừ | Chủ trọ phát hành | Chứng từ chuyển Không cần thanh toán, khóa các dòng, không tạo giao dịch và đủ điều kiện hoàn thành nghĩa vụ hóa đơn cuối. |
| INV-11 | Hợp đồng giá tháng 3.000.000 đồng kết thúc lúc 00:00 ngày 15/04 | Tronee tính tiền thuê từ ngày 01/04 đến thời điểm kết thúc | Tính 14 trên 30 ngày, tiền thuê 1.400.000 đồng. |
| INV-12 | Chủ trọ công bố giá điện mới hiệu lực 01/05 và có số đọc tại ranh giới | Lập hóa đơn tháng 04 và tháng 05 | Áp đúng hai đơn giá theo kỳ và dùng số đọc ranh giới nhất quán. |
| INV-13 | Biểu mẫu thiếu chỉ số bắt buộc hoặc tổng tiền âm | Chủ trọ bấm Tạo và phát hành | Hiển thị lỗi để chủ trọ bổ sung hoặc chỉnh số liệu. Backend không tạo hóa đơn. |
| INV-14 | Ký 20/05, hiệu lực 01/06. Kỳ 05 phát hành ngày 02/06 | A, B, C ở cùng và chủ xem danh sách, chi tiết và tệp | Chỉ A và chủ có quyền xem kỳ 05. B trả kỳ 06, không nhận nợ A. C không thấy cả hai. Nợ kỳ 05 có thể trì hoãn trả cọc cho B. |
| INV-15 | Hóa đơn kỳ 04/2027 đủ tháng, đã có đủ chỉ số | Chủ trọ phát hành lúc 23:59 ngày 30/04 rồi lúc 00:00 ngày 01/05/2027 theo giờ Việt Nam | Lần đầu bị từ chối và nêu ngày phát hành được. Lần sau phát hành được (D57-187). |
| INV-16 | Hợp đồng kết thúc 00:00 ngày 15/04 hoặc chỉ chuyển người ngày đó | Phát hành ngày 15/04 | Chỉ trường hợp kết thúc hợp đồng được lập kỳ cuối 01–14/04. Nếu chỉ chuyển giao, chờ hết tháng và lập một hóa đơn cho B. |
| INV-17 | Hóa đơn Unpaid hạn 05/05, PaymentDay là 5, chưa cấp QR | Chủ trọ phát hành bản sửa ngày 06/05 | Màn sửa hiện hạn cũ 05/05 và hạn mới 05/06 trước khi xác nhận. Hạn thành 05/06. Lưu người phát hành bản sửa, thời điểm và hạn cũ. Người thuê nhận thông báo (D57-187). |
| INV-18 | Hóa đơn có dịch vụ theo đồng hồ và chủ trọ không gửi ảnh đồng hồ | Người thuê mở chi tiết | Thấy chỉ số đầu, chỉ số cuối, lượng dùng và đơn giá. Thiếu ảnh không chặn phát hành (D57-187). |
| INV-19 | Hóa đơn Unpaid 500.000 đồng, chưa cấp QR | Chủ trọ phát hành bản sửa có khấu trừ 500.000 đồng, hoặc bản sửa có khấu trừ 600.000 đồng | Trường hợp đầu chuyển sang Không cần thanh toán, không ghi PaidAt và không tạo doanh thu. Trường hợp sau bị từ chối, hóa đơn giữ 500.000 đồng và hạn cũ (D57-188). |
| INV-20 | Đang sửa, phụ lục chỉ đổi giá có hiệu lực | Chủ bỏ phiên | Đóng phiên, giữ nguyên bản phát hành, số tiền và mọi chặn thanh toán. |

## 8. Thanh toán, hoa hồng và tất toán cọc

### Ba nghĩa vụ độc lập

| Nghĩa vụ | Tiền đi đâu | Tronee ghi nhận bằng cách nào |
| --- | --- | --- |
| Tiền thuê và dịch vụ chuyển khoản | Người thuê → tài khoản chủ trọ đã kết nối | SePay Bank Hub đối soát tiền vào thông qua tài khoản/VA phù hợp. |
| Tiền thuê và dịch vụ trả tiền mặt | Người thuê → chủ trọ | Chủ trọ có quyền xác nhận đã nhận đủ và chịu trách nhiệm về việc xác nhận. |
| Phí nền tảng | Chủ trọ → Tronee | Tronee lập kỳ phí tháng. Chủ trọ thanh toán qua payOS, Tronee ghi nhận sau đối soát. |
| Cọc và tất toán | Người thuê → Tronee → người được hưởng | Tronee giữ cọc. Mỗi lần hoàn/chuyển có đích đến, chứng từ và trạng thái riêng. Tingee là ứng viên cần xác nhận khả năng thu và chi. |

Cấu hình và kiểm tra quyền tài khoản ngân hàng trước khi phát hành hướng dẫn thanh toán hoặc giải ngân. Tronee không cung cấp ví nội bộ hay thao tác rút tiền. SePay dùng để nhận diện giao dịch thuê, chủ trọ thanh toán phí qua yêu cầu thanh toán của Tronee.

### Xác nhận thanh toán thuê và đối soát

- Khi hóa đơn phát hành, người có quyền xem thấy nội dung và tổng tiền. Nút **Thanh toán** chỉ hiện với người được phép thanh toán cho hóa đơn theo nghĩa vụ và quyền hiện hành (D57-151). Tronee chỉ tạo QR chuyển khoản khi người thuê bấm nút này trên hóa đơn `Unpaid`. BE lấy số phải trả từ hóa đơn và tài khoản nhận đã liên kết của chủ trọ. Người thuê không nhập số tiền, tài khoản nhận hoặc nội dung dùng để đối soát trên Tronee. Bấm lại khi mã hiện tại còn dùng được thì trả lại cùng mã. Nếu mã cũ đang được đối soát và kết quả chưa rõ, hiển thị thông điệp và các hành động tại [mục 11](#11-ngoại-lệ-tích-hợp-và-trung-tâm-hỗ-trợ) (D57-152).
- Kênh chuyển khoản phải **nhận đúng số tiền của hóa đơn trong một giao dịch**. Phương án tích hợp ưu tiên VA riêng theo đơn, để nhận diện hóa đơn bằng VA/mã đơn của provider và không dựa vào nội dung chuyển khoản do người thuê nhập. Nếu app ngân hàng cho sửa số tiền, cấu hình được bật phải từ chối khoản chuyển sai số tiền. Nếu cần khóa cả ô nội dung trong app ngân hàng, phải kiểm thử trên cấu hình thực tế. Chỉ bật QR cho cấu hình đáp ứng yêu cầu nhận tiền vào đúng tài khoản chủ trọ và kiểm soát số tiền.
- BE xác minh nguồn webhook, kết nối, tài khoản nhận, chiều tiền vào, mã đối soát, số tiền và thời điểm hợp lệ. Khi công nhận, lưu giao dịch, đánh dấu Paid và ghi PaidAt theo thời điểm giao dịch được ngân hàng xác nhận trong cùng lần ghi nghiệp vụ. Trang trở về từ provider chỉ phản ánh tiến trình.
- Khi người thuê trả tiền mặt, Landlord bấm “Đã thanh toán tiền mặt” trên hóa đơn Unpaid. Tronee ghi PaidAt tại thời điểm xác nhận. Trong hai kênh MVP, hóa đơn Paid không có giao dịch chuyển khoản được công nhận là tiền mặt. Không suy từ giao dịch chưa khớp hoặc đến sau khi đã xác nhận tiền mặt.
- Một giao dịch được công nhận cho mỗi nghĩa vụ. Một giao dịch không được trả hai nghĩa vụ. Webhook gửi lại không tạo khoản thu hay doanh thu mới. Giao dịch trùng tiền thực tế, tiền thiếu/thừa hoặc sai mã lưu để đối soát và không thay thế giao dịch đã công nhận. Tronee cần tra cứu bù khi thiếu callback theo khả năng provider.

#### Đối soát báo chuyển khoản hóa đơn

- Mã sự kiện nhận diện thông báo, mã giao dịch trong từng kết nối nhận diện khoản tiền. Khi mã sự kiện đã dùng cho Y xuất hiện trên báo xác thực khác cho X, giữ nguyên Y. Nếu X liên kết đáng tin với QR cũ hoặc hóa đơn, lưu đủ chứng cứ và chặn bắt đầu sửa, phát hành bản sửa, hủy hóa đơn, mở QR mới và ghi nhận tiền mặt, kể cả báo thiếu 1 đồng hay mâu thuẫn chiều tiền. Bỏ phiên sửa không gỡ chặn. Chỉ bị nêu tên khi thiếu liên kết thì lưu để tra soát, không khóa theo tên. Cùng một giao dịch mâu thuẫn giữa hai nghĩa vụ vẫn theo PAY-07B.
- Tra cứu độc lập ngay khi phát hiện bằng kết nối và mã giao dịch gốc. Kiểm tra chứng từ, tài khoản nhận, mã QR, phiên bản hóa đơn, chiều tiền, số tiền, loại tiền và thời điểm ghi có. Cho kết luận dù không có mã sự kiện mới. Kênh không hỗ trợ tra cứu theo mã giao dịch thì chuyển Admin ngay. Quá 24 giờ từ lần phát hiện đầu mà chưa kết luận thì tạo một việc **P0** cho Admin. Lặp báo không đặt lại thời hạn hay nhân việc. Không tự gỡ theo thời gian.
- Khi còn chờ, không yêu cầu khách trả lại và không báo quá hạn. Giữ hạn gốc. Nếu xác minh rõ chuyển thiếu, kết luận **Chưa thanh toán đủ**, giữ chứng từ khoản đã nhận để tra soát, kết thúc chờ của riêng khoản đó. Không ghi Paid. Các khoản khác đang chờ vẫn chặn, điều kiện đóng QR của PAY-20 vẫn áp dụng.
- Dùng giờ ghi có làm PaidAt khi công nhận chuyển khoản. Giờ xác minh không được trước giờ ghi có hay sau mốc tiếp nhận đáng tin tương ứng. Không tự nới độ chính xác. Nếu giờ bất hợp lý hoặc thiếu căn cứ thì tra cứu độc lập, kể cả khi mã sự kiện chưa từng trùng. Không dùng một báo lỗi để loại tiền, mở sửa hay tự công nhận khi gửi lại.
- Giữ mốc xác minh hợp lệ đầu tiên. Bản lặp của cùng sự kiện không tự nâng mốc hay thay biên nhận. Báo mới phải đáp ứng các điều kiện thời gian và nội dung. Khi thiếu mốc đầu đáng tin thì kết luận bằng tra cứu có căn cứ.
- Hai khoản thật cho một hóa đơn thì khoản đầu tiên được xác minh đủ điều kiện tất toán một lần. Khoản còn lại vào hồ sơ tiền thừa, kể cả có giờ ghi có sớm hơn. Không nhân phí hay chuyển sang hóa đơn khác. Chủ trọ nhận tiền nên chịu trách nhiệm hoàn phần thừa. Tronee báo cả hai bên và theo dõi đến khi có xác nhận đã hoàn, không tự hoàn thay chủ.

Màn hình thanh toán và đối soát chi tiết áp dụng quyền xem tại [mục 7](#quyền-xem-và-lịch-sử-hóa-đơn). Một hợp đồng còn nhiều người có nghĩa vụ vẫn tất toán theo tất cả hóa đơn đã phát hành còn hiệu lực và căn cứ giải quyết cọc tại [mục 6](#bàn-giao-và-hoàn-tất-hợp-đồng). Giữ chứng từ lịch sử, chứng từ đã phát hành bất biến theo quy tắc hiện hành và quy trình sửa Unpaid riêng tại mục 7 (D57-151).

### Hoa hồng theo kỳ

- Tronee tổng hợp doanh thu đã công nhận của chủ trọ, gồm hóa đơn nhận tiền mặt đã xác nhận. Dòng hoa hồng có nguồn đối chiếu là giao dịch nhận tiền hoặc hóa đơn tiền mặt. Không lấy mọi khoản tiền vào ngân hàng chủ trọ làm doanh thu. Cọc giữ chờ xử lý được theo dõi riêng.
- Khi chốt kỳ, tạo khoản phí và chi tiết nguồn đủ để giải thích số tiền. payOS thu khoản phí này. Chủ trọ nợ phí không làm thay đổi Paid của hóa đơn người thuê. Tỷ lệ khởi điểm là **5% trên tổng giá trị chính xác, trước khi làm tròn, của các dòng `InvoiceItems.ItemType = Rent` trên hóa đơn đã thanh toán** (D57-125). Các dòng dịch vụ, phụ thu và khấu trừ chỉ ảnh hưởng tổng hóa đơn theo mục 7, không tham gia căn cứ tính phí. Ví dụ, hóa đơn 3.000.000 đồng gồm 2.500.000 đồng tiền thuê và 500.000 đồng dịch vụ thì hoa hồng là **125.000 đồng**. Chốt cuối tháng và hạn thanh toán 7 ngày lịch kể từ lúc phát hành kỳ phí theo Q12.
- Mỗi hóa đơn có tối đa một nguồn hoa hồng hợp lệ. Webhook lặp hoặc xác nhận lặp không tạo thêm dòng phí. Quy trình sửa kỳ phí sau chốt thuộc phạm vi sau MVP.

### Giữ và tất toán cọc

- Tronee chỉ xác nhận khoản cọc được công nhận một lần. Khi ký hết hạn hợp lệ, dùng quy tắc tại mục 6. Khi hợp đồng kết thúc, cọc có thể hoàn người thuê, chuyển chủ trọ hoặc chia cho cả hai theo thỏa thuận đã được xác nhận. Khi điều kiện chi chưa xác định hoặc còn bất đồng, chưa tự động chuyển tiền.
- Khoản thu phát hiện sau khi đã giải phóng khoảng thuê đi vào luồng Admin xử lý ngoại lệ. Khoản đang tranh chấp được giữ đến khi có thỏa thuận được xác nhận hoặc căn cứ giải quyết theo chính sách của Tronee.
- Phân bổ theo người nhận và số tiền, kiểm tra tổng phần đã chi và đang dành chi không vượt tiền thực nhận có thể giải ngân. Ghi mỗi lần chi và đích nhận. Khi timeout hoặc kết quả chưa rõ, tra cứu lệnh cũ trước khi thử lại. Chỉ tất toán sau khi các phần đã được xác nhận chi thành công. Tiền cọc nhận thừa/muộn được xử lý theo giao dịch nguồn bất thường, không lấy từ cọc hợp lệ của yêu cầu.
- **Tronee chịu phí lệnh chi cọc trong MVP**, gồm hoàn toàn bộ, chuyển toàn bộ, chia cọc, hoàn ngoại lệ và phí phát sinh khi gửi lại lệnh chi đã xác nhận thất bại. Mỗi người nhận được đúng số tiền đã duyệt. Phí được đối soát riêng theo từng lệnh chi như chi phí vận hành của Tronee và không làm giảm số dư cọc. Khi chia cọc, tính chi phí theo các lệnh thực tế.
- Trước khi chạy tiền thật, cần xác minh quyền chi, nguồn tiền, sự kiện thu/chi, tài khoản nhận và cách provider thu phí để người nhận nhận đủ số tiền đã duyệt (Q13).

### Admin xử lý ngoại lệ tiền cọc

1. Admin được cấp quyền xử lý tiền cọc mở danh sách ngoại lệ. Danh sách gồm khoản thu phát hiện muộn, chuyển sai hoặc trùng, tranh chấp trả cọc, và lệnh chi lỗi hoặc chưa rõ kết quả. Các khoản chi đã đủ điều kiện tự động theo quy tắc của Tronee được đưa thẳng vào luồng chi.
2. Hồ sơ cho phép đối chiếu yêu cầu thuê hoặc hợp đồng, giao dịch gốc, số đã chi và số còn giữ, người nhận và tài khoản đích đã xác minh, đề xuất của các bên và lịch sử lệnh chi. Với khoản thu phát hiện muộn, Admin đối chiếu giao dịch và người nhận, kiểm tra các lần hoàn trước đó, rồi duyệt hoàn cho người thuê. Giữ nguyên yêu cầu đã hết hạn hoặc đã rút.
3. Với tranh chấp, Tronee xác nhận tiếp nhận trong **2 ngày làm việc**. Từ lúc Tronee gửi yêu cầu bổ sung, hai bên có **7 ngày lịch** để phản hồi hoặc thống nhất. Chỉ khi mọi hóa đơn còn hiệu lực của hợp đồng đều Paid hoặc Không cần thanh toán và hai bên cùng xác nhận chi riêng, số tiền, người nhận của phần không tranh chấp, Admin có quyền mới được duyệt chi phần đó. Phần đang tranh chấp tiếp tục được giữ.
   - Hết hạn mà vẫn bất đồng, hồ sơ chuyển **Chờ kết quả giải quyết tranh chấp**. Tronee thông báo số tiền đang giữ, lý do và điều kiện giải ngân. Im lặng không được tính là đồng ý.
   - Căn cứ giải ngân là cùng một phương án phân bổ được hai bên xác nhận, hoặc bản án hay quyết định có hiệu lực của cơ quan có thẩm quyền áp dụng cho khoản tiền đó. Hợp đồng, biên bản, ảnh và chứng từ dùng để đối chiếu từng khoản. Admin không tự xác định tỷ lệ chia khi các bên chưa thống nhất.
4. Khi duyệt, BE ghi người duyệt, thời điểm, căn cứ, số tiền và người nhận rồi tạo lệnh chi. Nếu lệnh trước đó chưa rõ kết quả, tra cứu trước. Chỉ cho thử lại khi xác nhận lệnh trước thất bại. Khi chia cho hai bên, theo dõi từng phần và chỉ tất toán cọc khi mọi phần đã chi thành công.

#### Quyết toán cọc sau khi đã chi riêng

- Hai bên xác nhận tổng quyền hưởng từng người. Trình bày riêng số đã nhận, số còn phải chi, khoản đang tranh chấp và lệnh chưa rõ kết quả. Đối chiếu mỗi chứng từ đúng một lần, gồm khoản hoàn theo phụ lục cũ và khoản khấu trừ đã chi cho chủ. Không tạo lệnh mới cho phần đã chi hoặc đã dành cho lệnh chưa rõ kết quả.
- Từ chối ngay khi lập nếu quyền hưởng mới thấp hơn số bên đó đã nhận. Báo rõ bên và số tối thiểu. Không tự thu hồi hoặc bù trừ. Chỉ chuyển ngoại lệ chênh lệch này cho Admin khi có bản án hoặc quyết định có hiệu lực của cơ quan có thẩm quyền.
- Lưu các phiên bản và chứng cứ trong cùng hồ sơ. Khi đổi số tiền, người nhận hoặc phân bổ, hai bên xác nhận lại. Admin có quyền kiểm tra và ghi nhận bản án hoặc quyết định có hiệu lực của cơ quan có thẩm quyền thay xác nhận trong đúng phần được giải quyết. Không tự quyết cách chia. Đã chi đủ và đủ điều kiện hoàn tất thì đóng hồ sơ, không lập lệnh 0 đồng.
- Còn hóa đơn chưa thanh toán thì có thể lập phương án, chưa được chi riêng. Khách được phản đối chính hóa đơn của mình kèm lý do. Gắn hồ sơ với hóa đơn và đưa vào danh sách tranh chấp của Admin. Không cấp quyền xem hóa đơn của người khác.
- Nếu một trong hai bên phản đối lúc lệnh đang xử lý, lưu thời điểm và lý do, ngừng lệnh mới liên quan và tra cứu lệnh cũ trước khi tính lại. Không tự đảo hoặc gửi lại. Ghi đúng số đã chi, phần chưa chi không được hiển thị đã tất toán. Giữ lịch sử khi rút phản đối.

| Case | Given | When | Then |
| --- | --- | --- | --- |
| PAY-01 | Tiền vào đúng người nhận, mã và số tiền của hóa đơn Unpaid | Webhook hợp lệ được xử lý lại | Một giao dịch được công nhận, một thời điểm PaidAt và một nguồn hoa hồng. |
| PAY-02 | Một hóa đơn Unpaid có xác nhận tiền mặt và webhook chuyển khoản đồng thời | Hai hành động được xử lý | Một đường thắng và xác định phương thức chính thức. Tiền thực nhận ở đường còn lại được đưa vào đối soát. |
| PAY-03 | Landlord đã thanh toán phí nhưng người dùng vừa quay lại từ trang thanh toán | Chưa có xác nhận giao dịch | Phí chưa được đánh dấu đã trả. Kết quả tới sau dựa trên đối soát hợp lệ. |
| PAY-04 | Hóa đơn người thuê đã Paid và kỳ phí của chủ trọ quá hạn | Người thuê mở hóa đơn | Hóa đơn vẫn Paid. |
| PAY-05 | Có hai phần cọc được duyệt chi và một lần chi chưa biết kết quả | Worker phục hồi | Đối soát lần cũ, không gửi chi lặp và chưa tất toán. |
| PAY-06 | Hai yêu cầu giải ngân có tổng vượt tiền cọc còn khả dụng | Gửi đồng thời | BE chặn phân bổ vượt số còn giữ. |
| PAY-07 | Phát hiện tiền cọc sau khi yêu cầu đã hết hạn hoặc đã rút và Admin có quyền đã xác minh giao dịch gốc, người nhận và lịch sử hoàn | Admin duyệt | Tronee ghi người duyệt và căn cứ, tạo lệnh hoàn theo giao dịch gốc. Yêu cầu giữ trạng thái hết hạn hoặc đã hủy tương ứng. |
| PAY-07B | Giao dịch của nghĩa vụ A được báo lại với cùng mã trong cùng kết nối | Phát lại y hệt, rồi báo mâu thuẫn cho nghĩa vụ B | Không ghi tiền lần hai. Giữ giao dịch gốc và lịch sử các biến thể. Khi có mâu thuẫn, chặn mở yêu cầu thanh toán, sửa hoặc hủy hóa đơn và giải ngân liên quan cho cả A và B. Chỉ chặn rút yêu cầu thuê đã Accepted có giao dịch cọc đang xác minh, vẫn cho rút khi Pending theo RENT-12 và RENT-13. Admin có quyền xác minh chứng cứ và xác định đúng nghĩa vụ trước khi gỡ chặn. Không tự chuyển tiền hay tự hoàn. Giải phóng phòng đúng hạn RENT-11 và tiếp tục tra soát tiền. |
| PAY-08 | Người thuê phản đối đề xuất khấu trừ và chưa có căn cứ giải quyết theo chính sách | Admin xem hồ sơ | Admin có thể yêu cầu chứng cứ. Phần tiền đang tranh chấp tiếp tục được giữ. |
| PAY-09 | Tài khoản Admin chưa được cấp quyền xử lý tiền cọc | Gửi thao tác duyệt hoàn hoặc chia cọc ngoại lệ | BE từ chối thao tác và không tạo lệnh chi. |
| PAY-10 | Cọc 5 triệu đồng được duyệt hoàn 4,5 triệu cho người thuê và chuyển 500.000 đồng cho chủ trọ | Hai lệnh chi được thực hiện và phát sinh phí | Mỗi bên nhận đủ số tiền đã duyệt. Tronee đối soát phí từng lệnh riêng với tiền cọc. |
| PAY-11 | Lệnh hoàn cọc đã được xác nhận thất bại và có phí phát sinh | Tronee gửi lại lệnh chi | Số tiền hoàn đã duyệt giữ nguyên. Tronee chịu phí phát sinh thực tế và đối soát theo từng lệnh. |
| PAY-12 | Hai bên còn bất đồng và đã qua 7 ngày lịch kể từ khi Tronee gửi yêu cầu bổ sung | Hệ thống xử lý hết hạn phản hồi | Hồ sơ chuyển Chờ kết quả giải quyết tranh chấp. Phần đang tranh chấp tiếp tục được giữ và không tự giải ngân. |
| PAY-13 | Hai bên đồng ý chi riêng phần không tranh chấp, cùng người nhận và số tiền | Admin có quyền xét duyệt và hệ thống kiểm lại trước khi chi | Chỉ chi phần đã xác nhận khi mọi hóa đơn còn hiệu lực đều Paid hoặc Không cần thanh toán. Còn một hóa đơn chưa xong thì chặn chi riêng. Giữ phần tranh chấp. |
| PAY-14 | Đã thu hóa đơn gồm 4 triệu tiền thuê, 500.000 đồng dịch vụ và khấu trừ 200.000 đồng | Tronee chốt kỳ hoa hồng áp dụng tỷ lệ 5% | Căn cứ tính phí là 4 triệu đồng, hoa hồng là 200.000 đồng. Hạn thanh toán là 7 ngày lịch kể từ khi phát hành kỳ phí. |
| PAY-15 | Đã thu hóa đơn 3.000.000 đồng gồm 2.500.000 đồng tiền thuê và 500.000 đồng dịch vụ | Tronee áp dụng tỷ lệ khởi điểm 5% | Căn cứ tính phí là 2.500.000 đồng, hoa hồng là 125.000 đồng. |
| PAY-16 | Chủ trọ vừa phát hành một hóa đơn Unpaid | Người thuê mở hóa đơn rồi bấm Thanh toán hai lần trong lúc cùng mã còn hiệu lực | Chỉ tạo QR khi người thuê bắt đầu thanh toán. Trả cùng mã khi bấm lại. Số tiền lấy từ hóa đơn và tiền về tài khoản chủ trọ. |
| PAY-17 | Hóa đơn 3.000.000 đồng có QR chuyển khoản trên cấu hình ngân hàng được đề xuất | Người thuê thử chuyển thiếu hoặc thừa | Ngân hàng từ chối khoản sai số tiền. Nếu kiểm thử cho thấy ngân hàng vẫn nhận, cấu hình chưa đạt tiêu chí để bật tính năng này. |
| PAY-18 | Hóa đơn dùng VA riêng theo đơn | Người thuê thử đổi nội dung chuyển khoản trong app ngân hàng và chuyển đúng số tiền | Tronee vẫn xác định đúng hóa đơn từ VA/mã đơn đã cấp và chỉ công nhận một giao dịch. BE ghi nhận app ngân hàng có cho sửa ô nội dung hay không trong kết quả tích hợp. |
| PAY-19 | Hóa đơn Unpaid chưa từng cấp QR và chủ trọ đã bắt đầu sửa | Người thuê bấm Thanh toán | BE chưa tạo QR và báo hóa đơn đang được chỉnh sửa. Sau khi phát hành bản sửa, QR dùng số tiền mới. |
| PAY-20 | Hóa đơn đã có QR còn khả năng nhận tiền hoặc yêu cầu tạo mã chưa rõ kết quả | Chủ trọ thử sửa hoặc hủy hóa đơn | BE chặn cả hai. Chỉ cho sửa hoặc hủy sau khi xác minh QR cũ không nhận được tiền và không còn giao dịch cần đối soát. Trong lúc chờ không nhắc trả lại và không báo quá hạn. |
| PAY-21 | Đang đối soát để đóng mã cũ trước khi sửa | Xác nhận khoản chuyển hợp lệ đã vào trước lúc mã đóng | Ghi Paid theo số tiền đã phát hành và dừng thao tác sửa. |
| PAY-22 | Hóa đơn Unpaid chưa cấp QR và chưa có thanh toán đang xử lý | Chủ trọ bắt đầu sửa cùng lúc người thuê bấm Thanh toán | Chỉ thao tác sửa hoặc cấp QR được thực hiện trước. Thao tác còn lại nhận kết quả bị chặn. |
| PAY-23 | Cọc 2 triệu, đã trả khách 300.000, tranh chấp 500.000 | Trình chi riêng khi đủ điều kiện, sau đó quyết toán khách 1,5 triệu và chủ 500.000 nếu chưa chi thêm | Trình tối đa 1,2 triệu. Khi quyết toán còn trả khách 1,2 triệu, chủ 500.000. Không trừ một chứng từ hai lần. |
| PAY-24 | Một bên nhận 300.000, nay chỉ được đề xuất 200.000 | Thử lập rồi thử lại với 300.000 | Từ chối ngay lần đầu, hiện tối thiểu 300.000. Lần sau phần còn phải chi cho bên đó bằng 0. Không tạo lệnh 0 hoặc tự bù. |
| PAY-25 | Đã xác nhận một bản rồi đổi người nhận hoặc số tiền | Thử dùng xác nhận cũ, sau đó xuất trình quyết định có hiệu lực của cơ quan có thẩm quyền | Bản mới phải xác nhận lại trừ đúng phần được quyết định. Giữ bản cũ, không cho Admin tự chia. |
| PAY-26 | Còn một hóa đơn nợ | Khách phản đối hóa đơn của mình kèm lý do | Chặn chi riêng, hồ sơ vào danh sách tranh chấp Admin. Không cho xem hóa đơn người khác. |
| PAY-27 | Hồ sơ đã Hoàn tất, lệnh chi đang xử lý | Lần lượt thử chủ và khách phản đối, sau đó lệnh thành công, thất bại hoặc chưa rõ | Hồ sơ vẫn Hoàn tất. Dừng lệnh mới liên quan, tra cứu, không chi lặp hoặc tự đảo. Chỉ ghi thành công phần đã xác nhận, phần còn lại chưa tất toán. |
| PAY-28 | Báo X dùng lại mã sự kiện của Y và khớp QR cũ, kể cả thiếu một đồng | Thử sửa, phát hành bản sửa, hủy hóa đơn, mở QR, thu tiền mặt và bỏ phiên | Chặn năm thao tác đầu. Bỏ phiên giữ chặn, tra cứu X ngay, Y nguyên vẹn. Báo chưa xác thực không tự khóa theo tên. |
| PAY-29 | Chỉ lặp cùng mã, lần đầu phát hiện lúc 09:00 | Thử đúng 24 giờ và ngay sau 24 giờ, rồi thử kênh không tra được | Chưa quá 24 giờ thì chưa nâng vì thời gian. Quá hạn tạo một P0, không gỡ. Kênh thiếu tra cứu chuyển Admin ngay. Không đòi trả lại hoặc báo quá hạn khi chờ. |
| PAY-30 | Tra cứu độc lập xác nhận chuyển thiếu | Kết luận khi còn hoặc không còn khoản chờ khác | Chưa thanh toán đủ, lưu khoản nhận, kết thúc chờ riêng. Không tự Paid, không bỏ chặn của khoản khác hay QR chưa đóng. |
| PAY-31 | Ghi có 10:05, xác minh 10:04 hoặc sau lúc tiếp nhận | Thử cả mã mới và mã trùng, gửi lại rồi tra cứu độc lập | Không mở sửa hoặc công nhận chỉ vì báo lỗi hay phát lại. Nếu đủ chứng cứ đã vào trước đóng QR thì PaidAt 10:05 và dừng sửa. |
| PAY-32 | Báo đầu hợp lệ 10:12, cùng mã lặp 10:18 | Báo khác hợp lệ 10:13 tới sau | Không đẩy mốc lên 10:18. Nếu mốc đầu thiếu tin cậy, yêu cầu tra cứu độc lập. |
| PAY-33 | Hai chuyển khoản đủ tiền cho cùng hóa đơn | Khoản xác minh sau có giờ ghi có sớm hơn | Giữ biên nhận đầu, tính phí một lần. Chủ hoàn tiền thừa, Tronee báo hai bên và theo dõi tới xác nhận hoàn. |
| PAY-34 | Chi riêng nhiều lần, hoàn theo phụ lục cũ và khấu trừ đã trả cho chủ | Đối chiếu bản cuối, lặp lại cùng chứng từ | Tính từng chứng từ đúng một lần theo người nhận. Nếu mọi phần đã chi đủ và đủ điều kiện thì đóng hồ sơ, không tạo lệnh 0 đồng. |
| PAY-35 | Quyền hưởng thấp hơn đã nhận | Thử chuyển Admin chỉ có đề nghị rồi thử với bản án có hiệu lực | Chỉ chuyển ngoại lệ này khi có bản án hoặc quyết định có hiệu lực của cơ quan có thẩm quyền. Không tự thu hồi, không bù trừ. |

## 9. Chat và thông báo

### Chat nội bộ

- Hỗ trợ trò chuyện trực tiếp và nhóm. Luồng liên hệ chủ trọ đi qua chat. Người cho thuê trả lời trực tiếp. Tự động trả lời có thể mở rộng ở giai đoạn sau cùng Agent. Phạm vi tệp MVP gồm ảnh và PDF, tối đa bốn tệp mỗi tin và 10 MB mỗi tệp.
- Tạo nhanh nhóm của một khu trọ lấy chủ trọ, các tài khoản người thuê chính và người ở cùng hiện cư trú thuộc hợp đồng phòng đang hiệu lực, gộp tài khoản trùng. Tổng số người không dùng thay danh sách tài khoản. Việc tạo nhóm là chụp danh sách tại thời điểm tạo. Cư dân đến/rời sau đó do chủ trọ thêm/gỡ thủ công.
- Chỉ thành viên đang tham gia được nhận và gửi tin mới. Thành viên mới không xem tin trước khi tham gia. Người tham gia lại không xem tin trong khoảng vắng mặt. Người chuyển đi nhưng chủ trọ chưa gỡ vẫn có quyền thành viên. Lịch sử tham gia phục vụ lọc quyền đọc. Mỗi khu có một nhóm tạo nhanh. Thành viên được tự rời. Thêm thủ công giới hạn ở tài khoản có căn cứ cư trú theo Q14.

### Thông báo

- App và email cho ba sự kiện: hợp đồng gốc đã sẵn sàng ký, phụ lục đã sẵn sàng ký, kết quả duyệt/từ chối hồ sơ đăng ký Landlord qua tài sản đầu tiên. Sự kiện sẵn sàng ký gửi cho tất cả người phải ký. Người dùng nộp lại sau từ chối và vẫn là Tenant tiếp tục thuộc luồng onboarding. Tài sản bổ sung của Landlord chỉ báo trong app.
- Các thông báo nghiệp vụ còn lại dùng app. Tin nhắn ở inbox Chat. Email xác minh đăng nhập/tài khoản đi theo tính năng xác thực. Email nghiệp vụ gửi tới địa chỉ đã xác minh và dẫn về Tronee. Giấy tờ và file riêng tư chỉ mở sau kiểm tra quyền.
- Một sự kiện tạo tối đa một thông báo app cho mỗi người nhận. Việc gửi email thất bại không làm đảo kết quả nghiệp vụ.
- Trung tâm thông báo cấp tài khoản dùng chung cho Người thuê và Chủ trọ. Mỗi thông báo ghi workspace và ngữ cảnh nghiệp vụ được phép hiển thị. Bộ lọc **Tất cả**, **Người thuê**, **Chủ trọ**. Hiển thị tổng số chưa đọc của tài khoản và số chưa đọc trong từng bộ lọc workspace tương ứng (D57-147).
- BE kiểm tra quyền đọc thông báo theo tài khoản người nhận và kiểm tra riêng quyền mở đích theo workspace và bản ghi. Người nhận vẫn đọc được tiêu đề và nội dung đã duyệt cho inbox của chính họ khi đích hết hạn, không khả dụng, bị xóa hoặc không còn quyền truy cập. Khi chặn mở đích, chặn tài liệu hợp đồng và dữ liệu bản ghi đích, kể cả dữ liệu từng được tải vào cache. Không lộ thêm dữ liệu của đích qua bản xem trước, URL hoặc cache (D57-147).
- Đích hợp lệ ở workspace khác được mở sau khi kiểm quyền và tự chuyển workspace tạm. Lựa chọn mặc định đã lưu của tài khoản trên thiết bị giữ nguyên. Chỉ ghi `ReadAt` lần đầu sau khi mở đích thành công. Mở đích thất bại giữ nguyên `ReadAt`, dù giá trị đang là null hay đã có mốc đọc (D57-147).
- Phân biệt đích hết hạn với đích tạm thời không khả dụng để hướng dẫn bước tiếp theo. Chỉ nêu đích đã bị xóa khi việc tiết lộ thông tin đó được phép. Với đích không có quyền truy cập, đưa người dùng về màn chính phù hợp (D57-147, D57-148).
- **Email báo hợp đồng sẵn sàng ký là bắt buộc trong MVP.** Khi bản hợp đồng gốc đã sẵn sàng và phiên ký mở cho cả hai bên, BE lưu trạng thái ký, thông báo app và công việc gửi email trong cùng transaction. Mỗi người phải ký có một công việc gửi email cho lần mở ký ban đầu. Email nêu hạn ký chung và dẫn vào trang hợp đồng. Khôi phục phiên ký tiếp tục theo Q09.
- MVP dùng `OutboxMessages` chung cho email xác minh tài khoản và ba sự kiện email nghiệp vụ. Worker kiểm tra link xác minh còn hiệu lực hoặc địa chỉ nhận email nghiệp vụ đã xác minh trước khi gửi. Lỗi tạm thời được thử lại theo lịch. Sau khi hết lượt thử hoặc gặp lỗi vĩnh viễn, ghi kết quả để vận hành tra cứu. Phát lại cùng sự kiện dùng cùng công việc gửi email. [Schema outbox](database/tronee-mvp-schema.md#4-outboxmessages--dùng-chung-trong-mvp).

### Link email, push và deep link

- Web, Android và iOS dùng cùng quy tắc. Ưu tiên mở app native đã cài khi nền tảng hỗ trợ, dự phòng mở Web. Nếu cần đăng nhập, giữ đích tối đa **30 phút** qua luồng đăng nhập. Nếu đang ở sai tài khoản, cho chọn đổi tài khoản rõ ràng. BE kiểm tra lại quyền trước khi hiển thị và cung cấp đường về màn chính an toàn nếu bị từ chối. Đích hết hạn hoặc không khả dụng có giải thích và hành động khôi phục an toàn (D57-148).
- Mốc 30 phút chỉ giữ ý định điều hướng. Hiệu lực phiên, token xác minh email, token đặt lại mật khẩu, hạn ký, hạn thanh toán tiền cọc và các hạn nghiệp vụ áp dụng độc lập. Chỉ nhận đích nội bộ theo allowlist và chặn chuyển hướng tùy ý. Mở link đưa người dùng đến đúng màn hình được phép. Thao tác nhạy cảm cần bước xác nhận và kiểm quyền riêng (D57-148).
- Triển khai logic dùng chung, dự phòng Web và kiểm thử điều hướng, bảo mật tự động. Android kiểm App Links và Digital Asset Links trên miền phát triển cô lập nếu có, dùng chứng chỉ ký phát triển được phép. Digital Asset Links hỗ trợ nhiều fingerprint. Giữ khóa production riêng và không cấp chứng chỉ phát triển trên miền production. iOS tiếp tục với tài khoản miễn phí, kiểm khả năng của xtool, provisioning profile và Associated Domains. Khả năng mở native chưa chứng minh là khoảng trống nghiệm thu. Không mua Apple Developer hoặc phát hành qua store (D57-155).

| Case | Given | When | Then |
| --- | --- | --- | --- |
| CHAT-01 | Hai hợp đồng cùng khu có chung một tài khoản cư trú | Chủ trọ tạo nhanh nhóm | Tài khoản đó chỉ được thêm một lần. |
| CHAT-02 | Nhóm đã được tạo | Có cư dân mới hoặc cư dân cũ kết thúc hợp đồng | Danh sách chat giữ nguyên tới khi chủ trọ cập nhật thủ công. |
| CHAT-03 | Người dùng bị gỡ rồi được thêm lại | Mở lịch sử | Không xem được tin trong thời gian không tham gia. |
| NOTIF-01 | Hợp đồng hoặc phụ lục đã sẵn sàng ký | Hệ thống phát sự kiện, rồi xử lý lặp | Mỗi người phải ký có một thông báo app và một công việc gửi email. Với hợp đồng gốc, email nêu hạn ký chung và dẫn về hợp đồng. |
| NOTIF-02 | Một hồ sơ onboarding và một tài sản bổ sung được duyệt | Hệ thống gửi kết quả | Onboarding gửi app và email. Tài sản bổ sung gửi app. |
| NOTIF-03 | Người nhận vẫn có quyền đọc thông báo trong inbox của mình và đã mất quyền mở hợp đồng | Đọc thông báo rồi thử mở đích | Vẫn đọc được tiêu đề và nội dung đã duyệt. BE chặn tài liệu hợp đồng và dữ liệu bản ghi đích, không lộ thêm qua bản xem trước, URL hoặc cache. Lần mở thất bại giữ nguyên `ReadAt` (D57-147). |
| NOTIF-03a | Web có thông báo hợp đồng trong inbox của người nhận và người này vừa mất quyền mở hợp đồng. Chạy với `ReadAt` null và với mốc đã lưu | Đọc thông báo, bấm mở đích rồi tải lại inbox | Vẫn thấy tiêu đề và nội dung đã duyệt. BE chặn hợp đồng và dữ liệu bản ghi đích, không lộ thêm qua bản xem trước, URL hoặc cache. Lần mở thất bại giữ nguyên `ReadAt`. Null vẫn là null, mốc đã lưu giữ nguyên (D57-147). |
| NOTIF-03b | Android và iOS có thông báo hợp đồng trong inbox của người nhận và người này vừa mất quyền mở hợp đồng. Chạy với `ReadAt` null và với mốc đã lưu | Đọc thông báo trong app, bấm mở đích rồi quay lại inbox | Vẫn thấy tiêu đề và nội dung đã duyệt. BE chặn hợp đồng và dữ liệu bản ghi đích, không lộ thêm qua bản xem trước, URL hoặc cache. Lần mở thất bại giữ nguyên `ReadAt`. Null vẫn là null, mốc đã lưu giữ nguyên (D57-147). |
| NOTIF-04 | Hợp đồng sẵn sàng ký, công việc gửi email đã được lưu | Dịch vụ gửi báo lỗi tạm thời | Worker thử lại trên cùng công việc. Hợp đồng vẫn chờ ký với hạn đã công bố và thông báo app vẫn hiển thị. |
| NOTIF-05 | Auth đã ghi nhận 5 lượt gửi lại trong 24 giờ | Người dùng yêu cầu gửi lại sau khi chuyển sang outbox chung | Auth vẫn áp dụng giới hạn hiện hành. Các lượt cũ còn trong cửa sổ được tính, kể cả khi nội dung thư đã được dọn. |
| NOTIF-06 | Tài khoản có thông báo chưa đọc ở cả hai workspace và đang dùng Người thuê | Mở thông báo Chủ trọ có đích còn quyền | Tự chuyển sang Chủ trọ sau kiểm quyền và chỉ đánh dấu đã đọc khi mở đích thành công. Tổng chưa đọc và số của bộ lọc Chủ trọ cùng giảm một. Lựa chọn đã lưu vẫn giữ nguyên (D57-147). |
| NOTIF-07 | Người dùng mở link hợp lệ từ email hoặc push | App native được hỗ trợ hoặc phải mở Web. Đích yêu cầu đăng nhập hoặc đang ở sai tài khoản | Ưu tiên native, dự phòng Web, cho đổi tài khoản, khôi phục ý định còn hạn sau xác thực và kiểm lại quyền trước khi mở (D57-148, D57-155). |
| NOTIF-08 | Ý định đã quá 30 phút, đích ngoài allowlist, đã hết hạn, không khả dụng hoặc bị xóa | Người dùng tiếp tục mở link | Hướng dẫn khôi phục phù hợp và an toàn, không chuyển hướng tùy ý, giữ nguyên `ReadAt` khi mở thất bại và không tự thực hiện thao tác nhạy cảm. Các hạn nghiệp vụ áp dụng độc lập (D57-147, D57-148). |

## 10. Việc cần làm và điều hướng theo workspace

Mỗi workspace Người thuê và Chủ trọ có danh sách việc riêng, ưu tiên các việc người dùng có thể thực hiện. Thời hạn thực tế và tác động nghiệp vụ có thể nâng mức ưu tiên. Theo thời hạn: khi việc **Cần xử lý** còn từ 24 giờ trở xuống tới hạn, nâng một mức, cao nhất P1. P0 chỉ dành cho ngoại lệ. Với yêu cầu thuê mới, hạn là lúc yêu cầu tự chuyển `Expired` theo RENT-14, không có hạn trả lời riêng. Cùng mức, việc gần hết hạn đứng trước, rồi đến việc chờ lâu hơn (D57-187). Riêng yêu cầu thuê mới nâng lên P1 khi còn từ 72 giờ trở xuống tới 00:00 ngày bắt đầu thuê, vì sau khi chấp nhận còn 24 giờ thanh toán tiền cọc và 48 giờ ký. Việc ở trạng thái khác **Cần xử lý** không nâng mức theo thời hạn (D57-188). Giữ định hướng ưu tiên chủ trọ quản lý nhiều khu và phòng (D57-150).

| Mức mặc định | Việc |
| --- | --- |
| P0 | Ngoại lệ tài chính cần can thiệp, tranh chấp, giao dịch bất thường, đối soát hóa đơn chưa kết luận sau hơn 24 giờ, sự cố vận hành nghiêm trọng. |
| P1 | Hạn hợp đồng sắp tới, ký hợp đồng, xác nhận bàn giao, nghĩa vụ sắp hết hạn. |
| P2 | Yêu cầu thuê mới, xác nhận lịch xem, tương tác đang chờ với người thuê tiềm năng. |
| P3 | Chốt chỉ số điện nước, chuẩn bị và phát hành hóa đơn, vận hành định kỳ. |
| P4 | Nhắc thanh toán, cập nhật thông tin, việc hành chính không gấp. |

Hiển thị rõ năm trạng thái **Cần xử lý**, **Chờ bên khác**, **Đang xử lý**, **Hoàn tất**, **Ngoại lệ cần can thiệp**. Xử lý nền và đối soát không cần thao tác chỉ hiện ở trạng thái theo dõi. Ví dụ, chủ trọ thấy yêu cầu thuê mới là P2 và hạn ký sắp tới là P1. Khi khoản chi đang đối soát, chủ trọ theo dõi trạng thái **Đang xử lý**. Nếu có ngoại lệ cần chủ trọ can thiệp, hiển thị việc P0 với trạng thái tương ứng (RENT-01, HAND-10, PAY-05, D57-150).

- Khi chủ trọ quyết định yêu cầu thuê, việc chờ quyết định rời **Cần xử lý** ngay. Nếu chấp nhận, hiện **Chờ khách đóng cọc** ở **Chờ bên khác**. Nếu từ chối, không giữ lại dòng nào (D57-187).
- Việc **Phát hành hóa đơn** xuất hiện ở danh sách của chủ trọ từ lúc hóa đơn phát hành được theo mục 7, tức ngày 01 tháng sau với kỳ đủ tháng. Việc này hiện hạn thanh toán dự kiến nếu phát hành hôm nay, vì phát hành đúng hoặc sau `PaymentDay` sẽ lùi hạn sang tháng kế tiếp (D57-187). Mức ban đầu là P3. Việc lên P2 khi còn từ 24 giờ trở xuống tới 00:00 của `PaymentDay` gần nhất sau mốc phát hành được, và giữ P2 cho tới khi phát hành (D57-188).
- **Hoãn:** danh sách việc **Hoàn tất** chưa làm ở đợt đầu. Tin nhắn chưa trả lời chưa thành việc cho đến khi hệ thống phân biệt được khách hỏi phòng với người đang thuê. Trong lúc đó, Chat vẫn hiện số tin chưa đọc (D57-187).

| Case | Given | When | Then |
| --- | --- | --- | --- |
| WORK-01 | Yêu cầu thuê Pending có ngày bắt đầu 10/01/2027 | Chủ trọ mở danh sách trước 00:00 ngày 07/01, rồi từ mốc đó, theo giờ Việt Nam | Trước mốc là P2. Từ mốc đó là P1, vì còn 72 giờ tới ngày bắt đầu. Yêu cầu vẫn tự hết hạn lúc 00:00 ngày 11/01 theo RENT-14 (D57-188). |
| WORK-02 | Việc P1 còn dưới 24 giờ tới hạn | Người dùng mở danh sách | Việc giữ P1, không thành P0 (D57-187). |
| WORK-03 | Chủ trọ có hai yêu cầu thuê đang chờ quyết định | Chấp nhận một yêu cầu, từ chối yêu cầu còn lại | Yêu cầu được chấp nhận chuyển thành **Chờ khách đóng cọc** ở **Chờ bên khác**. Yêu cầu bị từ chối không còn trong danh sách (D57-187). |
| WORK-04 | Hợp đồng có kỳ 04/2027 đủ tháng chưa lập hóa đơn, PaymentDay là 5 | Chủ trọ mở danh sách ngày 30/04, 01/05, 04/05 và 05/05/2027 | Ngày 30/04 chưa có việc. Từ 01/05 có việc **Phát hành hóa đơn** ở mức P3 với hạn thanh toán dự kiến 05/05. Từ 00:00 ngày 04/05 là P2. Ngày 05/05 hạn thanh toán dự kiến là 05/06, việc vẫn là P2 cho tới khi phát hành (D57-187, D57-188). |

### Điều hướng Mobile Chủ trọ

Năm mục dưới đây là kiến trúc thông tin đã duyệt. Chat và Thông báo có điểm truy cập thường trực, dễ tìm. Thiết kế hình ảnh cuối chờ bộ nhận diện của PO (D57-150, D57-153).

| Mục | Nội dung |
| --- | --- |
| Tổng quan | Doanh thu, tỷ lệ lấp đầy và phòng còn trống, nghĩa vụ tồn đọng, việc cần làm và cảnh báo vận hành. |
| Khu trọ | Tài sản, phòng, giá dịch vụ dùng chung, tiện ích, công khai khu/phòng và vận hành tài sản. |
| Hợp đồng | Yêu cầu thuê, lịch xem, hợp đồng, phụ lục, quản lý cư trú và bàn giao. |
| Thu chi | Hóa đơn, doanh thu cho thuê, công nợ, cọc, tiến trình thanh toán và đối soát, kỳ phí nền tảng, tổng hợp tài chính trong phạm vi MVP đã duyệt. |
| Tài khoản | Thông tin cá nhân, hồ sơ chủ trọ, trạng thái xác minh, cài đặt và chuyển workspace. |

Trợ lý AI xuất hiện theo ngữ cảnh trong các luồng Chủ trọ như quản lý khu và phòng, chuẩn bị thao tác hàng loạt, chuẩn bị hóa đơn, tóm tắt vận hành, soạn nháp và chuẩn bị việc, giải thích và gợi ý theo ngữ cảnh. Các quyền đọc và soạn nháp theo phê duyệt hiện hành. Trợ lý không tự thực hiện thao tác tài chính, hợp đồng hoặc thao tác nhạy cảm khác (D57-150).

## 11. Ngoại lệ tích hợp và Trung tâm hỗ trợ

### Thông điệp và hành động

Các thông điệp sau phản ánh trạng thái đang xác minh hoặc khôi phục. Luồng gốc tiếp tục quyết định quyền, thời hạn và kết quả nghiệp vụ (D57-152).

| Ngoại lệ | Thông điệp | Hành động | Ràng buộc |
| --- | --- | --- | --- |
| Định danh xung đột (Q02, Q03) | Thông tin định danh của bạn cần được xác minh thêm. | Yêu cầu hỗ trợ xác minh. Theo dõi trạng thái xử lý. | Giữ quy trình xác minh, không tự gộp danh tính hoặc tiết lộ thông tin của tài khoản khác. |
| Khôi phục tài liệu hợp đồng (Q01, Q08, SIGN-10) | Hệ thống đang kiểm tra và khôi phục tài liệu hợp đồng của bạn. | Theo dõi tiến độ. Liên hệ hỗ trợ. | Giữ quy tắc ký, khôi phục, khoảng thuê và bảo vệ cọc theo D57-115. Trạng thái chưa rõ tiếp tục hiển thị đang xử lý. |
| QR thanh toán cũ chưa rõ kết quả (Q13, PAY-20) | Mã thanh toán đang được kiểm tra. Vui lòng chưa thực hiện chuyển khoản. | Kiểm tra trạng thái. Báo đã chuyển tiền. Liên hệ hỗ trợ. | Giữ khóa và đối soát theo luồng thanh toán. Báo đã chuyển tiền chỉ cung cấp thông tin để đối soát. Chặn ghi nhận trùng và chỉ dẫn chuyển khoản mâu thuẫn. |

### Luồng hỗ trợ tối thiểu đề xuất cho MVP

- Một Trung tâm hỗ trợ cấp tài khoản dùng chung giữa các workspace được phép. Khi yêu cầu hỗ trợ từ một ngoại lệ, hiển thị mã hồ sơ duy nhất, ngữ cảnh, trạng thái, hành động phù hợp và lịch sử trạng thái. BE tự gắn tham chiếu nghiệp vụ và chẩn đoán tối thiểu khi có quyền, để người dùng không phải nhập lại dữ liệu đã có (D57-152).
- Đề xuất trạng thái **Đã tiếp nhận → Đang xử lý → Chờ người dùng** khi cần bổ sung, rồi trở lại **Đang xử lý** hoặc chuyển **Đã đóng** khi xử lý xong. Có thể đóng trực tiếp từ Đang xử lý khi đã có kết quả. Tái dùng Chat để trao đổi giữa người nộp và nhân sự có quyền hỗ trợ đúng hồ sơ. Tái dùng Notifications để báo mỗi lần đổi trạng thái. Kiểm quyền hồ sơ, quyền thành viên và quyền bản ghi gốc khi mở ngữ cảnh. Không đưa credential, thông tin bảo mật nội bộ, payload provider nhạy cảm hay dữ liệu cá nhân không liên quan vào hồ sơ, Chat hoặc thông báo (D57-149, D57-152).

| Case | Given | When | Then |
| --- | --- | --- | --- |
| SUPPORT-01 | Người dùng có quyền trên ngoại lệ và đã mở hồ sơ hỗ trợ | Người có quyền hỗ trợ đúng hồ sơ nhắn qua Chat và đổi trạng thái | Người nộp xem mã, ngữ cảnh được phép và lịch sử, nhận thông báo trạng thái. Tài khoản ngoài hồ sơ bị chặn. Hồ sơ hỗ trợ không đổi kết quả KYC, ký hay thanh toán (D57-152, phương án MVP đề xuất). |

## Cần chốt

Quy tắc nghiệp vụ MVP đã được duyệt tại [các quyết định nghiệp vụ](#quy-tắc-mvp-đã-chốt). Các mục dưới đây cần cấu hình hoặc bằng chứng triển khai trước khi bật phần tương ứng.

| Mã | Việc còn cần hoàn thành | Chủ trì / gói bị ảnh hưởng |
| --- | --- | --- |
| Q01, Q13 | Kiểm thử kênh ký với hai chữ ký hợp đồng, ba chữ ký chuyển giao, giấy tờ hết hạn giữa phiên, phục hồi phiên và tải lại chứng cứ đã ký. | BE tích hợp · T01, T05, T06 |
| Q02, Q03 | Kiểm thử danh mục đã chốt bằng mẫu thật cho chủ sở hữu, người được ủy quyền và người thuê cho thuê lại. Xác minh kết quả quét với loại không được hỗ trợ và KYC xuyên CCCD/hộ chiếu. | BA, vận hành và BE tích hợp · T01, T02 |
| Q08 | Hoãn nghiên cứu file mẫu thật, ánh xạ placeholder và kiểm thử sinh `SigningOriginal` đến lượt thiết kế mẫu. | BA và BE tài liệu · T04, T06 |
| Q12 | Kiểm tra mỗi hóa đơn chỉ được tính hoa hồng một lần. Quy trình điều chỉnh kỳ phí đã chốt chuyển sang phạm vi sau MVP. | BA, BE và vận hành · T08 |
| Q13 | Hoàn thành các thử nghiệm ngân hàng, thu kỳ phí và thu/chi cọc trong [bằng chứng cần có từ tích hợp](#bằng-chứng-cần-có-từ-tích-hợp). | BE tích hợp và vận hành · T08 |

## Quy tắc MVP đã chốt

Các bảng dưới đây là quy tắc nghiệp vụ đã duyệt. Cột kiểm tra cung cấp tình huống để FE, BE và QA đối chiếu khi triển khai. Các yêu cầu kiểm thử provider và dữ liệu thực tế vẫn theo mục Cần chốt.

#### Thuê, ký, phụ lục và kết thúc hợp đồng

| Mã | Quy tắc | Tình huống cần kiểm tra |
| --- | --- | --- |
| Q01 | Giữ nguyên quy tắc đã chốt nếu provider vẫn xác thực được người ký. Nếu provider chặn và Tronee xác nhận sự cố, cho tối đa **24 giờ từ lúc ghi nhận sự cố** để xác minh lại và khôi phục. Khi khôi phục dùng quy tắc chung 48 giờ ở mục 6. Nếu hết thời gian phục hồi, chuyển vận hành đối soát nguyên nhân và lựa chọn kết thúc theo ngoại lệ. Khoản cọc không tự chuyển cho chủ trọ vì lỗi đã được ghi nhận. Nếu xác nhận lỗi tích hợp không thể phục hồi và không có tranh chấp, hoàn đủ cọc cho người thuê. | Phiên phục hồi sau 12 giờ thì mở lại hạn ký chung. Phiên không phục hồi và có callback chậm phải được đối soát trước khi kết thúc hoặc ra quyết định chi. |
| Q08 | Dùng một bộ dữ liệu chuẩn cho mọi bố cục. Lập bảng ánh xạ danh tính, tài sản, ngày thuê, giá, cọc, hạn thanh toán tiền thuê, số người và nội quy tới nguồn tương ứng. Nếu dữ liệu bắt buộc thiếu trước khi mở cọc, báo rõ và chặn bước cọc. Lấy mẫu theo chính sách hiện hành lúc sinh tài liệu. Nếu khi đó file mẫu không truy cập được hoặc không thể render, giữ cọc ở `Held` và xử lý lỗi tạo tài liệu trước khi mở ký. Hạn ký 48 giờ bắt đầu khi bản gốc sẵn sàng cho cả hai bên. | Đổi bố cục lúc chờ cọc áp dụng cho lần tạo hợp đồng sau đó. Thiếu file mẫu khiến chưa mở ký. Bản gốc đã lưu được dùng lại khi xử lý lặp. |
| Q09 | MVP dùng cấu hình hệ thống chung **24 giờ đóng cọc, 48 giờ ký**, chưa mở màn hình chỉnh hạn theo từng giao dịch. Mốc đã công bố được lưu trên giao dịch. Khi khôi phục ký, gửi thông báo **trong app** cho cả hai bên, nêu hạn chung mới. Email sẵn sàng ký ban đầu theo mục 9. | Khi phiên phục hồi, hai bên thấy cùng hạn mới ngay cả khi một bên đã ký ở phiên còn dùng được. Thay đổi cấu hình sau này không sửa deadline đã công bố. |
| Q11 | Chủ trọ tạo phụ lục, khách có thể đề nghị qua Chat. Chủ được rút trước khi đủ chữ ký, bên được yêu cầu ký có thể từ chối. Chuyển giao theo mục 6, ba bên ký chậm nhất trong ngày hiệu lực, giữ cọc và đổi người hưởng, không phân bổ nợ. Đổi số người qua phụ lục riêng. | Giữ hóa đơn theo người đứng tên cuối kỳ. Kiểm APPX-01 đến APPX-08, INV-14 và INV-16. Người ở cùng tự nhận lời mời bằng tài khoản của mình, lời mời trùng không tạo khoảng ở mới. |
| Q16 | Gia hạn dùng phụ lục đã ký trước ngày kết thúc và kiểm tra cam kết thuê tiếp theo. Nếu không gia hạn kịp, giữ luồng kết thúc hiện hành. Kết thúc sớm theo thỏa thuận dùng tài liệu hai bên xác nhận, ghi ngày kết thúc mới và khoản thanh toán/cọc cần xử lý. Khi đề nghị và khi xác nhận, từ chối nếu có người ở cùng đã xác nhận vào ở từ ngày kết thúc mới trở đi. Từ ngày kết thúc mới, dùng cùng luồng bàn giao và hóa đơn kỳ cuối. Yêu cầu đơn phương hoặc tranh chấp chuyển vận hành theo điều khoản áp dụng. | Phụ lục gia hạn đụng thời gian của người thuê kế tiếp thì không thể áp dụng. Hai bên chốt kết thúc sớm ngày 15 thì hóa đơn cuối dùng mốc ngày 15. |

#### Hóa đơn và hoa hồng

| Mã | Quy tắc | Tình huống cần kiểm tra |
| --- | --- | --- |
| BILL-01 | Chia kỳ tại đầu/cuối hợp đồng, mốc phụ lục đổi giá thuê hoặc số người. Chuyển giao không chia kỳ hay tách hóa đơn. Thuê/phí theo tháng = đơn giá tháng × số ngày thuộc đoạn / số ngày của tháng. Phí theo người-tháng tính thêm số người của từng đoạn. Quy ước ngày đầu tính, ngày kết thúc loại trừ, phù hợp mốc kết thúc 00:00. Dùng decimal chính xác cho mọi dòng, cộng chính xác rồi làm tròn **một lần ở tổng hóa đơn** đến đồng VND, nửa đơn vị ra xa 0. Số tiền hiển thị của từng dòng được phân bổ sao cho tổng các dòng bằng tổng hóa đơn (D57-125). | Kỳ 04/2027 từ 01/04 đến mốc 00:00 ngày 15 có 14 ngày tính tiền. Giá tháng 3.000.000 đồng cho ra 1.400.000 đồng tiền thuê. Chuyển giao 10/05 thì B trả trọn kỳ 05. Chuyển 01/06 hoặc 10/06 thì A trả kỳ 05 và B trả kỳ 06. |
| BILL-03 | MVP cho giá dịch vụ mới có hiệu lực từ đầu tháng kế tiếp. Chủ trọ công bố cho người thuê trước mốc hiệu lực. Giữ nguyên giá của các kỳ đã phát hành. Trước ngày hiệu lực, chủ trọ được sửa cách tính, đơn giá, ngày kết thúc hoặc rút giá đã công bố; từ ngày hiệu lực thì không (D57-184). Khi rút giá có giá trước nối liền, chủ trọ phải chọn giá trước tiếp tục áp dụng hay ngừng thu dịch vụ. Với thu theo đồng hồ, dùng cùng số đọc tại ranh giới làm cuối kỳ trước và đầu kỳ sau. Đổi giá giữa tháng là phạm vi mở rộng nếu thực sự cần. | Giá điện đổi từ 01/05. Hóa đơn tháng 04 vẫn dùng đơn giá cũ và tháng 05 dùng giá mới. Chỉ số tại ranh giới được dùng nhất quán. |
| BILL-04 | Cho xuất chứng từ tổng bằng 0 ở trạng thái **Không cần thanh toán**. Trạng thái này thỏa điều kiện hoàn tất nghĩa vụ hóa đơn kỳ cuối, không ghi giao dịch hoặc doanh thu. Bản sửa đưa tổng của hóa đơn Unpaid về 0 cũng chuyển sang trạng thái này. Nếu tổng âm, từ chối tạo hóa đơn hoặc phát hành bản sửa, và yêu cầu chủ trọ chỉnh khoản khấu trừ về mức hợp lệ (D57-188). | Giảm toàn bộ hóa đơn cuối thì người thuê không phải thực hiện bước trả tiền. Tổng âm chưa phát hành được và không tạo mã thanh toán. |
| BILL-05 | Hóa đơn Unpaid được chỉnh sửa theo quy tắc khóa cấp QR ở mục 7. Hạn thanh toán của bản sửa tính lại theo ngày phát hành bản sửa (D57-187). Luồng hủy và phát hành bản thay thế vẫn áp dụng cho trường hợp hủy hợp lệ. Hóa đơn đã trả giữ nguyên chứng từ và trạng thái Paid. | Chủ trọ thử sửa hóa đơn đã thanh toán hoặc hóa đơn có QR còn nhận tiền thì BE từ chối. Hóa đơn Unpaid đã hủy không được dùng để tất toán. |
| BILL-06 | Chủ trọ nhập chỉ số đầu và cuối khi lập hóa đơn hoặc bàn giao. Hai chỉ số là bắt buộc. Ảnh đồng hồ không bắt buộc và triển khai ở đợt sau (D57-187). Người thuê thấy hai chỉ số, lượng dùng và đơn giá, và có thể phản hồi. Thiếu chỉ số bắt buộc thì báo lỗi trên biểu mẫu và chưa tạo hóa đơn. MVP tính theo một cặp số đọc đầu/cuối cho đồng hồ của đơn vị thuê. Trường hợp thay đồng hồ giữa kỳ nằm ngoài phạm vi MVP. Khoản dùng chung, nếu cần thu, cấu hình theo tháng/người-tháng đã thỏa thuận. | Thiếu chỉ số cuối của dịch vụ tính theo đồng hồ thì chưa phát hành hóa đơn. |
| Q12 | Tỷ lệ khởi điểm **5% trên tổng giá trị chính xác, trước khi làm tròn, của các dòng `Rent` trên hóa đơn đã thanh toán** (D57-125), gồm tiền mặt được xác nhận và chuyển khoản được công nhận. Chỉ lấy dòng `Rent`, giữ nguyên căn cứ khi có dòng dịch vụ, phụ thu hoặc khấu trừ. Hóa đơn Không cần thanh toán không tạo nguồn phí. Gộp theo tháng ghi nhận tiền, chốt khi hết tháng theo giờ Việt Nam và đặt hạn thanh toán **7 ngày lịch kể từ khi phát hành kỳ phí**. Admin cấu hình tỷ lệ theo ngày hiệu lực, dùng tỷ lệ tại ngày ghi nhận nguồn. Chỉ dùng một nguồn phí cho mỗi hóa đơn đã thanh toán. Sửa kỳ phí đã chốt để triển khai sau MVP. Khi quá hạn, nhắc và hiển thị công nợ. | Hóa đơn 3 triệu gồm 2,5 triệu tiền thuê và 500.000 đồng dịch vụ phát sinh 125.000 đồng hoa hồng sau khi thu. Hóa đơn đã trả có 4 triệu tiền thuê và dòng khấu trừ bất kỳ vẫn có căn cứ phí 4 triệu. |

#### Tài khoản, tài sản, tương tác và thông báo

| Mã | Quy tắc | Tình huống cần kiểm tra |
| --- | --- | --- |
| Q02 | Giữ chặn trùng chính xác cùng giấy tờ. Tín hiệu trùng xuyên giấy tờ đưa Admin xem xét trước khi cấp kết quả KYC mới nếu tính năng đã được kiểm chứng. Chưa tự chặn chỉ vì trùng tên hoặc tín hiệu tương đồng. Cần thử một người dùng CCCD/hộ chiếu ở hai hồ sơ và hai người có dữ liệu dễ nhầm. [Persona về tín hiệu tương đồng](https://help.withpersona.com/articles/Hle9tEjLOPc7iQI6SlG1sJ/). | Hai người trùng tên không bị từ chối tự động. Cùng giấy tờ trên hai tài khoản vẫn bị chặn theo quy tắc đã chốt. |
| Q03 | Người nộp hồ sơ chọn tư cách và nộp chứng cứ theo [danh mục đã chốt](#giấy-tờ-tài-sản-và-kyc). File mờ hoặc lỗi tải thì cho nộp lại. Cảnh báo nghi giả hoặc loại chưa hỗ trợ đi vào hàng chờ Admin có quyền. Khi quét lỗi kỹ thuật, giữ hồ sơ chờ quét lại trước khi chuyển Admin duyệt. | Nhận cảnh báo ở lớp quét thì tài sản chưa được duyệt. Admin xem chứng cứ quyền cho thuê và ghi lý do của quyết định ngoại lệ theo quy trình. |
| Q04 | Tài sản phải được duyệt, có dữ liệu nhận diện, địa chỉ và cấu hình thuê cần thiết trước khi công khai. Dùng cover và giá hợp lệ khi công khai. Với khu theo phòng, giá nằm ở phòng, còn nhà nguyên căn cần giá trên tài sản. Phòng có cờ công khai/ẩn riêng độc lập với trạng thái vận hành (`Available`, `Reserved`, `Occupied`, `Maintenance`); chủ trọ ẩn hoặc hiện phòng ở mọi trạng thái vận hành, khi ẩn vẫn giữ nguyên trạng thái vận hành và các cam kết thuê hiện có (D57-159). Chủ trọ chủ động bật nhận yêu cầu cho khoảng tương lai khi phòng đang thuê và hệ thống vẫn kiểm tra lịch. Ẩn/bảo trì chặn yêu cầu mới cho phạm vi bị ảnh hưởng; phòng ẩn không xuất hiện trên kênh công khai. Yêu cầu Pending được giữ, BE kiểm tra lại khả dụng trước khi accept. Cam kết hiện có tiếp tục theo luồng đã chốt. | Chủ trọ bật nhận thuê sau ngày trả phòng thì yêu cầu chồng lấn vẫn bị chặn. Một yêu cầu Pending tới trước khi bảo trì không thể được accept vào khoảng bảo trì. Chủ trọ ẩn phòng đang ở Reserved, Occupied hoặc Maintenance thì phòng biến mất khỏi kênh công khai nhưng trạng thái vận hành và cam kết hiện có giữ nguyên (D57-159). |
| Q05 | Dùng 1–5 sao và bình luận tùy chọn. Tác giả được sửa hoặc gỡ đánh giá. Giữ bản ghi đã gỡ để duy trì giới hạn mỗi người một đánh giá trên mỗi hợp đồng. Cho đánh giá riêng khi thực sự cư trú qua hợp đồng khác. Admin có quyền ẩn nội dung vi phạm và ghi người xử lý, thời điểm, lý do. | Người ở cùng đủ điều kiện có thể đánh giá. Gỡ rồi gửi lại trên cùng hợp đồng không tạo bản ghi thứ hai. Đánh giá đã gỡ hoặc bị ẩn không hiện công khai. |
| Q06 | MVP dùng Chat để trao đổi lịch xem. Mở quản lý lịch xem khi có Agent hoặc khi Product xác định nghiệp vụ cần lịch có cấu trúc. Thiết kế lịch xem đã chốt được dùng lúc mở tính năng. | Hai khách hẹn cùng giờ qua Chat vẫn được chủ trọ xử lý bình thường. Phạm vi nghiệm thu lịch tự động bắt đầu khi có Agent. |
| Q14 | Một nhóm tạo nhanh mỗi khu, chủ trọ là quản trị mặc định. Lúc tạo lấy danh sách cư trú hiện hành. Sau đó thêm/gỡ thủ công. Chỉ cho thêm tài khoản có căn cứ cư trú, thành viên được tự rời, chủ trọ quản lý thành viên. Khi mở luồng đổi chủ, quyền quản trị nhóm được chuyển qua thao tác có kiểm tra quyền. Chat trực tiếp hỗ trợ hai bên trong luồng liên hệ và hợp đồng. Giai đoạn đầu hỗ trợ ảnh và PDF, tối đa bốn tệp mỗi tin và 10 MB mỗi tệp. Agent và tự động trả lời nâng cao triển khai sau. | Gọi tạo nhóm hai lần trả cùng nhóm. Thành viên đã rời ngừng nhận tin mới. Người ngoài khu không có quyền đọc nhóm. |
| Q15 | Thông báo app khi có hành động tiếp theo hoặc kết quả có ảnh hưởng. Yêu cầu thuê mới gửi chủ trọ. Kết quả xử lý, hạn và đối soát cọc gửi người thuê liên quan. Khi quá hạn 24 giờ mà không có cọc hợp lệ, chủ trọ cũng nhận thông báo rằng kỳ thuê đã được nhả, không kèm thông tin riêng của người thuê (D57-184). Phát hành hóa đơn, phát hành bản sửa và hủy hóa đơn gửi người trả, kết quả thanh toán gửi hai bên. Bàn giao, đề xuất cọc và kết quả hoàn/chuyển gửi các bên tương ứng. Cư dân cùng ở nhận thông báo lời mời liên kết và thay đổi liên quan trực tiếp đến họ. Giữ ba nhóm email đã chốt. Mỗi loại sự kiện phải có đích điều hướng và kiểm tra quyền khi mở. Hiển thị ở trung tâm cấp tài khoản và phân loại theo workspace, ngữ cảnh tại mục 9 (D57-147). | Người ở cùng không nhận thông báo hóa đơn/cọc nếu không phải bên có nghĩa vụ hoặc người hưởng. Webhook lặp không tạo hai thông báo cho cùng người nhận. |

#### Bằng chứng cần có từ tích hợp

Tài liệu công khai dùng để chọn kịch bản kiểm thử. Kết quả tích hợp trên tài khoản và cấu hình của Tronee là căn cứ khóa luồng production.

| Luồng | Bằng chứng cần thu và tiêu chí đạt |
| --- | --- |
| Q13 · SePay cho tiền thuê | Trên mỗi cấu hình ngân hàng được mở cho chủ trọ, chứng minh liên kết, tạo QR lúc bấm Thanh toán, nhận tiền về đúng tài khoản chủ trọ, từ chối thiếu/thừa và tìm lại giao dịch khi webhook thất bại. Kiểm thử sửa hoặc bỏ nội dung chuyển khoản và xác định giao dịch bằng VA/mã đơn. Chạy bấm tạo trùng, lặp callback và mất liên kết. Nếu cần vô hiệu QR cho chỉnh sửa hóa đơn, thử đóng mã rồi thanh toán lại từ ảnh QR đã lưu. [SePay VA theo đơn hàng](https://developer.sepay.vn/vi/sepay-api/v2/don-hang/tao-don-hang) · [API giao dịch Bank Hub](https://developer.sepay.vn/vi/bankhub/api/api-giao-dich/danh-sach-giao-dich). |
| Q13 · payOS cho kỳ phí | Tạo link cho đúng kỳ phí và tài khoản Tronee, xác minh webhook, đối chiếu bằng API trạng thái khi callback chậm. Chạy link hết hạn, callback lặp, thanh toán thiếu/thừa và tra cứu giao dịch thực tế. Chỉ chốt Paid khi đủ căn cứ. [payOS API](https://payos.vn/docs/api/). |
| Q13 · Tingee hoặc kênh thu/chi cọc | Yêu cầu xác nhận mô hình tài khoản và quyền sử dụng dòng tiền trên cấu hình thương mại. Chạy thu cọc vào nguồn đã chọn rồi chi từ chính nguồn đó theo ba kịch bản hoàn, chuyển và chia. Chứng minh số tiền mỗi người nhận đúng số đã duyệt, phí thu riêng, tra cứu lệnh cũ khi timeout và khôi phục lệnh thất bại mà không chi trùng. Kiểm tra khả năng giữ và chi riêng phần không tranh chấp. Tài liệu công khai của HENO nêu các phương án chi, cần xác minh cấu hình cụ thể và điều kiện trước khi chọn. [Tingee Open API](https://tingee.vn/open-api/) · [HENO triển khai chi hộ](https://trienkhai.tingee.vn/). |
| Q01/Q13 · Kênh ký | Dùng tài liệu mẫu thật để chạy hai bên ký theo hai thứ tự, đang ký thì giấy tờ hết hạn, phiên cần phục hồi, callback lặp hoặc tới muộn, và lấy file cùng bằng chứng sau hoàn tất. Kiểm tra riêng phụ lục chuyển giao có người ký thứ ba. Điều kiện đạt là xác thực được người ký, tài liệu và thời điểm, kể cả khi phiên hết hạn. |
| Q02/Q03 · KYC và sàng lọc giấy tờ | Đo trùng đúng giấy tờ, cùng người dùng giấy tờ khác, và cảnh báo nhầm. Với giấy tờ tài sản, thử file thật, khó đọc, không hỗ trợ, lỗi kỹ thuật và tập mẫu kiểm soát có bất thường. Chốt đầu vào Admin có thể xem và đường xử lý từng kết quả. |

T07 triển khai công thức hóa đơn để T08 có căn cứ tính hoa hồng. Tích hợp provider có thể chạy song song. BA, FE, BE và QA đối chiếu kết quả đổi ngày, kỳ thuê và người trả tiền khi nghiệm thu phụ lục, gia hạn.

### Phương án cho các điểm còn lại

Danh mục giấy tờ và kịch bản kiểm thử ký, thanh toán đã được duyệt. Mẫu hợp đồng thực tế được nghiên cứu ở lượt riêng.

| Mã | Phương án MVP | Điều kiện để chốt |
| --- | --- | --- |
| Q02, Q03 · KYC và quyền cho thuê | Dùng hai bước dưới đây. KYC xác minh người thực hiện. Hồ sơ tài sản giúp Admin đối chiếu quyền cho thuê theo địa chỉ, phạm vi và thời hạn. | Danh mục theo ba tư cách đã chốt. Kiểm thử trên mẫu thật trước khi bật luồng sàng lọc và duyệt tài sản. |
| Q01, Q13 · Ký và thanh toán | Đã duyệt bộ kịch bản kiểm thử theo từng nghĩa vụ trong mục Bằng chứng cần có từ tích hợp. | Chờ thực hiện và thu kết quả trên cấu hình Tronee. Việc duyệt kịch bản không đồng nghĩa các provider đã vượt qua kiểm thử. |

#### Giấy tờ tài sản và KYC

**KYC áp dụng cho người dùng.** Khi gửi yêu cầu thuê hoặc nộp hồ sơ trở thành chủ trọ, người dùng phải có KYC còn hiệu lực. Nếu hồ sơ đã qua KYC còn hiệu lực, dùng lại kết quả cho các tài sản tiếp theo. Provider xác minh giấy tờ tùy thân được cấu hình và người thực hiện. Tronee lưu kết quả, mã phiên và dữ liệu đối chiếu cần thiết theo schema tài khoản. Chặn cùng giấy tờ thuộc hai tài khoản. Với cùng một người dùng CCCD trên tài khoản A và hộ chiếu trên tài khoản B, cần kiểm thử khả năng của provider. Tín hiệu tương đồng chuyển rà soát, không tự kết luận hai hồ sơ là cùng một người. [Persona Repeat check](https://help.withpersona.com/articles/6pGzYouPWF1Z4SKzLWRMT5/) · [Persona Correlated Verifications](https://help.withpersona.com/articles/Hle9tEjLOPc7iQI6SlG1sJ/).

**Hồ sơ tài sản áp dụng cho từng tài sản đưa lên Tronee.** Người nộp chọn tư cách trước khi tải bộ chứng cứ tương ứng.

| Tư cách | Chứng cứ Tronee chấp nhận | Điều Admin cần đối chiếu |
| --- | --- | --- |
| Chủ sở hữu | Giấy chứng nhận thể hiện quyền đối với tài sản đăng cho thuê. Chứng cứ quyền sở hữu khác đi qua xem xét thủ công và phải được Tronee chấp nhận trước khi dùng để duyệt. | Danh tính đã KYC, người có quyền trên giấy tờ, tài sản và địa chỉ. Hồ sơ đồng sở hữu hoặc không khớp chuyển xem xét thủ công. |
| Người được ủy quyền | Chứng cứ quyền của người ủy quyền và văn bản giao quyền cho thuê. | Người được ủy quyền có đúng tài khoản đã KYC và giấy tờ có bao quát tài sản, phạm vi, thời hạn cùng quyền ký nếu chính người đó đứng tên ký. |
| Người thuê muốn cho thuê lại | Hợp đồng gốc và điều khoản hoặc văn bản cho phép cho thuê lại áp dụng cho phần tài sản đang đăng. | Người nộp đúng là bên thuê, phạm vi được phép và thời hạn còn cho phép. Nếu quyền hoặc chứng cứ chưa rõ, yêu cầu bổ sung trước khi duyệt. [Mẫu hợp đồng thuê nhà ở trên Cổng TTĐT Chính phủ](https://xaydungchinhsach.chinhphu.vn/mau-hop-dong-thue-nha-o-119240827172441217.htm). |

- **Lớp quét của provider** trả về kết quả sàng lọc file. File thiếu hoặc mờ thì yêu cầu tải lại. Lỗi kỹ thuật thì chờ quét lại. Cảnh báo nghi giả hoặc loại chưa hỗ trợ đi vào hàng chờ Admin có quyền theo quy trình Q03.
- **Lớp duyệt của Admin** đối chiếu người có quyền, tài sản, địa chỉ, phạm vi cho thuê và hiệu lực chứng cứ. Địa chỉ ghi khác vì thay đổi đơn vị hành chính thì đối chiếu các thông tin nhận diện trước khi kết luận. Chỉ duyệt khi hồ sơ đủ căn cứ. Giấy tờ có tín hiệu hợp lệ từ provider vẫn chưa hoàn thành bước duyệt.
- **Lưu trữ và kiểm thử.** Chứng cứ tài sản lưu trong storage riêng tư theo từng tài sản. Giấy tờ định danh gốc thuộc luồng KYC của provider. Thử riêng các case chính chủ, người được ủy quyền có hoặc thiếu quyền, người thuê có hoặc thiếu quyền cho thuê lại, địa chỉ khác, giấy hết hạn, file khó đọc và cùng một người dùng hai loại giấy tờ trên hai tài khoản.

## Chia task và triển khai song song

Mỗi gói có một đầu mối FE và BE thống nhất quyền, trạng thái, dữ liệu và tác vụ trước khi lập trình phần liên quan. QA dùng mã case trong bảng để tạo dữ liệu kiểm thử riêng và đối chiếu kết quả giữa UI, API và dữ liệu. Phụ thuộc là dữ liệu/điểm tích hợp cần có để hoàn thành gói. Có thể dùng dữ liệu giả lập theo hợp đồng đã thống nhất để làm song song. Trạng thái hoặc chính sách chưa chốt chưa được mặc định trong dữ liệu giả lập đưa vào production.

| Gói | Phạm vi và đầu ra | Phụ thuộc tích hợp | Case bàn giao |
| --- | --- | --- | --- |
| T01 | Tài khoản, workspace, đăng nhập và KYC. FE luồng tài khoản/xác minh. BE quyền actor, phiên, liên kết provider và hết hạn danh tính. Nền quyền chi tiết, MFA và audit Admin (D57-146, D57-149). | Auth nền có sẵn. Bổ sung quy tắc xác minh email Google. Phối hợp T10 chuyển email xác minh và giới hạn gửi lại sang outbox chung. T02 gọi thao tác đổi role khi duyệt hồ sơ đầu. | AUTH-01 đến AUTH-10, ADMIN-01, NOTIF-05 |
| T02 | Catalog loại/địa giới, tài sản, phòng, giấy tờ và duyệt. FE màn nộp hồ sơ, phòng, Admin duyệt. BE vòng đời tài sản và phân quyền object. | T01 cho owner/Admin và nâng role. Có thể làm catalog, phòng và dữ liệu mẫu trước tích hợp quét. | AUTH-04, PROP-01, PROP-02, PROP-03, PROP-04, PROP-05, PROP-07, PROP-09, PROP-10, PROP-11, PROP-14 |
| T03 | Danh sách tin, chi tiết và bản đồ, media, tiện ích, yêu thích, đánh giá. | T02 cho danh mục và quyền công khai. Đánh giá tích hợp T06 cho hợp đồng/cư dân. | PROP-04, PROP-05, PROP-06, PROP-08, PROP-12, PROP-13, PROP-14 |
| T04 | Chính sách, giá dịch vụ và catalog template. FE form cấu hình và xem trước. BE tính giá/cọc và trả template đã chọn. | T02 cho đối tượng tài sản. Catalog template và dịch vụ có thể làm độc lập. | CFG-01, CFG-02, CFG-03, CFG-04, CFG-05 |
| T05 | Yêu cầu thuê, giữ khoảng thuê, hạn thanh toán tiền cọc và màn hành trình. | T01/T02/T04 cho actor, đối tượng và snapshot. T08 báo kết quả đối soát cọc. T06 trả tiến trình ký. | RENT-01, RENT-02, RENT-03, RENT-04, RENT-05, RENT-07, RENT-08, RENT-09, RENT-10, RENT-11, RENT-12, RENT-13, RENT-14 |
| T06 | Sinh tài liệu, phiên ký, hợp đồng hiện hành, phụ lục, cư dân và bàn giao. FE trang ký/trạng thái và bàn giao. BE công nhận chữ ký, áp dụng phụ lục, ghi nhận bàn giao và điều phối hoàn tất hồ sơ. | T04 cho template. T05 cung cấp request bất biến và cọc Held. T07 cung cấp hóa đơn cuối và T08 xử lý trả cọc. Có thể làm render và validate phụ lục với dữ liệu giả. | SIGN-01, SIGN-02, SIGN-03, SIGN-04, SIGN-05, SIGN-06, SIGN-07, SIGN-08, SIGN-09, SIGN-10, RENT-08, RENT-09, HAND-01, HAND-02, HAND-03, HAND-04, HAND-05, HAND-06, HAND-07, HAND-08, HAND-10, APPX-01, APPX-02, APPX-03, APPX-04, APPX-05, APPX-06, APPX-07, APPX-08, PAY-13, PAY-23, PAY-24, PAY-25, PAY-26, PAY-27, PAY-34, PAY-35 |
| T07 | Lập hóa đơn, phát hành, hủy, hiển thị chi tiết kỳ và hóa đơn bàn giao. | T04 cho giá dịch vụ, T06 cho điều khoản hiện hành và mốc kết thúc, T08 cho thanh toán. Biểu mẫu tạo và phát hành cùng cấu trúc dòng có thể làm trước công thức phân kỳ. | INV-01, INV-02, INV-03, INV-04, INV-05, INV-06, INV-07, INV-08, INV-09, INV-10, INV-11, INV-12, INV-13, INV-14, INV-15, INV-16, INV-17, INV-18, INV-19, INV-20, WORK-04, HAND-01, HAND-02, HAND-09, HAND-10, PAY-19, PAY-20, PAY-21, PAY-22, PAY-26, PAY-28, PAY-29, PAY-30, PAY-31, PAY-32, PAY-33 |
| T08 | Kết nối ngân hàng, đối soát, thu phí kỳ, đề xuất trả cọc và Admin xử lý ngoại lệ. FE hướng dẫn thanh toán, tra cứu kết quả và màn hình Admin. BE adapter, công nhận giao dịch, đối soát và chi. | T05 cho nghĩa vụ cọc, T06 cho tiến trình ký và bàn giao, T07 cho hóa đơn. Phát triển adapter và contract test song song với các gói nguồn. | RENT-04, RENT-10, RENT-11, SIGN-04, SIGN-05, SIGN-06, HAND-02, HAND-03, HAND-10, PAY-01, PAY-02, PAY-03, PAY-04, PAY-05, PAY-06, PAY-07, PAY-07B, PAY-08, PAY-09, PAY-10, PAY-11, PAY-12, PAY-13, PAY-14, PAY-15, PAY-16, PAY-17, PAY-18, PAY-19, PAY-20, PAY-21, PAY-22, PAY-23, PAY-24, PAY-25, PAY-26, PAY-27, PAY-28, PAY-29, PAY-30, PAY-31, PAY-32, PAY-33, PAY-34, PAY-35 |
| T09 | Chat nội bộ, thành viên nhóm, tạo nhanh nhóm khu trọ. Lịch xem MVP trao đổi qua Chat theo Q06. Tái dùng Chat cho hồ sơ hỗ trợ (đề xuất D57-152). | T01 cho user và quyền hỗ trợ, T02 cho chủ khu, T06 cho danh sách cư trú lúc tạo. Chat trực tiếp và quyền thành viên có thể làm trước query cư trú. Kết hợp T10 khi đổi trạng thái hỗ trợ. | CHAT-01, CHAT-02, CHAT-03, RENT-06, SUPPORT-01 |
| T10 | Danh sách việc theo workspace (mục 10), inbox cấp tài khoản, đã đọc sau mở đích, deep link, outbox dùng chung và gửi email nghiệp vụ (D57-147, D57-148, D57-155). Email hợp đồng sẵn sàng ký bắt buộc trong MVP. | T01 cho user/email/trạng thái xác minh, khôi phục đích qua đăng nhập và chuyển hàng đợi email Auth. T02 và T06 phát ba sự kiện app/email. Các gói khác phát sự kiện theo Q15, gồm đổi trạng thái hỗ trợ theo đề xuất D57-152. | NOTIF-01 đến NOTIF-08, SUPPORT-01, PAY-29, WORK-01 đến WORK-03 |

Thứ tự tích hợp đề xuất cho QA:

1. Đăng ký → nộp tài sản → qua hai bước kiểm tra → duyệt → trở thành Landlord → công khai phòng.
2. Gửi hai đề nghị trùng → chọn một → trả cọc → ký hai chiều → tới ngày thuê → áp dụng phụ lục → tạo hóa đơn theo điều khoản hiện hành.
3. Phát hành → trả đủ qua SePay hoặc xác nhận tiền mặt → tổng hợp phí → đối soát payOS. Chạy thêm trường hợp webhook lặp, trả sai, xác nhận đồng thời và khoản đến muộn.
4. Kết thúc quá hạn ký hoặc kết thúc hợp đồng → quyết định cọc → chi từng phần → khôi phục lần chi chưa rõ kết quả → tất toán.
5. Khởi tạo nhóm từ cư dân đã có hiệu lực, thêm/gỡ thủ công, kiểm tra quyền lịch sử. Xác nhận thông báo đúng người và đúng kênh suốt các luồng trên.

### Tài liệu đối chiếu

- [Schema database MVP](database/tronee-mvp-schema.md) và cấu trúc chi tiết dòng hóa đơn (tài liệu tham chiếu gốc: `invoice-item-schema.md`).
- Các quyết định mở về hóa đơn (tài liệu tham chiếu gốc: `billing-business-flow-open-decisions.md`) và quyết định luồng thanh toán (tài liệu tham chiếu gốc: `payment-flow-decision.md`).
- Đề xuất Chat nội bộ (tài liệu tham chiếu gốc: `chat-schema-proposal.md`) và schema quản lý template hợp đồng (tài liệu tham chiếu gốc: `contract-template-schema.md`).
