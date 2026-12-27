# Cập nhật DEV theo đợt

Quy trình đưa DEV từ `90c3ee93` lên bản mới (D57-177). PO chạy từng khối qua SSH trên máy `tronee-dev`.

| Đợt | Nội dung | Quay về |
| --- | --- | --- |
| 1 | Mạng, key ring, role, migration, API và Web từ `develop`, địa giới, Tunnel | `90c3ee93` |
| 2 | Email vào Mailpit, C5, kho tệp. Có sẵn migration MFA và KYC | Bản đợt 1, vẫn chạy trên schema của đợt 2 (mục 6.1) |
| 3 | KYC mô phỏng, MFA Admin, màn duyệt khu trọ | Bản đợt 2, hoặc bản đợt 1 (mục 6.1) |
| 4 | Tìm phòng, yêu cầu thuê, chat, tiện ích, yêu thích (mục 5.3) | `78c2dcfe` (mục 6.1) |

Mỗi đợt có sao lưu riêng. Khôi phục thử chạy sau đợt 1 và phải đạt trước đợt 2.

## 1. Quy tắc

- Mỗi khối tự chạy được trong một phiên SSH mới. Chạy lần lượt, đợi dòng `OK` rồi mới sang khối sau.
- Gặp `STOP`, hoặc không thấy dòng `OK`, thì dừng, không chạy lại, gửi dòng `STOP` cho TL. Dòng này không chứa mật khẩu hay khoá.
- Mọi khối dùng `dev-update.py` tự giữ khoá `/run/tronee-dev-bootstrap.lock`. Không bọc thêm `flock`.
- Script không xoá image, volume hay cơ sở dữ liệu đang dùng. Nó chỉ xoá cơ sở dữ liệu tạm do chính nó vừa tạo khi khôi phục thử.
- **Không dọn image** (`docker image prune`, `docker system prune`) cho tới khi đợt mới nhất được nghiệm thu. Image của đợt trước là đường quay về, ở đợt 4 là `78c2dcfe`.
- Dưới 10 GB trống thì script dừng. Báo TL, không tự xoá dữ liệu.
- Mật khẩu và khoá chỉ nhập khi script hỏi (không hiện trên màn hình). Không dán vào lệnh, Chat hay ảnh chụp.
- `tronee_bootstrap` chỉ dùng tại chỗ để tạo role, đọc danh mục, sao lưu lần đầu và tạo cơ sở dữ liệu khôi phục. Migration chạy bằng `tronee_dev_migrator`, API chạy bằng `tronee_dev_app`.

## 2. Chuẩn bị cho mọi đợt

### 2.1. TL giao trước

1. SHA đầy đủ đã merge vào `develop`, CI đạt trên đúng SHA đó.
2. Tệp Git bundle chứa SHA, kèm SHA-256 của tệp.
3. Xác nhận đã dừng việc nặng trên máy. **PO báo TL trước khối 2.4 ít nhất 15 phút**: máy có 4 CPU và đang chạy các worker.
4. Đợt 2 và đợt 3: kết quả chạy bản đang dùng trên cơ sở dữ liệu đã có migration và quyền của bản mới. Chưa có thì không bắt đầu, kể cả khi bản mới không thêm migration, vì bước `migrate` luôn đặt lại quyền của role runtime.
   - Đợt 2: đã có, xem bảng ở mục 6.1. Chỉ đúng khi bản đợt 1 là `352e62d1` và bản đợt 2 không có migration hay quyền nào khác bản đã thử.
   - Đợt 3: chưa có. TL chạy thử sau khi chốt SHA của đợt 3.

### 2.2. Ghi tham số của đợt

Mở tệp bằng `sudo nano /var/lib/tronee-dev-release/next.env`, thay mọi `<...>`. Tệp không chứa bí mật.

```dotenv
revision=<sha-40-ky-tu>
bundle=<duong-dan-git-bundle>
bundle_sha256=<sha256-cua-bundle>
hostname=<dev-hostname>
mail_hostname=<mail-dev-hostname>
media_url=https://<media-dev-hostname>
media_bucket=<public-bucket>
private_bucket=<private-bucket>
email_from=no-reply@<dev-hostname>
vpc_cidr=<vpc-cidr>
source=/var/lib/tronee-dev-release/source/${revision}
build=/var/lib/tronee-dev-release/builds/${revision}
manifest=${build}/release.json
```

### 2.3. Lấy mã nguồn đúng SHA

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
test "$(df --output=avail -BG / | tail -1 | tr -dc 0-9)" -ge 10 || { echo 'STOP: còn dưới 10 GB'; exit 1; }
python3 -c 'import yaml' || { echo 'STOP: thiếu gói python3-yaml'; exit 1; }
echo "$bundle_sha256  $bundle" | sha256sum -c -
install -d -m 0700 "$(dirname "$source")" "$(dirname "$build")"
test ! -e "$source" || { echo "STOP: $source đã có"; exit 1; }
git clone --quiet --no-checkout "$bundle" "$source"
git -C "$source" checkout --quiet --detach "$revision"
test "$(git -C "$source" rev-parse HEAD)" = "$revision"
echo "OK source $revision"
RUN
```

Mong đợi: `OK source <sha>`. Dừng an toàn: khối này chỉ tạo thư mục nguồn, DEV không đổi.

### 2.4. Build image

Chỉ chạy khi TL đã xác nhận dừng việc nặng. Nếu mất kết nối SSH thì build dừng, DEV không bị ảnh hưởng; nên chạy trong `tmux`.

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
test "$(df --output=avail -BG / | tail -1 | tr -dc 0-9)" -ge 10 || { echo 'STOP: còn dưới 10 GB'; exit 1; }
image=$(grep -oE 'docker.io/moby/buildkit:\S+@sha256:[0-9a-f]{64}' "$source/.github/workflows/deploy-dev.yml")
docker buildx inspect tronee-release >/dev/null 2>&1 ||
    docker buildx create --name tronee-release --driver docker-container --driver-opt "image=$image" </dev/null
export BUILDX_BUILDER=tronee-release
nice -n 10 bash "$source/infra/delivery/prepare.sh" "$revision" "$build" </dev/null
docker buildx stop tronee-release
for service in api web; do
    reference=$(jq -er ".images.$service" "$manifest")
    docker load --quiet --input "$build/$service.oci.tar"
    docker tag "${reference#*@}" "${reference%@*}:$revision"
    docker image inspect --format '{{json .RepoDigests}}' "$reference" | jq -e --arg r "$reference" 'index($r) != null' >/dev/null
done
df -h / | tail -1
echo "OK build $revision"
RUN
```

