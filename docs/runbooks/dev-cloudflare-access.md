# Development HTTPS, Cloudflare Access, IPAM và đường ra R2

Tài liệu này mô tả cấu hình hạ tầng riêng cho môi trường **Development** phục vụ bản trình diễn D57-173 theo các quyết định PO **D57-170**, **D57-172** và **D57-173**. Thiết kế tách thành hai tệp Compose:

1. [`infra/app/compose.dev-cloudflare.yaml`](../../infra/app/compose.dev-cloudflare.yaml): overlay riêng cho dự án ứng dụng **`tronee-dev-apps`** (IP cố định cho `web`, mạng ingress dùng chung `tronee-dev_cloudflare_ingress`, `r2-egress`, mount ghi bền `/run/tronee/keyring` cho Data Protection key ring của `api`, mount Nginx và tmpfs 128 MB cho upload).
2. [`infra/app/compose.dev-tunnel.yaml`](../../infra/app/compose.dev-tunnel.yaml): dự án Compose độc lập **`tronee-dev-tunnel`** chỉ chạy `cloudflared`, nối vào mạng external `tronee-dev_cloudflare_ingress` và mạng ra Internet riêng `cloudflare_egress`.
3. [`infra/app/compose.dev-mail-viewer.yaml`](../../infra/app/compose.dev-mail-viewer.yaml) *(tùy chọn, bật tách khỏi tunnel chính)*: overlay bổ sung cho `tronee-dev-tunnel` mở trang xem thư Mailpit chỉ-đọc (`<mail-dev-hostname>`) qua container Nginx nhỏ [`infra/app/mail-viewer.nginx.conf`](../../infra/app/mail-viewer.nginx.conf) gắn vào `tronee-dev_private` và mạng ingress riêng `mail_ingress` với `cloudflared` (tuyệt đối không nối `cloudflared` vào `tronee-dev_private`).

Khi không bật hai tệp này, `compose.yaml`, `compose.dev.yaml`, `compose.test.yaml` (Testing) và `first-dev.py` giữ nguyên 100% hành vi. `first-dev.py` giữ nguyên cho lần triển khai nền đầu tiên (và từ chối chạy khi đã có container); **overlay này chỉ áp dụng qua quy trình cập nhật** (`deployment.md`). Tập lệnh `infra/delivery/verify-running.sh` tiếp tục chạy bình thường khi overlay đang bật.

> [!IMPORTANT]
> Mọi thao tác trên Cloudflare do **Product Owner (PO)** thực hiện; mọi thao tác Docker, tệp bí mật, tường lửa và mạng trên VPS `tronee-dev` do **quản trị viên VPS** thực hiện trong khoá triển khai. Không lưu token, khoá R2, tên miền thật hay tệp `.env` thật trong kho mã nguồn, tham số dòng lệnh, biến môi trường của `cloudflared` hoặc nhật ký.

## 1. Kiến trúc mạng và phân tách dự án

Việc tách `tronee-dev-tunnel` khỏi `tronee-dev-apps` mang lại hai lợi ích vận hành cốt lõi: **tắt khẩn cấp tunnel không đụng tới ứng dụng**, và **cập nhật/khởi động lại ứng dụng không làm rơi hay tạo lại tunnel**.

| Mạng | Dự án sở hữu | Loại | Thành viên | Mục đích và giới hạn |
| --- | --- | --- | --- | --- |
| `data` (`tronee-dev_private`) | `tronee-dev` (Phase 4) | `external`, `internal: true` | `api`, `postgres`, `redis`, `mailpit` | Mạng dữ liệu hiện có. Không thay đổi, không có đường ra Internet. |
| `application` | `tronee-dev-apps` | `internal: true`, IPAM tĩnh | `web` (IP cố định), `api` | Chỉ nối `web` với `api`. `cloudflared` **không** thuộc mạng này nên không chạm được `api` trực tiếp. |
| `cloudflare_ingress` (`tronee-dev_cloudflare_ingress`) | `tronee-dev-apps` (tên cố định, `external` ở `tronee-dev-tunnel`) | `internal: true`, IPAM tĩnh | `web` (alias `web`), `cloudflared` (IP cố định) | Chỉ nối `cloudflared` tới `http://web:8080`. `cloudflared` không định tuyến hay phân giải được `api`, `postgres`, `redis`, `mailpit` hay `r2-egress`. |
| `cloudflare_egress` | `tronee-dev-tunnel` | bridge (`tronee-cf-eg`, ra ngoài) | `cloudflared` | Đường ra outbound duy nhất của `cloudflared` tới Cloudflare Edge. Không publish cổng host. |
| `r2_api` | `tronee-dev-apps` | `internal: true` | `api`, `r2-egress` (alias = hostname R2) | Cô lập đường gọi R2 của `api`. `api` chỉ nằm trên các mạng `internal: true`, không có đường ra Internet chung. |
| `r2_egress` | `tronee-dev-apps` | bridge (`tronee-r2-eg`, ra ngoài) | `r2-egress` | Đường ra TCP/443 của container chuyển tiếp `r2-egress` tới đúng endpoint R2 đã cho phép. |
| `mail_ingress` *(tùy chọn)* | `tronee-dev-tunnel` (khi kèm `compose.dev-mail-viewer.yaml`) | `internal: true` | `cloudflared`, `mail-viewer` (alias `mail-viewer`) | Mạng ingress riêng thứ hai chỉ nối `cloudflared` tới `http://mail-viewer:8080`. `mail-viewer` proxy chỉ-đọc (`GET`/`HEAD` + WebSocket `GET /api/events` cùng origin; chặn gửi, relay, xoá, `/proxy` và `link-check` vì hai đường này khiến Mailpit tự gọi URL) tới đích cố định `mailpit:8025` trên `tronee-dev_private`; `cloudflared` **không** nối `tronee-dev_private`. |

**Thứ tự bắt buộc giữa hai dự án:**
- **Khi bật mới hoặc sau `down`:** luôn `up` **`tronee-dev-apps` trước** (tạo mạng `tronee-dev_cloudflare_ingress` và đợi `web` healthy), sau đó mới `up` **`tronee-dev-tunnel`**.
- **Khi tắt hoàn toàn hoặc đổi IPAM (`down tronee-dev-apps`):** luôn dừng/gỡ **`tronee-dev-tunnel` trước** (để `cloudflared` tách khỏi `tronee-dev_cloudflare_ingress`), sau đó mới `down tronee-dev-apps`.
- **Khi chỉ cập nhật phiên bản API/Web:** chỉ chạy cập nhật trên `tronee-dev-apps` (kèm `-f infra/app/compose.dev-cloudflare.yaml`), không cần dừng `tronee-dev-tunnel`.
- **Khi cần ngắt truy cập khẩn cấp:** chỉ dừng `tronee-dev-tunnel` (`cloudflared`), giữ nguyên `tronee-dev-apps`.

### 1.1. Lý do chọn container Nginx `stream` (`ssl_preread`) thay vì tường lửa host cho đường ra R2

| Tiêu chí | Nginx `stream` + `ssl_preread` (`r2-egress`) | Tường lửa host (`nftables` / `ufw` / `DOCKER-USER`) |
| --- | --- | --- |
| Độ chính xác đích đến | Cho phép **duy nhất 1 SNI** `<r2-account-id>.r2.cloudflarestorage.com`; mọi SNI khác hoặc lưu lượng không TLS bị từ chối ngay (`127.0.0.1:1`). | Endpoint R2 dùng dải IP anycast Cloudflare dùng chung và thay đổi; mở cổng 443 theo dải IP Cloudflare sẽ mở đường tới hàng triệu tên miền khác trên Cloudflare. |
| Cô lập container `api` | `api` tiếp tục ở hoàn toàn trên các mạng `internal: true`, không có default gateway ra Internet. | Phải gắn `api` vào mạng có đường ra Internet và phụ thuộc hoàn toàn vào quy tắc firewall host. |
| Bảo toàn TLS đầu cuối | `r2-egress` chỉ chuyển tiếp TCP theo SNI, không giải mã TLS, không giữ khoá R2; `api` tự kiểm chứng chứng chỉ TLS của Cloudflare R2. | Tương đương về TLS đầu cuối, nhưng bề mặt tấn công mạng rộng hơn nhiều. |
| Quản trị và hoàn tác | Khai báo trong Compose overlay (container `read_only`, non-root, `cap_drop: [ALL]`), tắt/bật theo dự án, không sửa firewall toàn host và tránh xung đột chuỗi `DOCKER-USER` khi nâng cấp Docker. | Thay đổi trạng thái toàn host, rủi ro cao hơn với `tronee-test` chạy cùng máy và khó kiểm tra tĩnh theo repo. |
| Cô lập PostgreSQL và Redis | `postgres`, `redis`, `mailpit` chỉ thuộc `tronee-dev_private`, không có bất kỳ đường ra nào. | Cần thêm luật chặn riêng cho mạng dữ liệu để tránh cấu hình sai. |

