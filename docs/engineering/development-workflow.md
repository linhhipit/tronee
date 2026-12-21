# Quy trình phát triển và bàn giao Tronee

Tài liệu dùng từ lúc nhận công việc đến PR, nghiệm thu và phát hành. Lệnh setup, môi trường và phiên bản nằm ở [tech stack](tech-stack.md).

## 1. Nguồn dùng để triển khai

| Câu hỏi | Nguồn và cách xử lý |
| --- | --- |
| Người dùng nào được làm gì, trạng thái nào thay đổi? | [Business flow](../business-flow.md), gồm actor, mã case, quyết định mở và các gói T01–T10. Nếu gặp hành vi chưa chốt, báo BA bằng một tình huống cụ thể và tiếp tục phần độc lập. |
| Bản ghi nào có thẩm quyền, field nào cần, quan hệ và constraint ra sao? | [Schema đích MVP](../database/tronee-mvp-schema.md). Đối chiếu DbContext, migration và dữ liệu cũ trước khi sửa. Sai khác giữa schema đích và snapshot là việc cần triển khai hoặc làm rõ. |
| Frontend và backend trao đổi gì? | Hợp đồng API của task, gắn với case BA. Chốt request, response, quyền, mã lỗi, khóa thao tác và dữ liệu mẫu trước khi FE và BE làm song song. API đang chạy là bằng chứng của hành vi hiện tại. |
| Build, phiên bản và test lấy từ đâu? | [Tech stack](tech-stack.md), manifest, Compose, workflow CI. Các bản phân tích cũ dùng để truy nguyên quyết định. Khi có khác biệt ảnh hưởng triển khai, cập nhật tài liệu có thẩm quyền trong cùng task với thay đổi đã được duyệt. |

## 2. Nhận task và khóa hợp đồng

1. **BA** ghi mục tiêu, actor, quyền trên đối tượng, điều kiện trước/sau, trạng thái, lỗi và cách tiếp tục. Chọn case từ business flow hoặc cấp mã mới sau khi quy tắc đã chốt. Xem xét thao tác lặp, đồng thời, hết hạn và mất kết nối khi chúng ảnh hưởng kết quả.
2. **Điều phối** xác định gói, đầu mối, phạm vi theo file/feature và phụ thuộc. Ghi rõ phần chạy được với fixture và phần cần API, dữ liệu hoặc provider thực. Với nhiều người làm cùng tính năng, thống nhất đầu mối sở hữu migration, schema snapshot và file dùng chung.
3. **FE, BE và QA** thống nhất bảng hợp đồng sau. Nếu sửa hành vi của một endpoint đang có, ghi caller chịu ảnh hưởng và kế hoạch chuyển đổi. QA dùng cùng JSON mẫu và mã case để viết tiêu chí quan sát được.

| Mục trong hợp đồng | Chi tiết cần bàn giao |
| --- | --- |
| Thao tác và dữ liệu | Route, method, DTO, trường bắt buộc hoặc nullable, giá trị enum, đơn vị, múi giờ, ví dụ thành công, nguồn dữ liệu có thẩm quyền. |
| Quyền | Actor, quyền trên bản ghi, trạng thái cho phép, người được nhận thông tin. Có case truy cập từ tài khoản khác hoặc URL trực tiếp khi áp dụng. |
| Lỗi và phục hồi | HTTP status, mã lỗi ổn định, lỗi từng field, hành động FE tiếp theo, lỗi có thể thử lại và dữ liệu nhập được giữ lại. |
| Đồng thời và bất đồng bộ | Quy tắc gửi lặp, khóa hoặc điều kiện ghi, định danh sự kiện, callback lặp/đến muộn, cách nhận biết trạng thái đang chờ và nguồn dùng để tra cứu. |
| Dữ liệu kiểm thử | Vai trò, trạng thái ban đầu, cách tạo dữ liệu riêng, dữ liệu nhạy cảm nào chỉ dùng fixture, test nào cần sandbox hoặc người vận hành. |

Nếu một nhánh nghiệp vụ chưa chốt, ghi case, phần bị ảnh hưởng và người quyết định. FE có thể dựng trạng thái theo hợp đồng đã chốt, BE có thể triển khai quy tắc độc lập, QA có thể chuẩn bị fixture. Trước khi tích hợp các phần, cập nhật cùng một hợp đồng và mã case.

## 3. Chia việc T01–T10