Mong đợi: `OK build <sha>`. Lỗi ở `docker tag` hoặc `RepoDigests` nghĩa là kho image của Docker không giữ digest OCI: dừng và báo TL, không sửa manifest. Dừng an toàn: DEV vẫn chạy bản cũ.

### 2.5. Kiểm trước khi thay đổi

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" preflight "$manifest" "$revision"
RUN
```

Chỉ đọc. Kiểm SHA, digest, đĩa, mạng dữ liệu, PostgreSQL, và API/Web đang chạy khớp biên nhận hiện tại. Mong đợi: `Current ... -> new ...; N pending migrations` rồi `OK preflight`.

## 3. Đợt 1

DEV ngừng vài phút ở khối 3.6. Các khối trước đó không làm gián đoạn.

### 3.1. Sao lưu

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" backup before-wave-1
RUN
```

Mong đợi: `Backup: /var/backups/tronee-dev/<giờ>-before-wave-1` và `OK backup`. Bản này có 0 migration vì DEV chưa có bảng, nên chưa khôi phục thử được.

Thư mục sao lưu gồm bản dump, schema, số dòng và quyền runtime của từng bảng, định nghĩa role (không có mật khẩu), key ring, `api.env`, `edge.env`, `migrator.env`, biên nhận và `SHA256SUMS`. Thư mục chứa bí mật, chỉ root đọc được. Nó nằm cùng ổ đĩa với DEV, nên mất máy là mất cả bản sao.

### 3.2. Tạo role migration

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" roles
RUN
```

- Kiểm trước, chỉ tạo phần thiếu. Chạy lại không đổi mật khẩu.
- Mật khẩu sinh trên máy, ghi vào `/etc/tronee-apps/development/migrator.env` (0600). PostgreSQL chỉ nhận mã SCRAM nên log không thể chứa mật khẩu.
- `tronee_dev_migrator` thành chủ schema `public`. `tronee_dev_app` giữ mật khẩu cũ, không tạo hay sửa được bảng.

Mong đợi: `OK roles`. API cũ vẫn chạy bình thường.

### 3.3. Ghi cấu hình mạng và key ring

Script hỏi hostname của endpoint R2 (`<account-id>.r2.cloudflarestorage.com`).

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" edge "$manifest" "$revision" \
    --hostname "$hostname" --mail-hostname "$mail_hostname" --existing-subnet "$vpc_cidr"
RUN
```

Sáu dải mạng mặc định là `172.30.20.0/28` đến `172.30.25.0/28`; đổi bằng tham số `--app-subnet`, `--web-ip`, ... (`edge --help`). Script dừng nếu có dải trùng với mạng Docker, tuyến của máy hoặc `vpc_cidr`. Mong đợi: `OK edge`.

### 3.4. Cập nhật `api.env`

Script hỏi Access Key ID và Secret Access Key của R2, rồi điền cùng cặp khoá cho hai bucket (chỉ chấp nhận trên DEV).

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" configure --r2 \
    --media-bucket "$media_bucket" --private-bucket "$private_bucket" --media-url "$media_url"
RUN
```

Khối này cũng đặt địa chỉ Web tin cậy, `Notifications__WebOrigin`, `Identity__KeyRingPath`, và tạo `Identity__SigningKey` nếu chưa có. Màn hình chỉ hiện tên biến.

**Khoá R2 là bắt buộc ở bước này.** `configure` dừng và không ghi gì nếu thiếu endpoint, bucket, URL ảnh hoặc khoá R2, và API từ đợt 1 đã dùng kho tệp.

**Từ khối này tới khi xong 3.6, không khởi động lại API bằng cách khác.** Cần dừng ở đây thì cứ dừng: API đang chạy không đọc lại tệp.

### 3.5. Migration và quyền

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" migrate "$manifest" "$revision"
python3 -B "$source/infra/delivery/dev-update.py" check-db
RUN
```

- Chạy `--migrate-database` bằng đúng image mới, trên mạng dữ liệu, với `VerifyFull` và CA của DEV. Đòi bản sao lưu trong 6 giờ gần nhất, cùng phiên bản schema.
- Danh sách quyền lấy từ `scripts/ci/migration-integration.sh` của chính bản phát hành, nên khớp với bộ kiểm trên CI. Có bảng ngoài danh sách, thiếu bảng, hoặc thừa quyền thì dừng.

Mong đợi: `Migrations: 0 -> N`, `OK migrate`, `OK check-db`. API cũ vẫn chạy được trên schema này.

Nếu `migrate` lỗi: mỗi migration nằm trong một giao dịch, phần đã xong được giữ lại. DEV vẫn chạy bản cũ. Báo TL.

### 3.6. Đưa API và Web mới lên

