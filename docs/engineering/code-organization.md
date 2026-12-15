# Tổ chức code Tronee

Tronee tổ chức code theo **tính năng nghiệp vụ** trong ASP.NET Core API, React Web và React Native với Expo Development Build. Khi thêm tính năng, đặt các file thường thay đổi cùng nhau dưới cùng một feature. Giữ hợp đồng gọi giữa các feature nhỏ và xác định rõ feature nào có quyền ghi dữ liệu. Hướng dẫn này áp dụng cho code mới và các phần được tách trong phạm vi task. Cấu trúc minh họa không yêu cầu tạo trước thư mục rỗng cho module Auth.

## 1. Vị trí đặt code

| Nội dung | Vị trí |
| --- | --- |
| Điểm khởi động, DI, middleware, health check | `src/Tronee.Api/Program.cs` và các thành phần hạ tầng hiện có. |
| Route, DTO, use case, quy tắc, entity của một feature | `src/Tronee.Api/Features/<Feature>/`. Dùng `PascalCase` cho thư mục, namespace và tên file C#. |
| PostgreSQL, Redis, cấu hình kết nối và migration dùng chung | `src/Tronee.Api/Infrastructure/`, giữ migration trong `Infrastructure/Migrations/`. |
| Router, layout dùng toàn app, khởi tạo Web | `src/Tronee.Web/src/main.tsx`, `App.tsx` và `src/app/` khi cần tách phần điều phối chung. |
| Màn hình, component, API và logic trình bày của một feature | `src/Tronee.Web/src/features/<feature>/`. Dùng `kebab-case` cho thư mục, `PascalCase.tsx` cho component/page, `use<Name>.ts` cho hook. |
| UI nguyên thủy, định dạng và hạ tầng HTTP thực sự dùng chung | `src/Tronee.Web/src/shared/` khi có nhu cầu dùng chung thực tế. Tổ chức theo trách nhiệm, ví dụ `ui/` hoặc `format/`. |
| Test | Giữ ba project dưới `tests/`. Với feature mới, nhóm test theo feature trong từng project. |

## 2. Backend theo feature

Ví dụ bố trí khi mở tính năng hóa đơn. Tên file mô tả vai trò, số lượng file tăng theo nghiệp vụ thực tế.

```text
src/Tronee.Api/
  Program.cs
  Features/
    Auth/                        # Ví dụ module tương lai
    Invoices/                   # Minh họa cho code mới
      InvoicesFeature.cs        # Đăng ký DI và route nhóm hóa đơn
      InvoiceModels.cs          # Request/response của API
      Invoice.cs                # Entity và trạng thái do feature quản lý
      PublishInvoice.cs         # Use case phát hành
      GetInvoice.cs             # Truy vấn đọc và projection
      InvoiceCalculation.cs     # Quy tắc tính tiền độc lập với HTTP
      InvoiceConfiguration.cs   # EF mapping khi cần tách khỏi DbContext
  Infrastructure/
    TroneeDbContext.cs
    Migrations/
```

### Trách nhiệm và hướng gọi

1. **Điểm đăng ký** nối feature vào DI và route group bằng cấu trúc hiện có. `Program.cs` lắp ghép các feature. Phần xử lý nghiệp vụ nằm trong feature.
2. **Endpoint** nhận DTO, xác định actor từ Auth, gọi use case hoặc truy vấn và ánh xạ response. Kiểm tra hình dạng đầu vào ở lớp validation. Use case kiểm tra actor có quyền với bản ghi, trạng thái và các điều kiện nghiệp vụ, kể cả khi được gọi từ worker hoặc feature khác. Giữ cách trả Problem Details và `traceId` của API.
3. **Use case ghi** điều phối quy tắc, dữ liệu và ranh giới transaction. Một nơi chịu trách nhiệm commit cho mỗi thao tác. Khi dùng `TroneeDbContext` trực tiếp, đặt truy vấn ở use case hoặc lớp đọc của feature. Thêm interface khi có một ranh giới thực tế cần thay thế, như cổng thanh toán. Dùng hàm thuần cho quy tắc chỉ cần dữ liệu đầu vào, như tính tiền từ đơn giá đã chọn.
4. **Đọc dữ liệu** đi qua truy vấn của feature, lọc theo quyền và project sang response. Endpoint gửi DTO đã chọn field. Entity EF và navigation dùng trong phần xử lý dữ liệu. EF mapping có thể đặt cạnh entity bằng `IEntityTypeConfiguration<T>` khi cần tách. Đăng ký mapping qua `TroneeDbContext` và kiểm tra migration/model snapshot sau thay đổi.
5. **Đặt tên theo hành động**. Với feature nhỏ, nhóm thao tác liên quan trong `<Feature>Service.cs` theo phạm vi của feature. Khi việc đọc, phát hành và hủy có điều kiện hoặc transaction riêng, tách theo ca sử dụng như `PublishInvoice`. Namespace bám đường dẫn. Dùng `internal` cho implementation trong assembly và chỉ mở phạm vi truy cập khi caller cần.

