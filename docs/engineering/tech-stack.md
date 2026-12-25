# Kiến trúc kỹ thuật và môi trường Tronee

[Quy trình](development-workflow.md), [tổ chức code](code-organization.md), [luồng nghiệp vụ](../business-flow.md) và [schema đích](../database/tronee-mvp-schema.md) là tài liệu được đọc cùng nhau. Foundation là Greenfield. Tài liệu nghiệp vụ và thiết kế database xác định trạng thái đích, chưa có implementation sản phẩm.

## 1. Nền tảng và công nghệ

| Lớp | Baseline |
| --- | --- |
| API | C# và ASP.NET Core Minimal API .NET 10. EF Core 10 + Npgsql cho PostgreSQL 17 và StackExchange.Redis cho kết nối Redis 7.4. API chỉ cung cấp health và OpenAPI kỹ thuật. |
| Web | React 19, TypeScript 5.9, Vite 7 và React Router 7. Ingress Development và Testing chuyển cùng origin tới API. |
| Mobile | React Native và Expo Development Build cho Android và iOS. Xác minh native riêng trên máy có SDK Android hoặc macOS/Xcode phù hợp; xem thư mục Mobile cho lệnh build. |
| Runtime | Google Cloud Ubuntu VPS hiện hữu, 4 vCPU, 24 GB RAM và 200 GB disk. Docker Compose, Nginx, mạng và volume tách Development/Testing. PostgreSQL, Redis và Mailpit dùng mạng nội bộ. |
| Kiểm thử | xUnit, các ca tích hợp PostgreSQL/Redis/Mailpit trên runner được duyệt, Playwright Chromium với sandbox, và axe cho kiểm tra khả năng tiếp cận cơ bản. |
| Phát hành | GitHub Free, CI theo SHA, Deployment Development qua image digest và phê duyệt quản trị riêng. |

Yêu cầu phiên tương lai gồm JWT trong bộ nhớ Web, refresh cookie HttpOnly, theo dõi phiên qua PostgreSQL, Web Locks và IndexedDB dự phòng. OAuth, KYC, dịch vụ tài chính và email nghiệp vụ chỉ thuộc thiết kế đích.

