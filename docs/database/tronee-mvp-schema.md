# Schema database MVP của Tronee

Tài liệu tổng hợp cấu trúc đích của PostgreSQL. Mỗi nhóm ghi field, kiểu và ràng buộc theo tài liệu đã chốt hoặc ghi rõ phần còn mở. Đây là đặc tả schema đích. Các cấu trúc đích bổ sung theo D57-146 đến D57-152 được ghi theo từng mục.

| Nhóm | Bảng |
| --- | --- |
| Tài khoản và KYC | AuthUsers, AuthSessions, RefreshCredentials, ExternalLogins, UserIdentities, KycSessions, IdentityDocumentClaims |
| Địa giới, tài sản và phòng | AdministrativeProvinces, AdministrativeWards, RentalPropertyTypes, RentalProperties, Rooms, RoomPriceTiers |
| Tiện ích, media và tương tác | Amenities, RentalPropertyAmenities, RoomAmenities, ListingMedia, FavoriteListings, RentalPropertyReviews |
| Vận hành tài sản | RentalPropertyPolicies, RentalPropertyServicePrices. RentalPropertyLegalDocuments là schema tham khảo. |
| Yêu cầu thuê và cọc | RentalRequests, RentalDeposits. ViewingAppointments đã có schema và triển khai khi mở tính năng. |
| Hợp đồng và ký | ContractTemplates, RentalContracts, ContractAppendices, ContractAppendixChanges, ContractFiles, ContractSigningSessions, ContractSignatures, ContractOccupants |
| Hóa đơn | BillingServiceTypes, Invoices, InvoiceRevisions, InvoiceItems |
| Chat và thông báo | Conversations, ConversationParticipants, ChatMessages, ChatMessageAttachments, Notifications |
| Quản trị (D57-149) | AdminPermissionGrants, AdminMfaEnrollments, AdminAuditEvents |
| Hỗ trợ (D57-152, đề xuất MVP) | SupportCases, SupportCaseStatusHistory |
| Hạ tầng dùng chung | OutboxMessages |
| Thanh toán | BankAccounts, BankAccountConnections, PaymentRequests, BankTransactions, CommissionPolicies, CommissionStatements, CommissionStatementItems, DepositSettlements, DepositPayouts, PayoutAttempts |

PK là khóa chính, FK là khóa ngoại, UK là ràng buộc duy nhất. Hậu tố `?` chỉ field nullable hoặc phụ thuộc luồng, theo ghi chú từng bảng. Khi nguồn chưa chốt kiểu SQL hoặc enum, tài liệu giữ tên và ý nghĩa nghiệp vụ. Hợp đồng tích hợp sẽ xác định kiểu cột và phạm vi định danh bên cung cấp trước migration.

## 1. Tài khoản và KYC

Nguồn schema tài khoản và KYC (tài liệu tham chiếu gốc: `account-identity-schema.md`).

### Quy tắc đã chốt