Mạng `tronee-dev-apps_application` đang dùng dải `/16` do Docker tự cấp. Docker không đổi được dải của mạng đang có, nên script gỡ hai container cùng mạng này rồi tạo lại. Mạng `tronee-dev_private`, PostgreSQL, Redis, Mailpit và volume giữ nguyên.

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" deploy "$manifest" "$revision" --recreate-network
RUN
```

Trước khi ghi biên nhận, script đọc tệp `cloudflared.conf` từ trong container Web. Web không đọc được thì `STOP`, vì khi đó Nginx bỏ qua IP thật của người dùng mà không báo lỗi. Mong đợi: các dòng `healthy`, `Replaced receipt: ...`, `Deployed ... in N s`, `OK deploy`. Thời gian ngừng dự kiến một đến ba phút, chưa đo trên máy thật. Nếu `STOP`, chạy ngay mục 6.1.

Riêng lỗi `Web cannot read the trusted ingress file` thì 6.1 cũng dừng ở đúng bước này, vì bản cũ dùng chung tệp đó. Khi ấy chạy lại khối 3.3 với `--replace` ở cuối lệnh để đặt lại chủ và quyền, rồi chạy lại 3.6. Vẫn lỗi thì ngắt Tunnel nếu đang bật (6.3) và báo TL.

### 3.7. Nhập địa giới và kiểm tải tệp qua Nginx

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" import-units "$manifest" "$revision"
web=$(docker ps -q --filter label=com.docker.compose.project=tronee-dev-apps --filter label=com.docker.compose.service=web)
docker exec "$web" sh -c 'head -c 2097152 /dev/zero > /tmp/probe
    wget -S -O /dev/null --post-file=/tmp/probe http://127.0.0.1:8080/api/files/uploads/probe 2>&1 | grep -m1 "HTTP/"
    rm /tmp/probe' </dev/null
RUN
```

- Mong đợi `Active provinces|wards: 34|3321` với bộ dữ liệu v5.2.0, rồi `OK import-units`. Chạy lại thì ghi 0 dòng. Script dừng nếu đã có khu trọ.
- Dòng `HTTP/` phải là `401` hoặc `404`: tệp 2 MB đã qua Nginx tới API. `413`, `500` hoặc `502` là lỗi, báo TL.

### 3.8. Bật Tunnel

Trước khối này:

1. PO xác nhận Cloudflare Access đã khoá cả hai hostname và **chưa** gắn Public Hostname.
2. Quản trị viên xem quy tắc chặn metadata ở [mục 5.4 của hướng dẫn mạng DEV](dev-cloudflare-access.md) và quyết định áp dụng.

Script hỏi Tunnel token ở lần đầu.

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" tunnel
RUN
```

Mong đợi: `Tunnel connected: ... protocol http2` và `OK tunnel`. Sau đó PO gắn Public Hostname, bật **Protect with Access** cho cả hai, và mở bằng cửa sổ ẩn danh để chắc chắn người lạ bị chặn. Kiểm tiếp theo mục 6 của hướng dẫn mạng DEV.

Nếu không có kết nối trong 60 giây: kiểm token và TCP 7844. API và Web không bị ảnh hưởng.

**Sau mỗi lần máy khởi động lại**, kiểm quy tắc chặn đường ra. Nếu dịch vụ này lỗi lúc khởi động thì Docker vẫn chạy mà không có quy tắc:

```bash
sudo tronee-dev-egress-guard status
sudo tronee-dev-egress-guard check
```

`status` xem quy tắc có đủ không, `check` thử thật từ hai mạng có đường ra. Thiếu `OK status` hoặc `OK egress guard check` thì ngắt Tunnel ngay bằng khối 6.3, báo TL, rồi mới sửa quy tắc.

### 3.9. Sao lưu sau đợt 1 và khôi phục thử

Chạy sau khi đợt 1 ổn định, bắt buộc đạt trước đợt 2.

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" backup after-wave-1
latest=$(ls -d /var/backups/tronee-dev/*-after-wave-1 | tail -1)
python3 -B "$source/infra/delivery/dev-update.py" rehearse "$latest"
RUN
```

Script khôi phục vào cơ sở dữ liệu tạm `tronee_restore_<giờ>`, so lịch sử migration, schema và số dòng từng bảng, cấp và kiểm quyền theo `grants.json`, rồi xoá cơ sở dữ liệu tạm đó. Cơ sở dữ liệu đang dùng chỉ được đọc. Mong đợi: `schema, history, counts and runtime grants match` và `OK rehearse`.

Nếu lỗi, cơ sở dữ liệu tạm được giữ lại để TL xem. Không bắt đầu đợt 2.

## 4. Đợt 2

Bản này đã có mã KYC, MFA Admin và màn duyệt, nhưng chưa dùng: không chạy `configure --kyc-simulated` và mục 5.1 cho tới đợt 3. Chưa có Admin thì chưa duyệt được hồ sơ tài sản.

1. Khối 3.9 đã báo `OK rehearse`. Làm lại 2.1 đến 2.5 với SHA mới. Giữ nguyên thư mục nguồn, build và image của đợt 1.
2. Chạy khối dưới. Khối này không đổi mạng nên không ngắt Tunnel; API và Web khởi động lại, gián đoạn ngắn.

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
update="$source/infra/delivery/dev-update.py"
python3 -B "$update" backup before-wave-2
python3 -B "$update" configure --email-from "$email_from"
python3 -B "$update" migrate "$manifest" "$revision"
python3 -B "$update" check-db
python3 -B "$update" deploy "$manifest" "$revision"
RUN
```

3. Kiểm: đăng ký tài khoản thử, mở thư ở trang xem thư, bấm link, đăng nhập. Ở trang nộp hồ sơ tài sản, tải một ảnh giấy tờ giả khoảng 2 MB: tệp phải hiện trong danh sách giấy tờ đã tải lên, tức API đã ghi được vào bucket riêng tư. Điền đủ biểu mẫu rồi bấm nộp thì trang phải báo cần xác minh danh tính.
4. Chưa kiểm được ở đợt này vì KYC tắt và chưa có Admin: nộp hồ sơ, mở lại giấy tờ, tải ảnh tin đăng lên bucket công khai. Kiểm ở đợt 3.

## 5. Đợt 3

1. Có kết quả chạy bản đợt 2 trên cơ sở dữ liệu mới (mục 2.1).
2. Làm lại 2.1 đến 2.5 với SHA mới, rồi chạy:

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
update="$source/infra/delivery/dev-update.py"
python3 -B "$update" backup before-wave-3
python3 -B "$update" configure --kyc-simulated
python3 -B "$update" migrate "$manifest" "$revision"
python3 -B "$update" check-db
python3 -B "$update" demo-template "$manifest" "$revision"
python3 -B "$update" deploy "$manifest" "$revision"
RUN
```