Lấy phiên bản chính xác từ `global.json`, `.node-version`, các lockfile và Compose. Xem [lệnh kiểm tra cục bộ](../../README.md#local-verification), [Foundation Smoke Test](../runbooks/foundation-smoke.md), [triển khai](../runbooks/deployment.md) và [khôi phục](../runbooks/recovery.md).

## 2. Phạm vi tích hợp MVP

| Tích hợp | Cách triển khai và điều kiện bàn giao |
| --- | --- |
| Outbox email | `OutboxMessages` thuộc schema đích MVP và sẽ thay `VerificationMails`. Email hợp đồng sẵn sàng ký bắt buộc. T01 và T10 dùng chung migration và hợp đồng ghi công việc. Nếu có môi trường kế thừa, phải bảo toàn job dang dở và dữ liệu đếm lượt gửi lại. Chỉ nghiệm thu sau khi worker chạy trên bảng đích và ca `NOTIF-01`, `NOTIF-04`, `NOTIF-05` đạt. Development gửi email bằng SMTP chuẩn vào Mailpit, bật bằng cấu hình riêng, mặc định tắt và không gửi ra ngoài (D57-176). [Schema outbox](../database/tronee-mvp-schema.md#4-outboxmessages--dùng-chung-trong-mvp) |
| Google | Cấu hình OAuth Web client thật cần origin đúng. Fixture Testing giúp kiểm tra hợp đồng ứng dụng. Việc kiểm tra cấu hình Google thật thuộc giai đoạn tích hợp tương lai với quyền riêng. Quy tắc xác minh riêng cho email bên thứ ba đã chốt và còn phải triển khai. [Auth](../business-flow.md#2-tài-khoản-đăng-nhập-và-kyc) |
| KYC và giấy tờ tài sản | Hai luồng nghiệp vụ khác nhau. KYC lưu kết quả, mã phiên và dữ liệu đối chiếu cần thiết. Chứng cứ tài sản lưu ở storage riêng tư, đi qua lượt sàng lọc và lượt Admin xác minh quyền cho thuê. Tích hợp xuyên CCCD/hộ chiếu và sàng lọc giấy tờ cần bằng chứng trên mẫu thật. Nhà cung cấp KYC chưa chốt. Development được dùng KYC và bước sàng lọc giấy tờ mô phỏng, có ghi nhãn rõ, bật bằng cấu hình riêng và mặc định tắt; kết quả mô phỏng không phải bằng chứng tích hợp (D57-171). [Giấy tờ và KYC](../business-flow.md#giấy-tờ-tài-sản-và-kyc) |
| Object storage | Development dùng Cloudflare R2 với hai bucket tách riêng: ảnh công khai và giấy tờ riêng tư. Chỉ dùng tệp giả. Khóa truy cập chỉ đặt trên máy chủ (D57-170). Development được dùng một khóa cho cả hai bucket; Production phải tách khóa (D57-175). Dịch vụ cho Production chưa chốt. [Bằng chứng tích hợp](../business-flow.md#bằng-chứng-cần-có-từ-tích-hợp) |
| Bản đồ, ký điện tử | Dùng hợp đồng theo nghiệp vụ và schema. Chốt dịch vụ cụ thể cùng thông số tích hợp khi có quyết định hoặc kết quả thử nghiệm. Kênh ký phải chứng minh xác thực người ký, quản lý phiên và lấy chứng cứ đúng tài liệu. [Bằng chứng tích hợp](../business-flow.md#bằng-chứng-cần-có-từ-tích-hợp) |
| Thanh toán | SePay cho đối soát tiền thuê về chủ trọ. payOS cho chủ trọ trả phí nền tảng. Tingee là ứng viên cho thu/chi cọc. Xác minh đúng luồng, tài khoản thương mại và khả năng tra cứu giao dịch trước khi bật; bằng chứng ở sandbox và môi trường thật phải được ghi riêng. [Luồng thanh toán](../business-flow.md#8-thanh-toán-hoa-hồng-và-tất-toán-cọc) |
| Chat | Chat nội bộ thuộc MVP. Bám quyền thành viên và lịch sử đã chốt khi thiết kế hợp đồng. Chat 1:1 bằng văn bản đọc và gửi qua REST; client hỏi tin mới theo con trỏ của tin cuối cùng đã nhận. Công nghệ truyền realtime (SSE hoặc SignalR) được quyết định khi cần, và dùng lại đúng con trỏ này. [Chat](../business-flow.md#chat-nội-bộ) |
| MFA Admin | Dùng TOTP. Khôi phục bằng lệnh của người vận hành trên máy chủ (D57-174). [Đăng ký MFA](../database/tronee-mvp-schema.md#10-adminmfaenrollments--đề-xuất-schema-đích-d57-149) |
| Truy cập Development | Tên miền phụ đi qua Cloudflare Tunnel. Bật Cloudflare Access trước khi công khai route (D57-172). `cloudflared` chạy ở project Compose riêng và chỉ nối vào mạng ingress riêng, không nối vào mạng của API (D57-175). Tên miền đặt bằng cấu hình. |
| Phát hành | Các workflow CI được chuẩn bị cục bộ. CD Development trên Google Cloud VPS đi từ commit đã tích hợp vào `develop`, qua CI đúng SHA và dùng image bất biến theo digest. Kích hoạt cần phê duyệt riêng. [CI](../../.github/workflows/ci.yml) |

Khi đề xuất thư viện hoặc dịch vụ mới, ghi tính năng cần nó, phiên bản hoặc hợp đồng dự kiến, chi phí vận hành nếu liên quan, dữ liệu giao cho bên ngoài, cách thử nghiệm và cách thu hồi thay đổi. Làm rõ quyết định có đổi nghiệp vụ, quyền hoặc dữ liệu nhạy cảm với đầu mối phù hợp trước khi khóa hợp đồng tích hợp.

## 3. Điều kiện kỹ thuật cho các lần triển khai tính năng tương lai

- Khi triển khai dữ liệu được bảo vệ bằng ASP.NET Core Data Protection, dùng key ring bền vững, chia sẻ giữa các instance theo môi trường và giới hạn quyền truy cập. Sao lưu cùng PostgreSQL. Diễn tập khôi phục trên Testing và xác nhận worker vẫn đọc được công việc mã hóa bằng khóa cũ trước khi phát hành.
- Dùng HTTPS, proxy đáng tin, origin và secret riêng theo môi trường. Mọi SMTP thật cần môi trường, quyền cấp và xác minh riêng. Duyệt thứ tự migration và rollout theo [quy trình phát hành](development-workflow.md#7-phát-hành-và-khôi-phục).
- Khi có outbox, theo dõi số công việc tồn, tuổi công việc cũ nhất và lỗi gần nhất. Khi có thanh toán, duy trì tham chiếu nội bộ và tham chiếu provider để đối soát theo luồng đã duyệt. Log chỉ giữ mã lỗi, trace và tham chiếu được phép chia sẻ.