**Điểm kỹ thuật chống vòng lặp DNS trong `r2-egress`:** Container `r2-egress` mang network alias bằng đúng hostname R2 trên mạng `r2_api` để `api` phân giải về nó qua Docker DNS (`127.0.0.11`). Vì vậy, cấu hình [`infra/app/r2-egress.nginx.conf`](../../infra/app/r2-egress.nginx.conf) bắt buộc dùng DNS ngoài (`resolver 1.1.1.1 1.0.0.1 valid=60s ipv6=off`) và **không bao giờ** dùng `127.0.0.11`, nhằm tránh tự phân giải lại chính mình.

**Rủi ro còn lại cần ghi nhận:** `r2-egress` không có đường vào từ bên ngoài, nhưng có đường ra DNS/443 trên `r2_egress`. Nếu `api` gửi SNI giả trùng đúng hostname R2, `r2-egress` vẫn chỉ kết nối tới địa chỉ DNS thật của đúng hostname R2 (không thể chuyển hướng tới máy chủ tuỳ ý). Container `r2-egress` chạy `read_only: true`, user `101:101`, `cap_drop: [ALL]`, `no-new-privileges:true` và chỉ dùng `sysctls: net.ipv4.ip_unprivileged_port_start=443` để mở cổng 443 mà không cần quyền root hay `CAP_NET_BIND_SERVICE` (giữ nguyên cổng 443 chuẩn để chữ ký AWS SigV4 `Host` header với R2 không bị sai lệch).

## 2. Dữ kiện Cloudflare và image đã xác minh, cùng các mục cần xác nhận

Các mục đánh dấu **[ĐÃ XÁC MINH 23/12/2026]** đã được Tech Lead đối chiếu tài liệu chính thức hoặc registry; các mục đánh dấu **[CẦN XÁC NHẬN]** phải được kiểm chứng trên tài liệu chính thức hoặc trực tiếp trên máy DEV:

- **[ĐÃ XÁC MINH 23/12/2026]** Image `cloudflared` đã ghim trực tiếp trong `infra/app/compose.dev-tunnel.yaml`: `docker.io/cloudflare/cloudflared:2026.12.2@sha256:1984c699f48667554b8249e4f4953bf3d217ec20a9f6974a3770fb79712087e4` (đã đối chiếu registry: `USER 65532:65532`, hỗ trợ `--token-file`).
- **[ĐÃ XÁC MINH 23/12/2026]** Image `r2-egress` dùng đúng digest Nginx đã ghim trong `infra/app/web.Dockerfile`: `docker.io/library/nginx:stable-alpine@sha256:e34b30a4e3653605a212b827a52133b54fb40b187547e5899ecd5f0cbe5f9e90`.
- **[ĐÃ XÁC MINH 23/12/2026]** Cloudflare Zero Trust gói Free có chi phí 0 USD, tối đa 50 người dùng.
- **[ĐÃ XÁC MINH 23/12/2026]** `cloudflared` hỗ trợ `originRequest.access` (`required: true`, `teamName`, `audTag` dạng danh sách) để tự kiểm tra JWT của Cloudflare Access tại origin trước khi chuyển lưu lượng tới `web`. Với Tunnel quản lý từ xa (remotely-managed), cấu hình này nằm tại mục **Protect with Access** trong bảng điều khiển Cloudflare.
- **[ĐÃ XÁC MINH 23/12/2026]** Cloudflare R2 yêu cầu hoàn tất đăng ký gói R2 (checkout) trước khi tạo API token. Token quyền **Object Read & Write** có thể giới hạn theo từng bucket riêng. Hạn mức miễn phí hàng tháng: **10 GB-month lưu trữ**, **1 triệu thao tác Class A**, **10 triệu thao tác Class B**; vượt ngưỡng sẽ phát sinh phí và trang giá không nêu trần chi tiêu cứng.
- **[ĐÃ XÁC MINH 23/12/2026]** Tên miền `r2.dev` chỉ dành cho phát triển và bị giới hạn tốc độ; gắn tên miền riêng cho bucket yêu cầu DNS zone nằm cùng tài khoản Cloudflare với bucket.
- **[CẦN XÁC NHẬN]** Quy tắc bypass theo đường dẫn cụ thể trong Cloudflare Access (ví dụ cho `/.well-known/assetlinks.json` khi bật Android App Links sau này) và mã HTTP chính xác `cloudflared` trả về khi thiếu hoặc sai JWT Access.
- **[CẦN XÁC NHẬN TRÊN CI / MÁY DEV]** Image `nginx:stable-alpine` đã ghim hỗ trợ `--with-stream_ssl_preread_module` và Docker daemon hỗ trợ `sysctls: net.ipv4.ip_unprivileged_port_start=443` (được kiểm tự động trong `scripts/ci/web-nginx-smoke.py` và kiểm lại trên máy DEV).
- **[CẦN XÁC NHẬN TRÊN MÁY DEV]** Lưu lượng qua Cloudflare Tunnel truyền `X-Forwarded-Proto: https` tới `web` (xác minh trong mục 6.3; trường hợp Tunnel chỉ gửi `CF-Visitor` thay vì `X-Forwarded-Proto`, ghi nhận và cập nhật trước khi mở cho người dùng).

## 3. Ảnh hưởng của Cloudflare Access tới Mobile, link email xác minh và Android App Links

| Luồng | Ảnh hưởng khi bật Cloudflare Access trên DEV | Phương án xử lý cho DEV / bản trình diễn D57-173 |
| --- | --- | --- |
| **App Mobile (React Native / Expo DEV build)** | Cloudflare Access mặc định yêu cầu đăng nhập trình duyệt và cấp cookie `CF_Authorization`. Client HTTP của app native (`fetch`) không tự xử lý chuyển hướng đăng nhập HTML của Access nên các lời gọi tới `https://<dev-hostname>/api/*` sẽ thất bại. | Bản trình diễn D57-173 chạy luồng Web nên giữ Access khóa toàn hostname ứng dụng. Khi cần thử app Mobile thật trên DEV sau này, dùng **Cloudflare Access Service Token** qua chính sách `Service Auth` (tiêm cục bộ ở bản build DEV nội bộ, tuyệt đối không commit bí mật vào repo hay APK công khai) hoặc cài đặt **Cloudflare WARP** đã ghi danh Zero Trust trên máy thử. **[CẦN XÁC NHẬN]** Kiểm chứng Service Token vẫn sinh header `Cf-Access-Jwt-Assertion` tương thích `originRequest.access`. |
| **Link email xác minh và deep link (D57-148)** | Trên DEV, email xác minh đi vào Mailpit nội bộ và dùng `Notifications__WebOrigin=https://<dev-hostname>`. Khi người thử mở link trên trình duyệt chưa đăng nhập Access, Cloudflare chuyển hướng qua màn hình đăng nhập Access rồi quay lại URL đích. WebView trong ứng dụng email không dùng chung cookie với trình duyệt chính nên có thể hỏi đăng nhập Access lần nữa. | Người thử nên mở link trên cùng trình duyệt đã có phiên Access. Cloudflare Access chỉ là lớp bảo vệ vòng ngoài cho DEV, không thay thế xác thực Tronee và không làm thay đổi hạn token xác minh email hay giới hạn giữ ý định điều hướng 30 phút (D57-148). |
| **Android App Links (`/.well-known/assetlinks.json`) (D57-155)** | Trình xác minh Digital Asset Links của Android tải `https://<dev-hostname>/.well-known/assetlinks.json` không kèm xác thực và yêu cầu HTTP 200 `application/json`, không chuyển hướng, không hỏi đăng nhập. Khi Access phủ toàn hostname, xác minh App Links tự động sẽ thất bại và liên kết mở bằng trình duyệt Web (dự phòng hợp lệ theo D57-148). | Giữ Access chặn toàn bộ hostname cho D57-173 (chưa bật `compose.dev-app-links.yaml`). Chỉ khi cần kiểm chứng App Links trên DEV về sau mới cân nhắc thêm chính sách Access Bypass hẹp chỉ cho đúng đường dẫn `/.well-known/assetlinks.json` **[CẦN XÁC NHẬN]** kèm ngoại lệ `originRequest.access` riêng cho đúng đường dẫn đó và kết hợp `compose.dev-app-links.yaml`; tuyệt đối không bypass `/api/*`. |

## 4. Việc của Product Owner (PO) trên Cloudflare

Thực hiện theo đúng thứ tự dưới đây (xem thêm bản tóm tắt ngắn tại `PO-STEPS.md` trong hồ sơ bàn giao):

1. **Thiết lập Zero Trust Free:** Kích hoạt Cloudflare Zero Trust gói Free (0 USD, tối đa 50 người dùng) và ghi lại `teamName`.
2. **Tạo Cloudflare Access TRƯỚC KHI gắn hostname vào Tunnel (bắt buộc theo D57-172):**
   - Tạo ứng dụng Self-hosted Access cho tên miền phụ DEV `<dev-hostname>` (ví dụ `dev.example.invalid`; không ghi tên miền thật vào repo).
   - Chỉ thêm chính sách **Allow** cho danh sách email nội bộ được PO phê duyệt (không thêm quy tắc mở công khai hay bypass toàn cục).
   - Lưu lại **Application Audience (`AUD`) Tag** của ứng dụng Access.
   - Chạy kiểm tra chính sách trên bảng điều khiển (Policy Tester) để xác nhận email ngoài danh sách bị từ chối.