- `AuthUsers.Role` giữ một giá trị phân loại tài khoản. Tài khoản mới là `Tenant`. Duyệt đăng ký chủ trọ đầu tiên đổi `Tenant` thành `Landlord` trong cùng transaction với quyết định duyệt tài sản. Tài khoản `Landlord` có thể hoạt động trong cả workspace Người thuê và Chủ trọ theo quyền hiện hành (D57-146).
- Workspace được chọn rõ gần nhất là tùy chọn theo thiết bị và tài khoản. Lưu tùy chọn tại thiết bị, tách theo định danh tài khoản, kiểm lại quyền qua BE trước khi dùng. Không thêm cột mặc định toàn cục vào `AuthUsers`. Việc tự chuyển tạm khi mở thông báo không ghi lại tùy chọn (D57-146, D57-147).
- `Role = Admin` xác định loại tài khoản quản trị. Quyền, phạm vi thao tác và điều kiện MFA được kiểm riêng theo mô hình quản trị bên dưới (D57-149).
- Có thể liên kết nhiều nhà cung cấp đăng nhập ngoài như Google và Facebook. Email do provider trả về không tự động gộp tài khoản.
- Tronee không lưu ảnh KYC hay từng bước retry. Provider quản lý luồng xác minh; Tronee lưu phiên hiện hành và kết quả danh tính hiện hành.
- KYC còn hiệu lực là điều kiện để gửi yêu cầu thuê hoặc nộp hồ sơ đăng ký trở thành chủ trọ. Giấy tờ hết hạn không làm user mất role `Landlord` hoặc quyền đối với hợp đồng hiện có. Nếu giấy tờ hết hạn khi chờ ký và dịch vụ ký vẫn xác thực được người ký, giữ phiên và hạn đã công bố. Trường hợp dịch vụ ký chặn thuộc [luồng ngoại lệ](../business-flow.md#cần-chốt).
- Sau khi xác minh danh tính thành công, Tronee không cho sửa `UserIdentities.LegalName` như một field hồ sơ thông thường. Nếu lần xác minh lại trả tên pháp lý khác, không tự ghi đè; đưa vào luồng xử lý sai lệch/chỉnh sửa danh tính cần chốt sau.
- Một giấy tờ chỉ gắn với một tài khoản Tronee, kể cả sau khi tài khoản đó thay giấy tờ. Đây là ràng buộc **theo giấy tờ**. Phát hiện cùng một người dùng CCCD và passport ở hai tài khoản phụ thuộc khả năng đối chiếu xuyên giấy tờ của provider và quy trình xử lý kết quả nghi trùng; DB không tự chứng minh được điều đó.

### 1. `AuthUsers` — schema đích

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh tài khoản. |
| `Email` | `varchar(254)` | Email liên hệ và đăng nhập. |
| `NormalizedEmail` | `varchar(254)` unique | Tra cứu và chống email trùng theo quy tắc chuẩn hóa đã đặc tả. |
| `DisplayName` | `varchar(100)` | Tên hiển thị do user chọn; không phải tên pháp lý. |
| `PasswordHash` | `text null` | Đăng nhập mật khẩu; null nếu chỉ dùng provider. |
| `Role` | `varchar(20)` NOT NULL, mặc định `Tenant` | Phân loại tài khoản. CHECK thuộc `Tenant`, `Landlord`, `Admin`. D57-146 và D57-149 quy định quyền theo workspace, hồ sơ và thao tác. |
| `CreatedAt` | `timestamptz` | Tính hạn tài khoản chưa xác minh email. |
| `VerifiedAt` | `timestamptz null` | Thời điểm Tronee công nhận email đã xác minh. Null trong lúc chờ xác minh. Kết quả KYC lưu tại `UserIdentities`. |
| `VerificationHash` | `text null` unique | Link xác minh email đang có hiệu lực. |
| `VerificationExpiresAt` | `timestamptz null` | Hạn link email đang có hiệu lực. |
| `LastVerificationSentAt` | `timestamptz null` | Mốc gần nhất Auth chấp nhận gửi link xác minh, dùng để áp giới hạn tối thiểu 60 giây giữa các lần gửi. |

Schema đích dùng `ExternalLogins` cho định danh Google. Chỉ áp dụng chuyển cột `GoogleSubject` và index cũ nếu có cơ sở kế thừa đã được kiểm chứng. Không thêm `IsKycVerified`, `IsLandlord`, `OnboardingStatus` hoặc profile chỉ để chép dữ liệu KYC. Khi triển khai, mã phát JWT và phản hồi user phải đọc `Role`.

Quy tắc Google đã chốt dùng các field xác minh email đã đặc tả. Với địa chỉ bên thứ ba, `VerifiedAt` giữ null cho đến khi link do Tronee gửi được xác minh. BE đánh giá `email_verified` và `hd` từ ID token hợp lệ tại thời điểm xử lý. Không cần thêm cột lưu các claim này. [Luồng Auth](../business-flow.md#2-tài-khoản-đăng-nhập-và-kyc).

### 2. `AuthSessions` — bổ sung dấu mốc MFA Admin (D57-149)

`Id uuid` PK; `UserId uuid` FK; `CreatedAt timestamptz`; `ExpiresAt timestamptz`; `RevokedAt timestamptz null`. Mỗi field đang phục vụ định danh, giới hạn hoặc thu hồi phiên. Một user có thể có nhiều phiên.

Bổ sung `AdminMfaVerifiedAt timestamptz null` cho thời điểm BE xác nhận MFA thành công trên phiên đang dùng (D57-149). Phiên cũ hoặc chưa xác minh MFA có giá trị null và chưa đủ điều kiện vào cổng Admin. BE kiểm lại phiên còn hiệu lực, trạng thái đăng ký MFA và quyền hiện hành. Khi đổi hoặc thu hồi đăng ký MFA, vô hiệu bằng chứng MFA của các phiên liên quan trong cùng transaction.

### 3. `RefreshCredentials` — giữ nguyên

`Hash text` PK; `SessionId uuid` FK; `UsedAt timestamptz null`. `UsedAt` phục vụ phát hiện dùng lại refresh token đã xoay; không nhập `user_tokens` của SmartRental.

### 4. `OutboxMessages` — dùng chung trong MVP

`OutboxMessages` thay `VerificationMails` trong schema đích. MVP dùng bảng chung cho email xác minh tài khoản, ba loại email thông báo nghiệp vụ và công việc sinh hợp đồng sau khi công nhận cọc. Foundation khởi tạo từ schema trống. `VerificationMails` chỉ là tình huống chuyển đổi nếu có một môi trường kế thừa.

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh công việc để xử lý, ghi log và tra cứu. |
| `Type` | `varchar(50)` | Chọn handler và cấu trúc payload. Phân biệt các loại email và công việc nội bộ `GenerateRentalContract`. |
| `RecipientUserId` | `uuid null` FK `AuthUsers.Id` | Bắt buộc với email để xác định người nhận và đếm lượt gửi lại. Null với công việc sinh hợp đồng. |
| `Payload` | `jsonb null` | Dữ liệu riêng theo `Type`. Email xác minh mang hash và nội dung chứa link đã mã hóa. Email nghiệp vụ mang tham chiếu sự kiện và đối tượng cần mở. Công việc sinh hợp đồng mang `RentalRequestId`. Xóa payload khi công việc kết thúc. |
| `DeduplicationKey` | `varchar(255)` | Định danh lần phát để sự kiện xử lý lại vẫn dùng cùng công việc. |
| `CreatedAt` | `timestamptz` | Xác định thời điểm xếp hàng và cửa sổ đếm lượt gửi lại. |
| `NextAttemptAt` | `timestamptz` | Mốc worker được lấy công việc để gửi hoặc thử lại. |
| `Attempts` | `int` | Đếm lần thực sự chạy handler để tính lịch thử lại và giới hạn số lần. |
| `CompletedAt` | `timestamptz null` | Thời điểm kết thúc xử lý. Null khi còn chờ hoặc sẽ thử lại. |
| `Outcome` | `varchar(16) null` | Kết quả cuối `Sent`, `Processed`, `Skipped` hoặc `Failed`. `Sent` ghi nhận dịch vụ gửi đã chấp nhận thư. `Processed` ghi nhận công việc nội bộ đã hoàn tất. |

- Unique `(Type, RecipientUserId, DeduplicationKey)` với `NULLS NOT DISTINCT`. Email nghiệp vụ dùng định danh ổn định của lần phát sự kiện. Email xác minh dùng định danh của lần cấp link. `GenerateRentalContract` dùng `RentalRequestId` làm khóa chống trùng. Worker lấy các dòng đến hạn theo `NextAttemptAt` bằng khóa dòng và `SKIP LOCKED`, với index cho các dòng chưa hoàn tất. `CompletedAt` và `Outcome` cùng có giá trị hoặc cùng null.
- Auth giữ giới hạn tối đa 5 lượt gửi lại được chấp nhận trong 24 giờ bằng `Type`, `RecipientUserId` và `CreatedAt`. Giữ các dòng cần đếm hết cửa sổ này, kể cả khi payload đã được xóa. Với email nghiệp vụ, giữ khóa chống trùng trong khoảng thời gian sự kiện nguồn còn có thể được phát lại.
- Nếu phát hiện môi trường kế thừa, migration phải bảo toàn thư chưa xử lý, dữ liệu bảo vệ link, lịch thử lại, số lần thử và các dòng còn dùng để tính giới hạn gửi lại. Chuyển cả nguồn ghi và worker sang outbox trước khi gỡ `VerificationMails`. [Luồng gửi email](../business-flow.md#thông-báo).

### 5. `ExternalLogins` — mới

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `UserId` | `uuid` FK | Tài khoản Tronee sở hữu liên kết. |
| `Provider` | `varchar(30)` | Phân biệt Google, Facebook và provider được hỗ trợ. |
| `ProviderSubject` | `varchar(255)` | Định danh ổn định do provider cấp. |

PK `(Provider, ProviderSubject)`; unique `(UserId, Provider)` nếu mỗi user liên kết tối đa một tài khoản của mỗi provider. Không có `Id`, email, tên, avatar, `LastUsedAt` hoặc `LinkedAt` vì chưa có hành vi nào cần các field đó. Chỉ nhận `Provider` thuộc tập provider được tích hợp.

### 6. `UserIdentities` — mới, kết quả KYC hiện hành

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `UserId` | `uuid` PK/FK | Tối đa một danh tính hiện hành/user. |
| `Provider` | `varchar(30)` | Nơi tạo kết quả KYC và tra cứu chứng cứ. |
| `ProviderReference` | `varchar(255)` | Tham chiếu kết quả cuối ở provider sau khi phiên tạm được dọn. |
| `LegalName` | `varchar(150)` | Tên pháp lý đã xác minh để chụp vào hợp đồng; khác `DisplayName`. |
| `DocumentType` | `varchar(30)` | Quy tắc chuẩn hóa số và hiệu lực giấy tờ. |
| `IssuingCountry` | `varchar(2)` | Cùng loại giấy tờ xác định không gian định danh của số. |
| `DocumentNumberCiphertext` | `bytea` | Số giấy tờ hiện hành được mã hóa để dùng khi nghiệp vụ cần đọc lại. Blob chứa nonce và tag xác thực. |
| `DocumentEncryptionKeyId` | `varchar(50)` | Chọn đúng khóa giải mã khi xoay khóa. |
| `DocumentFingerprint` | `bytea` | FK tới claim của giấy tờ hiện hành; dùng HMAC để kiểm tra trùng. |
| `DocumentExpiresOn` | `date` | Kiểm tra giấy tờ còn hạn tại thời điểm giao dịch; giai đoạn đầu chỉ nhận giấy tờ có hạn xác định. |
| `VerifiedAt` | `timestamptz` | Thời điểm kết quả KYC có hiệu lực. |
| `RevokedAt` | `timestamptz null` | Vô hiệu hóa kết quả trước hạn mà vẫn giữ được trạng thái để xử lý. |

Không lưu `IsExpired` hoặc `IsKycVerified`; điều kiện hiện hành là có hàng này, `RevokedAt IS NULL` và `DocumentExpiresOn` chưa qua ngày hiệu lực. Không lưu DOB, giới tính, ảnh, OCR thô, số giấy tờ dạng rõ hoặc bản giấy tờ cũ có thể giải mã khi chưa có nghiệp vụ yêu cầu. Mã hóa có xác thực ở tầng ứng dụng; khóa mã hóa và HMAC riêng, nằm ngoài database. `ProviderReference` có thể bằng mã inquiry/session cuối, nhưng được giữ vì các dòng `KycSessions` kết thúc có thể được dọn.

Unique `(Provider, ProviderReference)` để cùng một kết quả provider không cấp KYC cho hai tài khoản. `DocumentNumberCiphertext` và `DocumentEncryptionKeyId` phải cùng có giá trị; phiên bản định dạng ciphertext nằm trong blob. Chỉ dùng kết quả provider trả giấy tờ còn hiệu lực theo chính sách đã chọn.

### 7. `KycSessions` — mới, phiên provider đang hoặc vừa xử lý

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Tạo định danh nội bộ trước khi provider trả mã và đối chiếu thao tác đồng thời. |
| `UserId` | `uuid` FK | User thực hiện KYC. |
| `Provider` | `varchar(30)` | Nơi phiên đang chạy. |
| `ProviderSessionId` | `varchar(255) null` | Tiếp tục phiên và đối chiếu webhook; null trước khi provider trả mã. |
| `Status` | `varchar(30)` | Trạng thái phiên như `Starting`, `InProgress`, `NeedsReview`, `Succeeded`, `Failed`, `Cancelled`, `Expired`. |
| `StartedAt` | `timestamptz` | Xử lý phiên bỏ dở. |
| `ExpiresAt` | `timestamptz null` | Biết khi nào phiên provider không thể tiếp tục. |
| `CompletedAt` | `timestamptz null` | Đóng phiên và xác định thời điểm dọn dữ liệu. |

Unique `(Provider, ProviderSessionId)` khi mã đã có; unique partial `UserId WHERE CompletedAt IS NULL`. Phiên kết thúc được giữ đủ để xử lý callback lặp rồi dọn theo thời hạn vận hành, không dùng làm lịch sử KYC dài hạn. Callback chỉ được thay `UserIdentities` nếu thuộc đúng phiên mở của user và kết quả cuối hợp lệ. `NeedsReview` không cấp KYC. Tronee chỉ chấp nhận kết quả cuối sau khi provider xử lý dấu hiệu trùng người theo cấu hình tích hợp đã kiểm chứng.

### 8. `IdentityDocumentClaims` — mới, giữ quyền gắn giấy tờ

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `DocumentFingerprint` | `bytea` PK | HMAC của `IssuingCountry + DocumentType + số đã chuẩn hóa`; unique toàn hệ thống theo giấy tờ. |
| `UserId` | `uuid` FK | Tài khoản được gắn giấy tờ. |
| `ClaimedAt` | `timestamptz` | Xác định thời điểm gắn đầu tiên khi xử lý tranh chấp và thời hạn lưu. |

Không lưu số giấy tờ cũ có thể giải mã ở bảng này. Khi user xác minh bằng giấy tờ mới, thêm claim mới và giữ claim cũ để giấy tờ cũ không gắn sang tài khoản khác. Nếu fingerprint đã thuộc user khác, không cấp KYC tự động. Việc xóa tài khoản và lưu claim lâu dài cần chính sách lưu giữ riêng. Có thêm unique `(UserId, DocumentFingerprint)` để FK kép `(UserId, DocumentFingerprint)` từ `UserIdentities` trỏ tới claim thuộc **chính user đó**, không chỉ trỏ theo fingerprint. FK `UserId` của claim phải chặn xóa vật lý user khi claim vẫn cần được giữ.

### Ranh giới kiểm chứng trước migration

1. Provider KYC được chọn phải trả được số, loại, nước cấp và hạn giấy tờ đã xác minh; nếu không, Tronee không thể thực hiện unique fingerprint và điều kiện hết hạn như thiết kế.
2. Một giấy tờ dùng ở hai tài khoản bị DB từ chối kể cả khi giấy tờ không còn là giấy tờ hiện hành của tài khoản đầu.
3. CCCD và passport của cùng người có fingerprint khác nhau. Chỉ chấp nhận KYC tài khoản thứ hai sau khi kiểm tra tín hiệu trùng người từ provider; tính năng và phạm vi kiểm tra đó phải được xác nhận trước khi hứa bảo đảm một người/một tài khoản.
4. Xác minh lại thành công thay kết quả hiện hành và thêm claim trong một transaction; thất bại không thay `UserIdentities`. Giấy tờ hết hạn không đổi role và không hủy hợp đồng hiện có.

Chưa thay đổi entity, migration, dữ liệu hoặc cấu hình provider trong repo.

### 9. `AdminPermissionGrants` — đề xuất schema đích (D57-149)

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh lần cấp quyền để audit và thu hồi. |
| `AdminUserId` | `uuid` NOT NULL FK → `AuthUsers.Id` | Tài khoản Admin nhận quyền. |
| `Permission` | `varchar(50)` NOT NULL | Mã thao tác từ danh mục BE, tách các quyền nhạy cảm như đọc giấy tờ, đối soát, duyệt ngoại lệ và duyệt chi. |
| `ScopeType` | `varchar(30)` NOT NULL | Loại phạm vi do BE định nghĩa, ví dụ `RentalProperty`, `SupportCase` hoặc `Global` cho thao tác được phép cấp toàn hệ thống. |
| `ScopeId` | `uuid` NULL | Đối tượng hoặc hồ sơ thuộc phạm vi. Null chỉ dùng với `Global`. |
| `GrantedAt` | `timestamptz` NOT NULL | Thời điểm cấp. |
| `RevokedAt` | `timestamptz` NULL | Thu hồi quyền, giữ lịch sử lần cấp. |

CHECK cặp `ScopeType`/`ScopeId` và `RevokedAt >= GrantedAt` nếu đã thu hồi. Unique partial trên `(AdminUserId, Permission, ScopeType, ScopeId) NULLS NOT DISTINCT WHERE RevokedAt IS NULL`. BE kiểm kiểu phạm vi và đối tượng theo mã quyền, kiểm Admin còn đủ điều kiện và áp dụng tách nhiệm vụ khi luồng yêu cầu. Cấp/thu hồi quyền và audit tương ứng ghi cùng transaction. Phải cấp rõ từng quyền cần dùng cho Admin hiện có khi chuyển tiếp. Danh mục mã và phạm vi cụ thể do TL thống nhất khi triển khai (D57-149).

### 10. `AdminMfaEnrollments` — đề xuất schema đích (D57-149)

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `AdminUserId` | `uuid` PK, FK → `AuthUsers.Id` | Đăng ký MFA hiện hành của từng Admin. |
| `Method` | `varchar(30)` NOT NULL | Phương thức xác minh đã cấu hình. |
| `Status` | `varchar(20)` NOT NULL | `Pending`, `Active` hoặc `Disabled`. |
| `CredentialRef` | `varchar(255)` NULL | Tham chiếu mờ đến chứng cứ xác thực tại nơi quản lý bảo vệ. |

Đăng ký `Active` cần chứng cứ xác thực hợp lệ và tham chiếu tương ứng. Không lưu bí mật MFA, mã khôi phục hoặc mã xác thực dạng rõ trong bảng, phiên hay audit. Việc kích hoạt, đặt lại và vô hiệu đăng ký phải có audit, kiểm quyền và thu hồi bằng chứng MFA cũ. Phương thức và quy trình khôi phục cần TL duyệt trước khi triển khai (D57-149).

### 11. `AdminAuditEvents` — đề xuất schema đích (D57-149)

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh bất biến của sự kiện. |
| `ActorUserId` | `uuid` NOT NULL FK → `AuthUsers.Id` | Admin thực hiện. |
| `OccurredAt` | `timestamptz` NOT NULL | Giờ server khi thực hiện. |
| `Action` | `varchar(50)` NOT NULL | Thao tác và kết quả, gồm xem dữ liệu hạn chế, cấp quyền và quyết định ngoại lệ. |
| `TargetType` | `varchar(30)` NOT NULL | Loại đối tượng hoặc hồ sơ được thao tác. |
| `TargetId` | `uuid` NULL | Định danh đối tượng khi có, hoặc định danh hồ sơ chứa quyết định. |
| `Reason` | `text` NOT NULL | Căn cứ tác nghiệp đã tối thiểu hóa. Phê duyệt ngoại lệ lưu tham chiếu đến chứng cứ quyết định được phép. |

Bảng append-only. Quyền ghi của ứng dụng chỉ cho thêm bản ghi, không sửa, xóa hoặc cascade xóa audit. Ghi audit cùng transaction khi thao tác làm thay đổi dữ liệu. Với lượt xem dữ liệu hạn chế, ghi vết trước khi trả dữ liệu. Giới hạn người đọc audit, tránh sao chép bí mật, giấy tờ hay payload provider. Index `(ActorUserId, OccurredAt DESC, Id DESC)` và `(TargetType, TargetId, OccurredAt DESC, Id DESC)` để truy vết theo người và đối tượng (D57-149).

## 2. Địa giới, tài sản và phòng

Nguồn địa giới hành chính (tài liệu tham chiếu gốc: `administrative-schema.md`) và schema tài sản và phòng (tài liệu tham chiếu gốc: `rental-property-schema.md`).

### Quyết định nghiệp vụ

- Tronee dùng hai cấp địa giới: tỉnh/thành phố và xã/phường/đặc khu. Không tạo bảng quận/huyện.
- Khi bất động sản có `Status` thuộc `Hidden`, `Published` (đã duyệt), Landlord không được sửa địa chỉ đã khai: `AddressLine`, `WardCode`, `Latitude`, `Longitude`.
- Cập nhật địa giới do hệ thống thực hiện có thể đổi tên hiển thị hoặc ánh xạ `WardCode` của bất động sản đã duyệt **mà không duyệt lại**. `Status`, người duyệt và thời điểm duyệt không đổi vì đây không phải yêu cầu sửa từ Landlord.
- Địa chỉ hiện hành của bất động sản được dựng từ dữ liệu địa giới hiện hành. Hợp đồng/tài liệu đã phát hành giữ snapshot địa chỉ tại thời điểm phát hành.

### Bảng đích tối thiểu

| Bảng | Field | Lý do |
| --- | --- | --- |
| `AdministrativeProvinces` | `Code varchar(20)` PK | Mã địa giới cấp tỉnh từ bộ dữ liệu chuẩn; chuỗi để giữ số 0 đầu. |
| | `Name varchar(255)` | Tên hiển thị hiện hành, gồm tiền tố chính thức nếu nguồn cung cấp. |
| | `IsActive bool` | Quyết định có được chọn cho địa chỉ mới. False không làm mất khả năng đọc địa chỉ cũ. |
| `AdministrativeWards` | `Code varchar(20)` PK | Mã địa giới cấp xã. |
| | `ProvinceCode varchar(20)` FK | Xác định đúng tỉnh/thành của ward. |
| | `Name varchar(255)` | Tên hiển thị hiện hành. |
| | `IsActive bool` | Quyết định có được chọn cho địa chỉ mới. |
| `RentalProperties` (phần địa chỉ) | `AddressLine text` | Số nhà/đường/địa chỉ chi tiết do Landlord khai trước duyệt. |
| | `WardCode varchar(20)` FK | Mã xã/phường/đặc khu; tỉnh suy ra từ ward. |
| | `Latitude numeric(10,7)` | Vị trí ghim trên bản đồ, phục vụ tìm kiếm theo bán kính. |
| | `Longitude numeric(10,7)` | Kinh độ của cùng vị trí. |

`AdministrativeWards.ProvinceCode` FK đến tỉnh `ON DELETE RESTRICT`; `RentalProperties.WardCode` FK đến ward `ON DELETE RESTRICT`. `Code` và `Name` không được rỗng sau trim. Chỉ dùng mã từ một bộ dữ liệu chuẩn nhất quán; không trộn mã từ các nguồn khác nhau có quy tắc khác nhau. Chưa thêm `Type`, `CreatedAt`, `UpdatedAt` vào từng dòng catalog vì chưa có chức năng Tronee cần truy vấn chúng. Nguồn, phiên bản và thời điểm của **lần import** được lưu trong manifest/job triển khai, không lặp trên mọi dòng.

`RentalProperties` không lưu `ProvinceCode` hoặc `AddressDisplay` như nguồn dữ liệu thứ hai. API có thể nhận `provinceCode` để xác nhận lựa chọn từ UI, nhưng chỉ lưu `WardCode` sau khi kiểm tra cặp mã khớp và cả ward lẫn province active. Khi đọc, ghép `AddressLine`, ward name, province name. Snapshot địa chỉ của hợp đồng nằm trong hợp đồng, không nằm trên bất động sản.

### Quy tắc cập nhật

| Tình huống | Xử lý |
| --- | --- |
| Chủ sở hữu sửa địa chỉ khi bất động sản `Rejected` và cho phép chỉnh sửa | Kiểm tra mã tỉnh/ward active, cùng cặp cha-con; lưu `AddressLine`, `WardCode` và tọa độ hợp lệ. |
| Landlord sửa `AddressLine`, `WardCode` hoặc tọa độ khi bất động sản ở `Hidden`, `Published` | Từ chối, không thay bất động sản; không có luồng gửi duyệt lại địa chỉ từ Landlord. |
| Catalog chỉ đổi tên hoặc loại đơn vị, mã không đổi | Import cập nhật tên; bất động sản giữ `WardCode`, địa chỉ hiển thị theo tên mới; không đổi approval. |
| Mã ward cũ chuyển 1–1 sang mã mới với ánh xạ được xác nhận | Import tạo mã mới, cập nhật `WardCode` các bất động sản bị ảnh hưởng bằng thao tác hệ thống, rồi đánh mã cũ inactive; không đổi approval. Toàn bộ áp dụng trong transaction hoặc quy trình có checkpoint và đối soát. |
| Một mã cũ có thể thuộc nhiều mã mới, hoặc ánh xạ chưa xác định được cho từng bất động sản | Không tự chọn mã mới. Xác định lại địa chỉ từng bất động sản qua quy trình quản trị dữ liệu trước khi cập nhật; đây là chỉnh sửa hệ thống, không phải lần duyệt bất động sản mới. |
| Tắt mã tỉnh/ward còn bất động sản tham chiếu | Cho đánh inactive để chặn chọn mới; không xóa dòng và không làm đứt FK của bất động sản cũ. |

Việc chuyển mã phải đối soát số bất động sản trước/sau import và xác nhận mỗi bất động sản có một ward đích đúng. Không thay `ProvinceCode` của một ward đang được tham chiếu để âm thầm chuyển toàn bộ bất động sản sang tỉnh khác. Thao tác Landlord và thao tác import phải dùng hai đường ghi có quyền và điều kiện riêng; DB FK bảo vệ mã tồn tại, còn quyền sửa theo actor/trạng thái được kiểm tra ở use case.

### 1. `RentalPropertyTypes`

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Code` | `varchar(40)` PK | Mã ổn định để FK và xử lý nghiệp vụ. |
| `Name` | `varchar(100)` NOT NULL | Nhãn Admin cấu hình cho giao diện. |
| `RentalMode` | `varchar(20)` NOT NULL | `ByRoom` hoặc `WholeProperty`; xác định đối tượng thuê và quyền tạo phòng. |
| `IsActive` | `boolean` NOT NULL | Chặn dùng loại này để tạo tài sản mới mà vẫn giữ tham chiếu cũ. |

Ban đầu có `ROOMING_HOUSE / Khu trọ / ByRoom` và `ENTIRE_HOUSE / Nhà nguyên căn / WholeProperty`. Admin được đổi `Name`, `IsActive`; không đổi `Code` hoặc `RentalMode` khi loại đã được tham chiếu. `Name` không rỗng sau trim. Thêm mode mới cần triển khai nghiệp vụ tương ứng.

### 2. `RentalProperties`

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh tài sản. |
| `OwnerUserId` | `uuid` FK → `AuthUsers` | Người sở hữu; người tạo khu đầu tiên vẫn đang là Tenant. |
| `PropertyTypeCode` | `varchar(40)` FK → `RentalPropertyTypes.Code` | Xác định loại và cách cho thuê. |
| `Name` | `varchar(255)` NOT NULL | Tên khu trọ/nhà nguyên căn do chủ sở hữu đặt. |
| `Description` | `text` NOT NULL | Nội dung giới thiệu và thông tin chi tiết cho người thuê. |
| `RulesText` | `text` NULL | Nội quy hiện hành áp dụng cho tài sản và các phòng thuộc khu trọ; null khi chủ trọ chưa thiết lập. |
| `AddressLine` | `text` NOT NULL | Địa chỉ chi tiết đã khai. |
| `WardCode` | `varchar(20)` FK → `AdministrativeWards.Code` | Địa giới cấp xã; tỉnh và địa chỉ hiển thị được suy ra. |
| `Latitude` | `numeric(10,7)` NOT NULL | Ghim vị trí trên bản đồ và làm dữ liệu gốc cho tìm kiếm theo bán kính. |
| `Longitude` | `numeric(10,7)` NOT NULL | Cặp kinh độ của vị trí bản đồ. |
| `RejectedReason` | `text` NULL | Lý do của quyết định từ chối gần nhất; null ở trạng thái khác. |
| `ReviewedByAdminId` | `uuid` NULL, FK → `AuthUsers` | Admin đưa ra quyết định gần nhất. |
| `ReviewedAt` | `timestamptz` NULL | Thời điểm quyết định gần nhất. |
| `Status` | `varchar(20)` NOT NULL, mặc định `Pending` | Một vòng đời: `Pending`, `Rejected`, `Hidden`, `Published`. |
| `MonthlyRent` | `numeric(14,2)` NULL | Giá tháng hiện hành khi `RentalMode = WholeProperty`; null khi `ByRoom`. |
| `CreatedAt` | `timestamptz` NOT NULL | Thời điểm tạo hồ sơ và thứ tự quản lý. |
| `UpdatedAt` | `timestamptz` NOT NULL | Thời điểm thay đổi hiện hành để quản lý và đồng bộ. |
| `PublishedAt` | `timestamptz` NULL | Lần công khai gần nhất, dùng làm thứ tự tin nhà nguyên căn ở trang tìm phòng. Giữ nguyên khi ẩn; null khi chưa từng công khai, hoặc khi tin đã ẩn từ trước lúc cột này được thêm. |
| `DeletedAt` | `timestamptz` NULL | Xóa mềm tài sản đã từng có phòng/giao dịch mà vẫn giữ FK lịch sử. |

`Name`, `Description`, `AddressLine` không rỗng sau trim. `RulesText` là văn bản tùy chọn, trim và lưu null nếu bỏ trống; khác `Description` vì chứa quy tắc người thuê cần tuân thủ. Giai đoạn đầu không tạo `RentalPropertyRules` hay PDF nội quy riêng. Khi nội quy được đưa vào hợp đồng, hợp đồng giữ snapshot của văn bản tại thời điểm giao kết; sửa `RulesText` hiện hành không thay đổi hợp đồng đã lập. `Latitude` trong `[-90,90]`, `Longitude` trong `[-180,180]`; hai tọa độ biểu thị một vị trí thực và bị khóa với Landlord sau duyệt. `MonthlyRent` null hoặc dương; tài sản `WholeProperty` phải có giá dương trước khi `Published`. `Pending` là chờ duyệt; `Rejected` là bị từ chối; `Hidden`, `Published` đều là **đã được duyệt**. `Rejected` cần lý do, reviewer và thời điểm; hai trạng thái đã duyệt cần reviewer/thời điểm và `RejectedReason = NULL`; `Pending` không có bộ field quyết định. Duyệt tài sản đầu tiên (`Pending → Hidden`) và đổi role Tenant → Landlord là một transaction, chỉ một lệnh duyệt `Pending` được thắng. Địa chỉ và loại bị khóa với Landlord từ khi tài sản vào một trong hai trạng thái đã duyệt; hệ thống vẫn cập nhật mã ward theo nhóm địa giới mà không duyệt lại.

Với mọi loại `RentalProperty`, người tạo phải cung cấp giấy tờ chứng minh quyền sở hữu hoặc quyền cho thuê tài sản; lưu chứng cứ private ở nhóm `RentalPropertyLegalDocuments`, không thêm cột file lên `RentalProperties` hoặc `ListingMedia` công khai. Quy tắc này áp dụng cho Khu trọ, Nhà nguyên căn và Căn hộ nếu được bổ sung vào catalog sau này. Do vòng đời hiện tại tạo thẳng bản ghi `Pending`, chứng cứ cần được gắn cùng thao tác tạo và Admin kiểm tra trước khi duyệt. Danh mục chứng cứ theo ba tư cách người nộp hồ sơ đã chốt trong [luồng giấy tờ tài sản và KYC](../business-flow.md#giấy-tờ-tài-sản-và-kyc).

### 3. `Rooms`

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh phòng, ổn định cho giao dịch thuê. |
| `RentalPropertyId` | `uuid` FK → `RentalProperties` | Phòng thuộc một tài sản loại `ByRoom`. |
| `RoomNumber` | `varchar(50)` NOT NULL | Nhận diện phòng trong khu; unique theo tài sản. |
| `Floor` | `int` NOT NULL | Cho người thuê biết phòng nằm ở tầng nào; số âm có thể biểu diễn tầng hầm. |
| `AreaM2` | `numeric(8,2)` NOT NULL | Diện tích phòng để người thuê so sánh và lọc. |
| `MaxOccupants` | `int` NOT NULL | Giới hạn số người và số mốc giá theo người. |
| `PricingMode` | `varchar(20)` NOT NULL | `Fixed` hoặc `ByOccupancy`; giữ lựa chọn cả khi phòng nháp chưa nhập giá. |
| `MonthlyRent` | `numeric(14,2)` NULL | Giá tháng hiện hành khi `Fixed`; null khi `ByOccupancy`. |
| `Status` | `varchar(20)` NOT NULL, mặc định `Available` | Trạng thái vận hành hiện tại của phòng: `Available`, `Reserved`, `Occupied`, `Maintenance` (tách cờ công khai/ẩn sang `IsPublished` theo D57-159). |
| `IsPublished` | `boolean` NOT NULL, mặc định `false` | Cờ hiển thị công khai tách khỏi trạng thái vận hành; phòng nháp mới tạo có `Status = Available` và `IsPublished = false` (D57-159). |
| `CreatedAt` | `timestamptz` NOT NULL | Thời điểm tạo phòng và thứ tự quản lý. |
| `UpdatedAt` | `timestamptz` NOT NULL | Thời điểm thay đổi hiện hành. |
| `PublishedAt` | `timestamptz` NULL | Lần gần nhất bật `IsPublished`, dùng làm thứ tự tin phòng ở trang tìm phòng. Ẩn rồi công khai lại tài sản cha không đổi mốc này. Null khi phòng chưa từng công khai, hoặc đã ẩn từ trước lúc cột này được thêm. |
| `DeletedAt` | `timestamptz` NULL | Xóa mềm phòng từng được tham chiếu bởi giao dịch/hợp đồng. |

`RoomNumber` không rỗng sau trim, unique không phân biệt hoa/thường trong cùng tài sản với `DeletedAt IS NULL`; `AreaM2 > 0`, `MaxOccupants > 0`. `MonthlyRent` null hoặc dương. `ByOccupancy` bắt buộc `MonthlyRent IS NULL`; `Fixed` không được có tier. Phòng `Fixed` phải có giá dương trước khi bật `IsPublished = true` (cho phép `MonthlyRent IS NULL` khi `IsPublished = false`). Chỉ tạo phòng dưới tài sản `ByRoom` đã duyệt; kiểm tra xuyên bảng trong use case ghi. `Status` biểu thị trạng thái vận hành hiện tại; hợp đồng/giữ chỗ là chứng cứ có thẩm quyền cho `Occupied`/`Reserved`. Khi nâng cấp từ dữ liệu cũ dùng `Status = 'Hidden'`, migration (`Up`) áp dụng hướng fail-closed (Q04, D57-159): (1) tài sản `Published` thiếu ảnh cover hoặc chính sách thuê, hoặc thuộc loại `WholeProperty` mà chưa có giá thuê dương, được chuyển về `Hidden` để chủ trọ công khai lại qua cổng Q04; (2) phòng `Status = 'Hidden'` chuyển sang `Status = 'Available'`, `IsPublished = false`; (3) phòng ở `Available`, `Reserved`, `Occupied`, `Maintenance` giữ nguyên trạng thái vận hành và chỉ nhận `IsPublished = true` khi đã đạt Q04 (phòng và tài sản cha chưa xóa, tài sản cha `Published`, có chính sách thuê, có ảnh cover phòng và giá hợp lệ theo `PricingMode`); các phòng còn lại nhận `IsPublished = false`. Chủ trọ bổ sung giá cho phòng kế thừa qua thao tác cập nhật giá phòng, dùng được ở mọi `Status` và không đổi `Status` hay `IsPublished`. `Down` kiểm toàn bộ trước khi cập nhật bất kỳ hàng nào và từ chối có kiểm soát, giữ nguyên dữ liệu, nếu: (a) có phòng chưa xóa, `IsPublished = false`, `Status` khác `Available`, thuộc tài sản cha chưa xóa đang `Published`; hoặc (b) có hàng, kể cả hàng xóa mềm, mà trạng thái dự kiến sau chuyển đổi (phòng `IsPublished = false` ở `Available` thành `Hidden`, các phòng khác giữ `Status`) vi phạm `CK_Rooms_Values` cũ, ví dụ phòng `Fixed` ẩn ở `Reserved` chưa có giá. Phòng `Fixed` ẩn ở `Available` chưa có giá trở thành `Hidden` nên vẫn hợp lệ với ràng buộc cũ.

### 4. `RoomPriceTiers`

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `RoomId` | `uuid` FK → `Rooms` | Phòng áp dụng mức giá. |
| `OccupantCount` | `int` | Số người ở ứng với mức giá. |
| `MonthlyRent` | `numeric(14,2)` | Giá tháng hiện hành tại mốc số người đó. |

PK `(RoomId, OccupantCount)`; `OccupantCount > 0`, `MonthlyRent > 0`. Chỉ có tier khi phòng ở mode `ByOccupancy`. Trước khi công khai, phải đủ một mức cho mỗi số người từ `1` đến `Rooms.MaxOccupants`; kiểm tra trong transaction vì ràng buộc trải nhiều hàng. Chuyển mode phải cập nhật room và xóa/thay tier trong cùng transaction. Giá trong yêu cầu thuê/hợp đồng là snapshot riêng, không lấy lại từ giá hiện hành.

### Vòng đời duyệt, vận hành và xóa mềm

Một `RentalProperties.Status` đủ cho vòng đời hiện tại vì sau khi duyệt, tài sản không quay lại chờ duyệt. Admin chuyển `Pending → Hidden` khi duyệt hoặc `Pending → Rejected` khi từ chối. Chủ sở hữu có thể sửa hồ sơ `Rejected` rồi gửi lại `Pending`; khi gửi lại, xóa bộ field quyết định gần nhất. Landlord chỉ được chuyển giữa `Hidden` và `Published` của tài sản mình sở hữu và chưa xóa. `ReviewedByAdminId`/`ReviewedAt` vẫn giữ quyết định duyệt khi Landlord đổi trạng thái vận hành. Không có field `ApprovalStatus`, `ReviewStatus` hoặc `IsPublished` song song.

Các chuyển trạng thái hợp lệ: `Pending → Hidden/Rejected` (Admin), `Rejected → Pending` (chủ hồ sơ gửi lại), `Hidden ↔ Published` (Landlord). `Status = Hidden/Published` là điều kiện suy ra `IsApproved = true` khi cần trả DTO hoặc lọc dữ liệu; không lưu thêm cờ này. Tài sản `Hidden` biến mất khỏi kênh công khai và chặn yêu cầu mới cho chính tài sản hoặc mọi phòng con.

| `RentalProperties.Status` | Ý nghĩa | Có hiển thị công khai? | Có nhận yêu cầu thuê mới? |
| --- | --- | --- | --- |
| `Pending` | Đang chờ Admin duyệt | Không | Không |
| `Rejected` | Admin từ chối | Không | Không |
| `Hidden` | Đã duyệt, chủ trọ chưa công khai/đang ẩn | Không | Không |
| `Published` | Đã duyệt, đang công khai | Có nếu chưa xóa | Có nếu còn khả dụng và mọi điều kiện giao dịch hợp lệ |

| `Rooms.Status` | Ai được chuyển trạng thái? | Có nhận yêu cầu thuê mới? |
| --- | --- | --- |
| `Available` (Phòng trống) | Trạng thái vận hành mặc định của phòng mới tạo (cùng `IsPublished = false`). Sau bàn giao, hệ thống cho khả dụng nếu đủ điều kiện vận hành và khoảng trống đủ thời hạn thuê tối thiểu. | Có nếu tài sản cha `Published`, `IsPublished = true` và toàn bộ khoảng ngày yêu cầu còn trống |
| `Reserved` (Đang giữ chỗ) | Không ai ghi vào cột. Hệ thống suy ra khi đọc, khi có giữ chỗ độc quyền hoặc cam kết tiếp theo chưa bắt đầu mà khoảng trống trước đó ngắn hơn thời hạn thuê tối thiểu. | Không cho yêu cầu xung đột |
| `Occupied` (Đang thuê) | Không ai ghi vào cột. Hệ thống suy ra khi đọc từ hợp đồng đã ký xong, từ ngày bắt đầu đến khi xác nhận bàn giao. | Không cho yêu cầu xung đột |
| `Maintenance` (Bảo trì) | Landlord chuyển từ phòng trống sang bảo trì và ngược lại | Không |

Cờ `Rooms.IsPublished` điều khiển hiển thị công khai độc lập với `Rooms.Status` (D57-159). Chủ trọ được ẩn (`IsPublished = false`) hoặc công khai (`IsPublished = true`, khi đủ điều kiện Q04) phòng ở mọi trạng thái vận hành mà không làm đổi `Reserved`, `Occupied`, `Maintenance` hay các cam kết thuê hiện có. Phòng chỉ xuất hiện công khai nếu tài sản cha ở `Published` và chưa xóa, đồng thời bản thân phòng chưa xóa và `IsPublished = true`. Phòng `Maintenance` có `IsPublished = true` vẫn hiển thị với nhãn tạm ngừng để người thuê có thể theo dõi, nhưng không nhận yêu cầu mới; `Reserved` và `Occupied` có `IsPublished = true` có thể hiển thị với nhãn tương ứng và chặn yêu cầu xung đột. Khi tắt `IsPublished = false`, phòng ở mọi trạng thái vận hành đều biến mất khỏi kênh công khai và chặn yêu cầu thuê mới; yêu cầu `Pending` được giữ và BE kiểm lại khả dụng trước khi accept. Nếu tài sản cha `Hidden`, mọi phòng con biến mất khỏi kênh công khai kể cả phòng có `IsPublished = true`. `Reserved` chỉ dùng khi một giao dịch thực sự giữ độc quyền phòng, không dùng cho mọi yêu cầu xem/thuê đang chờ. Landlord không được tự gán `Reserved` hoặc `Occupied`. `Reserved` được suy ra khi đọc từ các khoảng đang giữ, không ghi vào cột `Rooms.Status`: giá trị trả về là `Reserved` khi cột là `Available` và khoảng trống trước lượt giữ kế tiếp ngắn hơn thời hạn thuê tối thiểu; `Maintenance` giữ nguyên. Tạo/hủy giữ chỗ và cập nhật khoảng giữ phải cùng transaction. Trạng thái `Occupied`, và `Available` hoặc `Reserved` sau bàn giao, phải đổi cùng lúc với hợp đồng: các trạng thái này được suy ra từ chính hợp đồng khi đọc, tại cùng một nơi với `Reserved`, và không luồng nào ghi chúng vào cột `Rooms.Status`. Vì vậy không đọc thẳng cột để biết phòng đang thuê (HAND-05, HAND-06). Lệnh tạo giao dịch cũng kiểm tra ràng buộc không có giữ chỗ/hợp đồng xung đột, không chỉ tin vào `Status`. Khi chuyển phòng sang `Maintenance`, các yêu cầu mới bị từ chối; yêu cầu đã gửi trước đó cần quy tắc xử lý riêng, không tự động hủy hợp đồng. `Rooms.Status` là trạng thái hiện tại, không mô tả mọi khoảng trống/đặt trước trong tương lai.

Chỉ `RentalProperties` và `Rooms` có `DeletedAt`. Xóa mềm tài sản chặn công khai, tạo phòng và yêu cầu thuê mới cho toàn bộ phòng con mà không cần ghi `DeletedAt` lên từng phòng. Xóa mềm một phòng không xóa tài sản cha. Không cho xóa mềm khi còn nghĩa vụ thuê/hợp đồng đang hiệu lực hoặc cam kết giữ chỗ trong tương lai; lịch sử vẫn tham chiếu đến bản ghi đã xóa mềm. `RentalPropertyTypes` dùng `IsActive` để ngừng chọn mới và giữ FK cũ. `RoomPriceTiers` chỉ là giá hiện hành: khi đổi mode/giá có thể thay hoặc xóa vật lý trong transaction, vì giá đã thỏa thuận nằm trong snapshot giao dịch.

## 3. Tiện ích, media và tương tác

Nguồn tiện ích (tài liệu tham chiếu gốc: `amenity-schema-analysis.md`), media (tài liệu tham chiếu gốc: `property-image-schema-analysis.md`) và yêu thích và đánh giá (tài liệu tham chiếu gốc: `listing-engagement-schema-analysis.md`).

### Catalog và liên kết tiện ích

| Bảng đề xuất | Vai trò | Fields lõi nếu triển khai |
| --- | --- | --- |
| `Amenities` | Catalog do Admin quản lý | `Id int` PK, `Name varchar(100)`, `Scope varchar(10)` (`Property`, `Room`, `Both`), `IconKey varchar(512)`, `IsActive bool` |
| `RentalPropertyAmenities` | Tiện ích áp dụng ở cấp bất động sản | `RentalPropertyId uuid` FK, `AmenityId int` FK; PK kép |
| `RoomAmenities` | Tiện ích chỉ áp dụng cho một phòng | `RoomId uuid` FK, `AmenityId int` FK; PK kép |

Hai bảng nối vẫn cần thiết dù quan hệ không có thuộc tính riêng. Mỗi dòng biểu diễn một liên kết hiện hành: cặp `(RentalPropertyId, AmenityId)` hoặc `(RoomId, AmenityId)`. Một tài sản/phòng có nhiều tiện ích và một tiện ích được dùng ở nhiều tài sản/phòng; không cột FK đơn nào trên hai bảng chính biểu diễn được cả hai chiều. PK kép bảo đảm một tiện ích chỉ được gắn một lần vào cùng đối tượng; hai FK giữ toàn vẹn tham chiếu. Không tạo `Id` riêng cho bảng nối. Lưu danh sách ID trong array/JSON sẽ làm việc kiểm tra FK, chống trùng và truy vấn lọc theo tiện ích kém trực tiếp. Gộp hai bảng nối thành một bảng có hai FK nullable cũng làm ràng buộc và truy vấn phức tạp hơn mà không giảm số quan hệ cần lưu.

`RentalPropertyAmenities` thay tên `rooming_house_amenities` để gắn được cả Khu trọ, Nhà nguyên căn và loại sau này. Nhà nguyên căn chỉ gắn tiện ích ở cấp `RentalProperties`, vì không có phòng con. Với Khu trọ, hai bảng nối biểu diễn hai phát biểu khác nhau: tiện ích cấp khu dùng chung/áp dụng cho mọi phòng, tiện ích cấp phòng chỉ có ở phòng được gắn. Cùng một mục catalog có thể được gắn ở cả hai cấp, nhưng không tự nhân bản các dòng liên kết.

**Quy tắc đã chốt:** mỗi phòng thuộc Khu trọ thừa hưởng tiện ích chung từ `RentalPropertyAmenities` của tài sản cha. Chủ trọ chỉ cấu hình thêm tiện ích riêng trong `RoomAmenities`. Ví dụ Khu trọ có WiFi và máy giặt dùng chung, phòng A có thêm điều hòa riêng: phòng A có hiệu lực cả ba tiện ích. Phòng không được sửa/xóa hai tiện ích chung trong luồng chỉnh sửa phòng; phải sửa ở tài sản cha.

Thừa hưởng được tính khi đọc, **không sao chép dòng** từ `RentalPropertyAmenities` sang mọi `RoomAmenities`. Khi tiện ích chung được thêm/bỏ ở Khu trọ, danh sách hiệu lực của mọi phòng thay đổi theo; các tiện ích riêng vẫn giữ nguyên. `RoomAmenities` chỉ lưu những gì thật sự thuộc riêng phòng. Nhà nguyên căn không có phòng con, nên toàn bộ tiện ích của nó nằm ở `RentalPropertyAmenities`.

API/màn hình chỉnh sửa phòng nên trả hai danh sách có nguồn rõ ràng: `sharedAmenities` lấy từ tài sản cha và hiển thị chỉ đọc, `privateAmenities` lấy từ `RoomAmenities` và được chỉnh sửa. Khi tìm kiếm theo tiện ích phòng, dùng hợp của hai nguồn cho **cùng một phòng**; nếu cùng `AmenityId` có ở cả hai nguồn thì bộ lọc chỉ tính một lần. Ở trang chi tiết có thể giữ hai nhóm để người thuê biết tiện ích chung hay riêng.

### Quy tắc ghi và tìm kiếm đề xuất

1. Admin tạo/đổi tên/tắt tiện ích và chọn `Scope`. Không xóa vật lý catalog đã được tham chiếu. Không thu hẹp scope khi còn liên kết ở cấp sẽ bị cấm; việc kiểm tra và cập nhật phải tránh ghi đồng thời.
2. Landlord chỉ gắn/bỏ tiện ích trên bất động sản hoặc phòng thuộc mình, không bị xóa mềm và ở trạng thái cho phép sửa. Chỉ tạo liên kết tới catalog `IsActive = true` và scope cho phép cấp đích. PK kép chặn gắn trùng.
3. Tắt catalog chặn gắn mới; dữ liệu đã gắn vẫn đọc được. Đổi tên catalog cập nhật nhãn hiện hành, không cần viết lại bảng nối.
4. Với bộ lọc nhiều tiện ích phòng, các điều kiện về giá, diện tích, trạng thái, `IsPublished = true` và **tất cả tiện ích hiệu lực** (chung + riêng) phải cùng khớp một phòng; phòng ẩn không được làm tài sản trúng bộ lọc (D57-159). Không dùng nhiều mệnh đề `Rooms.Any(...)` độc lập khiến các phòng khác nhau cùng làm một tài sản trúng kết quả.
5. Phòng `Maintenance` đang bật `IsPublished = true` có thể vẫn hiện trong kết quả xem/theo dõi nếu bộ lọc không yêu cầu “còn trống”; bộ lọc “có thể thuê ngay” chỉ nhận phòng thực sự khả dụng. Tài sản `Hidden` và phòng ẩn (`IsPublished = false`) không hiện công khai (D57-159).

### `ListingMedia`

| Bảng | Field | Lý do |
| --- | --- | --- |
| `ListingMedia` | `Id uuid` PK | Định danh ổn định để thay, xóa hoặc chọn đúng mục media. |
| | `RentalPropertyId uuid` NULL, FK | Ảnh thuộc tài sản, bao gồm cả Nhà nguyên căn; null nếu ảnh thuộc phòng. |
| | `RoomId uuid` NULL, FK | Ảnh thuộc phòng; null nếu ảnh thuộc tài sản. |
| | `ObjectKey text` | Tham chiếu file trong storage; API sinh URL trả FE. |
| | `MediaType varchar(20)` | Cho FE biết phải hiển thị ảnh thường, ảnh 360 độ hay video. |
| | `IsCover boolean` | Chọn ảnh bìa của tài sản/phòng mà không quản lý thứ tự các ảnh còn lại. |

CHECK bắt buộc **đúng một** trong `RentalPropertyId`, `RoomId` khác null; cả hai là FK thật. `ObjectKey`, `MediaType` và `IsCover` không null; `ObjectKey` unique toàn bảng. `MediaType` nhận `Image`, `Panorama360`, `Video`; ở giai đoạn đầu API chỉ nhận `Image` cho đến khi luồng upload và FE hỗ trợ hai loại còn lại. Hai unique index có điều kiện, lần lượt trên `RentalPropertyId` và `RoomId` với điều kiện `IsCover = true`, bảo đảm **tối đa một** ảnh bìa cho mỗi gallery. Đề xuất CHECK `IsCover = true` chỉ khi `MediaType = Image`. DB không thể bảo đảm đơn giản rằng một gallery có ảnh thì **phải có** ảnh bìa; use case tạo ảnh đầu tiên, đổi hoặc xóa ảnh bìa phải giữ quy tắc này trong transaction. Các ảnh không phải bìa không có thứ tự do Landlord chỉnh; API có thể trả chúng theo `Id` để kết quả ổn định. Backend tạo/kiểm tra key thuộc đúng upload và đúng chủ sở hữu trước khi lưu; DB không tự xác minh file tồn tại trong storage.

### Luồng và quy tắc

1. Landlord quản lý media của tài sản/phòng mình sở hữu. Hai gallery riêng về mặt truy vấn và giao diện, cùng lưu trong `ListingMedia` theo owner FK. Nhà nguyên căn không có gallery phòng.
2. Landlord upload ảnh hợp lệ, backend kiểm tra object/phiên upload và quyền sở hữu, rồi gắn key vào gallery. Ảnh đã gắn vào tài sản `Published`, hoặc vào phòng có `IsPublished = true` thuộc tài sản `Published`, xuất hiện công khai ngay sau khi ghi DB thành công, không thay `RentalProperties.Status` và không tạo trạng thái duyệt ảnh.
3. Ảnh thường đầu tiên được gắn vào một gallery trở thành ảnh bìa. Landlord có thể chọn ảnh thường khác làm bìa; cập nhật bìa cũ và mới trong một transaction, khóa gallery khi cần chống hai yêu cầu đồng thời. Xóa ảnh bìa khi vẫn còn ảnh thường khác phải chỉ định hoặc tự chọn ảnh bìa thay thế trong cùng transaction; không để gallery công khai có ảnh mà không có bìa. Thêm, bớt hoặc thay ảnh không được làm lộ file chưa ghi thành công. Nếu ghi DB thất bại, gallery và ảnh bìa cũ vẫn giữ nguyên; file upload thừa được dọn sau. Nếu dọn file cũ thất bại, liên kết DB vẫn là nguồn gallery hiện hành và có thể dọn lại.
4. Đổi hoặc xóa ảnh khi đã có yêu cầu thuê/hợp đồng không sửa snapshot pháp lý đã phát sinh. Việc thay ảnh không làm thay đổi địa chỉ/tọa độ đã khóa sau duyệt.
5. Gallery và URL ảnh trả qua API công khai dùng cùng cổng hiển thị của đối tượng chủ: ảnh tài sản chỉ hiện khi tài sản `Published` và chưa xóa; ảnh phòng chỉ hiện khi tài sản cha `Published`, phòng chưa xóa và `IsPublished = true` (D57-159). Khi tài sản bị ẩn, phòng bị tắt `IsPublished` hoặc bị xóa mềm, ảnh không hiện công khai; bật lại cờ khi tài sản cha vẫn `Published` thì ảnh hiện lại. Không cần ghi trạng thái riêng lên từng ảnh.

### `FavoriteListings`

SmartRental lưu `(UserId, RoomingHouseId, CreatedAt)` với PK kép; chỉ lưu Khu trọ và chỉ liệt kê mục vẫn công khai. Điểm tốt là một người không lưu trùng cùng khu và có thời điểm để xếp danh sách. Giới hạn là không thể lưu một phòng cụ thể đang `Maintenance`; nút toggle cũng dễ tạo kết quả ngược ý định khi hai yêu cầu lặp hoặc đồng thời.

**Đã triển khai:** cho phép lưu cả tài sản lẫn phòng cụ thể trong một bảng `FavoriteListings`.

| Field | Lý do |
| --- | --- |
| `Id uuid` PK | Bảng có hai owner FK nullable nên cần khóa ổn định cho ORM và thao tác xóa. |
| `UserId uuid` FK | Người lưu chỗ thuê; role Landlord vẫn có quyền lưu như người thuê. |
| `RentalPropertyId uuid` NULL, FK | Lưu cả khu trọ hoặc nhà nguyên căn. |
| `RoomId uuid` NULL, FK | Theo dõi đúng phòng, kể cả phòng `Maintenance` còn công khai (`IsPublished = true`). |
| `CreatedAt timestamptz` | Sắp danh sách theo thời điểm người dùng lưu chỗ thuê. |

CHECK đúng một trong hai FK đối tượng khác null. Hai unique index có điều kiện trên `(UserId, RentalPropertyId)` và `(UserId, RoomId)` chặn lưu trùng. Index `(UserId, CreatedAt DESC, Id DESC)` phục vụ danh sách đã lưu theo trang. Ba FK dùng Restrict, vì bản ghi được tham chiếu không bị xóa vật lý. Không thêm `IsActive` hoặc `DeletedAt`: bỏ yêu thích là xóa liên kết hiện hành. Lưu và gỡ là hai hành động tường minh, không toggle; lặp lại cho cùng kết quả. Khi tài sản chuyển `Hidden`, giữ liên kết nhưng không trả nội dung bị ẩn ở API công khai; khi trở lại `Published`, mục lưu có thể xuất hiện lại. Khi phòng bị ẩn (`IsPublished = false`), giữ liên kết lưu nhưng không trả nội dung phòng ở API công khai; khi phòng công khai lại, mục lưu có thể xuất hiện lại (D57-159). Phòng `Maintenance` tiếp tục xem được khi tài sản cha `Published` và phòng có `IsPublished = true`, nhưng không gửi yêu cầu thuê mới.

### `RentalPropertyReviews`

| Field | Kiểu | Vai trò |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh đánh giá. |
| `RentalContractId` | `uuid` FK | Nguồn xác định hợp đồng và tài sản được đánh giá. |
| `ReviewerUserId` | `uuid` FK | Tác giả và chủ thể kiểm tra quyền. |
| `Rating` | `smallint` | Số sao từ 1 đến 5. |
| `Comment` | `text null` | Bình luận tùy chọn. |
| `Status` | `varchar(20)` | `Visible`, `RemovedByAuthor`, `HiddenByAdmin`. |
| `CreatedAt` | `timestamptz` | Thời điểm tạo đánh giá. |
| `ModeratedByAdminId` | `uuid null` FK | Admin đã ẩn nội dung. |
| `ModeratedAt` | `timestamptz null` | Thời điểm quyết định ẩn. |
| `ModerationReason` | `text null` | Căn cứ ẩn nội dung. |

Người thuê chính và người ở cùng có tài khoản đủ điều kiện khi đã bắt đầu cư trú theo hợp đồng. Unique `(RentalContractId, ReviewerUserId)` áp dụng cả khi đánh giá đã gỡ hoặc ẩn. Hợp đồng khác đủ điều kiện có thể có đánh giá riêng. Chỉ `Visible` hiển thị công khai. Admin ghi đủ ba field kiểm duyệt khi chuyển sang `HiddenByAdmin`. Tác giả sửa nội dung hoặc gỡ đánh giá của mình. Sửa nội dung không tự chuyển bài bị ẩn về công khai.

## 4. Chính sách, giá dịch vụ và giấy tờ tài sản

Nguồn schema vận hành tài sản (tài liệu tham chiếu gốc: `property-operations-schema-analysis.md`).

### `RentalPropertyPolicies`

**Schema chính sách hiện hành gồm 8 field đã chốt:** `ContractTemplateId` là field thứ 8, cho phép chọn bố cục hợp đồng theo tài sản; xem `contract-template-policy-analysis.md` (tài liệu tham chiếu gốc: `contract-template-policy-analysis.md`).

| Field | Kiểu đề xuất | Mục đích |
| --- | --- | --- |
| `RentalPropertyId` | `uuid` PK, FK → `RentalProperties.Id` | Một tài sản tối đa một chính sách hiện hành. |
| `MinRentalMonths` | `smallint` NOT NULL | Thời gian thuê tối thiểu để kiểm tra yêu cầu thuê. |
| `MaxRentalMonths` | `smallint` NULL | Giới hạn tối đa nếu Landlord đặt; null là không giới hạn. |
| `DepositMode` | `varchar(20)` NOT NULL | `ByRentMonths` hoặc `FixedAmount`; quyết định field cọc nào có hiệu lực. |
| `DepositMonths` | `smallint` NULL | Số tháng tiền thuê dùng tính cọc khi mode `ByRentMonths`. |
| `DepositAmount` | `numeric(14,2)` NULL | Số tiền cọc chung cho tài sản khi mode `FixedAmount`. |
| `PaymentDay` | `smallint` NOT NULL | Ngày trong tháng là hạn thanh toán tiền thuê. Landlord chọn từ 2 đến 28, mặc định 5 (D57-188). Tiền thuê trả sau, nên đây là hạn thanh toán cho kỳ đã kết thúc (D57-187). |
| `ContractTemplateId` | `uuid` NOT NULL, FK → `ContractTemplates.Id` | Bố cục hợp đồng bắt buộc chọn khi cấu hình chính sách; Tronee dùng mẫu này để tự tạo hợp đồng sau cọc. |

`MinRentalMonths > 0`; `MaxRentalMonths IS NULL OR MaxRentalMonths >= MinRentalMonths`; `PaymentDay BETWEEN 1 AND 28`. BE chỉ nhận giá trị mới từ 2 đến 28; ràng buộc DB vẫn nhận ngày 1 để giữ dữ liệu đã có (D57-188). Giới hạn 28 tránh tháng không có ngày 29–31; nếu muốn chọn các ngày đó, cần chốt quy tắc chuyển sang ngày cuối tháng. `DepositMonths` hiện là số tháng nguyên dương; chỉ đổi sang số thập phân nếu cần cọc nửa tháng. `PaymentDay` là quy tắc hiện hành để lập hợp đồng mới; lịch thanh toán của hợp đồng đã chốt dùng snapshot của hợp đồng, không đọc lại bảng này. Kỳ đầu tính từ ngày bắt đầu thuê theo BILL-01. Hạn thanh toán tính từ ngày phát hành theo [business flow](../business-flow.md#tạo-và-phát-hành), kể cả khi ngày bắt đầu thuê không trùng `PaymentDay`.

Không thêm `Id`, `IsActive`, `DeletedAt`, `CreatedAt` hoặc `UpdatedAt` khi chưa có luồng riêng cần chúng. `RenewalNoticeDays` và `AllowShortTermRenewal` chờ chốt quy tắc gia hạn. Cần phân biệt “báo trước ít nhất N ngày” với “chỉ được gia hạn trong N ngày cuối” trước khi thiết kế field gia hạn.

**Đã chốt hướng lưu cọc sau khi làm rõ số tháng biến đổi:** chủ trọ có thể đặt cọc bằng `N` tháng tiền thuê, gồm cả hai tháng, hoặc bằng một số tiền cố định. Do đó chính sách cần `DepositMode` (`ByRentMonths`, `FixedAmount`), `DepositMonths` nullable và `DepositAmount` nullable. Với `ByRentMonths`, `DepositMonths > 0` và `DepositAmount IS NULL`; với `FixedAmount`, `DepositMonths IS NULL` và `DepositAmount > 0`. Dùng DB CHECK để chặn tổ hợp sai. Tronee không lưu số tiền tính ra trên dòng chính sách `ByRentMonths`, vì số tiền phụ thuộc giá thuê của phòng/tài sản tại lúc tạo giao dịch. FE hiển thị dự tính; BE tính lại từ giá thuê đã chọn và lưu số tiền cọc snapshot vào yêu cầu thuê/hợp đồng. Với `FixedAmount`, mọi phòng thuộc cùng tài sản dùng số cọc cố định này. Nếu sau này cần cho Tenant đề nghị một mức khác, lưu đề nghị trên yêu cầu thuê và chờ Landlord chấp nhận, không dùng `DepositAmount` chính sách để chứa đề nghị đó.

### `RentalPropertyServicePrices`

**Đã chốt luồng:** Chủ trọ chọn thời điểm tạo và phát hành hóa đơn. Tronee tính tiền từ cấu hình giá, chỉ số đồng hồ theo khoảng tính và số người ở. Chỉ những dịch vụ tài sản chủ động cấu hình **thu phí** mới có dòng giá và được đưa vào hóa đơn. Catalog do Admin quản lý là danh sách lựa chọn, không phải danh sách khoản thu bắt buộc. Ví dụ tài sản chỉ thu điện thì Landlord chỉ cấu hình giá điện; hóa đơn không yêu cầu giá nước, Internet hoặc rác bằng 0. Với dịch vụ không thu, không tạo dòng hóa đơn dịch vụ và không bắt nhập chỉ số cho mục đích tính tiền. Việc không có giá **không tự chứng minh dịch vụ được cung cấp miễn phí**: dịch vụ có thể không có hoặc người thuê tự trả nhà cung cấp. Nếu sản phẩm muốn hiển thị nhãn “Miễn phí”, cần nguồn thông tin dịch vụ được cung cấp/bao gồm trong tiền thuê, không suy ra chỉ từ thiếu dòng giá.

**Đã chốt bảng `RentalPropertyServicePrices` gồm 6 field:**

| Field | Kiểu đề xuất | Mục đích |
| --- | --- | --- |
| `RentalPropertyId` | `uuid` FK → `RentalProperties.Id` | Tài sản thu dịch vụ. |
| `ServiceTypeId` | `uuid` FK → `BillingServiceTypes.Id` | Loại dịch vụ được thu; catalog 5 field đã chốt ở `billing-service-type-schema.md`. |
| `PricingUnit` | `varchar(30)` NOT NULL | `MeterReading`, `PerMonth` hoặc `PerPersonPerMonth`. |
| `UnitPrice` | `numeric(14,2)` NOT NULL | Đơn giá dương cho đơn vị tính đã chọn. |
| `EffectiveFrom` | `date` NOT NULL | Ngày giá bắt đầu có hiệu lực. |
| `EffectiveTo` | `date` NULL | Ngày kết thúc hiệu lực, null nếu chưa có ngày kết thúc. |

PK `(RentalPropertyId, ServiceTypeId, EffectiveFrom)`; `UnitPrice > 0`. Với cùng tài sản và dịch vụ, các khoảng hiệu lực không chồng lấn và tại một ngày chỉ có tối đa một giá. Đề xuất diễn giải khoảng `[EffectiveFrom, EffectiveTo)` (ngày kết thúc không còn hiệu lực) để đổi giá không cần trừ một ngày; nếu `EffectiveTo` khác null thì phải lớn hơn `EffectiveFrom`. Đóng khoảng cũ rồi thêm dòng mới khi đổi giá; không sửa giá đã tới ngày hiệu lực. Dòng chưa tới ngày hiệu lực được sửa hoặc rút (D57-184): rút là xóa dòng, và nếu có giá trước nối liền thì chủ trọ chọn cho giá trước tiếp tục áp dụng, không còn ngày kết thúc, hay để dịch vụ ngừng thu. Thời điểm công bố nằm ở bảng 1-1 `RentalPropertyServicePricePublications` cùng PK; sửa giá thì cập nhật thời điểm này, rút giá thì xóa cả hai dòng. Hóa đơn giữ snapshot tên/cách tính/đơn giá/số lượng/thành tiền. Tiện ích có sẵn như Wi-Fi chung không tự động thành khoản thu. Không cần `Id`, `IsActive`, `Note`, `CreatedAt`, `UpdatedAt` hoặc giá 0 cho dịch vụ không thu. Ngừng thu dịch vụ phải là thao tác chủ ý bằng cách đóng khoảng hiệu lực. Cách áp dụng thay đổi giá giữa một kỳ tính tiền và lịch ghi chỉ số sẽ được chốt trong nhóm hóa đơn.

### `RentalPropertyLegalDocuments` — tham khảo

Field ứng viên gồm `Id`, `RentalPropertyId` (FK), `DocumentType`, `ObjectKey`, `UploadedAt`, `ScreeningStatus`. File chứng minh quyền sở hữu hoặc quyền cho thuê nằm trong storage riêng tư. Provider sàng lọc ở lớp đầu, Admin xác minh quyền cho thuê ở lớp sau. Tài liệu đã dùng để duyệt phải được giữ làm chứng cứ. Loại giấy tờ, số lượng file và metadata provider cần chốt khi tích hợp. Nội quy dùng `RentalProperties.RulesText`.

## 5. Lịch xem, yêu cầu thuê và cọc

Nguồn lịch xem (tài liệu tham chiếu gốc: `viewing-appointment-schema-analysis.md`), yêu cầu thuê 15 field (tài liệu tham chiếu gốc: `rental-request-extended-schema-proposal.md`) và tiền cọc (tài liệu tham chiếu gốc: `rental-reservation-deposit-analysis.md`).

### `ViewingAppointments` — đã chốt khi mở tính năng

Người muốn thuê có thể hẹn xem một phòng cụ thể của khu trọ hoặc một tài sản `WholeProperty`; không đặt lịch xem cả khu trọ thay cho một phòng khi mục tiêu thuê là phòng. Bảng dùng hai FK nullable `RoomId` và `RentalPropertyId` với CHECK đúng một FK khác null. Khi `RoomId` có giá trị, suy ra tài sản từ phòng; khi `RentalPropertyId` có giá trị, chỉ nhận tài sản loại `WholeProperty`. `RequesterUserId` là người muốn xem, bất kể tài khoản có role Tenant hay Landlord.

**Schema lõi đã chốt khi chức năng lịch xem được triển khai (8 field):**

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh để Chat, thông báo và thao tác lịch tham chiếu. |
| `RoomId` | `uuid` FK nullable | Mục tiêu xem phòng trong khu trọ. |
| `RentalPropertyId` | `uuid` FK nullable | Mục tiêu xem tài sản `WholeProperty`. |
| `RequesterUserId` | `uuid` FK | Người yêu cầu xem. |
| `ScheduledAt` | `timestamptz` | Giờ người thuê đề nghị hoặc giờ hai bên đã chốt. |
| `Status` | `varchar(20)` | `Pending`, `Confirmed`, `Declined`, `Cancelled`. |
| `CreatedAt` | `timestamptz` | Thời điểm yêu cầu được tạo, phục vụ sắp xếp và giới hạn spam. |
| `UpdatedAt` | `timestamptz` | Xác định lần sửa gần nhất để đồng bộ giao diện, thông báo và hạn chế thao tác trên bản lịch cũ. |

Cần CHECK đúng một target FK. `ConversationId` không thuộc dữ liệu lõi của lịch: một lịch có thể được tạo qua Chat, bằng thao tác của người cho thuê hoặc qua Agent sau này. Khi cần truy vết cuộc hội thoại, lưu `AppointmentId` trên sự kiện/tin nhắn Chat tương ứng; chỉ thêm `ConversationId` vào bảng lịch nếu luồng thực tế đòi lịch phải luôn thuộc đúng một cuộc hội thoại. Không cần `HostUserId` khi người dẫn xem mặc định là chủ tài sản và không có quy tắc chặn trùng xuyên tài sản. Không cần `EndsAt` vì Tronee chưa quản lý thời lượng hoặc sức chứa buổi xem; nếu sau này đặt lịch xem nhóm có điểm tập trung và giờ kết thúc, bổ sung theo luồng thực tế. Không thêm `CreatedByUserId` khi không có yêu cầu phân biệt tác nhân ghi lịch; không thêm ghi chú hoặc lý do nếu hội thoại đã lưu. Không thêm `DeletedAt`: hủy và từ chối là trạng thái nghiệp vụ. Không thêm `Completed` khi chưa có xác minh buổi xem đã diễn ra. Lịch `Confirmed` có `ScheduledAt` trong quá khứ chỉ được hiển thị là đã qua.

### `RentalRequests`

### Quy tắc nguồn dữ liệu

Trong lúc chờ cọc và ký, các yêu cầu cạnh tranh vẫn ở `Pending`. Khi hợp đồng hoàn tất ký, chỉ tự từ chối yêu cầu `Pending` của cùng phòng hoặc cùng nhà nguyên căn có khoảng thuê chồng lấn.

Khi Tenant gửi request, backend chụp các điều khoản có thể đổi từ giá/chính sách và nội quy ở cùng một mốc. Request là một đề nghị bất biến. Landlord xem và accept đúng đề nghị đó. Nếu hai bên muốn điều khoản khác, kết thúc request cũ và tạo request mới theo business flow. Sau khi cọc được xác nhận, Tronee tự tạo hợp đồng từ điều khoản bất biến và file mẫu hiện hành của tài sản tại lúc sinh tài liệu. `RentalContracts` giữ dữ liệu hiện hành có thể đổi bởi phụ lục sau khi ký.

### 15 field đã chốt

| Field | Kiểu đề xuất | Vai trò |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh hành trình thuê, cọc, hợp đồng. |
| `RoomId` | `uuid` NULL FK | Mục tiêu thuê khi tài sản `ByRoom`. |
| `RentalPropertyId` | `uuid` NULL FK | Mục tiêu thuê trực tiếp khi `WholeProperty`. |
| `ApplicantUserId` | `uuid` NOT NULL FK | Tenant gửi đề nghị và đứng tên ban đầu. |
| `DesiredStartDate` | `date` NOT NULL | Ngày bắt đầu đề nghị. |
| `ExpectedEndDate` | `date` NOT NULL | Ngày kết thúc đề nghị. |
| `ExpectedOccupantCount` | `int` NOT NULL | Số người ở đề nghị, dùng kiểm sức chứa và tính giá. |
| `MonthlyRentSnapshot` | `numeric(14,2)` NOT NULL | Giá tháng lúc gửi, không đọc lại giá hiện hành khi accept. |
| `DepositAmountSnapshot` | `numeric(14,2)` NOT NULL | Số tiền cọc cuối cùng lúc gửi, không đọc lại mode/số tháng cọc khi accept. |
| `PaymentDaySnapshot` | `smallint` NOT NULL | Hạn thanh toán tiền thuê được Tenant nhìn thấy lúc gửi; chính sách đổi sau đó không sửa đề nghị. |
| `RulesTextSnapshot` | `text` NULL | Nội quy đã được trình bày lúc gửi; null nếu không có nội quy. |
| `Status` | `varchar(20)` NOT NULL | `Pending`, `Accepted`, `Rejected`, `Cancelled`, `Expired`; trạng thái xử lý, không phải nội dung đề nghị. |
| `RejectedReason` | `text` NULL | Lý do request kết thúc theo nhánh từ chối. |
| `CreatedAt` | `timestamptz` NOT NULL | Mốc gửi và chụp snapshot. |
| `UpdatedAt` | `timestamptz` NOT NULL | Mốc thay đổi trạng thái gần nhất, không cho phép đổi snapshot. |

`PaymentDaySnapshot BETWEEN 1 AND 28`, giữ nguyên cả yêu cầu đã gửi với ngày 1 (D57-188); `RulesTextSnapshot` null khi không có nội quy. Đúng một trong `RoomId`, `RentalPropertyId` khác null. `RoomId` cố định đúng phòng được đề nghị; `Rooms.RoomNumber` chỉ là nhãn hiển thị và có thể đọc từ phòng, không chụp vào request. Bên cho thuê được suy từ `RentalProperties.OwnerUserId` theo mô hình hiện tại; chưa có luồng chuyển chủ tài sản nên không thêm `LandlordUserId` chỉ vì khả năng tương lai. Tên pháp lý đọc từ danh tính đã xác minh và không được sửa sau khi xác minh theo quy tắc Tronee vừa chốt; địa chỉ tài sản đã duyệt không cho Landlord sửa. Không thêm `LandlordLegalNameSnapshot`, `TenantLegalNameSnapshot`, `PropertyAddressSnapshot` lên request. File hợp đồng đã phát hành/ký giữ bản địa chỉ và tên xuất hiện trong tài liệu đó. Cập nhật tên/mã địa giới do hệ thống vẫn có thể thay đổi cách hiển thị địa chỉ hiện hành; nếu cần tái hiện chính xác chữ địa chỉ Tenant thấy lúc gửi request, phải đánh giá lại nhu cầu snapshot ở giai đoạn sau.

Năm field điều khoản gốc (`DesiredStartDate`, `ExpectedEndDate`, `ExpectedOccupantCount`, `MonthlyRentSnapshot`, `DepositAmountSnapshot`) và hai field mới đều khóa sau insert. Chỉ trạng thái/lý do/thời điểm cập nhật được đổi theo state machine; không dùng `UpdatedAt` để đại diện thời điểm Landlord accept. Nếu cần lưu timestamp người thuê xác nhận lại trước cọc như một hành động riêng, đánh giá `TenantConfirmedAt` theo business flow; không tự thêm vào 15 field nền. `MinRentalMonths`/`MaxRentalMonths` là điều kiện kiểm tra tại lúc gửi, không là điều khoản cần chụp. `DepositMode`/`DepositMonths` không cần lặp khi số tiền cọc cuối cùng đã được chụp. Không chụp giá dịch vụ; `RentalPropertyServicePrices` áp dụng theo ngày hiệu lực và hóa đơn giữ đơn giá thực dùng.

### Template hợp đồng trong luồng tự tạo — chỉ khác bố cục

Landlord chọn bố cục ở `RentalPropertyPolicies.ContractTemplateId`. Khi tự tạo hợp đồng, Tronee đọc `TemplateObjectKey` của mẫu đang được cấu hình và điền điều khoản bất biến từ yêu cầu thuê. `RentalRequests` giữ 15 field đã chốt. `ContractFiles.SigningOriginal` là bản được giữ nguyên từ sau khi lưu hợp lệ, kể cả khi mẫu sau đó thay đổi hoặc job chạy lại. Schema template (tài liệu tham chiếu gốc: `contract-template-schema.md`).

### `RentalDeposits`

Một yêu cầu chỉ có thể phát sinh một nghĩa vụ cọc sau khi Landlord chấp nhận. Bảng lưu khoản phải trả và kết quả thu tiền; từng lần thử thanh toán, mã provider, webhook và hoàn tiền thuộc nhóm giao dịch thanh toán. Khoản cọc có thể tồn tại lâu hơn bước ký, nên không dùng nó làm nguồn duy nhất để xác định tài sản đang được giữ hoặc đã thuê.

| Field đã chốt | Kiểu | Lý do |
| --- | --- | --- |
| `RentalRequestId` | `uuid` PK/FK | Quan hệ 1–1 với yêu cầu đã `Accepted`; không cần `Id` thứ hai khi không có nhiều kỳ cọc cho cùng yêu cầu. |
| `PaymentDeadlineAt` | `timestamptz` | Hạn người thuê chuyển cọc, bằng thời điểm chấp nhận yêu cầu cộng 24 giờ. Nếu giao dịch đang xử lý hoặc chưa có kết quả chắc chắn tại hạn, giữ khoảng thuê để tra soát tối đa đến `PaymentDeadlineAt + 2 giờ`. Hạn thanh toán tiền cọc giữ nguyên. |
| `Status` | `varchar(20)` | Vòng đời nghĩa vụ cọc: `PendingPayment`, `Held`, `Expired`, `Cancelled`, `Settled`. Không trộn trạng thái ký hợp đồng hoặc từng giao dịch vào đây. |
| `CreatedAt` | `timestamptz` | Thời điểm nghĩa vụ cọc được phát hành. |
| `UpdatedAt` | `timestamptz` | Biết lúc trạng thái khoản cọc được cập nhật gần nhất; hỗ trợ theo dõi worker/callback và xử lý đồng thời. |

Số tiền phải trả lấy từ `RentalRequests.DepositAmountSnapshot` bất biến, phải dương; bảng cọc không lặp `AmountDue`. Thời điểm nhận tiền lấy từ giao dịch thu đã xác nhận, không lặp `PaidAt`; điều này phụ thuộc vào việc có bảng giao dịch làm nguồn có thẩm quyền. `PaymentDeadlineAt = CreatedAt + thời lượng đóng cọc Tronee cấu hình tại thời điểm chấp nhận yêu cầu`; cùng một thời điểm được dùng để chấp nhận yêu cầu và tạo khoản cọc trong một transaction. Lưu deadline tuyệt đối để thay đổi cấu hình về sau không đổi hạn cũ. `PaymentDeadlineAt > CreatedAt`. Không thêm `RoomId`, `RentalPropertyId`, `TenantUserId`, `LandlordUserId`, `Currency` nếu Tronee chỉ dùng VND, mã giao dịch hay `RefundAmount` vào bảng này. `RentalRequestId` là khóa để màn hình hành trình ba bước mở đúng khoản cọc.

**Quyết định dòng tiền đã chốt:** Tronee là bên thu và giữ khoản cọc trong giai đoạn chờ điều kiện xử lý, rồi hoàn cho Tenant hoặc chuyển cho Landlord. `RentalDeposits` không phải sổ tiền: cần các giao dịch thu, hoàn và chuyển riêng, mỗi giao dịch có số tiền, người nhận, trạng thái xử lý, mã đối soát và khóa chống xử lý lặp. Nếu cọc được chia cho hai bên, tổng tiền đã hoàn/chuyển và tiền còn giữ phải bằng số đã thu được xác nhận; không được thanh toán vượt số còn giữ. Khi yêu cầu hoàn và chuyển diễn ra đồng thời, phải giữ phần tiền đang xử lý trong transaction trước khi gọi provider và giải phóng phần giữ nếu giao dịch thất bại. Từng sự kiện provider phải được xử lý idempotent và đối soát với báo cáo của kênh thanh toán. Không lưu `RefundAmount`/`TransferredAmount` tổng hợp trên `RentalDeposits` khi có thể tính từ sổ giao dịch có thẩm quyền. Nút rút yêu cầu dừng khi đang xác minh hoặc đã công nhận khoản cọc.

Ghi nhận giao dịch cọc hợp lệ, chuyển cọc sang `Held` và xếp `GenerateRentalContract` trong cùng transaction. Worker tạo tối đa một hợp đồng cho mỗi `RentalRequestId`, dùng snapshot điều khoản và mẫu đọc tại thời điểm sinh tài liệu. Hai bên dùng cùng hạn ký và có thể ký theo bất kỳ thứ tự nào. Khi hết hạn ký hợp lệ và cả hai đều chưa ký, Tronee hoàn toàn bộ cọc cho người thuê. Nếu lỗi đã được xác nhận và khôi phục được việc ký, hạn chung là 48 giờ kể từ lúc cả hai có thể ký tiếp. Tranh chấp cần xử lý ngoại lệ. Quyền giữ khoảng thuê dựa vào yêu cầu đã chấp nhận, cọc và hợp đồng.

## 6. Hợp đồng, phụ lục và hồ sơ ký

### `ContractTemplates`

Admin quản lý các file mẫu hợp đồng chưa điền dữ liệu; Landlord bắt buộc chọn một mẫu khi cấu hình `RentalPropertyPolicies.ContractTemplateId`. Các mẫu chỉ khác bố cục, không thay đổi điều khoản hay quy tắc nghiệp vụ. Ảnh người dùng đưa ra chỉ minh họa cơ chế điền chỗ trống, không xác định nội dung hoặc tập placeholder của Tronee. Sau khi cọc được xác nhận, Tronee điền dữ liệu đã chốt và tạo `ContractFiles.SigningOriginal` để ký.

| Field | Kiểu | Mục đích |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh mẫu để chính sách tài sản tham chiếu. |
| `Name` | `varchar(150)` NOT NULL | Tên hiển thị cho Admin quản lý và Landlord lựa chọn. |
| `TemplateObjectKey` | `text` NOT NULL UNIQUE | Khóa object của file mẫu chưa điền trong storage private; không lưu URL có thời hạn. |
| `IsActive` | `boolean` NOT NULL | Chặn chọn mẫu cho chính sách mới khi Admin ngừng cung cấp; không xóa file đã được tham chiếu. |

`Name` không rỗng sau trim; `TemplateObjectKey` không rỗng và mỗi key chỉ thuộc một dòng. Không ghi đè bytes ở cùng `TemplateObjectKey`; thay file phải tạo object mới và cập nhật key qua thao tác Admin được kiểm soát. `IsActive = false` không tự thay `ContractTemplateId` trong các chính sách đã có hoặc nội dung file hợp đồng đã phát hành. Cần chốt quy trình xử lý chính sách còn tham chiếu mẫu ngừng cung cấp trước khi triển khai thao tác này; không xóa vật lý dòng còn được FK tham chiếu.

**Định dạng DOCX là lựa chọn kỹ thuật được đề xuất**, chưa được người dùng chốt riêng. Nếu dùng DOCX, placeholder phải có tên/định dạng xác định; khi Admin tải lên phải kiểm tra khả năng render, placeholder được hỗ trợ, các phần bắt buộc và nguồn dữ liệu để điền. PDF `SigningOriginal` sinh từ request/điều khoản đã chốt và file mẫu; từ lúc phát hành, file này bất biến. Không thêm `LayoutConfig`, `IsDefault`, `ContentType`, URL trực tiếp, `CreatedAt` hoặc `UpdatedAt` khi chưa có luồng cần chúng.

Điều kiện nghiệp vụ của phương án 4 field là mọi file mẫu có cùng nội dung điều khoản. Admin phải kiểm soát lời văn cố định và không dùng việc thay file mẫu để thay quyền/nghĩa vụ người thuê. Nếu sau này cho phép khác điều khoản, phải thiết kế lại bước người thuê xem/chấp thuận và cách khóa phiên bản file trước cọc; không âm thầm áp điều khoản mới lúc tạo hợp đồng.

### `RentalContracts` — 11 field

`PrimaryTenantUserId` hỗ trợ người thuê chính đứng tên hiện hành khi có phụ lục chuyển giao; `RentalRequests.ApplicantUserId` tiếp tục lưu người gửi yêu cầu ban đầu.

| Field | Kiểu đề xuất | Mục đích |
| --- | --- | --- |
| `RentalRequestId` | `uuid` PK/FK → `RentalRequests.Id` | Một yêu cầu đã trả cọc có tối đa một hợp đồng; dùng làm khóa cho chữ ký, file, phụ lục. |
| `PrimaryTenantUserId` | `uuid` FK → `AuthUsers.Id` | Người đứng tên chịu trách nhiệm thuê ở thời điểm hiện tại; ban đầu bằng `RentalRequests.ApplicantUserId`, thay khi phụ lục chuyển giao có hiệu lực. |
| `StartDate` | `date` NOT NULL | Ngày bắt đầu thuê theo điều khoản hiện hành; ban đầu lấy từ request, có thể đổi nếu phụ lục hợp lệ và chưa xung đột lịch. |
| `EndDate` | `date` NOT NULL | Ngày kết thúc thuê hiện hành, cần cho lịch khả dụng và gia hạn. |
| `MonthlyRent` | `numeric(14,2)` NOT NULL | Giá thuê tháng hiện hành cho hóa đơn mới; khác snapshot ban đầu bất biến của request. |
| `PaymentDay` | `smallint` NOT NULL | Ngày trong tháng là hạn thanh toán tiền thuê hiện hành, dùng để tính `Invoices.DueDate`. |
| `OccupantCount` | `int` NOT NULL | Số người được khai báo để ở và làm căn cứ tính phí hiện hành; có thể thay đổi qua phụ lục có ngày hiệu lực. Không đồng nghĩa số tài khoản đã liên kết với hợp đồng. |
| `Status` | `varchar(20)` NOT NULL | Trạng thái bước ký và vòng đời thuê; không mã hóa bên nào đã ký trong field này. |
| `SigningDeadlineAt` | `timestamptz` NOT NULL | Hạn ký ban đầu là 48 giờ kể từ lúc tài liệu đúng đã sẵn sàng để cả hai ký. |
| `CreatedAt` | `timestamptz` NOT NULL | Thời điểm Tronee tạo hồ sơ hợp đồng từ cọc đã thu và điều khoản đã chấp thuận. |
| `UpdatedAt` | `timestamptz` NOT NULL | Lần cập nhật cuối của trạng thái/điều khoản hiện hành, hữu ích cho đồng bộ và xử lý cạnh tranh. |

`StartDate < EndDate`, `MonthlyRent > 0`, `PaymentDay BETWEEN 1 AND 28`, `OccupantCount > 0`; với phòng, không vượt `Rooms.MaxOccupants`. Ban đầu năm điều khoản cấu trúc (`StartDate`, `EndDate`, `MonthlyRent`, `PaymentDay`, `OccupantCount`) phải khớp `RentalRequests` + bản điều khoản chấp thuận trước cọc; không cho sửa trực tiếp trước khi đủ hai chữ ký. Sau đó chỉ cập nhật khi phụ lục đã ký đến ngày có hiệu lực; cập nhật lịch khả dụng/nghĩa vụ tiền liên quan trong cùng transaction. Hóa đơn đã phát hành giữ snapshot kỳ cũ. `Status` dự kiến phân biệt `PendingSignatures`, `Signed` (đã đủ chữ ký nhưng chưa vào kỳ thuê), `Active`, `Ended`, `Terminated`, `SigningExpired`, `Cancelled`; danh sách cuối còn cần chốt theo các case kết thúc.

Nội quy ban đầu lấy từ `RentalRequests.RulesTextSnapshot`. File ký giữ nội dung đã ký. Hợp đồng giữ điều khoản hiện hành, thay đổi sau khi phụ lục hợp lệ có hiệu lực. Danh sách trạng thái cuối phụ thuộc business flow.

**Bàn giao và hoàn tất.** `RentalContracts.Status` thể hiện Chờ bàn giao từ 00:00 ngày kết thúc theo giờ Việt Nam. Khi chủ trọ phát hành hóa đơn cuối và gửi đề xuất xử lý cọc, hồ sơ chuyển Chờ tất toán và hệ thống xét lại khả dụng của phòng. Hồ sơ chỉ hoàn tất khi toàn bộ hóa đơn đã phát hành còn hiệu lực thuộc hợp đồng đều Paid hoặc Không cần thanh toán và đề xuất trả cọc hiện hành được các bên xác nhận hoặc có căn cứ thay thế hợp lệ cho phần liên quan theo mục 8 của tài liệu nghiệp vụ. Điều kiện này đọc theo `Invoices.RentalContractId`. Kết quả chi cọc có vòng đời riêng. [Luồng bàn giao](../business-flow.md#bàn-giao-và-hoàn-tất-hợp-đồng).

### `ContractAppendices` — 6 field đề xuất

| Field | Kiểu đề xuất | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Một hợp đồng có nhiều phụ lục; file phụ lục tham chiếu vào ID này. |
| `RentalContractId` | `uuid` FK → `RentalContracts.RentalRequestId` | Hợp đồng mẹ được sửa đổi. |
| `CreatedByUserId` | `uuid` FK → `AuthUsers.Id` | Ghi người lập bản nháp; không suy ra từ chủ tài sản hiện tại nếu quyền sở hữu đổi. Quyền tạo cần chốt ở luồng phụ lục. |
| `EffectiveDate` | `date` | Ngày thay đổi bắt đầu áp dụng; tách khỏi ngày ký. |
| `Status` | `varchar(30)` | Vòng đời nghiệp vụ của phụ lục, khác trạng thái phiên và chữ ký từng bên. |
| `CreatedAt` | `timestamptz` | Mốc tạo phụ lục/bản nháp để truy vết và sắp xếp. |

Vòng đời đề xuất gồm `Draft`, `PendingSignatures`, `AwaitingDocument`, `Signed`, `Applied`, `Expired`, `Cancelled`, `Withdrawn`, `Declined`, `Conflict`. Suy ra chữ ký từng bên từ `ContractSignatures`. Với chuyển giao, bắt buộc có `EffectiveDate` khi tạo. Chữ ký cuối phải có trước 00:00 giờ Việt Nam ngày kế tiếp ngày hiệu lực (APPX-01). Xét thời điểm ký thật, không dựa vào giờ nhận thông báo. Nếu hết ngày vẫn thiếu chữ ký thì chuyển `Expired`, không sửa hợp đồng hoặc cọc. Hết hạn kỹ thuật của một phiên không thay hạn ký nghiệp vụ. Giữ lịch sử và tạo phụ lục mới nếu cần.

Không thêm `AppendixType` khi một phụ lục có thể đồng thời đổi nhiều điều khoản ngoài chuyển giao; loại thay đổi và tập người phải ký phải suy ra từ chi tiết có cấu trúc. Không thêm `AppendixNumber` nếu mã `Id`/số sinh khi lập PDF đủ để nhận diện; nếu pháp lý/sản phẩm cần số thứ tự hiển thị ổn định, đánh giá riêng. Không lặp `SignedAt`, `SigningSessionId`, `OriginalFileId` hoặc `FullySignedFileId` trên bảng này; truy qua các bảng đã chốt. Không thêm `UpdatedAt`, `AppliedAt`, `StatusReason` khi chưa có luồng cụ thể đòi hỏi chúng.

### `ContractAppendixChanges` dùng JSONB có kiểm soát — 5 field đã chốt

| Field | Kiểu đề xuất | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Phân biệt nhiều thay đổi cùng loại trong một phụ lục, như hai người ở hoặc hai dịch vụ. |
| `ContractAppendixId` | `uuid` FK → `ContractAppendices.Id` | Mỗi thay đổi thuộc đúng một phụ lục. |
| `ChangeKey` | `varchar(40)` | Mã nghiệp vụ nằm trong danh sách cho phép, ví dụ `MonthlyRent`, `PaymentDay`, `EndDate`, `OccupantCount`, `PrimaryTenant`, `Occupant`, `Rules`, `ServicePrice`; không nhận tên trường tùy ý từ FE. |
| `OldValue` | `jsonb` NULL | Giá trị trước thay đổi, theo schema cố định của `ChangeKey`; null khi thêm mới. |
| `NewValue` | `jsonb` NULL | Giá trị sau thay đổi, cùng schema; null khi xóa. |

Không cho cả hai value cùng null hoặc giống nhau. Giá trị scalar có định dạng thống nhất: tiền dùng chuỗi thập phân chuẩn để không mất độ chính xác khi đi qua JavaScript, ngày dạng ISO date, số người là integer, user/service ID là UUID string. Với thay đổi nhiều thuộc tính, dùng object có schema version cụ thể do BE định nghĩa. BE nhận lệnh nghiệp vụ có kiểu, kiểm tra user/FK, giới hạn giá, ngày, sức chứa, quyền và xung đột; rồi tự tạo JSONB chuẩn hóa. Không áp dụng một JSON patch tổng quát vào `RentalContracts`: mỗi `ChangeKey` có handler riêng để đối chiếu old value và cập nhật đúng dữ liệu. Tập người phải ký cũng được xác định từ `ChangeKey` và payload, đặc biệt `PrimaryTenant` phải có chữ ký người nhận.

Đánh đổi: PostgreSQL không thể áp FK/type constraint trực tiếp cho mọi ID/giá trị nằm trong JSONB. Bù lại cần validation ở BE trước khi phát hành, khi nhận callback và khi áp dụng; kiểm tra lại old value trong transaction và lưu PDF đúng payload đã khóa. Nếu sau này một loại thay đổi phát sinh truy vấn quan trọng hoặc cần FK bảo đảm ở DB, chỉ tách riêng loại đó sau khi có nhu cầu thật. Không thêm `ChangeType`, `TargetType`, `TargetId`, `FieldName`, `SortOrder`, `CreatedAt` như SmartRental khi chúng có thể suy ra từ `ChangeKey`, old/new value hoặc phụ lục mẹ. FK đến `ContractAppendices` dùng `ON DELETE RESTRICT` khi phụ lục đã phát hành; không xóa lịch sử đã ký.

### Quy tắc validate theo `ChangeKey`

`ChangeKey` đóng vai trò discriminator của kiểu dữ liệu, không phải tên cột tùy ý. BE có một registry/handler cố định cho từng key; FE gửi yêu cầu đổi giá trị mới theo DTO nghiệp vụ, không gửi `OldValue` để tự quyết định lịch sử. BE lấy old value từ dữ liệu hợp đồng tại mốc hiệu lực dự kiến (bao gồm phụ lục ký trước có hiệu lực sớm hơn), validate new value và chuẩn hóa trước khi lưu. Ví dụ:

| `ChangeKey` | Hình dạng JSONB của old/new | Quy tắc bổ sung |
| --- | --- | --- |
| `MonthlyRent` | JSON string thập phân, ví dụ `"5000000.00"` | Parse thành decimal; `> 0`; mức mới khác cũ. |
| `PaymentDay` | JSON integer, ví dụ `5` | Trong khoảng 2–28 (D57-188). Hợp đồng đã ký với ngày 1 giữ nguyên nếu phụ lục không đổi trường này. |
| `EndDate` | JSON string ISO date, ví dụ `"2027-12-31"` | Parse thành date; sau `StartDate`; kiểm tra lịch thuê. |
| `OccupantCount` | JSON integer | `> 0`, không vượt sức chứa; không suy ra danh tính từng người ở. |
| `PrimaryTenant` | Mỗi giá trị là một chuỗi UUID JSON, lần lượt là người thuê cũ và mới | Khác nhau, đủ điều kiện, chỉ một thay đổi trong phụ lục chuyển giao mới. Không kèm điều chỉnh điều khoản, danh sách nợ hoặc lệnh chia cọc. |

`OldValue` và `NewValue` có cùng schema theo key khi cả hai có giá trị. SQL `NULL` có nghĩa không tồn tại ở thao tác thêm/xóa; không cho JSON literal `null` để tránh hai cách biểu diễn. DB đặt CHECK cho `ChangeKey` hợp lệ, ít nhất một value có mặt và hai value không bằng nhau; kiểm tra kiểu/range/FK cụ thể ở BE. Khi key được đổi cấu trúc trong tương lai, tạo phiên bản key/schema mới hoặc migration dữ liệu có kiểm soát, không âm thầm diễn giải lại lịch sử cũ.

Trước khi phát hành PDF ký, BE validate lại mọi dòng, chống hai thay đổi trùng key/đối tượng, rồi khóa payload và tạo PDF từ cùng payload. Khi phụ lục có hiệu lực, transaction khóa/kiểm soát cạnh tranh trên hợp đồng, giải mã từng value theo key, so sánh old với giá trị hiện hành, chạy handler ứng với key để áp dụng new và chuyển `Applied`. Callback ký chỉ xác nhận chữ ký/file; không được thay đổi payload đã phát hành. Nếu old không khớp, không sửa dữ liệu đã ký hoặc ghi đè hiện hành; đưa phụ lục vào xử lý xung đột.

### `ContractFiles`

| Field | Kiểu đề xuất | Vì sao cần |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh đúng một file để chữ ký/phiên ký có thể tham chiếu, kể cả khi phải sinh lại do lỗi. |
| `RentalContractId` | `uuid` NULL FK → `RentalContracts.RentalRequestId` | Xác định file của hợp đồng gốc; khóa chính của `RentalContracts` hiện là `RentalRequestId`. |
| `ContractAppendixId` | `uuid` NULL FK → `ContractAppendices.Id` | Xác định file của phụ lục cụ thể. |
| `FileKind` | `varchar(30)` | `SigningOriginal` (bản phát hành để ký) hoặc `FullySigned` (bản sau khi đủ chữ ký bắt buộc). Không dùng `IsSigned` riêng. |
| `ObjectKey` | `text` UNIQUE | Địa chỉ nội bộ của object trong private storage. File chỉ truyền qua API, kiểm quyền ở mỗi lần tải; không cấp URL trực tiếp tới storage. |
| `Sha256Hash` | `bytea` | SHA-256 của bytes file đã lưu; kiểm tra toàn vẹn khi nhận từ provider và khi truy xuất. |
| `CreatedAt` | `timestamptz` | Thời điểm Tronee ghi nhận artifact; thời điểm từng người ký thuộc bảng chữ ký. |

`Sha256Hash` dài 32 byte; `ObjectKey` không rỗng và unique. File là PDF trong luồng giai đoạn đầu nên xác thực MIME/định dạng khi nhận, chưa cần lưu `ContentType`. Không lưu URL provider hay signed URL có thời hạn, `IsLegallySigned`, `Status`, `UpdatedAt`, `DeletedAt` hoặc tên file hiển thị theo mặc định. Không ghi đè cùng `ObjectKey`; khi cần tái tạo do lỗi, cấp key và hàng mới, giữ bản cũ nếu đã từng được phát hành hoặc ký.

### Quan hệ với bước ký và ngoại lệ

1. Sau khi cọc được xác nhận, đọc file mẫu hiện hành theo chính sách tài sản. Render PDF từ điều khoản bất biến của `RentalRequests`, lưu object, tính hash và tạo hàng `SigningOriginal`. Chỉ khi file có thể truy cập đúng cho cả hai mới bắt đầu `RentalContracts.SigningDeadlineAt`.
2. Các bên ký theo bất kỳ thứ tự nào. Mỗi chữ ký/phiên ký phải liên kết tới **đúng `ContractFiles.Id` của bản đưa đi ký**. Người ký sau phải thấy ai đã ký trước, danh tính/thời điểm và, nếu provider tạo được, bản xem trước có chữ ký đó trước khi xác nhận. Phần điều khoản không thay đổi; bytes PDF sau chữ ký đầu có thể khác `SigningOriginal`. Phiên ký phải chứng minh tất cả chữ ký bắt buộc cùng gắn với một nội dung điều khoản bất biến. Nếu phiên hết hạn khi thiếu chữ ký, giữ file gốc và chứng cứ chữ ký đã có, không tạo giả `FullySigned`.
3. Sau khi đủ chữ ký hợp lệ cùng một bản nội dung, lấy PDF hoàn tất từ provider, kiểm tra và lưu thành hàng `FullySigned` với key/hash mới. Không yêu cầu hash bản hoàn tất bằng hash bản đưa đi ký; kiểm tra ràng buộc phiên ký và nội dung qua provider/chứng cứ ký. Chỉ chuyển tài liệu sang trạng thái đã ký khi file hoàn tất và chứng cứ mọi chữ ký bắt buộc đã được ghi nhận nhất quán.
4. Nếu bản đã phát hành sai nội dung đã chấp thuận hoặc provider lỗi, không sửa object cũ; vô hiệu phiên ký cũ, dừng xử lý quá hạn và chỉ mở phiên mới trên tài liệu đã đối chiếu đúng. Nếu có bên đã ký bản sai, xử lý ngoại lệ/tranh chấp; không tính chữ ký đó cho bản mới.
5. Storage và PostgreSQL không cùng một transaction: upload/kiểm hash trước rồi tạo hàng DB; có cơ chế dọn object mồ côi khi ghi DB thất bại và giám sát trường hợp hàng DB trỏ tới object không còn truy cập được. Không xóa vật lý chứng cứ đã ký theo thao tác xóa hợp đồng.

Không đặt unique đơn giản `(RentalContractId, FileKind)` cho `SigningOriginal`: lỗi tạo file hoặc tái phát hành có thể sinh nhiều artifact cần giữ. Phiên ký phải xác định bản nào đang có hiệu lực và chặn ký nhầm bản cũ; chi tiết thuộc bảng `ContractSigningSessions`/`ContractSignatures` phân tích tiếp. `FullySigned` hợp lệ cuối cùng chỉ được chọn từ phiên ký hoàn tất, không dựa vào `CreatedAt` mới nhất.

Bản xem trước sau chữ ký đầu có thể do provider trả về từ cùng phiên ký. Chưa mặc định thêm hàng `PartiallySigned` vào `ContractFiles`; chỉ thêm khi Tronee phải tự lưu artifact này để xem lại/kiểm toán hoặc provider không bảo đảm truy xuất được. Tronee vẫn phải giữ chứng cứ chữ ký đầu và đúng bản nội dung đã đưa đi ký kể cả khi phiên ký hết hạn.

Hai FK chủ sở hữu có ràng buộc XOR: đúng một trong `RentalContractId`, `ContractAppendixId` có giá trị. File phụ lục đi tới hợp đồng mẹ qua `ContractAppendices.RentalContractId`. `FileKind` chỉ mô tả giai đoạn ký, còn chủ sở hữu file được xác định bằng FK. Phiên ký trỏ tới file đầu vào và file hoàn tất, không lặp FK phụ lục.

Luật Giao dịch điện tử 2023, Điều 10–13 nhấn mạnh tính toàn vẹn, khả năng truy cập và dữ liệu để xác định nguồn gốc/thời điểm của thông điệp dữ liệu. Đây là lý do giữ file bất biến cùng hash và chứng cứ ký, không phải kết luận rằng một hash đơn lẻ đã đủ giá trị pháp lý. Nguồn: https://vbpl.vn/FileData/TW/Lists/vbpq/Attachments/165913/VanBanGoc_luat20-2023-qh15..pdf.

Chưa thay đổi entity, migration hoặc dữ liệu.

### `ContractSigningSessions`

| Field | Kiểu đề xuất | Mục đích |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh một lần phát hành phiên ký; `ContractSignatures` dùng làm FK. |
| `SigningOriginalFileId` | `uuid` FK → `ContractFiles.Id` | Bản nội dung được đưa cho các bên ký. |
| `FullySignedFileId` | `uuid` NULL FK → `ContractFiles.Id` | Bản có đủ chữ ký của chính phiên này; null cho tới khi nhận và lưu kết quả. |
| `Provider` | `varchar(50)` | Dịch vụ ký xử lý phiên; cần khi đối soát mã phiên và chuyển provider. |
| `ProviderSessionId` | `varchar(255)` NULL | Mã phiên bên provider; null khi đang chuẩn bị; unique theo `Provider` khi có giá trị. |
| `Status` | `varchar(30)` | Trạng thái vận hành của phiên, không chứa trạng thái ký của từng bên. |
| `CreatedAt` | `timestamptz` | Thời điểm tạo phiên; phân biệt lần ký lại do lỗi. |

`SigningOriginalFileId` phải chỉ file `FileKind=SigningOriginal`. `FullySignedFileId`, khi có, phải chỉ file `FileKind=FullySigned` cùng chủ sở hữu với file gốc: cùng `RentalContractId` hoặc cùng `ContractAppendixId`. Chủ sở hữu tài liệu và số bên phải ký được xác định từ file gốc, phụ lục và quy tắc nghiệp vụ; phiên không lặp `RentalContractId`/`ContractAppendixId`. Một file hoàn tất không được gắn cho hai phiên. Việc bảo đảm ràng buộc xuyên bảng có thể cần giao dịch/trigger hoặc khóa ghép phù hợp khi triển khai.

Giá trị `Status` đang đề xuất: `Preparing`, `AwaitingSignatures`, `Finalizing`, `Completed`, `Failed`, `Expired`, `Cancelled`. Không thêm `PartiallySigned` vì suy ra từ `ContractSignatures`. `Completed` chỉ khi đủ chữ ký bắt buộc, file hoàn tất đã được kiểm tra và `FullySignedFileId` được ghi. Chữ ký từ phiên bị thay thế không được cộng vào phiên mới. Hạn ký có hậu quả xử lý cọc của hợp đồng gốc lấy từ `RentalContracts.SigningDeadlineAt`. Phiên ký có thể chuyển `Expired` do hết hạn kỹ thuật trong khi phụ lục vẫn chờ ký. Phụ lục thường không có hạn ký nghiệp vụ và có thể chờ ký qua phiên mới. Với phụ lục chuyển giao, đổi phiên không gia hạn ký. Từ đúng 00:00 giờ Việt Nam ngày kế tiếp ngày hiệu lực, không nhận chữ ký mới dù phiên còn hạn. Callback lặp được xử lý idempotent theo phiên/chữ ký. Kết quả mâu thuẫn phải chuyển xử lý ngoại lệ.

SmartRental `ContractSigningEnvelope` lưu nhiều cột về file/snapshot/provider. Tronee tránh lặp hash và vị trí file vì chúng đã ở `ContractFiles`; không lưu URL ký có thời hạn vào bảng phiên. Khi chọn provider phải kiểm tra cách lưu bằng chứng ký độc lập lâu dài và định danh participant, rồi đánh giá mở rộng nếu API thực tế đòi hỏi.

### `ContractSignatures`

| Field | Kiểu đề xuất | Mục đích |
| --- | --- | --- |
| `SigningSessionId` | `uuid` FK → `ContractSigningSessions.Id` | Gắn chữ ký với đúng phiên và bản `SigningOriginal`; là phần thứ nhất của PK ghép. |
| `SignerParty` | `varchar(30)` | Vai trò trong tài liệu ký; là phần thứ hai của PK ghép. Giá trị hiện chốt: `Tenant`, `IncomingTenant`, `Landlord`. |
| `SignerUserId` | `uuid` FK → `AuthUsers.Id` | Người thực tế đã ký; không suy ra từ role tài khoản hoặc người đứng tên hiện tại sau chuyển giao. |
| `SignedAt` | `timestamptz` | Thời điểm chữ ký được xác thực; đối chiếu hạn ký và thứ tự sự kiện. |

PK `(SigningSessionId, SignerParty)` bảo đảm mỗi vai trò ký tối đa một lần trong một phiên; thao tác/webhook lặp phải idempotent và không ghi đè chứng cứ cũ. Bảng không có `Status` vì chỉ chứa chữ ký đã xác thực, không có `SigningOrder` vì các bên được ký theo thứ tự bất kỳ. Không xóa cascade khi hợp đồng hoặc phiên ký còn là chứng cứ.

### Số người ký theo tài liệu

- Hợp đồng gốc: `Tenant` và `Landlord` (hai chữ ký).
- Phụ lục thông thường giữa người thuê đang đứng tên và người cho thuê: `Tenant` và `Landlord`.
- Phụ lục chuyển giao: `Tenant` (người thuê chuyển giao), `IncomingTenant` (người nhận) và `Landlord` (ba chữ ký). Không ký lại hợp đồng gốc.

`ContractSigningSessions` trỏ tới đúng file được phát hành; `ContractFiles` xác định tài liệu là hợp đồng gốc hay phụ lục. Tập người phải ký được xác định từ loại tài liệu và điều khoản phụ lục.

#### Điều kiện chuyển giao Q11

- Lưu bất biến phiên bản nội dung ba bên xác nhận, gồm ngày hiệu lực, kỳ cuối của A, kỳ đầu của B, toàn bộ quyền hưởng cọc sang B và cảnh báo hóa đơn A có thể làm chậm trả cọc. Gắn đủ ba chữ ký với chính tài liệu này. Không ghi khoản tự thỏa thuận giữa A và B thành công nợ Tronee.
- Khi tạo và trước chữ ký cuối, khóa theo hợp đồng và đọc lại các kỳ đã kết thúc, hóa đơn còn hiệu lực, phiên sửa và trạng thái đối soát. Không thiếu kỳ, không còn phiên sửa, không còn đối soát và mọi hóa đơn còn hiệu lực phải là `Paid` hoặc `NoPaymentRequired`. Không coi bản hủy là đã lập đủ. Chống phát sinh thay đổi xen giữa kiểm tra và ghi.
- Chỉ áp dụng đúng một lần khi đủ chữ ký hợp lệ và tới ngày hiệu lực. Đối chiếu người cũ, ghi lịch sử người đứng hợp đồng và quyền hưởng cọc cùng lần cập nhật `PrimaryTenantUserId`. Tính ranh giới trách nhiệm theo 00:00 giờ Việt Nam. Giữ nguyên bản ghi thu cọc, số dư, giá, ngày kết thúc và hạn thanh toán. Không phát sinh chi cho A, thu thêm B hoặc sửa hóa đơn A.
- Dữ liệu phân bổ nợ hoặc chia cọc theo chuyển giao cũ chỉ phục vụ bảo toàn chứng cứ và rà soát tương thích. Dừng sử dụng cho nghiệp vụ mới. Không xóa hoặc diễn giải lại dữ liệu cũ. Báo PO trước khi xóa mã hay dữ liệu.

Thông tin provider, trạng thái phiên, mã envelope, callback, chứng cứ/biên bản ký và khả năng truy xuất sau khi phiên hết hạn thuộc thiết kế phiên ký hoặc storage chứng cứ sẽ phân tích riêng. Nếu provider thực tế cần định danh từng participant để đối soát callback, đánh giá bổ sung khi tích hợp, không suy đoán field lúc này.

### `ContractOccupants`

`ContractOccupants` ở giai đoạn này ghi **người ở cùng đã liên kết tài khoản**, không phải danh sách đầy đủ mọi người thực tế ở. Người thuê chính có quyền từ tư cách đứng tên hợp đồng và lịch sử chuyển giao, không cần lặp ở bảng này chỉ để đánh giá.

| Field | Kiểu đề xuất | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Một user có thể ở nhiều đợt trong cùng hợp đồng; mỗi khoảng có ID riêng. |
| `RentalContractId` | `uuid` FK → `RentalContracts.RentalRequestId` | Xác định hợp đồng và tài sản đã ở. |
| `UserId` | `uuid` FK → `AuthUsers.Id`, NOT NULL | Tài khoản người ở cùng đã xác nhận liên kết; phục vụ quyền đánh giá/tra cứu hợp đồng. |
| `MoveInDate` | `date` | Ngày bắt đầu ở theo thỏa thuận đã có hiệu lực. |
| `MoveOutDate` | `date` NULL | Ngày kết thúc ở, exclusive; null nếu chưa xác định. |
| `CreatedAt` | `timestamptz` | Thời điểm chấp nhận liên kết/ghi dòng, khác `MoveInDate` có thể được khai hồi tố; hữu ích khi rà soát quyền đánh giá. |

Không có `Status`: `MoveInDate` và `MoveOutDate` cho biết chưa vào/đang ở/đã rời. `MoveOutDate > MoveInDate` nếu có. Một `UserId` không được có các khoảng ở chồng nhau trong cùng hợp đồng. Có thể dùng exclusion constraint theo khoảng ngày ở PostgreSQL; xác nhận lại khi thiết kế migration. Khi hợp đồng thực sự kết thúc, đóng khoảng ở còn mở tại ngày kết thúc hiệu lực. Không cascade xóa lịch sử cư trú/chứng cứ đánh giá.

`UserId` chỉ được tạo khi người dùng xác nhận liên kết bằng tài khoản của chính họ hoặc cơ chế đối soát đáng tin cậy; Landlord không được gắn tùy ý ID của người khác. Nếu phụ lục đã ký thêm một người nhưng người đó chưa có tài khoản/chưa xác nhận, chỉ cập nhật `RentalContracts.OccupantCount`; chưa tạo dòng `ContractOccupants`. Sau này khi họ liên kết tài khoản, tạo dòng với `MoveInDate` có căn cứ từ phụ lục và `CreatedAt` là thời điểm liên kết. Nếu phụ lục bớt người đã liên kết, đặt `MoveOutDate` khi phụ lục có hiệu lực. Người đã ở rồi rời đi vẫn có thể được xét đánh giá theo khoảng ở lịch sử; người chưa tới ngày vào không đủ điều kiện.

Nguồn mẫu hợp đồng (tài liệu tham chiếu gốc: `contract-template-schema.md`), hợp đồng (tài liệu tham chiếu gốc: `rental-contract-schema-analysis.md`), phụ lục (tài liệu tham chiếu gốc: `contract-appendix-schema-analysis.md`), file (tài liệu tham chiếu gốc: `contract-file-schema-analysis.md`), phiên ký (tài liệu tham chiếu gốc: `contract-signing-session-schema-analysis.md`), chữ ký (tài liệu tham chiếu gốc: `contract-signature-schema-analysis.md`) và người ở (tài liệu tham chiếu gốc: `contract-occupant-schema-analysis.md`).

## 7. Hóa đơn định kỳ

### `BillingServiceTypes`

| Field | Kiểu | Vai trò |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh ổn định cho bảng giá dịch vụ và dòng hóa đơn. |
| `Name` | `varchar(100)` NOT NULL | Tên dịch vụ do Admin cấu hình, như Điện, Nước, Internet. |
| `IconKey` | `varchar(512)` NOT NULL | Khóa ảnh icon trong storage; API tạo URL cho FE. |
| `MeterUnit` | `varchar(30)` NULL | Đơn vị chỉ số như `kWh`, `m3`; null nếu loại dịch vụ không tính theo đồng hồ. |
| `IsActive` | `boolean` NOT NULL | Cho phép/chặn chọn loại dịch vụ cho cấu hình giá mới mà không xóa lịch sử. |

`Name` không rỗng, unique sau khi chuẩn hóa hoa thường/khoảng trắng. `IconKey` phải trỏ tới ảnh đã được hệ thống xác thực; không lưu URL có hạn sử dụng. Nếu `RentalPropertyServicePrices.PricingUnit = MeterReading`, loại dịch vụ phải có `MeterUnit`. Có `MeterUnit` không buộc mọi tài sản phải thu theo đồng hồ; từng tài sản chọn `PricingUnit` ở bảng giá của mình. `IsActive = false` chặn cấu hình giá mới, không tự xóa bảng giá/hóa đơn đã có. `InvoiceItems.DescriptionSnapshot` giữ tên lúc phát hành và `Details.unit` giữ mã đơn vị đã dùng, nên đổi tên/icon hiển thị của catalog không viết lại hóa đơn cũ; không đổi ý nghĩa/đơn vị đo của một loại đã được dùng.

### `Invoices` — 14 field

| Field | Kiểu | Vì sao cần; nếu thiếu thì sao |
| --- | --- | --- |
| `Id` | `uuid` PK | Khóa cho các dòng và giao dịch thanh toán sau này; nếu thiếu không có tham chiếu ổn định. |
| `InvoiceNumber` | `varchar(50)` NOT NULL, UNIQUE | Mã hóa đơn được cấp khi tạo và phát hành. |
| `RentalContractId` | `uuid` NOT NULL FK → `RentalContracts.RentalRequestId` | Biết hợp đồng bị tính tiền, tài sản và quyền xem; nếu chỉ gắn phòng thì không hỗ trợ Nhà nguyên căn. |
| `BillToUserId` | `uuid` NOT NULL FK → `AuthUsers.Id` | Người đứng hợp đồng ở ngày cuối thuộc kỳ tính tiền theo lịch sử Q11. Giữ bất biến qua phát hành muộn và sửa. Không lấy người thuê hiện tại để suy ra người trả của kỳ cũ. |
| `BillingMonth` | `date` NOT NULL, ngày luôn là 1 | Lưu tháng được tính dưới dạng ngày chuẩn, ví dụ `2027-04-01`; API/FE hiển thị `04/2027`. Dùng lọc/sắp xếp/chống phát trùng, không cần chuỗi `MM/YYYY`. |
| `DueDate` | `date` NULL | Hạn thanh toán của hóa đơn cần thanh toán. Có thể null nếu tổng tiền bằng 0. |
| `Status` | `varchar(20)` NOT NULL | `Unpaid`, `Paid`, `Cancelled` hoặc `NoPaymentRequired` (**Không cần thanh toán**); thể hiện nghĩa vụ thanh toán và vòng đời của chứng từ. |
| `CreatedAt` | `timestamptz` NOT NULL | Mốc tạo bản ghi hóa đơn. |
| `IssuedAt` | `timestamptz` NOT NULL | Mốc công bố bản đang có hiệu lực. Lần phát hành đầu diễn ra cùng lúc tạo hóa đơn. |
| `Revision` | `int` NOT NULL | Số của bản đang có hiệu lực, bắt đầu từ 1. Các dòng của bản trước vẫn được giữ. |
| `EditingStartedAt` | `timestamptz` NULL | Có giá trị khi chủ trọ đang sửa hóa đơn `Unpaid` theo quy tắc khóa cấp QR. |
| `PaidAt` | `timestamptz` NULL | Có giá trị khi `Paid`. Với tiền mặt, lấy thời điểm chủ trọ xác nhận. Với chuyển khoản, lấy thời điểm ngân hàng ghi nhận giao dịch được công nhận thanh toán. |
| `CancelledAt` | `timestamptz` NULL | Mốc hủy chứng từ đã phát hành; nếu thiếu không biết tại thời điểm đối chiếu hóa đơn còn hiệu lực hay chưa. |
| `CancellationReason` | `text` NULL | Ghi lý do hủy/sửa sai để hai bên hiểu vì sao hóa đơn đã nhận không còn hiệu lực; không buộc họ suy từ Chat. |

### Ràng buộc và chuyển trạng thái

- `BillingMonth` là ngày 1 của tháng, lưu kiểu `date` để DB có thể ràng buộc và làm phép tính tháng; format `MM/YYYY` là biểu diễn ở API/FE. Mọi dòng phải nằm trong `[BillingMonth, BillingMonth + 1 month)`. Tiền thuê và dịch vụ tính theo phần thời gian thuê trong tháng, nên một kỳ cuối có thể kết thúc ngày 15. Dòng theo đồng hồ cần chỉ số đầu/cuối của khoảng thực tính. `SUM(InvoiceItems.Amount)` trên các dòng của bản đang có hiệu lực là tổng hiển thị và số phải thanh toán; không nhận tổng từ FE.
- Khi **tạo hóa đơn**, Landlord được gửi **0..N** khoản phụ thu/khấu trừ; mỗi khoản thành một `InvoiceItem` riêng với mô tả cụ thể, không ghi đè đơn giá tiền thuê/dịch vụ. Chủ trọ nhập dữ liệu trên biểu mẫu. Khi dữ liệu hợp lệ, BE lưu các dòng cùng lúc tạo và phát hành hóa đơn. Thay đổi sau phát hành thực hiện theo quy tắc khóa cấp QR với hóa đơn Unpaid.
- Chỉ phát hành từ 00:00 giờ Việt Nam của ngày kết thúc khoảng tính, ngày này không thuộc khoảng (INV-15, INV-16, D57-187).
- Tạo và phát hành ở trạng thái `Unpaid`: khi chủ trọ phát hành và hóa đơn có đủ dữ liệu cùng tháng với tổng dương, backend kiểm tra lại giá/chỉ số, cấp mã, lưu `IssuedAt` và `DueDate` trong cùng transaction. Hạn thanh toán là mốc `PaymentDay` gần nhất của hợp đồng sau ngày phát hành theo giờ Việt Nam. Từ đây chỉ cập nhật nội dung hóa đơn Unpaid qua quy tắc khóa cấp QR ở business flow.
- Tổng bằng 0 được phát hành ở trạng thái **Không cần thanh toán**, khóa nội dung và đủ điều kiện hoàn thành nghĩa vụ hóa đơn kỳ cuối. Không ghi `PaidAt`, không tạo giao dịch hay nguồn doanh thu. Nếu tổng âm hoặc thiếu dữ liệu bắt buộc, trả lỗi và chưa tạo hóa đơn.
- `Unpaid → Paid` khi chủ trọ có quyền xác nhận đã nhận đủ tiền mặt, hoặc khi webhook/đối soát công nhận một giao dịch chuyển khoản trả đủ `SUM(InvoiceItems.Amount)` cho đúng hóa đơn và người nhận. Ghi `PaidAt` cùng lần chuyển trạng thái. Thao tác lặp giữ nguyên kết quả. Hóa đơn `Paid` được giữ cố định.
- Phát hành bản sửa của hóa đơn `Unpaid` tính lại `DueDate` theo ngày phát hành bản sửa. Mỗi bản phát hành phải lưu bền thời điểm, người phát hành và hạn thanh toán của bản đó, để đối chiếu hạn cũ (INV-17, D57-187). Các giá trị này nằm ở `InvoiceRevisions`.
- `Unpaid → Không cần thanh toán`: khi bản sửa đưa tổng về 0. Khóa nội dung, `DueDate` thành null, không ghi `PaidAt`, không tạo giao dịch hay nguồn doanh thu. Hạn cũ vẫn được lưu theo bản phát hành trước. Bản sửa có tổng âm bị từ chối và hóa đơn giữ nguyên (BILL-04, D57-188).
- `Unpaid → Cancelled`: chỉ cho hủy hóa đơn chưa nhận tiền hợp lệ và không còn vướng đối soát theo PAY-07B, PAY-20 và PAY-28. Giữ mã, `IssuedAt`, `DueDate` và mọi dòng cũ. `CancelledAt` và `CancellationReason` bắt buộc. Tạo hóa đơn thay thế với mã mới. `Cancelled` là trạng thái kết thúc.
- Mỗi `(RentalContractId, BillingMonth)` có tối đa một hóa đơn còn hiệu lực. Khóa duy nhất có điều kiện `WHERE "Status" <> 'Cancelled'` không chứa `BillToUserId`. Trước khi đổi khóa vật lý phải kiểm các nhóm trùng và lịch sử người trả, dừng để tra soát nếu có xung đột. Không tự gộp, hủy hay xóa chứng từ. Với kỳ có ngày kết thúc loại trừ, dùng ngày liền trước mốc kết thúc kỳ để xác định người trả. Chuyển giao không tách dòng theo người hay kết thúc kỳ sớm.
- Mọi hóa đơn có `IssuedAt` và `InvoiceNumber`. Hóa đơn `Unpaid`, `Paid` và `Cancelled` có `DueDate`. Hóa đơn `Cancelled` có `CancelledAt` và `CancellationReason`. Chỉ `Paid` có `PaidAt`. Tổng tiền lấy từ các dòng hóa đơn. Chỉ báo quá hạn khi `DueDate < today AND Status = Unpaid` và không còn chờ đối soát. Giữ ngày hạn gốc.

Người thuê chỉ được xem hóa đơn mang `BillToUserId` của mình. Chủ trọ xem trong phạm vi quản lý. Kiểm danh sách, chi tiết, tệp và thông báo theo cùng điều kiện. Không cấp quyền theo cư trú, quyền hưởng cọc hoặc người thuê hiện tại. Xem [quyền xem hóa đơn](../business-flow.md#quyền-xem-và-lịch-sử-hóa-đơn).

### `InvoiceRevisions` — 5 field

Mỗi lần phát hành, kể cả lần đầu và mỗi bản sửa, ghi thêm một dòng. Dòng đã ghi không đổi (INV-17, D57-187).

| Field | Kiểu | Vai trò |
| --- | --- | --- |
| `InvoiceId` | `uuid` PK (thành phần), FK → `Invoices.Id` | Hóa đơn được phát hành. |
| `Revision` | `int` PK (thành phần) | Số thứ tự của bản phát hành, bắt đầu từ 1. |
| `IssuedAt` | `timestamptz` NOT NULL | Thời điểm phát hành bản này. |
| `IssuedByUserId` | `uuid` NOT NULL FK → `AuthUsers.Id` | Người phát hành bản này. |
| `DueDate` | `date` NULL | Hạn thanh toán của bản này. Null khi tổng bằng 0. |

### `InvoiceItems` — 10 field

| Field | Kiểu | Vai trò |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh dòng hóa đơn. |
| `InvoiceId` | `uuid` NOT NULL, FK ghép cùng `Revision` → `InvoiceRevisions` | Dòng thuộc đúng hóa đơn. |
| `Revision` | `int` NOT NULL | Bản phát hành chứa dòng này. Tổng hóa đơn chỉ cộng các dòng của bản đang có hiệu lực. |
| `ItemType` | `varchar(20)` NOT NULL | `Rent`, `Service`, `Surcharge`, `Deduction`; xác định bản chất dòng, kể cả khi `ServiceTypeId` null. |
| `ServiceTypeId` | `uuid` NULL FK → `BillingServiceTypes.Id` | Chỉ có giá trị với `ItemType = Service`. |
| `DescriptionSnapshot` | `varchar(255)` NOT NULL | Tên khoản thu tại lúc phát hành; không đổi khi Admin sửa tên catalog. |
| `PeriodStart` | `date` NOT NULL | Đầu khoảng được tính, inclusive. |
| `PeriodEnd` | `date` NOT NULL | Cuối khoảng được tính, exclusive. |
| `Details` | `jsonb` NOT NULL | Bản chụp đầu vào và đơn giá cần để diễn giải phép tính. |
| `Amount` | `numeric(14,2)` NOT NULL | Thành tiền của dòng do BE tính và phân bổ tại lúc phát hành, sao cho tổng các dòng bằng tổng hóa đơn đã làm tròn một lần (BILL-01, D57-125). |

### `Details` — cấu trúc đã chốt

```json
{
  "quantity": "25.000",
  "unit": "kWh",
  "unitPrice": "4000.00",
  "inputs": {
    "startReading": "120.000",
    "endReading": "145.000"
  }
}
```

Bốn key `quantity`, `unit`, `unitPrice`, `inputs` ở cấp đầu luôn có mặt; đây là **schema JSONB đã chốt**, không thêm key `v`, `method` hoặc `amount`. `quantity` và `unitPrice` là chuỗi decimal chuẩn; `unit` là mã đơn vị ổn định cho tiền thuê/dịch vụ, hoặc `""` cho phụ thu/khấu trừ; `inputs` là object. Với dòng theo đồng hồ, phụ thu và khấu trừ, giá trị chính xác của dòng là `quantity × unitPrice` trước khi làm tròn. Với tiền thuê, dịch vụ theo tháng và dịch vụ theo người-tháng, BE tính giá trị chính xác từ đơn giá, số ngày của khoảng và số ngày của tháng, thêm số người với dịch vụ theo người-tháng. `quantity` của các dòng này có thể đã làm tròn, nên không tính lại tiền bằng `quantity × unitPrice`. Tổng hóa đơn làm tròn một lần, nên `Amount` của một dòng có thể lệch 1 đồng so với tự làm tròn dòng đó (BILL-01, D57-125). Phần tháng lẻ được dựng lại chính xác từ `PeriodStart`, `PeriodEnd` và số ngày của tháng. `Amount` ở cột riêng, không lặp trong JSON. Nếu thay cấu trúc JSON không tương thích về sau, cần migration hoặc mở rộng tương thích ngược.

| `ItemType` | `ServiceTypeId` | `unit` | `inputs` | Nguồn `unitPrice` / cách xác định `quantity` |
| --- | --- | --- | --- | --- |
| `Rent` | NULL | `month` | `{}` | `RentalContracts.MonthlyRent` có hiệu lực; `quantity` là số tháng được thu. |
| `Service` theo tháng | Có | `month` | `{}` | `RentalPropertyServicePrices.UnitPrice` có hiệu lực; `quantity` là số tháng tính phí. |
| `Service` theo người-tháng | Có | `person-month` | `{}` | Giá dịch vụ có hiệu lực; `quantity` là tổng người-tháng. |
| `Service` theo đồng hồ | Có | `BillingServiceTypes.MeterUnit`, như `kWh`, `m3` | `startReading` và `endReading` | Giá dịch vụ có hiệu lực; `quantity = endReading - startReading`. |
| `Surcharge` / `Deduction` | NULL | `""` | `{}` | Landlord nhập khoản tùy chọn khi tạo hóa đơn hoặc sửa hóa đơn `Unpaid` đủ điều kiện; `quantity = 1`, `unitPrice` dương/âm theo loại. |

Với phòng trong Khu trọ, dòng `Service` dùng `RentalPropertyServicePrices` của Khu trọ mẹ; với Nhà nguyên căn dùng bảng giá của chính tài sản. Chỉ dịch vụ được cấu hình thu phí mới có dòng. `unit` được chụp vào `Details` khi phát hành; FE có thể hiển thị `month` là “tháng”, `person-month` là “người-tháng”, `m3` là “m³”; với `unit = ""`, không hiện đơn vị. `DescriptionSnapshot` được BE tự điền cho `Rent` là `"Giá thuê"` và cho `Service` bằng `BillingServiceTypes.Name`; với `Surcharge`/`Deduction`, Landlord nhập mô tả cụ thể khi còn nháp. Sau phát hành không cập nhật snapshot khi catalog đổi tên.

### Ví dụ

| Khoản | `Details` | `Amount` |
| --- | --- | --- |
| Tiền thuê một tháng | `{"quantity":"1.0000","unit":"month","unitPrice":"5000000.00","inputs":{}}` | `5000000.00` |
| Điện 120 → 145 kWh | `{"quantity":"25.000","unit":"kWh","unitPrice":"4000.00","inputs":{"startReading":"120.000","endReading":"145.000"}}` | `100000.00` |
| Nước 20 → 28 m³ | `{"quantity":"8.000","unit":"m3","unitPrice":"20000.00","inputs":{"startReading":"20.000","endReading":"28.000"}}` | `160000.00` |
| Internet một tháng | `{"quantity":"1.0000","unit":"month","unitPrice":"100000.00","inputs":{}}` | `100000.00` |
| Phí rác 2 người-tháng | `{"quantity":"2.0000","unit":"person-month","unitPrice":"30000.00","inputs":{}}` | `60000.00` |
| Phụ thu | `{"quantity":"1.0000","unit":"","unitPrice":"150000.00","inputs":{}}` | `150000.00` |
| Khấu trừ | `{"quantity":"1.0000","unit":"","unitPrice":"-100000.00","inputs":{}}` | `-100000.00` |

### Ràng buộc và giới hạn

- `PeriodStart < PeriodEnd`; `unitPrice` dương với `Rent`/`Service`/`Surcharge`, âm với `Deduction`, và `Amount` không trái dấu với `unitPrice`. `quantity > 0`, trừ dòng theo đồng hồ có hai chỉ số bằng nhau: đây là dòng hợp lệ với `quantity` và `Amount` bằng 0 (D57-121). Dịch vụ không thu không có dòng. Tổng bằng 0 phát hành ở trạng thái **Không cần thanh toán** (BILL-04). Tổng âm thì không tạo hóa đơn.
- Mọi `PeriodStart/PeriodEnd` phải nằm trong tháng `Invoices.BillingMonth`; tiền thuê và dịch vụ trên cùng hóa đơn đều thuộc tháng đó. Nếu tháng có hai người đứng tên, chia các dòng theo khoảng trách nhiệm của từng người và tạo hóa đơn tương ứng.
- BE tạo `Details` cho `Rent`/`Service` từ hợp đồng, bảng giá và chỉ số đã nhập; không chấp nhận JSON tùy ý từ FE. `ServiceTypeId`, `unit` và hình dạng `inputs` của `Service` phải phù hợp `RentalPropertyServicePrices.PricingUnit` được chọn. Dòng theo đồng hồ phải có đúng hai chỉ số, `endReading >= startReading` và `quantity = endReading - startReading`. `Rent`/dịch vụ không đo có `inputs = {}`; điều chỉnh có `quantity = 1`, `unit = ""`, `inputs = {}` và BE lấy tiền từ lệnh nhập khoản điều chỉnh đã validate.
- `DescriptionSnapshot` không rỗng. Khi tạo và phát hành, BE chụp tên từ nguồn hiện hành cùng các giá trị tiền. `BillingServiceTypes.Name` có thể đổi về sau mà không viết lại hóa đơn cũ.
- Hóa đơn `Unpaid` chỉ sửa theo [quy tắc khóa cấp QR](../business-flow.md#sửa-hóa-đơn-unpaid-và-khóa-cấp-qr). Trong lúc sửa, nội dung đang có hiệu lực không đổi. Hóa đơn `Paid` hoặc `Cancelled` giữ nguyên chứng từ. Thay bảng giá không tự đổi đơn giá đã lưu trong `Details`.
- MVP ghi một cặp chỉ số đầu/cuối theo dòng dịch vụ. Thay đồng hồ giữa kỳ thuộc phạm vi sau MVP.
- Tháng lẻ và người-tháng tính theo số ngày thực của tháng, làm tròn một lần ở tổng (BILL-01, D57-125). Giá dịch vụ mới chỉ có hiệu lực từ đầu tháng (BILL-03).

### Phụ thu và khấu trừ — đã chốt cấu trúc dòng

`ItemType` có `Rent`, `Service`, `Surcharge`, `Deduction`. Không dùng `ServiceTypeId = NULL` để suy ra mọi dòng là tiền thuê nữa: `Rent`, `Surcharge`, `Deduction` có FK null; `Service` có FK tới `BillingServiceTypes`. `DescriptionSnapshot` của hai loại điều chỉnh do Landlord nhập trên biểu mẫu và BE kiểm tra không rỗng/độ dài.

Vẫn dùng đúng bốn key chung của `Details`. Phụ thu VND 150.000: `{"quantity":"1.0000","unit":"","unitPrice":"150000.00","inputs":{}}`, `Amount = 150000.00`. Khấu trừ VND 100.000: `{"quantity":"1.0000","unit":"","unitPrice":"-100000.00","inputs":{}}`, `Amount = -100000.00`. Quy tắc phân bổ `Amount` ở trên áp dụng cho mọi dòng. `ItemType` và dấu của `unitPrice`/`Amount` phải khớp. Các dòng Rent/Service không âm. Tổng hóa đơn là tổng có dấu của mọi dòng. Nếu tổng bằng 0, phát hành ở trạng thái **Không cần thanh toán**.

Khi tạo hóa đơn, Landlord có thể gửi **0..N dòng phụ thu hoặc khấu trừ**. BE lưu các dòng trong cùng transaction tạo và phát hành hóa đơn. Tiền thuê và dịch vụ do BE tính. Khoản điều chỉnh có mô tả riêng, còn `Details.inputs` giữ `{}`. FE hiển thị tổng trước khi phát hành. Sau khi phát hành, áp dụng quy tắc chỉnh sửa hóa đơn `Unpaid` và khóa QR.

Hóa đơn kỳ cuối lấy kỳ và mốc tính tiền thuê, dịch vụ theo ngày kết thúc hiện hành của hợp đồng sau phụ lục có hiệu lực. Chủ trọ thêm phụ thu hoặc khấu trừ khi lập hóa đơn theo nhu cầu. Với khoản bàn giao phát sinh ngoài kỳ, `PeriodStart/PeriodEnd` biểu diễn khoảng ghi nhận trong kỳ hóa đơn. Ngày phát sinh và căn cứ thể hiện ở mô tả dòng điều chỉnh. Bàn giao trễ giữ nguyên kỳ hóa đơn và mốc tính các dòng tiền thuê, dịch vụ.

Nguồn catalog dịch vụ (tài liệu tham chiếu gốc: `billing-service-type-schema.md`), hóa đơn (tài liệu tham chiếu gốc: `invoice-schema-analysis.md`), dòng hóa đơn và Details (tài liệu tham chiếu gốc: `invoice-item-schema.md`) và quy tắc hóa đơn còn mở (tài liệu tham chiếu gốc: `billing-business-flow-open-decisions.md`).

## 8. Chat và thông báo

### `Conversations` (7 field)

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh cuộc Chat để thành viên và tin nhắn tham chiếu. |
| `Type` | `varchar(20)` | Phân biệt `Direct`, `PropertyGroup` và `Support` (đề xuất D57-152), từ đó áp ràng buộc tạo/đọc theo loại. |
| `DirectUserLowId` | `uuid` NULL FK `AuthUsers.Id` | Người thứ nhất của cặp Direct sau khi chuẩn hóa thứ tự UUID; cho phép unique cặp trong DB. |
| `DirectUserHighId` | `uuid` NULL FK `AuthUsers.Id` | Người thứ hai; cùng LowId chặn hai cuộc Chat 1:1 giữa cùng hai người. |
| `RentalPropertyId` | `uuid` NULL FK `RentalProperties.Id` | Chỉ nhóm khu trọ cần bối cảnh tài sản; Chat Direct không gắn cứng một chỗ thuê. |
| `Title` | `varchar(150)` NULL | Tên nhóm mặc định theo tên khu và có thể đổi; Direct hiển thị tên người còn lại. |
| `CreatedAt` | `timestamptz` | Mốc tạo để truy vết và phân trang hộp thư khi chưa có tin. |

CHECK theo `Type`: Direct có hai user FK khác nhau, sắp thứ tự `Low < High`, không có property/title. PropertyGroup có property/title, không có hai user FK. Với loại Support, hai user FK, property và title đều null. Dữ liệu hiển thị lấy từ hồ sơ hỗ trợ, quyền đọc và gửi xét theo hồ sơ và thành viên (đề xuất D57-152). Unique partial cho cặp Direct. Đề xuất unique partial `RentalPropertyId` của PropertyGroup nếu chốt **một nhóm cộng đồng mặc định/khu trọ**. Kiểm tra tài sản có `RentalMode = ByRoom` tại use case ghi. Cặp Direct trùng FK thành viên ở mức biểu diễn nhưng có vai trò riêng: tạo khóa unique ở DB; bảng thành viên bên dưới giữ lịch sử/quyền đọc. Hai dòng phải được tạo cùng transaction.

### `ConversationParticipants` (7 field)

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Mỗi lần tham gia có ID riêng; một người có thể rời rồi vào lại. |
| `ConversationId` | `uuid` FK `Conversations.Id` | Xác định cuộc Chat. |
| `UserId` | `uuid` FK `AuthUsers.Id` | Xác định tài khoản được đọc và gửi tin. |
| `Role` | `varchar(15)` | `Admin` hoặc `Member`; chỉ Admin nhóm được quản lý thành viên. Direct có hai Member. |
| `JoinedAt` | `timestamptz` | Giới hạn lịch sử thành viên mới được xem. |
| `LeftAt` | `timestamptz` NULL | Chặn đọc/gửi tin mới khi bị gỡ/rời, vẫn giữ quyền với tin trong khoảng đã tham gia. |
| `LastReadMessageId` | `uuid` NULL FK `ChatMessages.Id` | Mốc đã đọc của từng lượt tham gia; tính unread mà không cần lưu bộ đếm. |

Unique partial `(ConversationId, UserId)` khi `LeftAt IS NULL`; không cho các khoảng của cùng người trong một conversation chồng lấn. `LastReadMessageId` phải thuộc cùng conversation và trong khoảng được xem, bảo vệ bằng composite FK nếu triển khai được và kiểm tra thời gian ở BE. Không có `UnreadCount` hoặc `IsMuted` vì chưa chốt những chức năng đó.

### `ChatMessages` (8 field)

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh tin; client có thể gửi UUID đã tạo để gửi lại an toàn khi mất kết nối. |
| `ConversationId` | `uuid` FK `Conversations.Id` | Tin thuộc đúng cuộc Chat. |
| `SenderParticipantId` | `uuid` NULL FK `ConversationParticipants.Id` | Gắn tin của người thật với đúng **lượt tham gia**; null cho tin hệ thống. |
| `SenderKind` | `varchar(12)` | `User` hoặc `System`; sau này thêm `Agent` mà không giả mạo một tài khoản người dùng. |
| `Body` | `text` NULL | Văn bản; null khi chỉ gửi file hoặc thẻ chỗ thuê. |
| `SharedRentalPropertyId` | `uuid` NULL FK `RentalProperties.Id` | Thẻ khu trọ/nhà được chia sẻ trong Chat. |
| `SharedRoomId` | `uuid` NULL FK `Rooms.Id` | Thẻ phòng được chia sẻ trong Chat. |
| `SentAt` | `timestamptz` | Thứ tự tin và giới hạn lịch sử theo lượt tham gia; lấy giờ server. |

CHECK: tối đa một FK chỗ thuê; `SenderKind = User` phải có SenderParticipantId, `System` không có. SenderParticipantId phải thuộc ConversationId và còn quyền gửi tại `SentAt`; có thể bảo vệ cùng-conversation bằng composite FK, kiểm tra quyền theo thời gian trong transaction gửi. Tin có nội dung không rỗng, một thẻ chỗ thuê hoặc ít nhất một attachment; trường hợp attachment-only kiểm tra trong transaction vì dữ liệu ở bảng con. Index `(ConversationId, SentAt, Id)` để phân trang ổn định. Không thêm `EditedAt`, `DeletedAt`, `ReplyToMessageId` trước khi chốt các chức năng đó.

### `ChatMessageAttachments` (6 field)

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh từng file trong một tin có nhiều file. |
| `ChatMessageId` | `uuid` FK `ChatMessages.Id` | File thuộc đúng tin. |
| `ObjectKey` | `text` UNIQUE | Vị trí file trong storage private; không lưu URL hết hạn. |
| `FileName` | `varchar(255)` | Tên an toàn để hiển thị/tải xuống. |
| `MimeType` | `varchar(100)` | Chọn trình hiển thị ảnh/file và giới hạn loại file. |
| `SizeBytes` | `bigint` | Kiểm tra giới hạn upload và hiển thị dung lượng. |

Backend xác minh file thực tồn tại, thuộc upload được phép và loại/kích thước thật trước khi gắn vào tin. File chỉ truyền qua API, kiểm quyền xem tin theo khoảng tham gia ở mỗi lần tải; không cấp URL trực tiếp tới storage. Không dùng `ListingMedia` công khai cho file Chat riêng tư.

### Quy tắc nhóm khu trọ

Lúc tạo nhóm lần đầu, thêm chủ trọ và các tài khoản hiện cư trú lấy từ `RentalContracts.PrimaryTenantUserId` cùng `ContractOccupants.UserId` của các hợp đồng phòng đang có hiệu lực trong cùng khu; loại trùng UserId. `OccupantCount` không chứa danh tính. Tạo lặp chỉ mở nhóm cũ, không chạy lại thêm hàng loạt. Sau đó mọi thao tác thêm/gỡ là thủ công; hợp đồng thay đổi không tự đổi quyền Chat. Người chuyển đi nhưng chủ trọ chưa gỡ vẫn được đọc/gửi tin mới; giao diện quản lý nên cảnh báo chủ trọ rà soát. Tin mới chỉ hiện với thành viên đang tham gia; thành viên mới không xem lịch sử trước `JoinedAt`; nếu rời rồi vào lại, không xem tin của khoảng vắng mặt. Trạng thái đang gõ/online là dữ liệu thời gian thực, không thuộc bốn bảng này.

### Điều còn cần chốt

- Một nhóm mặc định/khu trọ hay cho tạo nhiều nhóm? Đề xuất một nhóm mặc định để nút tạo nhanh idempotent.
- Chủ trọ chỉ được thêm tài khoản cư dân hiện hành đã liên kết hợp đồng, hay thêm bất kỳ tài khoản Tronee nào? Đề xuất giới hạn cư dân hiện hành.
- Thành viên có được tự rời nhóm không, và ai có quyền đổi Admin khi chủ khu trọ thay đổi? Đề xuất cho rời, chuyển quyền Admin theo một thao tác rõ ràng, không suy từ việc đổi owner FK.
- Có cho mỗi tin nhiều attachment không? Schema đề xuất hỗ trợ; nếu sản phẩm chỉ cho một, có thể gộp vào tin và bỏ bảng attachment.

### `Notifications` — 9 field

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Định danh thông báo để mở/đánh dấu đã đọc; có thể cấp UUID ổn định theo event-recipient khi phát bất đồng bộ để chống tạo lặp. |
| `RecipientUserId` | `uuid` FK `AuthUsers.Id` | Inbox riêng và quyền đọc; không dùng vai trò hiện hành làm người nhận vì vai trò có thể đổi sau sự kiện. |
| `Type` | `varchar(50)` | Mã sự kiện cố định của backend; cùng `TargetId` xác định ngữ cảnh nghiệp vụ và đích nội bộ được phép (D57-147, D57-148). |
| `Workspace` | `varchar(15)` NOT NULL | Ngữ cảnh lúc phát sự kiện, CHECK thuộc `Tenant` hoặc `Landlord`. Dùng để lọc và đếm chưa đọc theo workspace của tài khoản (D57-147). |
| `Title` | `varchar(255)` | Tiêu đề đã duyệt cho inbox của người nhận, được chụp khi tạo để giữ nội dung lịch sử (D57-147). |
| `Body` | `text` | Nội dung đã duyệt cho inbox của người nhận, lưu khi tạo với dữ liệu đã tối thiểu hóa (D57-147). |
| `TargetId` | `uuid` NULL | Định danh nguồn cần mở; bảng đích suy từ `Type`, không cần `ReferenceType` tự do. Null cho thông báo không dẫn tới bản ghi cụ thể. |
| `CreatedAt` | `timestamptz` | Sắp xếp inbox và xác định thời điểm phát. |
| `ReadAt` | `timestamptz` NULL | Null là chưa đọc; có giá trị là đã đọc và ghi thời điểm, không cần `IsRead`. |

Quyền đọc thông báo theo `RecipientUserId` được kiểm tra riêng với quyền mở đích. Người nhận vẫn đọc được tiêu đề và nội dung đã duyệt (`Title` và `Body`) trong inbox của chính họ khi đích hết hạn, không khả dụng, đã xóa hoặc không còn quyền truy cập. `TargetId` là tham chiếu điều hướng, `Type` xác định loại đích trong allowlist của BE. BE kiểm tra workspace và quyền trên bản ghi khi mở. Nếu chặn đích, không trả tài liệu hợp đồng hoặc dữ liệu bản ghi đích và không lộ thêm dữ liệu qua bản xem trước, URL hoặc cache. Nguồn dữ liệu nghiệp vụ vẫn ở bảng sở hữu bản ghi. Không lưu URL tùy ý hay ý định điều hướng 30 phút trong `Notifications` (D57-147, D57-148).

Tạo thông báo trong cùng transaction với hành động nghiệp vụ, dùng `Id` ổn định theo lần phát sự kiện và người nhận. Với sự kiện có email, ghi thêm công việc vào `OutboxMessages` trong transaction đó. Index `(RecipientUserId, CreatedAt DESC, Id DESC)` cho inbox và partial index `(RecipientUserId, Workspace) WHERE ReadAt IS NULL` để đếm tổng và theo workspace khi cần tối ưu. Giữ `ReadAt >= CreatedAt`. Ghi `ReadAt` lần đầu sau khi mở đích thành công và kiểm quyền người nhận, đánh dấu lặp giữ thời điểm cũ. Mở đích thất bại giữ nguyên `ReadAt`, kể cả null hoặc mốc đã lưu. Khi có thông báo kế thừa, điền `Workspace` từ sự kiện/quan hệ có căn cứ trước khi áp NOT NULL. Không suy từ workspace đang mở hoặc role hiện tại. Trong giai đoạn chuyển tiếp, giữ tiêu đề, nội dung đã duyệt và mốc đọc đã lưu của thông báo chưa phân loại cho chính người nhận. Chỉ mở đích sau khi xác định workspace và kiểm quyền hiện hành (D57-147).

### Phân kênh app và email đã chốt

Email **thông báo nghiệp vụ** chỉ dành cho ba loại sự kiện dưới đây; cả ba đều có thông báo trong app. Email chỉ tóm tắt và dẫn về trang cần đăng nhập; không đính kèm KYC, giấy tờ tài sản, hợp đồng ký hoặc dữ liệu nhạy cảm. Trạng thái nghiệp vụ vẫn lấy từ bảng nguồn, không suy ra từ việc gửi/đọc email.

| Sự kiện | Người nhận | Kênh | Quy tắc |
| --- | --- | --- | --- |
| Hợp đồng đã được hệ thống tạo và sẵn sàng ký | Các bên phải ký | App + email | Gửi một lần khi bản hợp đồng bất biến sẵn sàng và phiên ký đã mở; email nêu hạn ký, dẫn vào hợp đồng. Không gửi lại chỉ vì một bên ký trước. |
| Phụ lục đã sẵn sàng ký | Tất cả người phải ký phụ lục, gồm bên chuyển giao nếu áp dụng | App + email | Gửi một lần khi nội dung phụ lục đã chốt và phiên ký mở; không gửi khi mới lưu bản nháp. |
| Kết quả đăng ký trở thành chủ trọ thông qua tài sản đầu tiên | Tenant nộp hồ sơ | App + email | Gửi kết quả duyệt hoặc từ chối của hồ sơ onboarding. Khi đã trở thành Landlord, kết quả duyệt các tài sản tiếp theo chỉ thông báo trong app. Thông báo onboarding thuộc ngữ cảnh `Tenant`. Kết quả duyệt đầu tiên có hành động chuyển sang Chủ trọ do người dùng chọn (D57-146). Nếu hồ sơ đầu bị từ chối và user vẫn là Tenant, lần nộp lại vẫn thuộc luồng đăng ký chủ trọ, không coi là tài sản bổ sung của Landlord. |

Các sự kiện nghiệp vụ khác (yêu cầu thuê, cọc, kết quả ký, lịch xem, KYC thông thường, tài sản bổ sung, hóa đơn, thanh toán, đánh giá, đổi trạng thái hỗ trợ theo đề xuất D57-152) dùng app; Chat dùng inbox Chat. Email xác minh địa chỉ, đặt lại mật khẩu và mã đăng nhập là **email phục vụ thao tác tài khoản**, không thuộc ba loại email thông báo nghiệp vụ trên. Đề xuất về email tổng hợp Chat trước đây không thuộc phạm vi đã chốt.

Chỉ gửi email thông báo nghiệp vụ tới địa chỉ đã xác minh. Một sự kiện nghiệp vụ tạo tối đa một thông báo app và một công việc gửi email cho mỗi người nhận. `Notifications.ReadAt` phục vụ inbox. Lịch thử lại và kết quả gửi nằm tại `OutboxMessages`. Nếu sau này Tronee muốn email nhắc hạn, biên nhận thanh toán hoặc email tổng hợp Chat thì cần chốt mở rộng riêng. Khi thiết kế kênh email, tuân thủ cấu hình xác thực domain và theo dõi tỷ lệ thư lỗi/spam theo hướng dẫn của nhà cung cấp email.

Nguồn chat (tài liệu tham chiếu gốc: `chat-schema-proposal.md`) và thông báo (tài liệu tham chiếu gốc: `notification-schema-analysis.md`).

## 9. Thanh toán — 10 bảng đã chốt

Tiền thuê và dịch vụ đi từ người thuê vào ngân hàng chủ trọ, SePay hỗ trợ đối soát. Chủ trọ thanh toán phí nền tảng theo kỳ qua payOS. `CommissionPolicies.RatePercent` khởi điểm là **5%**, áp dụng lên tổng giá trị chính xác, trước khi làm tròn, của các dòng `Rent` trong hóa đơn đã thanh toán (D57-125). Dòng dịch vụ, phụ thu và khấu trừ không tham gia căn cứ tính. Ví dụ, hóa đơn có 2.500.000 đồng tiền thuê và 500.000 đồng dịch vụ phát sinh 125.000 đồng hoa hồng sau khi thu. Tronee giữ cọc và chi cho người hưởng theo quyết định nghiệp vụ. Tingee là ứng viên kết nối ngân hàng cho cọc, còn phụ thuộc quyền thu và chi trên tài khoản thực tế.

| Bảng | Fields |
| --- | --- |
| `BankAccounts` | `Id`, `OwnerUserId?`, `BankBin`, `AccountNumberEncrypted`, `AccountHolderName`, `VerifiedAt?`, `DisabledAt?` |
| `BankAccountConnections` | `Id`, `BankAccountId`, `Provider`, `ExternalConnectionId`, `Status` |
| `PaymentRequests` | `Id`, `InvoiceId?`, `RentalDepositId?`, `CommissionStatementId?`, `ConnectionId`, `ReferenceCode`, `AcceptedTransactionId?`, `ProviderRequestId?` |
| `BankTransactions` | `Id`, `ConnectionId`, `ExternalTransactionId`, `Direction`, `Amount`, `OccurredAt`, `PaymentRequestId?`, `PayoutAttemptId?` |
| `CommissionPolicies` | `Id`, `RatePercent`, `EffectiveFrom`, `ClosingDay`, `PaymentTermDays` |
| `CommissionStatements` | `Id`, `LandlordUserId`, `BillingMonth`, `Status`, `IssuedAt?`, `DueAt?` |
| `CommissionStatementItems` | `Id`, `StatementId`, `SourceTransactionId?`, `CashInvoiceId?`, `OriginalItemId?`, `CommissionPolicyId`, `RevenueAmount`, `CommissionAmount`, `Reason?` |
| `DepositSettlements` | `Id`, `RentalDepositId`, `Reason`, `Status`, `CreatedAt`, `ApprovedAt?`, `ContractSigningSessionId?`, `TenantAcceptedAt?`, `LandlordAcceptedAt?`, `SourceTransactionId?` |
| `DepositPayouts` | `Id`, `SettlementId`, `RecipientUserId`, `Amount` |
| `PayoutAttempts` | `Id`, `DepositPayoutId`, `SourceConnectionId`, `DestinationBankAccountId`, `RequestKey`, `Status`, `CreatedAt`, `ProviderPayoutId?` |

`Id` là PK của từng bảng. Các cột `*Id` dùng FK đến bảng nghiệp vụ tương ứng, trừ mã do provider cấp. `RentalDepositId` trỏ tới PK `RentalDeposits.RentalRequestId`. `OriginalItemId` trỏ vào dòng hoa hồng gốc. Metadata riêng và enum của provider phải đối chiếu với đặc tả tích hợp.

- Tiền mặt dùng xác nhận của chủ trọ có quyền trên hóa đơn. Dùng `Invoices.PaidAt` chung cho hai phương thức. Tiền mặt lấy thời điểm chủ trọ xác nhận, chuyển khoản lấy thời điểm giao dịch được ngân hàng xác nhận đã nhận tiền. Hóa đơn `Paid` có giao dịch được công nhận qua `PaymentRequests.AcceptedTransactionId` là chuyển khoản. Hóa đơn `Paid` có `PaidAt` và không có giao dịch được công nhận là tiền mặt trong phạm vi hai phương thức này. Giao dịch đến muộn hoặc chưa khớp không thay đổi phương thức. Ghi trạng thái, thời điểm và liên kết giao dịch được công nhận trong cùng transaction. Dòng phí tiền mặt tham chiếu `CashInvoiceId`, duy nhất với dòng gốc. Số tiền lấy từ chi tiết hóa đơn đã phát hành. Phương án giữ 10 bảng mới.

- Một yêu cầu thu bền vững cho mỗi nghĩa vụ trong phương án tối giản. Với hóa đơn tiền thuê, tạo QR khi người thuê bấm Thanh toán, dùng số phải trả do BE tính và tài khoản nhận của chủ trọ. Dùng lại mã khi còn hiệu lực. Mỗi mã đã cấp phải đối soát được số tiền lúc cấp, kể cả khi hóa đơn Unpaid được sửa sau khi mã đóng. Giá trị này có thể lấy từ dữ liệu yêu cầu thu hoặc provider nếu truy xuất được khi đối soát. Trạng thái đã trả suy từ giao dịch được chấp nhận và nghĩa vụ gốc. Chỉ bổ sung vòng đời yêu cầu, thời hạn, hoặc dữ liệu checkout nếu provider phát hành link có vòng đời độc lập và phải khôi phục link đó. Nếu cần phát hành lại QR/link, giữ lịch sử từng mã và ràng buộc chỉ một giao dịch được công nhận trên **nghĩa vụ**, kể cả khi tiền đến từ hai mã. Khả năng từ chối chuyển sai số tiền và định danh qua VA được kiểm thử theo từng cấu hình ngân hàng trước khi bật.
- Khi công nhận giao dịch, khóa nghĩa vụ và kiểm tra nguyên tử giao dịch thuộc yêu cầu, đúng tài khoản, chiều vào, đủ tiền và đáp ứng điều kiện thời hạn. Hoàn tất ghi nhận và cập nhật trạng thái nghĩa vụ cùng transaction. Giao dịch đã được công nhận phải duy nhất và giữ lịch sử. Webhook trùng dùng cùng định danh giao dịch. Chỉ cần inbox `ProviderEvents` nếu xác nhận webhook trước khi ghi nghiệp vụ hoặc cần phát lại độc lập. Nếu xử lý đồng bộ, chỉ ACK sau commit và phải có cơ chế chủ động truy vấn bù sự kiện mất.
- `AccountNumberFingerprint` chỉ cần khi có quy tắc bắt buộc kiểm tra trùng tài khoản bằng khóa đối chiếu. `CredentialRef` và `Purpose` chỉ thêm khi có bí mật riêng theo kết nối hoặc cần cấu hình quyền nhiều mục đích trên cùng tài khoản. `BankReference`/nội dung chuyển cần lưu phần thực sự dùng để ghép và đối soát theo hợp đồng tích hợp. Tránh hai bản sao của cùng thông tin tài khoản đích. `DestinationBankAccountId` trên lần chi đã đủ nếu bản ghi tài khoản bất biến và được lưu trong suốt thời hạn tra soát.
- Cọc MVP có thể đối soát từ giao dịch được công nhận và các khoản phân bổ/chi còn hiệu lực. Khóa dòng cọc khi duyệt để tổng đã chi và đã dành chi không vượt tiền được phép giải ngân. Chỉ cho một lần chi đang xử lý hoặc chưa rõ kết quả cho mỗi phần. Lỗi cuối cho thử lại cùng nghĩa vụ. Dùng tra cứu mã cũ khi timeout. Chỉ tất toán sau khi mọi phần được xác nhận thành công. Ba bảng sổ kép chỉ xem xét khi cần đối soát quỹ và phí ngân hàng trong hệ thống, hạch toán nhiều tài khoản hoặc hỗ trợ các điều chỉnh mà sổ chi tiết hiện tại không biểu diễn được.

**Dữ liệu cần bảo toàn cho PAY-13 và PAY-20/21** (thiết kế đích, chưa phải migration triển khai).

- Theo từng hồ sơ và phiên bản, giữ tổng quyền hưởng mỗi bên, xác nhận, căn cứ của cơ quan có thẩm quyền nếu có, lệnh đã đối soát và phần đang chờ. Khóa cọc, kiểm toàn bộ hóa đơn hợp đồng trước chi riêng, trừ mỗi khoản đã chi đúng một lần. Từ chối quyền hưởng dưới số đã nhận, trả số tối thiểu từng bên. Lưu phản đối kèm bên, lý do, thời điểm và hóa đơn hoặc lệnh liên quan. Chặn lệnh mới có liên quan trong khi tra cứu, không đánh dấu tất toán phần chưa chi.
- Giữ mã sự kiện riêng với cặp kết nối và mã giao dịch. Lưu nguồn, lần phát hiện đầu, các báo lặp và mâu thuẫn, giờ ghi có, xác minh và tiếp nhận độc lập đủ độ chính xác, liên kết QR và phiên bản hóa đơn, bằng chứng tra cứu và kết luận. Không xóa chứng cứ khi rút yêu cầu thuê. Theo dõi chờ theo từng giao dịch liên quan, không để kết luận một khoản gỡ chặn khoản khác. Tạo việc Admin P0 một lần khi quá 24 giờ chưa kết luận, không tự gỡ.
- Tách biên nhận tất toán đầu tiên khỏi khoản chuyển thừa và khoản thiếu đã xác minh. Khoản thừa lưu người phải hoàn là chủ trọ, thông báo hai bên và xác nhận hoàn. Không nhân hoa hồng. Với tiền cọc thực nhận sau khi rút, Admin hoàn theo PAY-07.
- Với ngoại lệ cọc, `AdminAuditEvents` ghi người duyệt, thời điểm và căn cứ, tham chiếu hồ sơ hoặc quyết định có khoản chi đã duyệt. Ghi audit cùng transaction của quyết định quản trị (D57-149). [Luồng Admin xử lý cọc](../business-flow.md#admin-xử-lý-ngoại-lệ-tiền-cọc).
- Tronee chịu phí lệnh chi cọc trong MVP. `DepositPayouts.Amount` là số tiền đã duyệt người nhận được hưởng. Đối soát phí riêng theo từng lệnh chi, giữ nguyên số tiền đã duyệt và số dư tiền cọc. Cách lấy dữ liệu phí phụ thuộc đặc tả provider.
- Khoản đến muộn, trùng hoặc sai số tiền vẫn là tiền thật. Nếu hoàn tự động, cần căn cứ trỏ tới đúng giao dịch thu bất thường và giới hạn hoàn theo giao dịch đó. Không lấy hạn mức từ khoản cọc hợp lệ.
- Ghi nhận khoản cọc hợp lệ và xếp công việc sinh hợp đồng vào `OutboxMessages` trong cùng transaction. Khóa chống trùng và ràng buộc một hợp đồng mỗi yêu cầu áp dụng theo `RentalRequestId`.

Nguồn schema thanh toán đã chốt (tài liệu tham chiếu gốc: `payment-schema-necessity-review.md`) và quyết định luồng tiền (tài liệu tham chiếu gốc: `payment-flow-decision.md`).

## 10. Phạm vi và quyết định còn mở

- `ViewingAppointments` có cấu trúc đã chốt để dùng khi mở luồng lịch xem. Agent đặt lịch tự động thuộc giai đoạn sau.
- `RentalPropertyLegalDocuments` là cấu trúc tham khảo cho nghiệp vụ bằng chứng quyền cho thuê.
- `ContractAppendices` giữ cấu trúc chính 6 field ở mức đề xuất. Danh sách trạng thái cuối và bộ `ChangeKey` ngoài các kiểu đã mô tả cần đặc tả khi triển khai.
- Căn cứ tính hoa hồng, tỷ lệ khởi điểm và lịch phí theo Q12 đã chốt trong [business flow](../business-flow.md#quy-tắc-mvp-đã-chốt). Mỗi hóa đơn chỉ có một nguồn phí hợp lệ. Quy trình sửa kỳ phí sau chốt thuộc phạm vi sau MVP. Tài khoản thu và chi cọc, quyền chi tự động, mã giao dịch và cơ chế tra soát phụ thuộc hợp đồng provider.
- `ReviewReports`, tính năng xem lịch sử xét duyệt tài sản (audit quản trị áp dụng theo D57-149), lịch sử KYC dài hạn, `RentalReservations`, `AcceptedRentalTerms`, `AcceptedRentalServiceTerms`, `MeterReadings`, ví nội bộ, bảng xác nhận tiền mặt, bộ sổ kép và bảng inbox webhook riêng nằm ngoài danh sách bảng MVP đã chốt.

## 11. Trung tâm hỗ trợ — đề xuất schema đích MVP (D57-152)

### `SupportCases`

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `Id` | `uuid` PK | Khoá hồ sơ cho API và lịch sử. |
| `CaseNumber` | `varchar(50)` NOT NULL UNIQUE | Mã hồ sơ để người dùng theo dõi, độc lập với quyền mở hồ sơ. |
| `RequesterUserId` | `uuid` NOT NULL FK → `AuthUsers.Id` | Người nộp yêu cầu. |
| `Workspace` | `varchar(15)` NOT NULL | Workspace lúc mở hồ sơ, dùng cùng tập mã với `Notifications.Workspace`. |
| `ContextType` | `varchar(30)` NOT NULL | Loại ngoại lệ/ngữ cảnh từ danh mục BE. |
| `ContextId` | `uuid` NULL | Tham chiếu nghiệp vụ theo loại, ví dụ phiên KYC, hợp đồng hoặc yêu cầu thanh toán. Null nếu không có tham chiếu được phép. |
| `DiagnosticRef` | `uuid` NULL | Mã đối chiếu nội bộ được phép, không phục vụ hiển thị cho người nộp. |
| `ConversationId` | `uuid` NOT NULL UNIQUE FK → `Conversations.Id` | Một cuộc Chat loại `Support` cho mỗi hồ sơ. |
| `Status` | `varchar(20)` NOT NULL | Trạng thái hiện hành đề xuất là `Received`, `InProgress`, `AwaitingRequester` hoặc `Closed`. |
| `CreatedAt` | `timestamptz` NOT NULL | Giờ tiếp nhận và sắp xếp danh sách. |

Index `(RequesterUserId, CreatedAt DESC, Id DESC)` cho danh sách cấp tài khoản và `(Status, CreatedAt, Id)` cho hàng chờ xử lý. Khi tạo hồ sơ, BE kiểm tham chiếu theo danh mục loại và quyền người nộp, rồi tạo hồ sơ, cuộc Chat, thành viên người nộp và dòng lịch sử đầu trong cùng transaction. Các hành động hiển thị theo trạng thái, ngữ cảnh và quyền hiện hành. Nhân sự hỗ trợ cần quyền trên hồ sơ và quyền thành viên liên quan để dùng Chat. Khi mở bản ghi nguồn, kiểm lại quyền riêng trên bản ghi. Chỉ lưu tham chiếu tối thiểu. Không ghi credential, thông tin bảo mật nội bộ, payload provider nhạy cảm hoặc dữ liệu cá nhân không liên quan (D57-149, D57-152).

### `SupportCaseStatusHistory`

| Field | Kiểu | Lý do |
| --- | --- | --- |
| `SupportCaseId` | `uuid` PK (thành phần), FK → `SupportCases.Id` | Hồ sơ có thay đổi. |
| `Sequence` | `integer` PK (thành phần) | Thứ tự chuyển trạng thái theo hồ sơ, bắt đầu từ 1. |
| `Status` | `varchar(20)` NOT NULL | Trạng thái sau lần chuyển, cùng tập mã với `SupportCases.Status`. |
| `ChangedByUserId` | `uuid` NULL FK → `AuthUsers.Id` | Người thực hiện, null khi do tác vụ hệ thống được phép. |
| `ChangedAt` | `timestamptz` NOT NULL | Thời điểm server ghi thay đổi. |

Khóa hồ sơ, kiểm quyền và trạng thái nguồn trước khi ghi chuyển trạng thái. Cập nhật `SupportCases.Status`, thêm dòng lịch sử và tạo `Notifications` cho người nộp trong cùng transaction khi trạng thái đổi, dùng định danh sự kiện ổn định theo hồ sơ và số thứ tự để chống phát trùng. Thông báo dẫn về hồ sơ hỗ trợ và mở sau khi kiểm quyền. Lịch sử giữ các dòng đã ghi. Thao tác quản trị có audit riêng theo D57-149 (D57-152).