### Quyền sở hữu giữa các feature

| Tình huống | Cách kết nối |
| --- | --- |
| Feature cần dữ liệu của feature khác để ra quyết định | Gọi hợp đồng đọc hoặc dùng projection có nguồn rõ ràng. Ví dụ Invoices đọc điều khoản hiện hành từ Contracts và giá đã hiệu lực từ cấu hình tài sản. |
| Feature yêu cầu đổi trạng thái thuộc feature khác | Đi qua use case do feature sở hữu cung cấp. Ví dụ Payments ghi nhận giao dịch và yêu cầu Invoices công nhận hóa đơn đã thanh toán. Quyền chuyển trạng thái hóa đơn thuộc Invoices. |
| Hai thao tác phải thành công cùng nhau | Use case điều phối chia sẻ transaction với phần ghi phụ thuộc. Ví dụ Contracts mở ký, ghi thông báo app và nhờ outbox xếp công việc gửi email trong cùng transaction. Worker gửi sau khi commit. |
| Tích hợp bên ngoài | Đặt interface và kiểu đầu vào sát feature cần tích hợp. Adapter dịch request/response của nhà cung cấp. Đặt adapter cạnh feature khi chỉ có một nơi dùng, hoặc đặt ở `Infrastructure/` khi nhiều feature cùng dùng đầu nối. Callback qua handler của feature sở hữu luồng. |

Các feature trong cùng API gọi hợp đồng C# trực tiếp. Nếu hai feature cần gọi ngược nhau, xác định thao tác điều phối hoặc xác định dữ kiện cần chuyển qua hợp đồng đọc để giữ hướng gọi rõ ràng. Tránh truyền toàn bộ `DbContext`, entity hoặc DTO của nhà cung cấp qua ranh giới chỉ để dùng vài field. Dùng cấu trúc nhỏ đủ cho đầu vào của case.

## 3. Frontend theo feature

Ví dụ bố trí cho màn hóa đơn mới. `main.tsx` và `App.tsx` là điểm vào; client HTTP và quản lý phiên được mở rộng khi feature cần.

```text
src/Tronee.Web/src/
  main.tsx
  App.tsx
  api.ts                         # HTTP client
  session.ts                     # Phiên tương lai
  features/
    invoices/                    # Minh họa cho code mới
      InvoiceDetailPage.tsx
      InvoiceItems.tsx
      invoiceApi.ts
      invoiceTypes.ts
      useInvoice.ts              # Khi logic tải/cập nhật cần tách ra
  shared/                        # Tạo khi có cơ sở dùng chung
    ui/
```