`demo-template` chạy lệnh `--create-demo-contract-template` của API bằng role migration, tạo bản ghi "Mẫu trình diễn, không có giá trị pháp lý". Chạy lại thì báo `already exists` và không đổi gì.

`service-types` chạy lệnh `--create-billing-service-types` của API, cũng bằng role migration. Lệnh thêm các loại dịch vụ còn thiếu trong Điện, Nước, Internet và Phí rác. Chạy lại không đổi tên, icon, đơn vị đồng hồ của loại đã có và không bật lại loại đã tắt. Chạy một lần sau `migrate` của bản đầu tiên có lệnh này:

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
update="$source/infra/delivery/dev-update.py"
python3 -B "$update" service-types "$manifest" "$revision"
RUN
```

`amenities` chạy lệnh `--create-amenities` của API, cũng bằng role migration. Lệnh thêm các tiện ích còn thiếu trong danh mục đầu. Chạy lại không đổi tên, phạm vi của tiện ích đã có và không bật lại tiện ích đã tắt. Chạy một lần sau `migrate` của bản đầu tiên có lệnh này:

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
update="$source/infra/delivery/dev-update.py"
python3 -B "$update" amenities "$manifest" "$revision"
RUN
```

### 5.1. Tạo Admin đầu tiên

1. Trên Web, đăng ký một tài khoản riêng cho Admin và xác minh email. Tài khoản này không dùng được không gian Người thuê hay Chủ trọ.
2. Thay `<email-admin>` rồi chạy. Lệnh `--create-first-admin` của API chạy bằng role runtime:

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" create-admin "$manifest" "$revision" \
    --email '<email-admin>' --reason 'Bản trình diễn 05/01/2027'
RUN
```

3. Thấy `OK create-admin` thì đăng nhập lại **ngay** và bật MFA. Cho tới lúc đó, ai có mật khẩu đều có thể bật MFA trước.
4. Chạy trọn luồng trình diễn, gồm mở lại giấy tờ và tải ảnh tin đăng, hai phần chưa kiểm được ở đợt 2.

- Admin có quyền `property-review` và `landlord-verification`, đủ để duyệt hồ sơ đầu tiên của một chủ trọ.
- Lệnh dừng khi đã có Admin, email chưa xác minh, hoặc tài khoản không phải Người thuê.
- `--reason` được lưu vào nhật ký Admin và không sửa được. Không ghi dữ liệu cá nhân hay bí mật.

### 5.2. Đặt lại MFA cho Admin

Chỉ dùng khi Admin mất ứng dụng xác thực, hoặc Web báo máy chủ chưa đọc được đăng ký xác thực (mất key ring). Xác nhận danh tính Admin qua kênh khác trước. Nhập sai mã quá nhiều lần thì chờ 15 phút, không cần đặt lại.

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" reset-admin-mfa "$manifest" "$revision" \
    --email '<email-admin>' --reason 'Mất điện thoại, đã xác nhận trực tiếp'
RUN
```

Lệnh `--reset-admin-mfa` chạy bằng role runtime, xoá đăng ký MFA và thu hồi mọi phiên của Admin. Sau đó Admin đăng nhập và bật MFA lại.

### 5.3. Đợt 4

Từ `78c2dcfe` lên bản có tìm phòng, yêu cầu thuê, chat, tiện ích và yêu thích. PO đã đồng ý ngày 29/12, muộn nhất 30/12 (D57-183).

1. Có kết quả chạy `78c2dcfe` trên cơ sở dữ liệu mới, trên đúng SHA sẽ đưa lên (mục 2.1).
2. Làm lại 2.1 đến 2.5 với SHA mới.
3. Sao lưu và khôi phục thử bản vừa sao lưu. Chưa có `OK rehearse` thì không đi tiếp:

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
update="$source/infra/delivery/dev-update.py"
python3 -B "$update" backup before-wave-4
python3 -B "$update" rehearse "$(ls -d /var/backups/tronee-dev/*-before-wave-4 | tail -1)"
RUN
```

4. Ngắt Tunnel trước khi nâng cơ sở dữ liệu. Khi API cũ đang đọc bảng phòng và tài sản, PostgreSQL có thể hủy truy vấn vì khóa chéo. Người dùng có thể gặp HTTP 500 ngay cả khi lệnh `migrate` báo thành công.

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
update="$source/infra/delivery/dev-update.py"
python3 -B "$update" tunnel --stop
RUN
```