3. **Tạo Cloudflare Tunnel (chưa gắn Public Hostname ngay):**
   - Tạo Tunnel mới đặt tên riêng cho DEV (ví dụ `tronee-dev`), bật MFA cho tài khoản quản trị Cloudflare và giới hạn chặt quyền sửa Tunnel.
   - Sao chép **Tunnel Token** một lần và bàn giao trực tiếp qua kênh bảo mật cho quản trị viên VPS ghi vào tệp root quản lý; không dán vào Git, PR, `edge.env` hay nhật ký.
4. **Thiết lập Cloudflare R2 (D57-170):**
   - Hoàn tất bước đăng ký gói R2 (checkout) trước khi tạo token.
   - Tạo **2 bucket riêng biệt** (chỉ chứa tệp giả trên DEV):
     - **Bucket ảnh công khai** (`<public-bucket>`): gắn **Custom Domain nằm cùng zone Cloudflare** với tài khoản R2 để làm `ObjectStorage__Public__BaseUrl`. **Lưu ý quan trọng:** Custom Domain của bucket ảnh **không đặt sau Cloudflare Access** vì thẻ `<img>` trên trình duyệt không tự gửi phiên xác thực Access; do đó bucket này chỉ được chứa ảnh giả (D57-170).
     - **Bucket giấy tờ riêng tư** (`<private-bucket>`): **giữ đóng hoàn toàn** (không bật public access, không gắn Custom Domain, không bật `r2.dev`), và cấu hình **Lifecycle rule tự xoá đối tượng có tiền tố `staged/` sau 2 ngày**. Không đặt rule xoá cho tiền tố `evidence/` hay toàn bucket.
   - **API Token R2 trên DEV:** Chấp nhận điền **cùng một cặp** `AccessKeyId` / `SecretAccessKey` cho cả `ObjectStorage__Public__*` và `ObjectStorage__Private__*` trên môi trường DEV theo cấu hình PO đã chuẩn bị; **môi trường Production bắt buộc phải tách thành hai token riêng biệt** (mỗi token chỉ có quyền trên đúng 1 bucket).
   - Ghi lại endpoint S3 R2: `https://<r2-account-id>.r2.cloudflarestorage.com`.
   - **Theo dõi mức dùng R2:** Vì hạn mức miễn phí là 10 GB-month, 1 triệu Class A, 10 triệu Class B mỗi tháng và không có trần chi tiêu cứng trên trang giá, PO bật thông báo Usage/Billing trên Cloudflare (nếu tài khoản hỗ trợ) và kiểm tra bảng R2 Metrics mỗi tuần trong đợt D57-173, đồng thời dọn tệp giả sau mỗi đợt thử nghiệm.
5. **Chỉ gắn Public Hostname sau khi quản trị viên xác nhận `tronee-dev-apps` nội bộ đạt và `tronee-dev-tunnel` đã chạy:**
   - Gắn `<dev-hostname>` vào Tunnel trỏ tới `http://web:8080` (tuyệt đối không trỏ tới `api`, địa chỉ host hay `169.254.169.254`).
   - Nếu bật trang xem thư Mailpit (`compose.dev-mail-viewer.yaml`), gắn thêm Public Hostname `<mail-dev-hostname>` trỏ tới `http://mail-viewer:8080` (đích cố định `mailpit:8025` chỉ-đọc).
   - **Bắt buộc bật lớp chặn thứ hai (Protect with Access) cho CẢ HAI hostname** (`<dev-hostname>` và `<mail-dev-hostname>`): mở **Additional application settings -> Access -> Protect with Access**, bật `required: true`, điền đúng `teamName` và `AUD` tag tương ứng của từng ứng dụng Access.
   - **Cảnh báo bảo mật trang xem thư DEV:** Bất kỳ ai được phép truy cập `<mail-dev-hostname>` đều có thể đọc **toàn bộ email và mọi link xác minh tài khoản trên DEV**. Danh sách Allow của ứng dụng Access cho `<mail-dev-hostname>` phải giới hạn chặt (chỉ PO và người thử DEV được duyệt), và DEV chỉ dùng tài khoản/dữ liệu giả.
   - Kiểm tra ngay trên trình duyệt ẩn danh cho cả hai hostname (người lạ bị chặn bởi Cloudflare Access) trước khi chia sẻ đường dẫn cho nhóm nội bộ.

## 5. Việc của quản trị viên trên VPS `tronee-dev`

### 5.1. Kiểm tra trước khi thay đổi và tạo `/etc/tronee-apps/development/edge.env` (ngoài khoá triển khai)

1. **Chọn dải subnet IPAM không trùng lặp (chưa có dải nào được duyệt sẵn trong repo):** Mọi dải mạng và IP tĩnh trong `compose.dev-cloudflare.yaml` và `compose.dev-tunnel.yaml` đều là biến môi trường bắt buộc (`:?`); thiếu bất kỳ biến nào, `docker compose` sẽ dừng. Trước khi chọn giá trị, quản trị viên bắt buộc kiểm tra đối chiếu với toàn bộ **mạng Docker hiện có**, **bảng định tuyến của máy chủ (`ip route`)** và **dải CIDR của mạng VPC GCP** để bảo đảm không chồng lấn:

   ```bash
   docker network inspect $(docker network ls -q) --format '{{.Name}} {{range .IPAM.Config}}{{.Subnet}}{{end}}'
   ip route
   # Đối chiếu thêm dải subnet của VPC trên GCP Console/CLI (không trùng với mạng nội bộ VPS và các cầu Docker)
   ```

   Trình kiểm tra `validate_dev_cloudflare.py` cần Python 3 và PyYAML trên máy chủ (`python3 -c 'import yaml'`; thiếu thì cài gói `python3-yaml`).

   Ví dụ minh hoạ cấu trúc biến (**chỉ là ví dụ minh hoạ, chưa phải giá trị đã duyệt**): `TRONEE_DEV_APP_SUBNET` dùng một dải `/28` RFC1918 (ví dụ `172.30.20.0/28`, chọn `TRONEE_DEV_WEB_IP` là `.10`), và `TRONEE_DEV_CLOUDFLARE_INGRESS_SUBNET` dùng một dải `/28` khác không chồng lấn (ví dụ `172.30.21.0/28`, chọn `TRONEE_DEV_CLOUDFLARED_IP` là `.10`). Bốn dải còn lại, ví dụ: ingress trang xem thư `172.30.22.0/28`, đường ra R2 `172.30.23.0/28`, đường ra tunnel `172.30.24.0/28`, mạng nội bộ từ API tới `r2-egress` `172.30.25.0/28`. Cả sáu không được trùng nhau hay trùng dải đang có. Docker cấp địa chỉ động từ đầu dải; nếu `up` báo địa chỉ cố định đã bị dùng, dừng tunnel rồi `down` và `up` lại theo mục 5.3. Tránh chọn địa chỉ `.0` (network), `.1` (gateway Docker) và địa chỉ broadcast.

2. **Lưu các biến không nhạy cảm của overlay vào tệp root quản lý `/etc/tronee-apps/development/edge.env` (mode `0600`, `root:root`):** Tệp này **chỉ** chứa tham số hạ tầng không bí mật (gồm cả biến tên miền `TRONEE_DEV_HOSTNAME`, tuyệt đối không ghi Tunnel token, khoá R2 hay mật khẩu DB/Redis vào đây). Hai image `cloudflared` và `r2-egress` đã ghim digest sẵn trong Compose nên không cần biến image trong `edge.env`:

   ```dotenv
   # /etc/tronee-apps/development/edge.env (root:root, mode 0600, không chứa bí mật)
   # Thay mọi giá trị <...> bằng giá trị đã duyệt cho tronee-dev (không dùng tên miền thật trong repo).
   TRONEE_DEV_HOSTNAME=<dev-hostname>
   # Tuỳ chọn: chỉ điền nếu bật trang xem thư chỉ-đọc (compose.dev-mail-viewer.yaml)
   # TRONEE_DEV_MAIL_HOSTNAME=<mail-dev-hostname>
   TRONEE_DEV_APP_SUBNET=<approved-app-subnet-cidr>
   TRONEE_DEV_WEB_IP=<approved-web-fixed-ip>
   TRONEE_DEV_CLOUDFLARE_INGRESS_SUBNET=<approved-cloudflare-ingress-subnet-cidr>
   TRONEE_DEV_CLOUDFLARED_IP=<approved-cloudflared-fixed-ip>
   TRONEE_DEV_MAIL_INGRESS_SUBNET=<approved-mail-ingress-subnet-cidr>
   TRONEE_DEV_R2_API_SUBNET=<approved-api-to-r2-egress-subnet-cidr>
   TRONEE_DEV_R2_EGRESS_SUBNET=<approved-r2-egress-subnet-cidr>
   TRONEE_DEV_TUNNEL_EGRESS_SUBNET=<approved-tunnel-egress-subnet-cidr>
   TRONEE_R2_ENDPOINT_HOST=<r2-account-id>.r2.cloudflarestorage.com
   TRONEE_CLOUDFLARED_TOKEN_FILE=<cloudflared-token-file-path>
   TRONEE_DEV_INGRESS_CONFIG_DIR=<trusted-ingress-dir-path>
   TRONEE_DEV_R2_EGRESS_ALLOWLIST_FILE=<r2-allowlist-file-path>
   TRONEE_DEV_KEYRING_DIR=<api-keyring-dir-path>
   ```

   Đường dẫn chuẩn trên máy DEV cho bốn mục cuối: `/etc/tronee-apps/development/cloudflared/tunnel.token`, `/etc/tronee-apps/development/trusted-ingress`, `/etc/tronee-apps/development/r2-egress-allowlist.conf` và `/etc/tronee-apps/development/keyring`. Tạo tệp với `install -o root -g root -m 0600 /dev/null /etc/tronee-apps/development/edge.env` trước khi ghi nội dung.