Ma trận dưới đây hỗ trợ lập task. Danh sách case đầy đủ và thứ tự nghiệm thu liên luồng nằm ở [bảng chia task nghiệp vụ](../business-flow.md#chia-task-và-triển-khai-song-song).

| Gói | Có thể thực hiện song song | Điểm phải gặp nhau khi tích hợp |
| --- | --- | --- |
| T01 · Tài khoản và KYC | FE Auth, workspace và trạng thái KYC. BE quyền, phiên và hợp đồng KYC, nền quyền chi tiết, MFA và audit Admin. QA kiểm quyền được cấp và phạm vi hồ sơ (D57-146, D57-149). | T02 nâng role khi duyệt hồ sơ đầu. T10 sở hữu hàng đợi email chung. T01 giữ kiểm tra link và giới hạn gửi lại khi chuyển worker. |
| T02 · Tài sản và phòng | Catalog, CRUD, màn nhập hồ sơ và Admin review bằng dữ liệu mẫu. | Nâng role với T01. Công bố dữ liệu cho T03/T04/T05. Chạy Q03 trên bằng chứng giấy tờ thật trước khi bật tích hợp sàng lọc. |
| T03 · Tìm và tương tác | FE thẻ phòng và trang tài sản, luồng media/tiện ích và yêu thích. | T02 cung cấp đối tượng công khai. T06 cung cấp căn cứ hợp đồng/cư dân để đánh giá. |
| T04 · Chính sách và template | Catalog mẫu, cấu hình giá dịch vụ và chính sách. | T05 dùng snapshot điều khoản của yêu cầu thuê. T06 đọc mẫu hiện hành lúc sinh hợp đồng và giữ bản gốc đã lưu. T07 đọc cấu hình giá đúng ngày hiệu lực. |
| T05 · Yêu cầu thuê và cọc | FE hành trình ba bước. BE kiểm tra khoảng thuê, chuyển trạng thái và deadline. | T08 xác nhận cọc. T06 nhận điều khoản đã chốt và mở ký. Chạy test yêu cầu chồng lấn và giao dịch đến muộn. |
| T06 · Hợp đồng và bàn giao | Sinh tài liệu từ fixture, UI ký và bàn giao, validate phụ lục. | T05 chuyển cọc Held. T07 cung cấp nghĩa vụ hóa đơn. T08 xử lý cọc. T10 lưu email bắt buộc khi mở ký. |
| T07 · Hóa đơn | Biểu mẫu và chi tiết hóa đơn. BE tính tiền thuê, dịch vụ, phụ thu, khấu trừ và phân kỳ. | T04/T06 cung cấp dữ liệu tính. T08 xác nhận thanh toán, quản lý hiệu lực QR và lấy căn cứ hoa hồng. |
| T08 · Thanh toán và phí | Adapter và kiểm tra provider theo Q13. FE UI đối soát và xử lý ngoại lệ với hợp đồng mẫu. | T05/T06/T07 xác định nghĩa vụ. Nghiệm thu webhook lặp, đến muộn, sai số tiền và thử lại trong trường hợp chưa chắc kết quả. |
| T09 · Chat | Tin nhắn trực tiếp, quyền thành viên và UI nhóm. Tái dùng Chat cho hồ sơ hỗ trợ (đề xuất D57-152). | T02/T06 cung cấp cư dân lúc tạo nhóm nhanh. Chủ trọ quản lý thành viên sau khi tạo. Kiểm quyền hồ sơ với T01 và thông báo đổi trạng thái với T10 theo SUPPORT-01. |
| T10 · Thông báo và outbox | Inbox cấp tài khoản, deep link Web/Mobile, worker gửi email và case retry (D57-147, D57-148, D57-155). | T01 dùng outbox chung và khôi phục đích qua đăng nhập. Chỉ lập kế hoạch chuyển `VerificationMails` nếu có dữ liệu kế thừa. T02/T06 phát sự kiện cùng transaction. Kiểm tra `NOTIF-01` đến `NOTIF-08`, phối hợp T09 cho SUPPORT-01 theo đề xuất D57-152. |

Tách task theo đầu ra kiểm thử được. Ví dụ với email hợp đồng, T10 giao hợp đồng xếp công việc và worker. T06 gọi hợp đồng đó lúc mở ký. T01 chuyển hàng đợi xác minh và kiểm tra giới hạn cũ. QA theo dõi từ lúc mở ký, lỗi SMTP, thử lại đến lúc người nhận mở trang ký. Migration và thay đổi snapshot có một đầu mối tích hợp tại một thời điểm để giữ đúng thứ tự áp dụng.

### Hợp đồng nội bộ đã chốt

Các điểm nối dưới đây dùng hợp đồng C# trong cùng API. FE nhận trạng thái qua hợp đồng HTTP của màn hình tương ứng. Nhóm sở hữu hai đầu thống nhất tên kiểu và mã lỗi khi triển khai API theo mã case.

| Điểm nối | Đầu vào và trách nhiệm | Kết quả, xử lý lặp và ca nghiệm thu |
| --- | --- | --- |
| T08 → T05 → T06 | T08 cung cấp tham chiếu giao dịch đã đối soát và `RentalRequestId`. T05 kiểm tra nghĩa vụ và thời hạn, ghi nhận giao dịch hợp lệ, chuyển cọc sang `Held` và xếp `GenerateRentalContract` trong cùng transaction. T06 nhận việc sau commit. | Job dùng `RentalRequestId` để tạo tối đa một hợp đồng, kể cả callback/worker chạy lặp. Khoản phát hiện sau khi giải phóng khoảng thuê đi vào luồng ngoại lệ. `RENT-04`, `RENT-10`, `RENT-11`, `SIGN-09`. |
| T06 → T10 | T06 cung cấp hợp đồng đã sẵn sàng, lần mở ký ban đầu, người phải ký và hạn chung. Transaction mở ký lưu trạng thái, thông báo app và job email. T10 chịu trách nhiệm gửi và thử lại sau commit. | Cùng lần mở ký và người nhận có tối đa một thông báo app và một job gửi. Lỗi SMTP giữ nguyên hạn chung. `NOTIF-01`, `NOTIF-04`. |
| T07 ↔ T08 | T07 cung cấp hóa đơn và số tiền có hiệu lực. T08 quản lý kết quả cấp, đóng và đối soát QR. Bắt đầu sửa và bắt đầu cấp QR cùng kiểm tra rồi ghi quyền thực hiện trong một transaction theo hóa đơn. | Hai thao tác đồng thời chỉ một đi tiếp. Timeout phía provider giữ trạng thái chờ đối soát. Nếu chưa xác minh QR cũ đã đóng và không còn giao dịch đang xử lý, hóa đơn tiếp tục khóa sửa. `PAY-19` đến `PAY-22`. |

## 4. Quy ước khi viết code

Dùng [hướng dẫn tổ chức code](code-organization.md) để chọn vị trí đặt file, ranh giới sở hữu dữ liệu, hướng phụ thuộc và cấu trúc test trước khi triển khai.

### Frontend

- Gắn mỗi màn hình và trạng thái quan trọng với case BA. Dùng hợp đồng API để xử lý trạng thái đang tải, trống, lỗi, đang gửi, hết hạn hoặc cần thử lại theo phạm vi của task. Dùng API cùng origin và cơ chế phiên khi được triển khai. BE quyết định quyền, số tiền, thời hạn và kết quả giao dịch.
- Ưu tiên giao diện tiếng Việt trên điện thoại. Dùng HTML ngữ nghĩa, label hiển thị, focus rõ, điều hướng bàn phím và phản hồi lỗi dễ đọc. Tái sử dụng thành phần đã có. Form xác thực hỗ trợ dán, autofill và trình quản lý mật khẩu.
- Khi API báo không thể hoàn thành, chỉ dẫn bước tiếp theo theo hợp đồng. Chặn gửi lặp do thao tác UI khi yêu cầu còn chạy. E2E tìm theo vai trò và nhãn người dùng nhìn thấy. Kiểm tra rộng/hẹp và bàn phím với luồng thay đổi.

### Backend và dữ liệu

- Nhóm endpoint, DTO, xử lý và validation vào `Features/`. Dùng `Infrastructure/` cho kết nối, DbContext và migration. Tách DTO khỏi entity EF Core, dùng async cho I/O và truyền `CancellationToken`. Trả Problem Details với mã ổn định và `traceId` theo nền API.
- Kiểm tra quyền trên đối tượng và trạng thái ở BE. Dùng constraint, cập nhật có điều kiện hoặc khóa phù hợp để bảo vệ quy tắc lúc có yêu cầu đồng thời. Với nhiều lần ghi phải cùng thành công, chốt transaction boundary rồi kiểm thử rollback. Lọc và project trước khi đọc về bộ nhớ. Với danh sách, dùng thứ tự ổn định và phân trang theo hợp đồng.
- Dùng PostgreSQL để kiểm tra quyền, trạng thái và dữ liệu nghiệp vụ. Nếu thêm Redis cho cache, ghi rõ dữ liệu nào chấp nhận cũ, TTL, cách làm mới sau commit và cách đọc khi Redis gián đoạn. Kiểm thử với PostgreSQL thật nếu hành vi phụ thuộc constraint, thời gian hoặc concurrency.
- Dùng migration EF Core có tên theo tác động schema. Rà lại SQL sinh ra, constraint/index, backfill, dữ liệu trước migration và khả năng chạy lại trên test DB. Khi thêm field bắt buộc cho bảng đang có dữ liệu, xác định cách điền dữ liệu hợp lệ trước khi siết constraint. Nếu đang chuyển bảng, kiểm tra nguồn ghi, dữ liệu tồn và worker cùng nhìn một cấu trúc tại thời điểm cutover. Lệnh và đường dẫn xem tại [README](../runbooks/foundation-smoke.md).

### Provider và dữ liệu nhạy cảm

- Xác minh callback theo hợp đồng của provider trước khi công nhận. Kiểm tra bản ghi, người nhận, số tiền hoặc phiên tương ứng. Dùng tham chiếu ổn định khi xử lý lặp. Khi kết quả chưa chắc chắn, tra lệnh hoặc giao dịch cũ trước khi thử tạo một lệnh mới. Ghi bằng chứng sandbox/thực tế theo [business flow](../business-flow.md#bằng-chứng-cần-có-từ-tích-hợp).
- Giữ dữ liệu private theo phạm vi nghiệp vụ. Quyền đọc giấy tờ và chứng cứ được kiểm tra lại khi mở file. Secrets, JWT, cookie, link xác minh và giấy tờ thật nằm ngoài log, Git và fixture chia sẻ. Chỉ ghi mã tham chiếu và thông tin đã được phép để hỗ trợ đối soát.
- Với email outbox, lưu intent cùng transaction với thay đổi nghiệp vụ. Kiểm tra điều kiện gửi ngay trước khi gửi. Test riêng lỗi SMTP, xử lý lặp, job dang dở và việc dọn dữ liệu theo schema. SMTP chấp nhận thư là kết quả gửi ở phía dịch vụ. Smoke test thật xác minh được cả cấu hình người nhận khi cần.

## 5. Kiểm thử và review

| Lớp | Cách chọn ca kiểm tra | Bằng chứng bàn giao |
| --- | --- | --- |
| Unit | Công thức tiền, deadline, điều kiện chuyển trạng thái hoặc logic có thể kiểm tra riêng. | Lệnh, kết quả và case bao phủ. Dùng dữ liệu biên thích hợp như cuối tháng, số tiền 0 hoặc thời hạn vừa qua. |
| Integration | Quyền với dữ liệu thật, constraint, atomicity, callback lặp, cập nhật đồng thời, migration và worker. | Dùng PostgreSQL/stack Testing. Ghi điều kiện trước/sau, trạng thái và dữ liệu xác nhận. |
| Browser E2E | Luồng qua UI, API và dữ liệu thật của stack test. Chọn luồng chính, lỗi quan trọng và phục hồi. | Mã case, commit, project desktop/mobile, môi trường và kết quả chạy. Ghi rõ provider dùng fixture hay sandbox. |
| Smoke test | Cấu hình triển khai hoặc tích hợp mà môi trường test mô phỏng được một phần. | Môi trường, commit/image, tình huống, kết quả và giới hạn của phép kiểm tra. |

Reviewer kiểm tra diff và case BA, kể cả quyền, migration, thao tác đồng thời và phần triển khai thêm ngoài đặc tả. Khi phát hiện lỗi, ghi mức độ, đường dẫn, case, tác động và cách xác nhận bản sửa mà không lộ dữ liệu. Khi phát hiện thiếu quy tắc, trả BA. Người sửa và reviewer xác nhận lại trên commit tích hợp sau cùng. Ghi các ca chưa chạy và lý do. Điều kiện nghiệm thu của feature đã chọn quy trình nhiều người gồm đặc tả chốt, FE/BE đạt hợp đồng, review độc lập, E2E đạt và CI xanh trên commit cuối.

## 6. Nhánh, PR và tích hợp

1. Nhánh phát hành là `main`. Nhánh tích hợp là `develop`. Khởi tạo `develop` một lần từ `main`. Lấy `develop` mới nhất trước khi mở nhánh công việc. Khi có worktree riêng, phân công một người ghi trên mỗi worktree tại một thời điểm.
2. Dùng `<type>/<slug>` hoặc `<type>/<issue-id>-<slug>`, chữ thường, nối bằng dấu gạch ngang. Commit theo Conventional Commits tiếng Anh dạng `<type>(<scope>): <subject>`. Đọc diff staged trước khi tạo commit.
3. Nhánh công việc mở PR vào `develop`. Mọi thay đổi trên `develop` và `main` đi qua PR. Cấm push trực tiếp và force push lên hai nhánh. Chỉ `develop` của repo mở PR release vào `main`.
4. Trước khi merge, kiểm tra đúng base, phạm vi thay đổi, case nghiệm thu và CI trên commit cuối của PR. Khi xử lý conflict hoặc nhận thêm commit, chạy lại các ca chịu ảnh hưởng và xác nhận CI mới.

Ví dụ lấy nhánh tích hợp và tạo nhánh công việc trên checkout đã xác nhận trạng thái sạch. Lệnh giả định `develop` đã tồn tại ở local và remote.

```powershell
git status --short
git fetch origin
git switch develop
git pull --ff-only origin develop
git switch -c feat/contract-ready-email
```

Khi sẵn sàng review, push nhánh công việc và mở PR vào `develop`. Nếu các task phụ thuộc nhau, ghi rõ PR tiền nhiệm và cập nhật lại base khi phần tiền nhiệm đã tích hợp.

Dùng mẫu sau cho nội dung PR.

```markdown
## Mục tiêu và phạm vi
- Gói, mã case, vấn đề người dùng gặp
- Đầu ra đã triển khai

## Hợp đồng và dữ liệu
- Route/DTO/mã lỗi, thay đổi schema, migration hoặc cấu hình
- Phụ thuộc, thứ tự phát hành và cách phục hồi nếu áp dụng

## Kết quả kiểm tra
| Case | Lệnh hoặc kịch bản | Môi trường | Kết quả |
| --- | --- | --- | --- |

## Còn thiếu bằng chứng
- Ca chưa chạy, lý do và người chịu trách nhiệm xác minh
```

## 7. Phát hành và khôi phục

| Thời điểm | Công việc |
| --- | --- |
| Trước PR release | Tổng hợp nhóm case, migration, config mới, phụ thuộc provider và thứ tự rollout từ `develop`. Xác nhận ca xuyên tính năng theo business flow. Xác minh backup, quyền thao tác và khả năng phục hồi cho release chạm dữ liệu. |
| Sau khi tích hợp `develop` | CD Development trên Google Cloud VPS dùng commit đã tích hợp vào `develop` và image digest từ cùng SHA đã qua CI. Kiểm tra môi trường và dừng rollout nếu migration lỗi. |
| Sau khi triển khai | Ở Foundation, kiểm tra `/health/live`, `/health/ready` và neutral smoke trên đúng revision. Khi có feature được phê duyệt, bổ sung ca theo phạm vi release và chỉ thử tích hợp thật sau khi được cấp quyền. |
| Khi cần khôi phục | Ghi commit, migration đã áp dụng và trạng thái tác vụ đang chạy. Chỉ quay lại image cũ nếu còn tương thích với schema và cấu hình. Với thay đổi dữ liệu khó đảo ngược, dùng phương án đã duyệt và đối soát công việc/email/giao dịch để tránh thực hiện lặp. |

## 8. Bàn giao bộ tài liệu cho team

Khi chia sẻ qua Git, kiểm tra `README.md`, các tài liệu trong `docs/engineering/`, `business-flow.md` và schema tổng hợp đều xuất hiện trong danh sách file của PR. Developer có thể đọc quy ước từ checkout sạch. Checkout sạch phải đủ để người phát triển tự thực hiện các bước build và kiểm thử.

## Tích hợp và phân quyền

Dùng nhánh `type/task-id-short-description` từ `develop`, một worktree mỗi nhiệm vụ, Conventional Commits và squash merge cho PR thông thường. Chốt reviewer độc lập và CI tại đúng PR head SHA trước khi tích hợp. Khi quyền GitHub Free không hỗ trợ cưỡng chế phía máy chủ, Acting Tech Lead dùng kiểm tra thủ công có bằng chứng theo SHA. Quyền push, merge và kích hoạt CD cần phê duyệt riêng. Foundation Smoke Test dùng dữ liệu tổng hợp kỹ thuật.