Đợi `OK tunnel`. Tạm dừng cả lượt truy cập nội bộ, kiểm thử tự động và tác vụ liên quan. Chờ các yêu cầu đang xử lý kết thúc. Nếu chưa xác minh được lưu lượng đã ngừng, dừng tại đây và báo TL. Giữ Tunnel đóng trong suốt quá trình nâng và kiểm tra.

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
update="$source/infra/delivery/dev-update.py"
python3 -B "$update" migrate "$manifest" "$revision"
python3 -B "$update" check-db
python3 -B "$update" service-types "$manifest" "$revision"
python3 -B "$update" amenities "$manifest" "$revision"
python3 -B "$update" deploy "$manifest" "$revision"
RUN
```

Đợi `OK` ở cả năm bước trong khối trên. Nếu gặp lỗi trước `deploy`, giữ Tunnel đóng và báo TL để kiểm tra phiên bản schema và quyền trước khi tiếp tục. Nếu `deploy` lỗi, thực hiện mục 6.1.

5. Khi chỉ cập nhật và dữ liệu đã đúng, kiểm tra trang tìm phòng. Đợi ba lần liền thành công rồi mới mở lại Tunnel bằng khối 3.8. Nếu cần khôi phục dữ liệu thì giữ Tunnel đóng và làm theo mục 6.2. Lần gọi đầu tiên sau khi API khởi động có thể chậm và trả lỗi 500.

```bash
sudo bash <<'RUN'
set -euo pipefail
web=$(docker ps -q --filter label=com.docker.compose.project=tronee-dev-apps --filter label=com.docker.compose.service=web)
good=0
for n in 1 2 3 4 5 6 7 8 9 10; do
    if docker exec "$web" wget -T 30 -q -O /dev/null http://127.0.0.1:8080/api/public/listings </dev/null; then good=$((good + 1)); else good=0; sleep 2; fi
    test "$good" -lt 3 || { echo "OK warm-up sau $n lần"; exit 0; }