3. Kéo trước 2 image đã ghim digest trong Compose (`r2-egress` và `cloudflared`):

   ```bash
   (
       set +x
       set -euo pipefail
       set -a
       . /etc/tronee-apps/development/edge.env
       set +a
       docker compose -p tronee-dev-tunnel -f infra/app/compose.dev-tunnel.yaml pull cloudflared
       docker pull docker.io/library/nginx:stable-alpine@sha256:e34b30a4e3653605a212b827a52133b54fb40b187547e5899ecd5f0cbe5f9e90
   )
   ```

4. Tạo các tệp cấu hình do root quản lý bên ngoài repo (tắt `set -x`, `umask 077` trước khi ghi token). Đường dẫn tải tệp `/api/files/uploads/` (chỉ `POST`, giới hạn `11m`, bật `proxy_request_buffering on`, `proxy_read_timeout 75s`, `client_body_timeout 60s`) đã cấu hình cố định trong [`infra/app/nginx.conf`](../../infra/app/nginx.conf), còn overlay gắn thêm tmpfs 128 MB riêng tại `/var/cache/nginx` (qua [`infra/app/dev-upload-temp.conf`](../../infra/app/dev-upload-temp.conf)) đủ chứa tối đa 8 lượt tải 11 MB đồng thời (88 MB + dự phòng 40 MB) trên container `read_only: true` mà không chạm vào `/tmp` (64 MB):

   ```bash
   (
       set +x
       set -euo pipefail
       set -a
       . /etc/tronee-apps/development/edge.env
       set +a

       # Thư mục và tệp token cho cloudflared (chỉ root ghi, UID 65532 đọc được, orca không đọc được)
       install -d -o root -g 65532 -m 0750 "$(dirname "$TRONEE_CLOUDFLARED_TOKEN_FILE")"
       # Ghi token một lần từ stdin (không đặt trên dòng lệnh hay lịch sử shell):
       umask 077
       install -o root -g 65532 -m 0440 /dev/null "$TRONEE_CLOUDFLARED_TOKEN_FILE"
       cat > "$TRONEE_CLOUDFLARED_TOKEN_FILE"
       # (dán token, nhấn Enter rồi Ctrl-D; xác nhận chỉ chứa 1 dòng không có khoảng trắng thừa)

       # Thư mục mảnh trusted-ingress cho Web (user nginx UID 101 đọc chỉ-đọc)
       install -d -o root -g 101 -m 0750 "$TRONEE_DEV_INGRESS_CONFIG_DIR"
       python3 infra/delivery/validate_dev_cloudflare.py render-trusted-ingress \
         "$TRONEE_DEV_CLOUDFLARED_IP" \
         > "$TRONEE_DEV_INGRESS_CONFIG_DIR/cloudflared.conf"
       chown root:101 "$TRONEE_DEV_INGRESS_CONFIG_DIR/cloudflared.conf"
       chmod 0440 "$TRONEE_DEV_INGRESS_CONFIG_DIR/cloudflared.conf"

       # Allowlist SNI duy nhất cho r2-egress
       python3 infra/delivery/validate_dev_cloudflare.py render-r2-allowlist \
         "$TRONEE_R2_ENDPOINT_HOST" \
         > "$TRONEE_DEV_R2_EGRESS_ALLOWLIST_FILE"
       chown root:101 "$TRONEE_DEV_R2_EGRESS_ALLOWLIST_FILE"
       chmod 0440 "$TRONEE_DEV_R2_EGRESS_ALLOWLIST_FILE"

       # Thư mục lưu Data Protection key ring ghi được và bền cho container API (read_only: true).
       # Đặt approved_manifest và revision của bản phát hành mới trước khi chạy, rồi kiểm chính xác APP_UID (dự kiến 1654):
       api_image=$(python3 infra/delivery/release.py select "$approved_manifest" "$revision" | jq -er '.images.api')
       api_uid=$(docker image inspect --format '{{.Config.User}}' "$api_image")
       printf 'Observed API image user/UID: %s\n' "$api_uid"
       case "$api_uid" in
         ''|*[!0-9]*)
           printf 'API image Config.User (%s) is not numeric; inspect UID before chown.\n' "$api_uid" >&2
           exit 1
           ;;
       esac
       install -d -o "$api_uid" -g "$api_uid" -m 0700 "$TRONEE_DEV_KEYRING_DIR"
   )
   ```

   > [!IMPORTANT]
   > **Sao lưu key ring cùng cơ sở dữ liệu:** Thư mục `TRONEE_DEV_KEYRING_DIR` (gắn vào `/run/tronee/keyring` trên `api`) chứa khoá ASP.NET Core Data Protection dùng để mã hoá token email xác minh chờ gửi và bí mật Admin MFA. **Mất thư mục key ring sẽ khiến các email chờ gửi và MFA không giải mã được.** Luôn sao lưu và khôi phục thư mục này đồng bộ với bản sao lưu PostgreSQL (`docs/runbooks/recovery.md`). Mount này hoàn toàn tách biệt với `/run/tronee/dev-ca.crt` nên `infra/delivery/verify-running.sh` tiếp tục đạt bình thường.

5. Kiểm tra cấu hình Nginx của `r2-egress` bằng container dùng một lần trước khi áp dụng:

   ```bash
   (
       set +x
       set -euo pipefail
       set -a
       . /etc/tronee-apps/development/edge.env
       set +a
       docker run --rm --read-only --user 101:101 \
         --tmpfs /tmp:rw,nosuid,nodev,noexec,size=16m \
         --sysctl net.ipv4.ip_unprivileged_port_start=443 \
         --mount type=bind,src="$PWD/infra/app/r2-egress.nginx.conf",dst=/etc/nginx/nginx.conf,readonly \
         --mount type=bind,src="$TRONEE_DEV_R2_EGRESS_ALLOWLIST_FILE",dst=/run/tronee/r2-egress/allowlist.conf,readonly \
         docker.io/library/nginx:stable-alpine@sha256:e34b30a4e3653605a212b827a52133b54fb40b187547e5899ecd5f0cbe5f9e90 \
         nginx -t
   )
   ```

### 5.2. Cập nhật `/etc/tronee-apps/development/api.env`

Giữ quyền `root:root`, mode `0600`, định dạng raw `KEY=value` (không dấu ngoặc shell). Bổ sung hoặc cập nhật đúng các khoá sau (và đảm bảo **KHÔNG** đặt `ASPNETCORE_FORWARDEDHEADERS_ENABLED`). Trên DEV chấp nhận điền cùng cặp khoá R2 cho cả `Public` và `Private` (Production bắt buộc tách 2 khoá riêng):

```dotenv
ForwardedHeaders__KnownProxies__0=<approved-web-fixed-ip>
Identity__KeyRingPath=/run/tronee/keyring
Notifications__WebOrigin=https://<dev-hostname>
ObjectStorage__Endpoint=https://<r2-account-id>.r2.cloudflarestorage.com
ObjectStorage__Public__Bucket=<public-bucket-name>
ObjectStorage__Public__AccessKeyId=<dev-r2-access-key-id>
ObjectStorage__Public__SecretAccessKey=<dev-r2-secret-access-key>
ObjectStorage__Public__BaseUrl=https://<public-media-custom-domain>
ObjectStorage__Private__Bucket=<private-bucket-name>
ObjectStorage__Private__AccessKeyId=<dev-r2-access-key-id>
ObjectStorage__Private__SecretAccessKey=<dev-r2-secret-access-key>
Email__Mode=Smtp
Email__From=no-reply@<dev-hostname>
Smtp__Host=mailpit
Smtp__Port=1025
Smtp__Security=None
Kyc__Mode=Simulated
```