| Thành phần | Trách nhiệm |
| --- | --- |
| `App.tsx` và `app/` | Lắp router, layout toàn app và các điểm khởi tạo. Trang của feature được import vào router theo hợp đồng định tuyến. |
| `*Page.tsx` | Đọc route params, nối dữ liệu với giao diện và điều phối trạng thái của màn hình. |
| Component | Nhận dữ liệu qua props và phát sự kiện người dùng. Giữ state tương tác cục bộ như lọc, tab hoặc mở hộp thoại gần nơi sử dụng. |
| `*Api.ts`, `*Types.ts` | Bao route và kiểu request/response của feature, gọi HTTP client và cơ chế phiên chung. Dùng tên field theo hợp đồng BE. Tách kiểu phục vụ hiển thị khi nó khác kiểu truyền qua mạng. |
| Hook | Đóng gói logic React nếu cần dùng lại hoặc giúp trang dễ đọc. Đặt tên diễn tả dữ liệu hoặc hành vi. |
| `shared/` | Thành phần dùng được ở nhiều feature mà không phụ thuộc rule của riêng feature nào. Chuyển lên khi đã có caller thực tế và thống nhất được trách nhiệm chung. |

Hướng import là `app → features → shared` hoặc client HTTP của nền tảng hoặc cơ chế phiên khi được triển khai. Các file cùng feature có thể import trực tiếp. Khi một feature cần UI hoặc thao tác của feature khác, dùng điểm vào được chủ feature công bố, như một component hay hàm API cụ thể. Core HTTP/phiên và `shared/` giữ độc lập với mã nghiệp vụ feature. Khi triển khai Auth, dùng một cơ chế điều phối phiên và một đường xử lý lỗi thống nhất.

Nguồn dữ liệu form nằm trong màn hình hoặc component sở hữu form. Dữ liệu do server quản lý được cập nhật từ phản hồi API hoặc đọc lại sau thao tác. Quyền, số tiền, trạng thái thanh toán và deadline hiển thị theo dữ liệu BE. Khi triển khai quản lý phiên, dùng session store chung cho phiên dùng toàn ứng dụng. Chỉ thêm state dùng toàn app khi nhiều nơi thực sự cần đọc và cập nhật cùng một trạng thái.

## 4. Test đặt cùng tên feature

```text
tests/
  Tronee.UnitTests/Invoices/InvoiceCalculationTests.cs
  Tronee.IntegrationTests/Invoices/PublishInvoiceTests.cs
  Tronee.E2E/specs/invoices/invoice-payment.spec.ts
```

- Unit đặt tên theo quy tắc hoặc đối tượng được kiểm tra. Integration đặt theo use case, endpoint hoặc ràng buộc DB. E2E đặt theo hành trình người dùng. Liên kết mã case BA trong tên kịch bản hoặc phần bàn giao.
- Chuẩn bị fixture cho đúng feature và trạng thái cần thử. Dùng helper chung cho thao tác lặp như tạo user hoặc đăng nhập. Giữ dữ liệu riêng cho các case cạnh tranh, retry và lỗi từng phần.
- Khi sửa quy tắc xuyên module, kiểm tra cả use case sở hữu và hành trình tích hợp. Ví dụ ca `NOTIF-04` kiểm tra hợp đồng vẫn ở trạng thái chờ ký khi worker thử gửi lại email. [Cách chạy test](../../README.md#local-verification).

## 5. Kiểm tra khi review cấu trúc

- [ ] Tìm được nơi đặt route, case nghiệp vụ, DTO, mapping và test theo tên feature.
- [ ] Mỗi trạng thái có một feature sở hữu. Thao tác xuyên feature có hợp đồng rõ và một nơi điều phối commit khi cần ghi nguyên tử.
- [ ] Tên thư mục và file diễn tả vai trò. Lớp, hook hoặc thành phần dùng chung có lý do dựa trên caller thực tế.
- [ ] API giữ hợp đồng trên các đường thành công và lỗi. FE hiển thị theo dữ liệu BE và tái sử dụng hạ tầng HTTP/phiên.
- [ ] Việc di chuyển code hiện có đi cùng phần đang sửa và có kiểm tra hồi quy phù hợp. Tách PR riêng nếu đổi cấu trúc lớn khiến reviewer khó đối chiếu thay đổi nghiệp vụ.

Foundation chỉ có ứng dụng khởi động và kiểm tra kỹ thuật. Mobile nằm ở `src/Tronee.Mobile`; dùng hợp đồng API chung khi có feature, giữ UI và vòng đời riêng từng nền tảng. Xem [quy trình phát triển](development-workflow.md).