done
echo 'STOP: tìm phòng chưa trả lời ổn định'; exit 1
RUN
```

6. Sao lưu sau khi cập nhật bằng `backup after-wave-4`.

Khi quay về `78c2dcfe` bằng mục 6.1, dữ liệu của bản mới vẫn được giữ nhưng bản cũ không hiện yêu cầu thuê, chat, tiện ích và yêu thích. Nếu chỉ lùi image, kiểm tra ứng dụng sau `OK rollback` rồi bật lại Tunnel theo mục 3.8. Nếu còn phải khôi phục dữ liệu, giữ Tunnel đóng và ngừng cả truy cập nội bộ qua mọi lần lùi image cho tới khi hoàn tất mục 6.2.

## 6. Quay lại

| Tình huống | Chọn |
| --- | --- |
| API hoặc Web không healthy, giao diện lỗi, chức năng mới hỏng, dữ liệu vẫn đúng | (a) Đổi image, mục 6.1 |
| Dữ liệu bị sửa hoặc mất sai, và không sửa được bằng bản vá | (b) Khôi phục cơ sở dữ liệu, mục 6.2. PO quyết định |
| Nghi lộ dữ liệu hoặc truy cập trái phép | Ngắt Tunnel trước, mục 6.3 |

Luôn thử (a) trước. (b) làm mất mọi dữ liệu phát sinh sau bản sao lưu.

### 6.1. (a) Quay về image trước

Khối này đưa DEV rời khỏi bản `revision` trong `next.env`. **Nếu cần khôi phục dữ liệu, thực hiện bước ngắt truy cập ở đầu mục 6.2 trước khi lùi image.** Giữ ngắt truy cập trong suốt quá trình, kể cả khi lùi nhiều lần hoặc API và Web khởi động lại.

```bash
sudo bash <<'RUN'
. /var/lib/tronee-dev-release/next.env
python3 -B "$source/infra/delivery/dev-update.py" rollback "$revision"
RUN
```

Script tự chọn đích và in ra trước khi làm:

- `revision` đã có biên nhận: về bản đứng ngay trước nó. Deploy lại cùng một bản không làm đổi đích này.
- `revision` lỗi trước khi có biên nhận: chạy lại bản tốt gần nhất, tức bản trong `current`.
- Không có bản trước: `STOP`.
- Cơ sở dữ liệu thiếu migration mà bản đích cần: `STOP`, DEV chưa đổi gì. Trường hợp này chỉ xảy ra sau khi khôi phục một bản sao lưu quá cũ, xem 6.2.

Đợi `Rolling back to <sha>`, `Deployed ...` và `OK rollback`. Chạy lại khối này không lùi thêm mà khởi động lại bản đích. Chỉ khi lùi image đơn thuần và đã kiểm tra ứng dụng mới bật lại Tunnel bằng khối 3.8. Nếu còn khôi phục dữ liệu thì tiếp tục mục 6.2 với Tunnel đóng.

Không đổi cơ sở dữ liệu và `api.env`. Vì sao an toàn:

- **Về `90c3ee93`:** bản này không đọc hay ghi bảng nào; kiểm tra sẵn sàng chỉ chạy `SELECT 1`. Các biến mới trong `api.env` bị bỏ qua. Mạng và overlay mới vẫn dùng được với bản này.
- **Về bản đợt 1 hoặc đợt 2:** migration giữa các đợt chỉ thêm, theo quy tắc của TL. Bản cũ không biết cột và bảng mới nhưng vẫn ghi được; phần đã chạy thử ghi ở dưới. Tệp cần giữ: key ring và `Identity__SigningKey`, để phiên đăng nhập và thư chờ gửi còn dùng được.
- Chỉ giữ Tunnel đang mở khi lùi image đơn thuần, không có sự cố truy cập và Access vẫn đúng. Với `90c3ee93`, mọi người dùng chung một hạn mức theo IP vì Nginx cũ không đọc IP từ Cloudflare; bản này chưa có đăng nhập nên không ảnh hưởng.

Chỉ khi chính overlay mạng gây lỗi ở đợt 1, thêm `--without-overlay` vào cuối lệnh `rollback`. Tunnel sẽ bị dừng. Chỉ dùng với `90c3ee93`: các bản có Identity cần key ring do overlay gắn.

#### Từ đợt 2 về đợt 1

Chạy khối 6.1 một lần với `revision` là bản đợt 2. Nếu đợt 2 đã triển khai nhiều bản, lặp lại như bước 3 của phần dưới. Bản đợt 1 khi đó chạy trên schema đã có MFA và KYC.

#### Từ đợt 3 về đợt 1

Công cụ không có lệnh nhảy thẳng về đợt 1. Mỗi lần `rollback` lùi đúng **một bản đã triển khai**, nên phải lùi lần lượt. Nếu một đợt đã triển khai nhiều bản thì số lần lùi nhiều hơn hai.

1. Chuẩn bị SHA của bản đợt 1. Image và thư mục nguồn của các bản đi qua phải còn trên máy.
2. Chạy khối 6.1 với `revision` là bản đợt 3. Đọc SHA ở dòng `Rolling back to <sha>`.
3. Nếu SHA đó chưa phải đợt 1: sửa dòng `revision=` trong `next.env` thành đúng SHA vừa in ra, tức bản đang chạy, rồi chạy lại khối 6.1. Các dòng khác giữ nguyên.
4. Lặp lại bước 3 tới khi `Rolling back to` in ra SHA của đợt 1 và có `OK rollback`. Mỗi lần API và Web đều khởi động lại.

Sau khi đã về đợt 1:

- Cơ sở dữ liệu vẫn có migration của đợt sau. Vì vậy `preflight`, `migrate`, `check-db`, `deploy` và `import-units` của bản đợt 1 sẽ `STOP`. Đây là kết quả đúng, không sửa bảng lịch sử migration.
- Khởi động lại bản đợt 1, ví dụ sau khi sửa `api.env`: chạy lại khối 6.1 mà không đổi `next.env`.
- Đi tiếp thì phải bằng một bản có đủ mọi migration đang có trong cơ sở dữ liệu. Bản vá tách từ đợt 1 không triển khai được.
- `api.env` không đổi. Bản đợt 1 bỏ qua `Kyc__Mode` và vẫn gửi thư bằng các biến `Email__*`, `Smtp__*`.
- Bản đợt 1 chưa có KYC: không nộp được hồ sơ tài sản mới, và danh sách chờ duyệt của Admin trống. Hồ sơ đang chờ không mất, hiện lại khi quay lên bản mới.
- Bản đợt 1 chưa có màn nhập mã MFA: Admin đăng nhập mới không vào được phần duyệt. Đăng ký MFA vẫn giữ nguyên; không cần đặt lại.

**Ảnh cũ trên schema có MFA và KYC đã được kiểm tới đâu**

| Ảnh | Schema | Kết quả |
| --- | --- | --- |
| Bản đợt 1 `352e62d1`, chưa có MFA và KYC | Migration của `71cab5e8`, với cả hai bộ quyền ở dưới | Đạt, chi tiết ở dưới |
| `90c3ee93` | Không đọc hay ghi bảng nào | Không phụ thuộc schema |

Hai bộ quyền đã thử, mỗi bộ một lượt đầy đủ, khác nhau ở bảng `RentalPropertyReviewDecisions`:

- Bộ của `71cab5e8`: role runtime còn `UPDATE` và `DELETE` trên bảng này.
- Bộ của `50de9e1c` (#79), `develop` vẫn dùng tới `391ed44e`: role runtime chỉ có `SELECT` và `INSERT`. Đây là bộ mà bước `migrate` của đợt 2 đặt lên DEV.

Migration và bộ quyền của `71cab5e8` và `50de9e1c` giống nhau ở mọi điểm khác. Nếu SHA đợt 2 có thêm migration hoặc đổi quyền so với `391ed44e` thì phải chạy thử lại trước khi triển khai. So bằng lệnh sau, chạy ở thư mục gốc của repo. Không in gì là giống:

```bash
git diff --stat 391ed44e <sha-dot-2> -- src/Tronee.Api/Infrastructure/Migrations scripts/ci/migration-integration.sh
```

Ngày 24/12/2026 đã chạy binary thật của cả hai bản với môi trường Production, chung một `api.env` và key ring, trên PostgreSQL 17 và Redis cô lập, bằng role runtime:

- Bản đợt 1 báo sẵn sàng, rồi làm được: đăng ký, xác minh bằng link trong thư, đăng nhập, gia hạn phiên, đăng xuất, đọc hồ sơ cá nhân, danh sách tài sản, trang công khai của tài sản và phòng, tạo và công khai phòng, sửa chính sách cho thuê.
- Dữ liệu do bản mới tạo, gồm một Admin đã bật MFA và một kết quả KYC, được bản đợt 1 đọc ra giống hệt và không bị thay đổi.
- Tài khoản, phiên và phòng do bản đợt 1 tạo dùng được ngay ở bản mới.
- Chưa kiểm: Web, image Docker, tải tệp lên R2. Hồ sơ tài sản và ảnh mẫu được thêm bằng SQL.

**Khi nào phải khôi phục từ bản sao lưu**

- Không cần khôi phục chỉ vì cơ sở dữ liệu còn bảng MFA hay KYC.
- Cần khôi phục khi dữ liệu đã bị sửa hoặc mất sai và không vá được, hoặc khi bản cũ báo lỗi vì schema mới (lượt chạy thử không gặp). PO quyết định, vì mọi dữ liệu phát sinh sau bản sao lưu sẽ mất.

Thứ tự khi vừa về đợt 1 vừa khôi phục dữ liệu của đợt 1: **lùi image xong trước**, rồi chạy `restore-db` ở mục 6.2 với `after-wave-1` hoặc `before-wave-2`, rồi chạy lại khối 6.1 mà không đổi `next.env` để bật bản đợt 1. Nếu khôi phục trước khi lùi image, `rollback` chọn bản liền trước là đợt 2 và `STOP` khi bản đó cần migration mà bản sao lưu không có. Nếu `restore-db` bị ngắt hoặc báo `STOP`, thực hiện quy trình đối soát ở mục 6.2 trước khi bật lại ứng dụng.

### 6.2. (b) Khôi phục cơ sở dữ liệu

**Ngắt truy cập trước khi lùi image để khôi phục và trước khi chạy `restore-db`.** Dùng khối 6.3 để dừng Tunnel, kiểm tra lệnh thành công và thấy `Còn chạy: 0`. Chặn cả đường truy cập nội bộ, dừng kiểm thử và tác vụ ghi, chờ các yêu cầu đang xử lý kết thúc. Kiểm tra lại các điều kiện này ngay trước `restore-db`, kể cả sau khi lùi image. Nếu chưa xác minh được, dừng và báo TL. Không mở lại Tunnel giữa các bước.

Chỉ chạy khi PO đã duyệt. Khối hỏi đường dẫn đầy đủ của bản sao lưu trong `/var/backups/tronee-dev`; bản đó phải có bảng.

`before-wave-N` được chụp trước migration của đợt N, nên nó mang dữ liệu và schema của đợt N-1. Chọn theo bản muốn chạy sau khi khôi phục:

| Muốn chạy | Bản sao lưu | Khởi động lại |
| --- | --- | --- |
| Đợt 1 | `after-wave-1` hoặc `before-wave-2` | Khối 6.1, khi đang ở đợt 2. Từ đợt 3 thì lùi image về đợt 1 trước, theo mục 6.1 |
| Đợt 2 | `before-wave-3` | Khối 6.1, khi đang ở đợt 3 |
| Đợt 3 (`78c2dcfe`) | `before-wave-4` | Khối 6.1, khi đang ở đợt 4: chạy trước để lùi image, rồi khôi phục, rồi chạy lại để bật API và Web |
| Vẫn bản `revision` hiện tại | Bản bất kỳ có bảng, không mới hơn bản này | Khối thứ hai bên dưới |

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
read -rp "Thư mục sao lưu: " backup </dev/tty
python3 -B "$source/infra/delivery/dev-update.py" restore-db "$backup" --confirm tronee
RUN
```