**Gửi thư vào Mailpit:** năm biến `Email__*` và `Smtp__*` ở trên bật gửi thư xác minh và thông báo. Khi cập nhật theo đợt, `dev-update.py configure --email-from <địa-chỉ>` ghi đúng năm biến này ([đợt 2](dev-update.md#4-đợt-2)).

- `Email__Mode` chỉ nhận `Smtp`. Bỏ hẳn biến này thì thư nằm chờ trong hàng đợi. Giá trị khác, kể cả chuỗi rỗng, làm API dừng khi khởi động.
- `Email__From` là một địa chỉ email ASCII, không kèm tên hiển thị.
- `Smtp__Security=None` chỉ dùng cho Mailpit trên `tronee-dev_private`; không đặt `Smtp__Username` và `Smtp__Password`.
- Link trong thư lấy từ `Notifications__WebOrigin`. Thiếu biến bắt buộc thì API dừng khi khởi động và lỗi ghi tên biến thiếu.
- Cách xem thư ở mục 6.4. Quy định chung cho mọi môi trường ở [deployment.md](deployment.md).

`Kyc__Mode` bật KYC mô phỏng, dùng từ đợt 3; cách bật và tắt ở [mục 8 của dev-update.md](dev-update.md#8-bật-và-tắt-kyc-mô-phỏng).

API chỉ bật Identity khi có `Identity__SigningKey`; khi đó `Identity__KeyRingPath` ở trên là bắt buộc. Tạo khoá ký ngay trên máy chủ, ghi thẳng vào `api.env`, không in ra màn hình.

**Lưu ý quan trọng về `SSL_CERT_FILE` và TLS công cộng cho R2:** Hiện tại DEV đặt `SSL_CERT_FILE=/run/tronee/dev-ca.crt` và `Root Certificate=/run/tronee/dev-ca.crt` để `api` tin CA nội bộ cho Redis TLS và PostgreSQL `SSL Mode=VerifyFull`. Khi `api` kết nối HTTPS tới Cloudflare R2 (dùng chứng chỉ CA công cộng), nếu .NET/OpenSSL báo lỗi chuỗi chứng chỉ công cộng vì `SSL_CERT_FILE` chỉ chứa `dev-ca.crt`, quản trị viên xử lý theo một trong hai cách (tuyệt đối không tắt xác minh TLS và luôn giữ nguyên mount `/run/tronee/dev-ca.crt` để `verify-running.sh` tiếp tục đạt):

- Cách ưu tiên: bổ sung `SSL_CERT_DIR=/etc/ssl/certs` vào `api.env` và kiểm chứng cả Redis TLS, PostgreSQL `VerifyFull` lẫn HTTPS tới R2 đều thành công.
- Cách thay thế nếu OpenSSL/.NET vẫn cần một tệp bundle duy nhất: tạo tệp root-owned ghép `/etc/ssl/certs/ca-certificates.crt` (từ image API) + `/etc/tronee-apps/development/dev-ca.crt`, mount chỉ-đọc vào `/run/tronee/ca-bundle.crt`, đặt `SSL_CERT_FILE=/run/tronee/ca-bundle.crt`, đồng thời giữ nguyên mount `/run/tronee/dev-ca.crt` và `Root Certificate=/run/tronee/dev-ca.crt` cho PostgreSQL.

Chạy kiểm tra tĩnh toàn bộ tệp Compose, Nginx, `edge.env` (bảo đảm không chứa bí mật) và `api.env` trước khi vào khoá triển khai:

```bash
python3 infra/delivery/validate_dev_cloudflare.py check-all \
  --app-dir infra/app \
  --edge-env /etc/tronee-apps/development/edge.env \
  --api-env /etc/tronee-apps/development/api.env
```

Trước lần bật overlay đầu tiên, chạy thêm lượt đối chiếu tự động với mọi mạng Docker và tuyến IPv4 của máy (mạng `application` cũ sẽ được tạo lại nên được bỏ qua; dải VPC vẫn phải đối chiếu tay hoặc thêm `--existing-subnet <vpc-cidr>`):

```bash
(
    set -euo pipefail
    subnets=$(
        docker network ls --format '{{.Name}}' |
            grep -vxE 'tronee-dev-apps_application|host|none' |
            xargs docker network inspect --format '{{range .IPAM.Config}}{{println .Subnet}}{{end}}'
        old=$(docker network inspect --format '{{range .IPAM.Config}}{{.Subnet}}{{end}}' tronee-dev-apps_application)
        ip -4 route show | awk -v old="$old" '$1 ~ /\// && $1 != old {print $1}'
    )
    args=()
    while IFS= read -r subnet; do
        case "$subnet" in *.*/*) args+=(--existing-subnet "$subnet") ;; esac
    done <<< "$subnets"
    python3 infra/delivery/validate_dev_cloudflare.py check-all --app-dir infra/app \
        --edge-env /etc/tronee-apps/development/edge.env \
        --api-env /etc/tronee-apps/development/api.env "${args[@]}"
)
```

Khi overlay đã bật, bảng `ip route` đã có tuyến của chính các mạng overlay và lượt đối chiếu sẽ báo trùng; khi đó chỉ dùng lệnh `check-all` thường.

### 5.3. Đổi IPAM mạng `application`, bật `tronee-dev-apps` rồi bật `tronee-dev-tunnel` trong khoá triển khai

Thay đổi IPAM trên `tronee-dev-apps_application` bắt buộc tạo lại cầu mạng `application`, gây gián đoạn ngắn dịch vụ Web/API của DEV. **Bắt buộc thực hiện trong khoá triển khai dùng chung `/run/tronee-dev-bootstrap.lock`**, không đụng tới mạng dữ liệu `tronee-dev_private`, không dùng `--volumes` và không khởi động lại dự án `tronee-dev` (`postgres`, `redis`, `mailpit`). Quy trình này chỉ áp dụng qua đường cập nhật (không chạy `first-dev.py`).

Mạng `application` hiện có dùng dải do Docker tự cấp (`/16`). Docker không đổi được dải của mạng đang có, nên khối 1 gỡ container và mạng của `tronee-dev-apps` rồi tạo lại. DEV ngừng từ lúc `down` tới khi API và Web healthy, dự kiến một đến ba phút (chưa đo trên máy thật). Nếu khối 1 lỗi, quay về theo mục 7.2: Docker tạo lại mạng bằng dải tự cấp, dữ liệu không bị ảnh hưởng.

```bash
flock -n /run/tronee-dev-bootstrap.lock bash -i
```

Trong shell đang giữ khoá, đặt `approved_manifest` và `revision` theo bản phát hành đã duyệt rồi chạy **khối 1** (bật nội bộ `tronee-dev-apps` trước, tạo mạng `tronee-dev_cloudflare_ingress`, chưa bật `tronee-dev-tunnel`):

```bash
(
    set +x
    set -euo pipefail
    set -a
    . /etc/tronee-apps/development/edge.env
    set +a
    release=$(python3 infra/delivery/release.py select "$approved_manifest" "$revision")
    export TRONEE_API_ENV_FILE=/etc/tronee-apps/development/api.env
    TRONEE_API_IMAGE=$(printf '%s' "$release" | jq -er '.images.api')
    TRONEE_WEB_IMAGE=$(printf '%s' "$release" | jq -er '.images.web')
    export TRONEE_API_IMAGE TRONEE_WEB_IMAGE

    dev_apps=(docker compose -p tronee-dev-apps
        -f infra/app/compose.yaml
        -f infra/app/compose.dev.yaml
        -f /etc/tronee-apps/development/apps-tls.yaml
        -f infra/app/compose.dev-cloudflare.yaml)

    # 1. Nếu tunnel đang chạy từ trước, dừng tunnel trước để tách khỏi tronee-dev_cloudflare_ingress
    docker compose -p tronee-dev-tunnel -f infra/app/compose.dev-tunnel.yaml down --remove-orphans

    # 2. Kiểm tra cú pháp compose im lặng (không in bí mật)
    "${dev_apps[@]}" config --quiet

    # 3. Dừng và gỡ riêng container và mạng application của tronee-dev-apps
    #    KHÔNG dùng --volumes, KHÔNG đụng mạng external tronee-dev_private
    "${dev_apps[@]}" down --remove-orphans

    # 4. Xác nhận mạng dữ liệu và dịch vụ Phase 4 vẫn nguyên vẹn
    docker network inspect --format '{{.Name}} internal={{.Internal}}' tronee-dev_private
    docker compose -p tronee-dev ps

    # 5. Bật ứng dụng nội bộ trước (tạo tronee-dev_cloudflare_ingress và đợi healthy)
    "${dev_apps[@]}" up --detach --wait --wait-timeout 120 --no-build --pull never r2-egress api web

    # 6. Xác minh IP cố định của web khớp ForwardedHeaders__KnownProxies__0
    web_ip=$(docker inspect --format '{{(index .NetworkSettings.Networks "tronee-dev-apps_application").IPAddress}}' \
        "$("${dev_apps[@]}" ps -q web)")
    test "$web_ip" = "$TRONEE_DEV_WEB_IP"
    printf 'Web fixed IP verified: %s\n' "$web_ip"

    # 7. Chạy verify-running.sh hiện hành (chạy nguyên trạng khi overlay đang bật)
    bash infra/delivery/verify-running.sh "$approved_manifest" "$revision"
)
```

Chỉ sau khi khối 1 đạt, kiểm tra rào chắn đường ra mục 5.4 (nếu quản trị viên duyệt áp dụng) **và PO xác nhận đã tạo Cloudflare Access chặn người lạ**, quản trị viên mới chạy **khối 2** độc lập dưới đây để bật dự án `tronee-dev-tunnel` (`cloudflared`, tự nạp lại `edge.env`, không phụ thuộc biến của subshell trước):

```bash
(
    set +x
    set -euo pipefail
    set -a
    . /etc/tronee-apps/development/edge.env
    set +a

    dev_tunnel=(docker compose -p tronee-dev-tunnel
        -f infra/app/compose.dev-tunnel.yaml)
    services=(cloudflared)
    # Trang xem thư chỉ bật khi edge.env có TRONEE_DEV_MAIL_HOSTNAME.
    if [ -n "${TRONEE_DEV_MAIL_HOSTNAME:-}" ]; then
        dev_tunnel+=(-f infra/app/compose.dev-mail-viewer.yaml)
        services+=(mail-viewer)
    fi

    "${dev_tunnel[@]}" config --quiet
    "${dev_tunnel[@]}" up --detach --wait --wait-timeout 60 --remove-orphans --no-build --pull never "${services[@]}"
    "${dev_tunnel[@]}" ps
    "${dev_tunnel[@]}" logs --since 2m --tail 50 cloudflared
)
```

Bật hoặc tắt trang xem thư: thêm hoặc bỏ `TRONEE_DEV_MAIL_HOSTNAME` trong `edge.env` rồi chạy lại khối 2 trong khoá triển khai. Khi tắt, PO gỡ Public Hostname `<mail-dev-hostname>` trước. `cloudflared` được tạo lại nên DEV ngắt khoảng vài giây; `tronee-dev-apps` không bị ảnh hưởng. Khi cần tắt gấp riêng trang này, dừng container theo nhãn như mục 7.1 với service `mail-viewer`.

`cloudflared` chạy với `--protocol http2`, chỉ cần TCP 7844. Đo đường ra từ trong mạng của tunnel và xem giao thức đang dùng (log phải ghi `protocol=http2`):

```bash
docker run --rm --network tronee-dev-tunnel_cloudflare_egress --dns 1.1.1.1 \
  docker.io/library/nginx:stable-alpine@sha256:e34b30a4e3653605a212b827a52133b54fb40b187547e5899ecd5f0cbe5f9e90 \
  sh -c 'nc -z -w 5 region1.v2.argotunnel.com 7844 && echo PASS_TCP_7844 || echo FAIL_TCP_7844'
docker logs --since 5m "$(docker ps -q --filter label=com.docker.compose.project=tronee-dev-tunnel \
  --filter label=com.docker.compose.service=cloudflared)" 2>&1 | grep -o 'protocol=[a-z0-9]*' | sort | uniq -c
```

Xác nhận log `cloudflared` ghi nhận kết nối tunnel thành công (`Registered tunnel connection`) và không in token. Sau đó PO mới thực hiện bước 5 ở mục 4 (gắn Public Hostname + bật **Protect with Access**).

> [!NOTE]
> Trong các lần cập nhật phiên bản DEV tiếp theo, khi overlay đang bật (`/etc/tronee-apps/development/edge.env` tồn tại), **mọi lệnh cập nhật và quay lại phiên bản trong [`deployment.md`](deployment.md#development-updates-and-rollback) đều nạp `edge.env` và kèm `-f infra/app/compose.dev-cloudflare.yaml`**, không đụng tới `tronee-dev-tunnel`.

### 5.4. Giảm thiểu rủi ro đường ra của `cloudflared` và `r2-egress` (GCP metadata và dịch vụ máy chủ)

> [!WARNING]
> **[CẦN QUẢN TRỊ VIÊN VPS PHÊ DUYỆT - KHÔNG TỰ ÁP DỤNG]** Các quy tắc tường lửa dưới đây thay đổi chuỗi `DOCKER-USER` và `INPUT` trên host (mức rủi ro L2 theo `policies/security.md`). Quản trị viên VPS phải rà soát, phê duyệt và tự thực thi.

**Rủi ro:** Container `cloudflared` trong `tronee-dev-tunnel` nối vào mạng `cloudflare_egress` (`tronee-cf-eg`) có đường ra Internet và bảng định tuyến của máy chủ. Vì tunnel được quản lý từ xa trên Cloudflare Dashboard, người có quyền sửa tunnel (hoặc tài khoản Dashboard bị chiếm quyền) có thể trỏ một Public Hostname tới **GCP Instance Metadata Server (`169.254.169.254`)** để đọc token OAuth của VM, tới **địa chỉ nội bộ của máy chủ** (các dịch vụ lắng nghe trên host) hoặc tới **máy khác trong mạng VPC**. Tương tự, `r2-egress` nối vào mạng `r2_egress` (`tronee-r2-eg`); dù `r2-egress` chỉ chuyển tiếp đúng SNI R2 qua DNS ngoài, việc chặn metadata và địa chỉ máy chủ trên cả hai cầu egress tạo thêm lớp phòng thủ L3 độc lập. `cloudflared` đã đặt `dns: 1.1.1.1, 1.0.0.1` và `r2-egress` dùng cùng DNS công cộng, vì DNS mặc định của VM GCP cũng nằm ở `169.254.169.254` và sẽ bị quy tắc này chặn.

1. **Bước 1 - Kiểm tra Service Account và Access Scopes của VM GCP (giảm tác động gốc):**

   ```bash
   # Kiểm tra service account và OAuth scopes gắn vào VM tronee-dev (chạy trên máy chủ hoặc từ quản trị GCP)
   curl -s -H "Metadata-Flavor: Google" \
     http://169.254.169.254/computeMetadata/v1/instance/service-accounts/default/email || true
   curl -s -H "Metadata-Flavor: Google" \
     http://169.254.169.254/computeMetadata/v1/instance/service-accounts/default/scopes || true
   ```

   Xác nhận VM `tronee-dev` không gắn quyền rộng (`cloud-platform`, quản trị Storage/Compute/IAM); lý tưởng là không gắn service account hoặc chỉ giữ scope tối thiểu (logging/monitoring), đồng thời tắt metadata legacy (`disable-legacy-endpoints=TRUE`) trên GCP Console.

2. **Bước 2 - Quy tắc `DOCKER-USER` (chặn lưu lượng chuyển tiếp tới metadata và VPC) và `INPUT` (chặn lưu lượng vào dịch vụ nội bộ của máy chủ) cho hai cầu `tronee-cf-eg` và `tronee-r2-eg`:**

   Thay `<host-primary-ip>` bằng IP nội bộ chính của máy chủ (từ `ip -4 addr show`) và `<vpc-cidr>` bằng dải CIDR của mạng VPC GCP. Không đụng tới mạng `tronee-test` hay các quy tắc sẵn có khác:

   ```bash
   # Chỉ áp dụng sau khi quản trị viên phê duyệt và đã tạo hai cầu tronee-cf-eg, tronee-r2-eg
   host_ip='<host-primary-ip>'
   vpc_cidr='<vpc-cidr>'
   rule_comment='tronee-dev-egress-guard'

   for br in tronee-cf-eg tronee-r2-eg; do
     # Cho phép gói phản hồi của kết nối hợp lệ đã thiết lập trước
     iptables -I DOCKER-USER 1 -i "$br" -m conntrack --ctstate ESTABLISHED,RELATED -j RETURN -m comment --comment "$rule_comment"
     # Chặn link-local / GCP metadata (169.254.169.254)
     iptables -I DOCKER-USER 2 -i "$br" -d 169.254.0.0/16 -j DROP -m comment --comment "$rule_comment"
     # Chặn truy cập tới IP máy chủ và các máy khác trong mạng VPC
     iptables -I DOCKER-USER 3 -i "$br" -d "${host_ip}/32" -j DROP -m comment --comment "$rule_comment"
     iptables -I DOCKER-USER 4 -i "$br" -d "$vpc_cidr" -j DROP -m comment --comment "$rule_comment"
     # Chặn mạng quản trị riêng (Tailscale và dải CGNAT) nếu máy chủ đang tham gia
     iptables -I DOCKER-USER 5 -i "$br" -d 100.64.0.0/10 -j DROP -m comment --comment "$rule_comment"

     # Chặn container trên cầu egress tự mở kết nối vào cổng nội bộ của chính máy chủ (đi qua chuỗi INPUT)
     iptables -I INPUT 1 -i "$br" -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT -m comment --comment "$rule_comment"
     iptables -I INPUT 2 -i "$br" -j DROP -m comment --comment "$rule_comment"
   done
   ```

   *(Ghi chú: quy tắc `iptables` nạp trực tiếp chỉ tồn tại tới lần khởi động lại tiếp theo trừ khi quản trị viên lưu bằng cơ chế tường lửa bền vững đã duyệt trên VPS.)*

3. **Bước 3 - Lệnh kiểm tra sau khi áp dụng:**

   ```bash
   # Xem lại các quy tắc đã gắn nhãn tronee-dev-egress-guard
   iptables -S DOCKER-USER | grep 'tronee-dev-egress-guard'
   iptables -S INPUT | grep 'tronee-dev-egress-guard'

   # Kiểm tra chặn âm tính từ container tạm trên hai mạng egress (phải thất bại / timeout)
   host_ip='<host-primary-ip>'
   nginx_img='docker.io/library/nginx:stable-alpine@sha256:e34b30a4e3653605a212b827a52133b54fb40b187547e5899ecd5f0cbe5f9e90'
   docker run --rm --network tronee-dev-tunnel_cloudflare_egress "$nginx_img" \
     sh -c 'nc -z -w 3 169.254.169.254 80 && echo FAIL_METADATA_REACHABLE || echo PASS_METADATA_BLOCKED'
   docker run --rm --network tronee-dev-tunnel_cloudflare_egress "$nginx_img" \
     sh -c "nc -z -w 3 $host_ip 22 && echo FAIL_HOST_REACHABLE || echo PASS_HOST_BLOCKED"
   docker run --rm --network tronee-dev-apps_r2_egress "$nginx_img" \
     sh -c 'nc -z -w 3 169.254.169.254 80 && echo FAIL_METADATA_REACHABLE || echo PASS_METADATA_BLOCKED'

   # Kiểm tra dương tính: hai mạng vẫn ra được 443 công cộng
   for net in tronee-dev-tunnel_cloudflare_egress tronee-dev-apps_r2_egress; do
     docker run --rm --network "$net" "$nginx_img" \
       sh -c 'nc -z -w 5 1.1.1.1 443 && echo PASS_EGRESS || echo FAIL_EGRESS'
   done
   ```

4. **Bước 4 - Lệnh gỡ quy tắc (hoàn tác tường lửa):**

   ```bash
   host_ip='<host-primary-ip>'
   vpc_cidr='<vpc-cidr>'
   rule_comment='tronee-dev-egress-guard'

   for br in tronee-cf-eg tronee-r2-eg; do
     iptables -D DOCKER-USER -i "$br" -d 100.64.0.0/10 -j DROP -m comment --comment "$rule_comment" || true
     iptables -D DOCKER-USER -i "$br" -d "$vpc_cidr" -j DROP -m comment --comment "$rule_comment" || true
     iptables -D DOCKER-USER -i "$br" -d "${host_ip}/32" -j DROP -m comment --comment "$rule_comment" || true
     iptables -D DOCKER-USER -i "$br" -d 169.254.0.0/16 -j DROP -m comment --comment "$rule_comment" || true
     iptables -D DOCKER-USER -i "$br" -m conntrack --ctstate ESTABLISHED,RELATED -j RETURN -m comment --comment "$rule_comment" || true
     iptables -D INPUT -i "$br" -j DROP -m comment --comment "$rule_comment" || true
     iptables -D INPUT -i "$br" -m conntrack --ctstate ESTABLISHED,RELATED -j ACCEPT -m comment --comment "$rule_comment" || true
   done
   iptables -S DOCKER-USER | grep 'tronee-dev-egress-guard' || echo 'All DOCKER-USER rules removed.'
   iptables -S INPUT | grep 'tronee-dev-egress-guard' || echo 'All INPUT rules removed.'
   ```

### 5.5. Danh sách mọi vị trí cần cập nhật khi đổi tên miền phụ DEV (`TRONEE_DEV_HOSTNAME`)

Tên miền phụ DEV không ghi cứng trong Compose, Nginx hay script. Khi cần đổi tên miền DEV sang giá trị mới `<new-dev-hostname>`, PO và quản trị viên cập nhật theo đúng thứ tự sau:

1. **Cloudflare Access (PO - làm trước):** Cập nhật hostname trên ứng dụng Self-hosted Access sang `<new-dev-hostname>` và kiểm lại chính sách chặn người lạ.
2. **Cloudflare Tunnel Public Hostname (PO):** Cập nhật Public Hostname sang `<new-dev-hostname>` trỏ về `http://web:8080`, giữ nguyên **Protect with Access** (`teamName`, `AUD` tag).
3. **Địa chỉ ảnh công khai R2 (PO + Admin, nếu đổi cùng tên miền):** Gắn Custom Domain mới cho bucket ảnh công khai trên cùng zone Cloudflare (không đặt sau Access) và cập nhật `ObjectStorage__Public__BaseUrl=https://<new-media-hostname>` trong `/etc/tronee-apps/development/api.env`.
4. **`/etc/tronee-apps/development/edge.env` (Admin):** Cập nhật `TRONEE_DEV_HOSTNAME=<new-dev-hostname>`.
5. **`/etc/tronee-apps/development/api.env` (Admin):** Cập nhật `Notifications__WebOrigin=https://<new-dev-hostname>`, rồi chạy lại `validate_dev_cloudflare.py check-all` và cập nhật `api` trong khoá triển khai.
6. **Trang xem thư (nếu đổi):** đổi Access và Public Hostname của trang này, rồi cập nhật `TRONEE_DEV_MAIL_HOSTNAME` trong `edge.env`.
7. **(Chỉ khi có bật Android App Links về sau):** Cập nhật `hosts/dev.conf` của `compose.dev-app-links.yaml` và cấu hình origin Mobile tương ứng.

## 6. Danh sách lệnh kiểm tra sau khi bật

### 6.1. Kiểm tra cô lập mạng trên VPS (quản trị viên)

```bash
# Không có container nào trong tronee-dev-apps hay tronee-dev-tunnel mở cổng host
docker compose -p tronee-dev-apps ps --format json | jq -r '.Name + " ports=" + (.Publishers | tostring)'
docker compose -p tronee-dev-tunnel ps --format json | jq -r '.Name + " ports=" + (.Publishers | tostring)'

# Kiểm tra cloudflared có đúng IP cố định trên tronee-dev_cloudflare_ingress và KHÔNG thuộc application/data
docker inspect --format '{{range $k, $v := .NetworkSettings.Networks}}{{$k}}={{$v.IPAddress}} {{end}}' \
  "$(docker compose -p tronee-dev-tunnel ps -q cloudflared)"

# Kiểm tra api chỉ thuộc các mạng internal (application, tronee-dev_private, r2_api)
docker inspect --format '{{range $k, $v := .NetworkSettings.Networks}}{{$k}}={{$v.IPAddress}} {{end}}' \
  "$(docker compose -p tronee-dev-apps ps -q api)"

# Kiểm tra postgres và redis chỉ thuộc tronee-dev_private (không có đường ra)
for svc in postgres redis mailpit; do
  docker inspect --format '{{.Name}}: {{range $k, $v := .NetworkSettings.Networks}}{{$k}} {{end}}' \
    "$(docker compose -p tronee-dev ps -q "$svc")"
done

# Kiểm tra không có token nào rò rỉ trong command hoặc biến môi trường của cloudflared
docker inspect --format '{{json .Config.Cmd}} {{json .Config.Env}}' \
  "$(docker compose -p tronee-dev-tunnel ps -q cloudflared)"
```

### 6.2. Kiểm tra đường ra R2 và chặn Internet chung

- Từ `api` (hoặc container tạm gắn cùng `r2_api` do quản trị viên kiểm tra):
  - Phân giải DNS `<r2-account-id>.r2.cloudflarestorage.com` trả về IP nội bộ của `r2-egress` trên `r2_api`.
  - Kết nối TLS tới `https://<r2-account-id>.r2.cloudflarestorage.com` thành công về mặt TLS handshake và kiểm chứng chứng chỉ công cộng (HTTP 400/403 từ R2 nếu không ký SigV4 vẫn chứng minh đã tới đúng R2 qua TLS đầu cuối).
  - Kết nối tới tên miền bất kỳ khác (ví dụ `https://example.com` hoặc nối trực tiếp `r2-egress:443` với SNI `example.com`) bị đóng kết nối ngay, log `r2-egress` ghi `status=502 sni="example.com"` và không có lưu lượng ra ngoài.
  - Kết nối tới IP công cộng trực tiếp từ `api` (ví dụ `1.1.1.1:443`) thất bại ngay (`Network is unreachable`).

### 6.3. Kiểm tra Cloudflare Access, IP thật, cookie `Secure`, hạn mức và giới hạn body

1. **Cloudflare Access (người lạ bị chặn):** Mở trình duyệt ẩn danh truy cập `https://<dev-hostname>/` và `https://<dev-hostname>/health/live`; phải bị chuyển hướng sang màn hình đăng nhập Cloudflare Access (không trả về nội dung ứng dụng). Thử email không thuộc danh sách Allow -> bị từ chối.
2. **Cookie `Secure` và `https` scheme:** Sau khi đăng nhập Access bằng email được phép, đăng nhập tài khoản thử nghiệm Tronee; kiểm tra phản hồi `POST /api/auth/login` có `Set-Cookie: __Host-tronee-refresh=...; HttpOnly; Secure; SameSite=Strict; Path=/` và `POST /api/auth/refresh` hoạt động bình thường.
3. **Chống giả header và hạn mức riêng theo IP thật:**
   - Gửi yêu cầu từ client A có giả thêm header `X-Forwarded-For: 203.0.113.99` và `CF-Connecting-IP: 203.0.113.99` -> vượt 40 yêu cầu ghi Identity/phút vẫn bị giới hạn `429` theo IP thật của client A (Cloudflare ghi đè `CF-Connecting-IP`, Nginx ghi đè `X-Forwarded-For` và `Forwarded`).
   - Cùng thời điểm đó, gửi yêu cầu từ client B (IP mạng công cộng khác, ví dụ 4G) -> vẫn được phục vụ bình thường với hạn mức 40 yêu cầu/phút riêng.
   - Kiểm tra kết nối trực tiếp vào `web` từ mạng nội bộ (không phải IP `cloudflared`) kèm header giả `CF-Connecting-IP` và `X-Forwarded-Proto: https` -> Nginx bỏ qua hoàn toàn (đã kiểm tự động ở `scripts/ci/web-nginx-smoke.py`).
4. **Giới hạn body 11 MB chỉ cho đường tải tệp `POST /api/files/uploads/` và kiểm tmpfs:**
   - Gửi POST > 1 MB (ví dụ 1,5 MB) vào một đường `/api/*` thường (không thuộc `/api/files/uploads/`) -> nhận HTTP `413`.
   - Gửi phương thức không phải POST (ví dụ `GET /api/files/uploads/test`) -> Nginx từ chối (`403`).
   - Gửi tệp giả <= 11 MB (ví dụ 2 MB và đúng 10 MB) vào `POST /api/files/uploads/...` -> qua được Nginx tới API (đệm qua tmpfs 128 MB tại `/var/cache/nginx/client_uploads`).
   - Gửi tệp giả > 11 MB (ví dụ 11,5 MB) vào `POST /api/files/uploads/...` -> Nginx chặn trả HTTP `413`.
   - Kiểm tra tmpfs trên container `web` đang chạy (`docker exec ... df -h /tmp /var/cache/nginx`) xác nhận `/var/cache/nginx` có dung lượng 128 MB, đủ cho 8 lượt tải 11 MB đồng thời khi container chạy `read_only: true`.

### 6.4. Kiểm tra trang xem thư (khi bật)

Chạy từ container `mail-viewer`, không cần đi qua Cloudflare:

```bash
cid=$(docker ps -q \
  --filter label=com.docker.compose.project=tronee-dev-tunnel \
  --filter label=com.docker.compose.service=mail-viewer)
docker exec "$cid" wget -q -O /dev/null http://127.0.0.1:8080/ && echo PASS_READ
for path in /api/v1/send /proxy /api/v1/message/latest/link-check; do
  docker exec "$cid" wget -S -q -O /dev/null "http://127.0.0.1:8080$path" 2>&1 | grep -q ' 403 ' \
    && echo "PASS_BLOCKED $path" || echo "FAIL $path"
done
docker exec "$cid" wget -S -q -O /dev/null --post-data '' http://127.0.0.1:8080/api/v1/messages 2>&1 |
  grep -q ' 403 ' && echo PASS_BLOCKED_POST || echo FAIL_POST
```

Trên trình duyệt đã qua Access: hộp thư hiện thư mới mà không cần tải lại. Mở một thư sẽ đánh dấu đã đọc; đó là hành vi của Mailpit khi đọc bằng `GET`. **[CẦN XÁC NHẬN TRÊN MÁY DEV]** Danh sách đường API lấy theo hiểu biết về Mailpit, chưa đối chiếu với đúng digest đang chạy.

## 7. Tắt khẩn cấp và quay lại (Rollback)

### 7.1. Ngắt truy cập từ Internet ngay lập tức (không cần biến môi trường, không đụng `tronee-dev-apps`)

Lệnh dưới đây dừng trực tiếp container `cloudflared` trong dự án `tronee-dev-tunnel` theo nhãn Docker Compose nên chạy được ngay trong mọi shell quản trị mới mà **không cần nạp `edge.env` hay tệp Compose nào** (PO đồng thời có thể gỡ Public Hostname trên Cloudflare Dashboard):

```bash
cid=$(docker ps -q \
  --filter label=com.docker.compose.project=tronee-dev-tunnel \
  --filter label=com.docker.compose.service=cloudflared)
if [ -n "$cid" ]; then
  docker stop --time 30 $cid
  docker inspect --format '{{.Name}} {{.State.Status}}' $cid
else
  printf 'No running cloudflared container found in tronee-dev-tunnel.\n'
fi
```

Thao tác này ngắt ngay mọi lưu lượng từ Cloudflare vào DEV mà **không hề chạm tới `tronee-dev-apps`** (`api`, `web`, `r2-egress`) hay dữ liệu.

### 7.2. Quay lại hoàn toàn cấu hình DEV trước overlay

> [!WARNING]
> Chỉ gỡ overlay khi cùng lúc quay về bản phát hành trước Identity. Từ khi `api.env` có `Identity__SigningKey`, API bắt buộc cần thư mục key ring do overlay gắn; chạy bản đó với ba tệp gốc thì API không ghi được khoá. Nếu chỉ muốn ngắt truy cập từ Internet, dùng mục 7.1 và giữ nguyên overlay.

Thực hiện trong `flock -n /run/tronee-dev-bootstrap.lock bash -i`:

1. PO gỡ Public Hostname trên Cloudflare Dashboard (giữ hoặc vô hiệu hoá ứng dụng Access; không xoá Access trước khi gỡ route).
2. Nạp `/etc/tronee-apps/development/edge.env` và manifest đang chạy, **gỡ `tronee-dev-tunnel` trước**, sau đó mới gỡ `tronee-dev-apps` (`down --remove-orphans`, **tuyệt đối không dùng `--volumes`**):

   ```bash
   (
       set +x
       set -euo pipefail
       set -a
       . /etc/tronee-apps/development/edge.env
       set +a
       release=$(python3 infra/delivery/release.py select "$approved_manifest" "$revision")
       export TRONEE_API_ENV_FILE=/etc/tronee-apps/development/api.env
       TRONEE_API_IMAGE=$(printf '%s' "$release" | jq -er '.images.api')
       TRONEE_WEB_IMAGE=$(printf '%s' "$release" | jq -er '.images.web')
       export TRONEE_API_IMAGE TRONEE_WEB_IMAGE

       # 1. Gỡ dự án tunnel (gồm cả mail-viewer nếu đang bật) trước để giải phóng mạng tronee-dev_cloudflare_ingress
       docker compose -p tronee-dev-tunnel \
         -f infra/app/compose.dev-tunnel.yaml \
         -f infra/app/compose.dev-mail-viewer.yaml \
         down --remove-orphans

       # 2. Gỡ các container và mạng nội bộ của tronee-dev-apps (KHÔNG --volumes)
       docker compose -p tronee-dev-apps \
         -f infra/app/compose.yaml \
         -f infra/app/compose.dev.yaml \
         -f /etc/tronee-apps/development/apps-tls.yaml \
         -f infra/app/compose.dev-cloudflare.yaml \
         down --remove-orphans
   )
   ```

3. Nếu trước đó đã áp dụng quy tắc tường lửa mục 5.4, gỡ các quy tắc `tronee-dev-egress-guard` theo bước 4 mục 5.4.
4. Di chuyển hoặc xoá `/etc/tronee-apps/development/edge.env` (sau khi sao lưu nếu cần) để mục [Development updates and rollback](deployment.md#development-updates-and-rollback) quay về luồng 3 tệp gốc, đồng thời cập nhật `/etc/tronee-apps/development/api.env`: gỡ `ForwardedHeaders__KnownProxies__0` (vì mạng `application` không còn IPAM tĩnh) và gỡ `Identity__*`, `Notifications__WebOrigin`, `ObjectStorage__*`, `Email__*`, `Kyc__Mode` khi quay về phiên bản API trước Identity. Giữ nguyên thư mục key ring và bản sao lưu của nó.
5. Khởi động lại `tronee-dev-apps` chỉ với 3 tệp gốc (`compose.yaml`, `compose.dev.yaml`, `/etc/tronee-apps/development/apps-tls.yaml`) theo mục [Development updates and rollback](deployment.md#development-updates-and-rollback) và chạy `bash infra/delivery/verify-running.sh "$approved_manifest" "$revision"`.
6. Xác nhận `tronee-dev_private` và các container/volume của `tronee-dev` (`postgres`, `redis`, `mailpit`) hoàn toàn không bị ảnh hưởng.