1. Script dừng API và Web, sao lưu trạng thái hiện tại (`before-restore`), khôi phục vào cơ sở dữ liệu mới và so sánh.
2. Script cấp cho role runtime đúng quyền đã ghi trong `grants.json` của bản sao lưu, rồi kiểm lại từng bảng. Chỉ khi khớp hoàn toàn mới đổi tên hai cơ sở dữ liệu trong một giao dịch.
3. Dữ liệu bị thay được giữ ở `tronee_before_<giờ>`. Không tự xoá. Script sao lưu lần nữa (`after-restore`) để bước `migrate` dùng được.

Chỉ tiếp tục khi thấy đủ `Database restored...`, `Backup: ...-after-restore` và `OK restore-db`. API và Web vẫn dừng. Nếu thiếu bất kỳ xác nhận nào, thực hiện đối soát bên dưới. Sau khi phục hồi thành công, dùng mục 6.1 để về đợt trước hoặc dùng khối dưới để giữ bản `revision` hiện tại.

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
update="$source/infra/delivery/dev-update.py"
python3 -B "$update" backup before-restart
python3 -B "$update" migrate "$manifest" "$revision"
python3 -B "$update" check-db
python3 -B "$update" service-types "$manifest" "$revision"
python3 -B "$update" amenities "$manifest" "$revision"
python3 -B "$update" deploy "$manifest" "$revision"
RUN
```

Bản sao lưu chụp trước đợt 4 chưa có danh mục dịch vụ và tiện ích, nên khối trên chạy lại `service-types` và `amenities`. Hai lệnh này không đổi mục đã có. Khối này chỉ dùng cho bản từ đợt 4 trở đi; `revision` cũ hơn thì bỏ hai dòng đó.

**Nếu `restore-db` bị ngắt, báo `STOP` hoặc thiếu xác nhận**

1. Kiểm tra lại Tunnel đã ngắt và các nguồn truy cập nội bộ vẫn dừng. Báo TL. Công cụ kiểm tra dung lượng, bản sao lưu và quyền trước khi dừng API và Web. Nếu lỗi ở đây, cả hai ứng dụng có thể vẫn chạy và chưa có `before-restore` của lượt này. Không tự chạy lại `restore-db`, `rollback`, `migrate` hoặc khởi động ứng dụng. Giữ nguyên các cơ sở dữ liệu và bản sao lưu.
2. Quản trị viên kiểm tra chỉ đọc tên và định danh các cơ sở dữ liệu, bao gồm `tronee` và `tronee_before_<giờ>`, rồi so lịch sử migration, dữ liệu và quyền với bản sao lưu đã chọn và `before-restore` của đúng lượt này nếu có. Không lấy bản của lần khác thay thế. Lệnh đổi tên có thể đã `COMMIT` trước khi công cụ kiểm tra lịch sử và in `Database restored`. Thiếu dòng này chưa cho biết cơ sở dữ liệu nào đang mang tên `tronee`.
3. Chỉ bật lại ứng dụng khi TL đã xác nhận đúng dữ liệu, schema, quyền và image tương thích. Nếu kết quả chưa rõ, giữ trạng thái bảo trì. Mọi lần khôi phục lại đều cần PO duyệt.

**Mở lại sau phục hồi.** Chỉ cấp lại truy cập khi TL xác nhận dữ liệu, quyền, schema và image tương thích, đồng thời API, Web, readiness và các kiểm tra chức năng nội bộ đều đạt. Dùng khối 3.8 để mở Tunnel, kiểm tra Access rồi mới tiếp tục các tác vụ đã dừng. Nếu còn nghi ngờ, giữ ngắt truy cập.

Key ring chỉ thêm khoá, không bỏ, nên thư mục hiện tại dùng được với mọi bản sao lưu cũ. Chỉ giải nén `keyring.tar` khi thư mục `/etc/tronee-apps/development/keyring` bị mất.

Bản `before-wave-1` không có bảng. Muốn quay về trước đợt 1 thì dùng 6.1; các bảng mới nằm yên, không ảnh hưởng `90c3ee93`.

### 6.3. Ngắt truy cập từ Internet

```bash
sudo bash <<'RUN'
set -euo pipefail
docker ps -q --filter label=com.docker.compose.project=tronee-dev-tunnel | xargs -r docker stop --time 30
remaining=$(docker ps -q --filter label=com.docker.compose.project=tronee-dev-tunnel | wc -l)
echo "Còn chạy: $remaining"
test "$remaining" -eq 0
RUN
```

Đợi lệnh thành công và `Còn chạy: 0`. Nếu có lỗi, chưa được coi là đã ngắt truy cập. Chỉ bật lại bằng khối 3.8 sau khi sự cố đã được xử lý. Khi khôi phục dữ liệu, phải đáp ứng đủ điều kiện mở lại ở mục 6.2.

## 7. Đã thử và chưa thử

Đã chạy thật trên PostgreSQL 17 cô lập, bằng chính trình chạy migration và lệnh nhập địa giới của API: tạo role, migration từ trống, quyền từng bảng, chặn DDL của role runtime, sao lưu, khôi phục thử, khôi phục thay thế khi còn phiên đang nối, và các ca phải dừng.

Ba khối `demo-template`, `create-admin`, `reset-admin-mfa` mới có unit test với Docker giả; các lệnh API bên trong đã chạy trên PostgreSQL 17 cô lập.

Đường lùi từ đợt 3 về đợt 1 mới được kiểm bằng unit test của `dev-update.py`, gồm cả thứ tự khôi phục dữ liệu. API bản đợt 1 đã chạy thử trên schema mới, phạm vi ghi ở mục 6.1.

Chưa thử, cần xem kỹ khi chạy trên DEV: các khối ở mục 8, Docker và Compose thật, nạp image OCI giữ digest, TLS tới PostgreSQL trong khối migration, đổi mạng, Tunnel, thời gian ngừng.

## 8. Bật và tắt KYC mô phỏng

Chỉ dùng trên DEV. Bản đợt 2 đã có mã KYC nhưng để tắt; đợt 3 mới bật. KYC mô phỏng không xác minh ai: người dùng tự chọn kết quả, dữ liệu do máy chủ tạo.

**Production không được có biến `Kyc__Mode` hay bất kỳ biến `Kyc__*` nào.** API không xét tên môi trường, nên đặt `Kyc__Mode=Simulated` ở Production là bật mô phỏng ngay tại đó.

### 8.1. Bật

Khối của đợt 3 (mục 5) đã bật sẵn bằng `configure --kyc-simulated`. Chỉ dùng khối dưới để bật lại sau khi đã tắt. Khối dừng nếu DEV không chạy đúng bản `revision` trong `next.env`:

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
running=$(python3 -I -c 'import json, sys; print(json.load(open(sys.argv[1]))["revision"])' /var/lib/tronee-dev-release/current/manifest.json)
test "$running" = "$revision" || { echo "STOP: DEV đang chạy $running, khác revision trong next.env"; exit 1; }
update="$source/infra/delivery/dev-update.py"
python3 -B "$update" configure --kyc-simulated
python3 -B "$update" deploy "$manifest" "$revision"
RUN
```

### 8.2. Dấu hiệu đã bật

```bash
sudo bash <<'RUN'
api=$(docker ps -q --filter label=com.docker.compose.project=tronee-dev-apps --filter label=com.docker.compose.service=api)
test -n "$api" || { echo 'STOP: API không chạy'; exit 1; }
echo "Dòng cảnh báo KYC: $(docker logs "$api" 2>&1 | grep -c 'KYC simulated mode is enabled')"
RUN
```

- `1`: đang bật. API ghi đúng một dòng mức `Warning` mỗi lần khởi động, nên số lớn hơn 1 nghĩa là container đã tự khởi động lại.
- `0`: đang tắt.
- API không healthy và log có `Configuration key 'Kyc:Mode' must be omitted or set to 'Simulated'`: giá trị sai hoặc rỗng. Chạy khối 8.1 hoặc 8.3.

### 8.3. Tắt

`dev-update.py` không có tuỳ chọn tắt; chạy `configure` không kèm `--kyc-simulated` vẫn giữ giá trị cũ. Khối dưới xoá mọi dòng `Kyc__*` trong `api.env` rồi khởi động lại API. Phải xoá cả nhóm, vì `Kyc__SimulatedScreeningScenario` còn lại một mình cũng làm API dừng.

```bash
sudo bash <<'RUN'
set -euo pipefail
. /var/lib/tronee-dev-release/next.env
env=/etc/tronee-apps/development/api.env
running=$(python3 -I -c 'import json, sys; print(json.load(open(sys.argv[1]))["revision"])' /var/lib/tronee-dev-release/current/manifest.json)
flock -n /run/tronee-dev-bootstrap.lock sed -i '/^Kyc__/d' "$env" || { echo 'STOP: không sửa được api.env'; exit 1; }
test "$(stat -c '%U %a' "$env")" = 'root 600' || { echo 'STOP: sai quyền api.env'; exit 1; }
update="$source/infra/delivery/dev-update.py"
if [ "$running" = "$revision" ]; then
  python3 -B "$update" deploy "$manifest" "$revision"
else
  python3 -B "$update" rollback "$revision"
fi
RUN
```

Khối khởi động lại đúng bản DEV đang chạy. Sau khi đã lùi, `next.env` vẫn ghi bản đã rời đi; khi đó khối dùng `rollback` như khi chạy lại khối 6.1, vì `deploy` sẽ đưa bản đó quay lại.

Mong đợi: `OK deploy` hoặc `OK rollback`, rồi khối 8.2 in `0`. Khi tắt:

- `/api/kyc/*` trả 404. Kết quả mô phỏng đã lưu vẫn còn nhưng không được tính là KYC hợp lệ, nên không nộp được hồ sơ tài sản mới.
- Hồ sơ đang chờ duyệt không còn kết quả sàng lọc nên Admin không mở hay duyệt được cho tới khi bật lại. Hồ sơ đã duyệt không đổi.
- `validate_dev_cloudflare.py check-all` báo thiếu `Kyc__Mode`. Lệnh đó đòi cấu hình trình diễn đầy đủ; `configure` và `deploy` không đòi biến này.
