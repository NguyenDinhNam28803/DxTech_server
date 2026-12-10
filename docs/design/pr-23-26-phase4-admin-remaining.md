# Thiết kế triển khai PR-23 → PR-26 (Phase 4 — phần quản trị còn lại)

- **Trạng thái:** Đã duyệt (02/12/2026). PR-23 đã code (xem A9). PR-26 còn **5 câu hỏi kinh doanh/pháp lý** (mục D9).
- **Dựa trên:** ADR-001/002/003 (module, một DbContext, handler), ADR-006 (id, tiền, thời gian), ADR-007 (xoá mềm, `xmin`),
  ADR-009 (role DB), ADR-012 (xác thực, khoá tài khoản), ADR-013 (thanh toán), `pr-09-10-…md` (schema Phase 3, mục A5 quyền DB),
  `pr-22-phase4-admin-sales.md` (API quản trị bán hàng).
- **Phạm vi:** 4 PR server + 2 patch web. Mỗi PR merge/deploy độc lập, theo thứ tự dưới đây.

| PR | Nội dung | Migration | Đụng luồng khách đang dùng? | Rủi ro |
|---|---|---|---|---|
| **PR-23** | Nhật ký thao tác admin (module `Audit`) + khoá/mở tài khoản | 1 bảng mới | Có, nhỏ: tạo đơn kiểm tra tài khoản còn hoạt động | Thấp |
| **PR-24** | Quản lý sản phẩm, gói, giá | Không | Có, nhỏ: tạo đơn nhận `expectedTotalVnd` (tuỳ chọn) | Thấp |
| **PR-25** | Xuất CSV đơn hàng, khách hàng | Không | Không | Thấp |
| **PR-26** | Mã giảm giá | 2 bảng mới + 1 cột | **Có**: báo giá giỏ, tạo đơn, hết hạn, tiền đến muộn | **Trung bình** |
| PR-C6 (web) | Tab "Sản phẩm & giá", khoá/mở TK, nút xuất CSV | — | — | — |
| PR-C7 (web) | Tab "Mã giảm giá" + ô nhập mã ở giỏ hàng | — | — | — |

Hiện trạng đã kiểm tra trong code (commit `464b194`), nên tài liệu bám vào cái có sẵn thay vì làm lại:

| Có sẵn | Ở đâu | Dùng cho |
|---|---|---|
| `UserStatus.Locked` + đăng nhập/refresh đã chặn `auth.account_disabled` | `Identity/Domain/IdentityEnums.cs`, `AuthHandlers.cs`, `SessionService.cs` | PR-23 |
| `SessionService.RevokeAllAsync`, lý do thu hồi `Admin`, `User.RotateSecurityStamp()` | `Identity/Auth` | PR-23 |
| Khoá tư vấn `pg_advisory_xact_lock(hashtext('identity.set_role'))` chống mất admin cuối | `Identity/Features/Admin/SetRole.cs` | PR-23 |
| Policy Admin đọc DB mỗi lần gọi (Status + Role + SecurityStamp) | `Identity/Auth/AuthSetup.cs:190` | PR-23 |
| `ProductVariant`: giá, giá gạch ngang, `IsDefault`, `IsActive`, xoá mềm, `xmin` | `Catalog/Domain` | PR-24 |
| `OrderItem` chụp giá + tên lúc đặt (`UnitPriceVnd`, `ProductNameSnapshot`) | `Sales/Domain/OrderItem.cs` | PR-24 (đổi giá không làm sai đơn cũ) |
| `orders.discount_vnd` + CHECK `total = subtotal − discount AND total > 0` | `ck_orders_amounts` | PR-26 |
| Extension `citext` | `AppDbContext` | PR-26 (mã không phân biệt hoa thường) |
| `CartQuote.DiscountVnd` (đang luôn 0) | `Sales/Features/Cart/QuoteCart.cs` | PR-26 |

---

# Phần A — PR-23: Nhật ký thao tác admin + khoá/mở tài khoản

## A1. Kết quả sau khi merge

| Hạng mục | Thay đổi |
|---|---|
| Database | Schema mới `audit`, bảng `audit.admin_actions` (chỉ thêm, không sửa, không xoá) |
| Code | Module mới `Audit` (Contracts/Domain/Persistence/Features/Api) · handler khoá/mở trong `Identity` |
| API | `POST api/admin/users/{id}/lock`, `/unlock` · `GET api/admin/audit` |
| Luồng khách | `CreateOrder` từ chối tài khoản không còn `active` (403 `auth.account_disabled`) |
| Biến môi trường | Không |
| Downtime | Không (tạo bảng mới) |

## A2. Vì sao cần một module nhật ký riêng

Hiện chỉ đơn hàng có vết (`sales.order_status_history`). Các thao tác ở PR-23 → PR-26 (khoá tài khoản, đổi giá,
xuất dữ liệu khách, tạo mã giảm giá) đều cần trả lời được "**ai, lúc nào, đổi gì, vì sao**". Đó là bằng chứng
khi khách khiếu nại ("hôm qua giá khác"), và là yêu cầu của NĐ 13/2023 về xử lý dữ liệu cá nhân (xuất CSV).

| Phương án | Ưu | Nhược | Chọn |
|---|---|---|---|
| **Module `Audit` riêng, một bảng chung, ghi qua contract `IAdminAudit`** | Một nơi xem toàn cảnh; 1 migration; đúng ranh giới module (ai cũng chỉ thấy Contracts) | Bảng chung nên cột `before/after` phải là `jsonb` (kém chặt hơn cột có kiểu) | ✅ |
| Mỗi module một bảng `*_history` | Kiểu dữ liệu chặt | 4–5 bảng gần giống nhau; muốn xem "admin X đã làm gì" phải UNION | ✗ |
| Ghi log ứng dụng (Serilog) | Không cần bảng | Log bị xoay vòng/xoá, sửa được, không truy vấn được từ trang admin | ✗ |
| Trigger PostgreSQL ghi mọi UPDATE | Không sót | Không biết "ai" (app dùng một role DB) và "vì sao"; ghi cả thay đổi do job | ✗ |

**Ghi cùng transaction:** dự án dùng **một `AppDbContext` cho mọi module** (ADR-002), và DbContext là scoped theo
request. Vì vậy `IAdminAudit.Record(...)` chỉ gọi `db.Add(...)`, không `SaveChanges`. Lần `SaveChangesAsync` của
handler sẽ ghi **cả thay đổi lẫn dòng nhật ký trong một transaction**: không bao giờ có thay đổi mà thiếu nhật ký,
cũng không có nhật ký của thay đổi đã rollback. Đổi lại, handler phải nhớ gọi `Record` trước `SaveChanges`. Test
kiểm tra điều này cho từng thao tác (mục A8).

## A3. DDL

```sql
CREATE SCHEMA audit;

CREATE TABLE audit.admin_actions (
  id           uuid        NOT NULL,                 -- UUID v7 ⇒ sắp theo thời gian, không cần index created_at riêng cho phân trang
  actor_id     uuid,                                 -- NULL = hệ thống (job, webhook) — mục D6
  action       text        NOT NULL,
  entity_type  text        NOT NULL,
  entity_id    text        NOT NULL,                 -- text: có thể là uuid, mã đơn DX…, hoặc mã coupon
  reason       text,
  before       jsonb,
  after        jsonb,
  ip           inet,
  created_at   timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT pk_admin_actions PRIMARY KEY (id),
  CONSTRAINT fk_admin_actions_users_actor_id FOREIGN KEY (actor_id) REFERENCES identity.users (id) ON DELETE RESTRICT,
  CONSTRAINT ck_admin_actions_action CHECK (action IN (
      'user.lock','user.unlock',
      'product.create','product.update','product.activate','product.deactivate','product.delete',
      'variant.create','variant.update','variant.price_change','variant.set_default','variant.activate','variant.deactivate','variant.delete',
      'export.orders','export.customers',
      'coupon.create','coupon.update','coupon.activate','coupon.deactivate','coupon.limit_raised_late')),
  CONSTRAINT ck_admin_actions_entity_type CHECK (entity_type IN ('user','product','variant','export','coupon')),
  CONSTRAINT ck_admin_actions_reason CHECK (reason IS NULL OR char_length(reason) BETWEEN 3 AND 500)
);
CREATE INDEX ix_admin_actions_entity ON audit.admin_actions (entity_type, entity_id, id DESC);
CREATE INDEX ix_admin_actions_actor  ON audit.admin_actions (actor_id, id DESC);
```

- `action` dùng CHECK thay vì enum PostgreSQL, giống các bảng khác (thêm giá trị = 1 migration nhỏ, không khoá bảng).
- **Không chứa dữ liệu cá nhân trong `before/after`:** với `user.lock` chỉ ghi `{"status":"active"}` → `{"status":"locked"}`,
  không chép email/tên. Khi khách yêu cầu xoá dữ liệu (ẩn danh hoá), nhật ký không giữ lại bản sao thông tin của họ.
- Lưu `ip` (lấy qua forwarded headers đã cấu hình ở Phase 0) để điều tra khi tài khoản admin bị lộ.
- Lưu bao lâu: chưa xoá tự động. Đề xuất 5 năm, theo thời hạn lưu chứng từ kế toán; quyết định ở Phase 5.

## A4. Quyền DB

Theo mẫu PR-9 mục A5 (hai nơi, cùng nội dung, idempotent):

| Nơi | Nội dung |
|---|---|
| Cuối `Up()` của migration `Audit_AdminActions` | `REVOKE UPDATE, DELETE, TRUNCATE ON audit.admin_actions FROM dxtechs_app` (nếu role tồn tại) |
| `deploy/postgres/roles.sql` mục **5d** (mới) | Cùng lệnh, bọc `IF to_regclass('audit.admin_actions') IS NOT NULL` |

Kết quả: kể cả khi API bị chiếm quyền (SQL injection), kẻ tấn công **không sửa hay xoá được dấu vết**.
CI `test-db-roles.sh` thêm 2 kiểm tra: `INSERT` được, `UPDATE`/`DELETE` bị từ chối.

## A5. Contract

```csharp
// server/Modules/Audit/Contracts/IAdminAudit.cs
public interface IAdminAudit
{
    /// Thêm dòng nhật ký vào DbContext hiện tại; được ghi cùng SaveChanges của handler gọi nó.
    void Record(Guid? actorId, string action, string entityType, string entityId,
                string? reason = null, object? before = null, object? after = null);
}
```
IP lấy từ `IHttpContextAccessor` bên trong implementation, nên các module gọi không phải truyền.

## A6. API khoá/mở tài khoản

| Endpoint | Body | Kết quả |
|---|---|---|
| `POST api/admin/users/{id}/lock` | `{ "reason": "…" }` (3–500 ký tự) | 200 `AdminCustomer` mới · 404 · 409 `identity.last_admin` / `identity.cannot_lock_self` / `identity.user_changed` · 422 `identity.user_disabled` |
| `POST api/admin/users/{id}/unlock` | `{ "reason": "…" }` | 200 · 404 · 422 nếu đang `active` hoặc `disabled` |

Các bước khoá, trong **một transaction**:
1. `pg_advisory_xact_lock(hashtext('identity.set_role'))`: **dùng lại khoá của `SetRole`**. Đổi role và khoá
   tài khoản vì vậy được xếp hàng với nhau. Hai admin khoá lẫn nhau cùng lúc thì người sau thấy mình là admin cuối và bị chặn.
2. Không cho tự khoá mình; không cho khoá admin `active` cuối cùng.
3. `Status = Locked`, `RotateSecurityStamp()`: mọi endpoint **admin** từ chối ngay ở request kế tiếp, vì policy đọc DB.
4. `RevokeAllAsync(userId, RefreshTokenRevokedReason.Admin)`: không refresh được nữa.
5. `IAdminAudit.Record("user.lock", …)`, `SaveChanges`, commit.

**Khoảng hở 15 phút và cách bịt.** Endpoint của khách không đọc DB ở mỗi request. Access token (JWT, 15 phút,
`AuthOptions.AccessTokenMinutes`) còn hạn thì người bị khoá vẫn gọi được `/api/orders` trong tối đa 15 phút.

| Phương án | Chọn |
|---|---|
| Kiểm tra trạng thái ở **mọi** request của khách | ✗ — thêm 1 truy vấn cho mọi request, trong khi thao tác nguy hiểm duy nhất là tạo đơn |
| **Chỉ `CreateOrder` kiểm tra** `IUserProfiles` (`IsActive`) trong transaction sẵn có | ✅ — 1 truy vấn theo khoá chính; xem đơn/key cũ trong 15 phút là chấp nhận được |
| Rút access token xuống 5 phút | ✗ — tăng tải refresh cho mọi khách để giải quyết một trường hợp hiếm |

**Đơn đang chờ thanh toán của người bị khoá:** không tự huỷ. Nếu khách đã chuyển khoản thì webhook vẫn áp tiền
và giao key như cũ, vì tiền đã nhận thì phải giao hàng. Nếu cần, admin huỷ tay ở trang đơn hàng (PR-22).

**Mở khoá:** `Status = Active`, `FailedLoginCount = 0`, `LockoutUntil = null`. Không đổi mật khẩu.
Tài khoản `disabled` (đã ẩn danh hoá theo NĐ 13) **không** mở lại được: dữ liệu đã bị xoá, mở lại là tài khoản rỗng.

## A7. API xem nhật ký

`GET api/admin/audit?entityType=&entityId=&actorId=&action=&page=&pageSize=` →
`PagedResult<AdminActionView>(Id, ActorId, ActorName, Action, EntityType, EntityId, Reason, Before, After, CreatedAt)`.
Tên người làm lấy qua `IUserDirectory`, theo lô (1 truy vấn cho cả trang). Trang chi tiết khách (PR-C6) và trang
sửa gói (lịch sử giá) dùng endpoint này với bộ lọc `entityType/entityId`.

## A8. Test

| Loại | Kiểm tra |
|---|---|
| Integration | Khoá ⇒ đăng nhập 403, refresh 401, endpoint admin 403 ngay (cùng access token cũ) |
| Integration | Khoá ⇒ `POST /api/orders` bằng access token còn hạn ⇒ 403 `auth.account_disabled` |
| Integration | Không tự khoá; không khoá admin cuối; hai admin khoá nhau song song ⇒ đúng 1 thành công |
| Integration | Mỗi thao tác có đúng 1 dòng `admin_actions`; thao tác lỗi (409/422) có 0 dòng |
| Integration | `dxtechs_app` không `UPDATE`/`DELETE` được `audit.admin_actions` |
| Cố ý phá | Bỏ `RevokeAllAsync` · bỏ advisory lock · bỏ kiểm tra ở `CreateOrder` · ghi nhật ký ngoài transaction ⇒ test phải đỏ |

## A9. Ghi chú triển khai (02/12/2026, sau khi code PR-23)

Những điểm làm khác hoặc chi tiết hơn bản thiết kế, kèm lý do:

| Thiết kế ghi | Đã làm | Lý do |
|---|---|---|
| `CreateOrder` thêm kiểm tra `IsActive`, trả 403 `auth.account_disabled` | **Không sửa** `CreateOrder`: đã có sẵn kiểm tra từ PR-11, trả 403 `sales.account_inactive`. Thêm test chứng minh | Giữ mã lỗi web đang xử lý; tránh sửa luồng khách không cần thiết |
| Khoá/mở trả `AdminCustomer` | Trả `UserDirectoryEntry` (contract của Identity) | `AdminCustomer` thuộc Sales — Identity không được tham chiếu (ADR-001). Web tải lại danh sách sau thao tác |
| Mở khoá tài khoản đang `active` ⇒ 422 | **409** `identity.not_locked`; khoá tài khoản đã khoá ⇒ **409** `identity.already_locked` | Theo quy ước 409/422 vừa chốt ở ADR-004 (N1): "sai trạng thái do vừa bị đổi" ⇒ 409. `disabled` vẫn 422 (không phụ thuộc thời điểm) |
| Advisory lock + kiểm tra admin cuối | Thêm **kiểm tra lại người thao tác** sau khi giữ khoá (403 `identity.actor_inactive`) | Policy Admin kiểm tra *trước* khi chờ khoá. Admin B vừa bị khoá trong lúc request của B xếp hàng vẫn có thể khoá admin C nếu không kiểm tra lại. Với kiểm tra này, nhánh "admin cuối" không còn đạt tới được qua HTTP — giữ làm lớp phòng thủ |
| `GET api/admin/audit` trả cả IP | Không trả IP | IP là dữ liệu cá nhân; chỉ cần khi điều tra trực tiếp trên DB |
| — | CHECK thêm `entity_id` 1–100 ký tự, `before/after` phải là object JSON | DB tự chặn dữ liệu sai, không chỉ dựa vào code |
| — | SQL thu hồi quyền **chép nguyên văn** vào migration (không tham chiếu hằng số) | Migration đã chạy không được đổi theo code sau này; unit test so 3 bản (class, migration, roles.sql) |

## A10. Bổ sung PR-33 (10/12/2026): nhật ký phủ thêm đơn hàng, khoản tiền, kho key

Khi soạn kịch bản nghiệm thu NT-4 phát hiện nhật ký admin **chưa ghi** huỷ/hoàn tiền/giao tay đơn, xử lý khoản lệch và nhập key
(dấu vết nằm rải ở `order_status_history`, `payments.resolved_*`, `inventory.import_batches`). Chọn phương án B: ghi vào nhật ký chung.

| Hành động | Loại đối tượng | `entity_id` | `before` → `after` | Lý do lấy từ |
|---|---|---|---|---|
| `order.cancel` | `order` | mã đơn | `pending_payment` → `cancelled` + `totalVnd` | lý do admin nhập |
| `order.refund` | `order` | mã đơn | trạng thái cũ → `refunded` + `totalVnd`, `revokeKeys` | lý do admin nhập |
| `order.fulfill` | `order` | mã đơn | `paid` → `fulfilled` | ghi chú admin |
| `payment.resolve` | `payment` | id khoản tiền | `matchStatus`, `resolved:false` → `amountVnd`, `resolved:true` | ghi chú xử lý (cắt 500 ký tự) |
| `inventory.import` | `inventory` | id lô nhập | — → `sku`, `total`, `inserted`, `duplicates`, `invalid` | ghi chú lô; **không bao giờ ghi nội dung key** |

Quyết định kỹ thuật:
- **Cùng transaction với thay đổi**: `IAdminAudit.Record` chỉ `db.Add`; `SaveChanges` của handler ghi cả hai. Audit lỗi ⇒ hành động không xảy ra (và ngược lại). Với nhập key, `KeyImporter` nhận `beforeCommit` để gắn dòng nhật ký vào đúng transaction của lô; chế độ chạy thử (dry-run) không ghi gì.
- **Chỉ ghi khi thành công**: thử huỷ đơn đã trả tiền (409), lý do sai (400), dry-run… không tạo dòng nhật ký (test kiểm tra đúng một dòng ở nhánh thành công, không dòng ở nhánh lỗi).
- **Migration** `Audit_OrderPaymentInventoryActions` thay hai CHECK (`ck_admin_actions_action`, `ck_admin_actions_entity_type`) bằng danh sách mới sinh từ `AuditActions.All` / `AuditEntityTypes.All`. `Down()` khôi phục danh sách cũ nên **sẽ lỗi nếu đã có dòng mới** — chủ ý (không âm thầm xoá bằng chứng).
- Ví dụ "loại đối tượng không hợp lệ" trong test đổi từ `order` sang `invoice` vì `order` nay hợp lệ.
- Client: nhãn tiếng Việt + hiện đủ mã đơn (bản vá `DXTechs-PR33-nhat-ky-nhan-client.patch`).

Bản sửa code review đi kèm: S3 (`PageRequest` chặn trang ≤ 100.000), S4 (`KeyImportRejectedException`), S5
(`role` sai ⇒ 400 `identity.bad_role`, đổi `IUserDirectory.ListAsync` sang `Result<…>`), N1 (chú thích `Error.cs` + ADR-004).

---

# Phần B — PR-24: Quản lý sản phẩm, gói và giá

## B1. Kết quả sau khi merge

| Hạng mục | Thay đổi |
|---|---|
| Database | **Không migration**: mọi cột đã có từ Phase 1 |
| API | `api/admin/catalog/products…`, `…/variants…` (mục B3) |
| Luồng khách | `CreateOrderRequest` thêm trường tuỳ chọn `expectedTotalVnd` (mục B5). Web cũ không gửi ⇒ hành vi không đổi |
| Quyền | Chỉ `Policies.Admin`. `editor` **không** sửa được giá (mục B6) |

## B2. Nguyên tắc

1. **Đổi giá không ảnh hưởng đơn đã tạo**, vì `order_items` đã chụp giá và tên (PR-11). Đổi giá chỉ ảnh hưởng báo giá giỏ và đơn mới.
2. **Không xoá cứng.** Xoá = xoá mềm (`deleted_at`). Đơn cũ vẫn trỏ được tới gói qua `variant_id`.
3. **`slug` của sản phẩm không sửa được sau khi tạo** ở PR này. Lý do: slug nằm trong URL đã được Google lập chỉ mục
   và có thể đang ở các link quảng cáo. Catalog chưa có bảng chuyển hướng 301 như Content (`content.slug_redirects`).
   Nếu thật sự cần đổi slug, làm sau, kèm bảng redirect cho catalog.
4. Mọi thay đổi ghi `IAdminAudit`. Đổi giá dùng hành động riêng `variant.price_change` với
   `before/after = { priceVnd, compareAtPriceVnd }`, để trang "lịch sử giá" lọc được nhanh.
5. Ghi đè đồng thời: `xmin` ⇒ 409 `catalog.product_changed` / `catalog.variant_changed`. Client gửi kèm `version`
   đọc được lúc mở form (giống PR-22 với đơn hàng).

## B3. API

| Method | Đường dẫn | Ghi chú |
|---|---|---|
| GET | `api/admin/catalog/products?q=&categoryId=&active=&page=` | Gồm cả sản phẩm đang tắt; mỗi dòng có số gói, khoảng giá, tồn kho (qua `IStockQuery`) |
| GET | `api/admin/catalog/products/{id}` | Kèm danh sách gói (cả gói tắt), `version` |
| POST | `api/admin/catalog/products` | Tạo; `slug` tự sinh từ tên (bỏ dấu tiếng Việt) nếu không gửi; trùng ⇒ 409 |
| PUT | `api/admin/catalog/products/{id}` | Sửa tên, mô tả, hãng, danh mục, nền tảng, tính năng, ảnh, nhãn. **Không** sửa slug |
| POST | `…/products/{id}/activate`, `/deactivate` | Tắt = ẩn khỏi trang bán; đơn đang chờ vẫn thanh toán được |
| DELETE | `…/products/{id}` | Xoá mềm; **422** nếu còn key `available` hoặc đơn `pending_payment` có gói của sản phẩm |
| POST | `…/products/{id}/variants` | Tạo gói |
| PUT | `api/admin/catalog/variants/{id}` | Sửa tên, SKU, thời hạn, số người dùng, giá, giá gạch ngang, cách giao, thứ tự |
| POST | `…/variants/{id}/default` | Đặt gói mặc định (mục B4) |
| POST | `…/variants/{id}/activate`, `/deactivate` · DELETE `…/variants/{id}` | Như sản phẩm |

**Kiểm tra dữ liệu** (trả 400 `catalog.invalid` kèm danh sách lỗi theo trường):
- Giá: `1.000 ≤ priceVnd ≤ 1.000.000.000`, là số nguyên VND.
- `compareAtPriceVnd` để trống, hoặc lớn hơn `priceVnd`.
- SKU khớp `^[A-Z0-9][A-Z0-9-]{2,39}$` và không trùng trong các gói chưa xoá.
- `platforms` nằm trong `Platforms.All`.
- `imageUrl` là đường dẫn `/media/…` (ảnh lấy từ thư viện ảnh của Content) hoặc để trống. Không nhận URL ngoài, để
  tránh nhúng ảnh theo dõi.
- **Đổi giá quá 50 % trong một lần** ⇒ client phải gửi `confirmLargeChange: true`. Không có cờ thì trả 422
  `catalog.price_change_large`. Lớp này chống gõ thừa/thiếu một số 0 (199.000 → 1.990.000); server bắt chứ không chỉ dựa vào web.

## B4. Gói mặc định

Mỗi sản phẩm có tối đa một gói mặc định (partial unique index có sẵn). Đổi mặc định từ A sang B, nếu để EF tự sắp
thứ tự câu lệnh, có thể chạy `SET is_default = true` cho B **trước** khi bỏ của A ⇒ vi phạm unique. Vì vậy handler
chạy hai câu `ExecuteUpdateAsync` theo thứ tự cố định trong một transaction: (1) bỏ mặc định mọi gói của sản phẩm,
(2) đặt B.

## B5. Giá đổi khi khách đang ở bước thanh toán

Khách mở giỏ lúc 199.000 ₫, admin đổi thành 249.000 ₫, khách bấm "Đặt hàng". Server tính lại giá khi tạo đơn
(PR-10/11), nên **tiền không bao giờ sai**. Nhưng khách sẽ thấy số khác trên mã QR, dễ gây khiếu nại.

| Phương án | Chọn |
|---|---|
| Không làm gì (tạo đơn với giá mới) | ✗ — khách bất ngờ |
| **`CreateOrderRequest.expectedTotalVnd` (tuỳ chọn)**: lệch tổng tiền ⇒ 409 `sales.price_changed` kèm báo giá mới; web hiện "Giá đã thay đổi, kiểm tra lại" | ✅ — 1 phép so sánh, không thêm truy vấn; client cũ không gửi trường này nên không ảnh hưởng |
| Khoá giá theo phiên giỏ (lưu báo giá phía server) | ✗ — thêm bảng và trạng thái, trong khi giá hiếm khi đổi |

## B6. Ai được sửa giá

Đề xuất **chỉ `admin`**. `editor` (biên tập viên nội dung, ADR-015) chỉ sửa bài viết. Nếu sau này cần biên tập viên sửa
mô tả sản phẩm, tách endpoint `PUT …/products/{id}/content` với policy riêng, không mở quyền sửa giá.

## B7. Test

- Unit: kiểm tra dữ liệu (giá, giá gạch ngang, SKU, slug tự sinh từ tên tiếng Việt có dấu).
- Integration:
  - Đổi giá ⇒ đơn cũ giữ giá cũ, báo giá giỏ ra giá mới.
  - `expectedTotalVnd` lệch ⇒ 409, khớp ⇒ 201.
  - Đổi mặc định A ⇒ B không lỗi unique.
  - Xoá sản phẩm còn key ⇒ 422.
  - Hai admin sửa cùng gói ⇒ 409.
  - Đổi giá > 50 % thiếu cờ ⇒ 422.
  - `editor` ⇒ 403.
  - Có dòng `variant.price_change` đúng `before/after`.
- Cố ý phá: bỏ chụp giá ở OrderItem (đơn cũ đổi theo) · bỏ thứ tự 2 câu ở B4 · ghi nhật ký thiếu giá cũ.

## B8. Ghi chú triển khai (02/12/2026, sau khi code PR-24)

Những điểm lệch hoặc bổ sung so với B1–B7, kèm lý do:

| # | Thiết kế ban đầu | Thực tế | Lý do |
|---|---|---|---|
| 1 | "Không migration" | Có migration `Catalog_ProductVersion`, nhưng **không sinh SQL** (chỉ ghi lịch sử EF) | `Product` chưa có thuộc tính `Version` ánh xạ `xmin`. `xmin` là cột hệ thống của PostgreSQL nên EF chỉ cập nhật snapshot model. Đã kiểm tra bằng `dotnet ef migrations script` |
| 2 | `imageUrl` chỉ `/media/…` | Nhận `/media/…` **và** `/products/…` | Dữ liệu mẫu (seed) đang dùng `/products/*.svg`. Nếu chỉ nhận `/media`, admin mở rồi lưu một sản phẩm mẫu sẽ bị báo lỗi ảnh. Cả hai đều là đường dẫn nội bộ một cấp, không có `..`, không có host |
| 3 | SKU luôn kiểm tra regex | SKU **không đổi** thì không kiểm tra lại định dạng | Dữ liệu cũ có thể theo luật cũ. Bắt sửa SKU chỉ để đổi giá sẽ làm hỏng đối chiếu key/đơn |
| 4 | Đổi cách giao (delivery) không nhắc | 422 `catalog.delivery_has_stock` nếu gói còn key `available` | Đổi `license_key` → `manual` khi còn key thì key đã nhập sẽ không bao giờ được giao |
| 5 | Gói mặc định: chỉ chạy hai câu UPDATE | Thêm 422 `catalog.variant_inactive`: gói đang tắt không được làm gói mặc định | Trang bán chọn gói mặc định để hiển thị trước. Gói tắt mà là mặc định thì khách thấy gói không mua được |
| 6 | Không nói gói đầu tiên | Gói **đầu tiên** của sản phẩm tự thành gói mặc định | Tránh sản phẩm có gói nhưng không có gói mặc định |
| 7 | — | **S1** (code review Phase 4) làm luôn ở PR này: top sản phẩm gom theo gói ở SQL, rồi theo **sản phẩm hiện tại** ở bộ nhớ (qua `IVariantDirectory.GetProductsAsync`, có `IgnoreQueryFilters` để gói đã xoá vẫn gom đúng). `TopProduct` thêm `ProductId` | PR-24 cho đổi tên sản phẩm. Nếu vẫn gom theo tên chụp trên đơn thì một sản phẩm bị tách thành hai dòng |
| 8 | 409 `sales.price_changed` "kèm báo giá mới" | Chỉ trả mã lỗi và tổng mới trong `detail`. Web gọi lại `POST /api/cart/quote` để lấy báo giá đầy đủ | Không lặp cấu trúc báo giá trong ProblemDetails. Web vốn đã có luồng quote |
| 9 | — | Sửa sản phẩm/gói mà **không có trường nào đổi** thì không ghi nhật ký và không tăng version | Bấm "Lưu" hai lần không tạo dòng nhật ký rác |
| 10 | — | Sửa gói ghi **hai** loại nhật ký tách nhau: `variant.price_change` (chỉ giá) và `variant.update` (các trường khác, chỉ trường đổi) | Trang lịch sử giá lọc theo `action` mà không phải đọc JSON |

**Mã lỗi PR-24:**

| HTTP | Mã | Khi nào |
|---|---|---|
| 400 | `catalog.invalid` | Lỗi dữ liệu, kèm `errors` theo từng trường. Gồm cả việc đổi slug |
| 404 | `catalog.product_not_found` / `catalog.variant_not_found` | Không có, hoặc đã xoá |
| 409 | `catalog.slug_taken` / `catalog.sku_taken` | Trùng. Kiểm tra trước, và bắt cả vi phạm unique index khi hai request đua nhau |
| 409 | `catalog.product_changed` / `catalog.variant_changed` | Lệch `version` (`xmin`) |
| 409 | `sales.price_changed` | `expectedTotalVnd` khác tổng hiện tại |
| 422 | `catalog.price_change_large` | Giá đổi > 50 % mà thiếu `confirmLargeChange` |
| 422 | `catalog.has_stock` / `catalog.has_pending_orders` | Xoá khi còn key hoặc còn đơn chờ thanh toán |
| 422 | `catalog.delivery_has_stock` / `catalog.variant_inactive` | Như mục 4 và 5 ở bảng trên |

**Test:**
- Unit `CatalogRulesTests`: 40 ca.
- Integration `AdminCatalogApiTests`: 10 ca, phủ toàn bộ B7, thêm S1, xoá có đơn chờ, tắt sản phẩm ⇒ trang bán 404, slug dùng lại được sau khi xoá.
- "Bỏ chụp giá ở OrderItem" không phá thử được: giá chụp nằm trong constructor `OrderItem` của PR-11 và không có đường đọc giá hiện tại để "quên" chụp. Test "đơn cũ giữ giá cũ" vẫn khoá hành vi này.

---

# Phần C — PR-25: Xuất CSV

## C1. API

| Method | Đường dẫn | Ghi chú |
|---|---|---|
| GET | `api/admin/sales/orders/export?status=&q=&from=&to=` | Cùng bộ lọc trang Đơn hàng (PR-22); mỗi dòng = 1 dòng hàng (đơn nhiều gói ⇒ nhiều dòng, lặp thông tin đơn) |
| GET | `api/admin/sales/customers/export?q=` | Cùng bộ lọc trang Khách hàng |

Trả về `text/csv; charset=utf-8`,
`Content-Disposition: attachment; filename="dxtechs-don-hang-2026-12-01.csv"`, `Cache-Control: no-store`.

## C2. Cột

**Đơn hàng:**
- Thông tin đơn: mã đơn, trạng thái, ngày tạo, ngày trả, ngày giao, ngày huỷ/hoàn.
- Khách: email, tên khách.
- Hoá đơn VAT: tên công ty, MST, địa chỉ, email nhận.
- Dòng hàng: sản phẩm, gói, SKU, đơn giá, số lượng, thành tiền dòng.
- Tổng đơn: tạm tính, giảm giá, tổng (mã giảm giá thêm sau PR-26).

**Khách hàng:** email, tên, công ty, MST, trạng thái tài khoản, ngày tạo, lần đăng nhập cuối, số đơn đã trả, tổng chi.

**Không bao giờ xuất:** license key (kể cả 4 ký tự cuối), mật khẩu băm, token, ghi chú đối soát nội bộ.

## C3. Bốn điểm kỹ thuật dễ sai

| # | Vấn đề | Cách xử lý |
|---|---|---|
| 1 | **Chèn công thức (CSV/formula injection):** khách đặt tên `=HYPERLINK("http://…")`; admin mở bằng Excel thì công thức chạy | Ô bắt đầu bằng `=`, `+`, `-`, `@`, tab, CR ⇒ thêm `'` ở đầu (khuyến nghị OWASP). Áp cho **mọi ô văn bản**; cột số do server sinh không cần |
| 2 | Excel mở UTF-8 thành ký tự lạ ("Nguyá»…n") | Ghi BOM `EF BB BF` ở đầu file |
| 3 | Excel máy cài vùng **Việt Nam** dùng `;` làm dấu phân cách danh sách, nên CSV dấu phẩy có thể dồn vào một cột | Xem bảng phương án bên dưới |
| 4 | Xuất 50.000 dòng làm đầy RAM | Ghi thẳng ra `Response.Body` theo luồng (`AsAsyncEnumerable` + `StreamWriter`), không dựng chuỗi lớn. Giới hạn **50.000 dòng**: vượt thì trả 422 `sales.export_too_large`, yêu cầu thu hẹp bộ lọc |

Về điểm 3:

| Phương án | Ưu | Nhược | Chọn |
|---|---|---|---|
| **CSV chuẩn RFC 4180 (dấu `,`) + BOM** | Mở đúng ở Google Sheets, LibreOffice, Excel vùng Mỹ, và mọi công cụ nhập dữ liệu | Excel vùng VN bấm đúp có thể dồn cột; phải dùng Data → From Text/CSV | ✅ PR-25 |
| Thêm dòng `sep=,` ở đầu | Excel nào cũng tách đúng cột | Excel **bỏ qua BOM** khi có dòng `sep=` ⇒ lỗi font tiếng Việt; công cụ khác đọc `sep=,` thành dữ liệu | ✗ |
| Xuất `.xlsx` (gói `DocumentFormat.OpenXml` của Microsoft) | Mở đúng ở mọi Excel, giữ kiểu số/ngày | Thêm gói (dù của Microsoft vẫn cần anh duyệt); khó ghi theo luồng hơn | Để sau, nếu kế toán thấy CSV bất tiện |

Định dạng số: tiền ghi **số nguyên không dấu phân cách** (`199000`) để Excel nào cũng hiểu là số. Ngày ghi
ISO 8601 theo giờ Việt Nam (`2026-12-01 14:05:00`).

## C4. Dữ liệu cá nhân

- Mỗi lần xuất ghi `IAdminAudit`: `action = export.orders|export.customers`, `after = { filters, rowCount }`.
  Không ghi nội dung file.
- Giới hạn tốc độ riêng: **10 lần xuất / admin / giờ** (dùng rate limiter đã có từ PR-8). Đây không phải để chống
  tải, mà để một phiên admin bị chiếm không rút được toàn bộ dữ liệu khách liên tục.
- File không lưu trên server: tạo ra và trả thẳng về trình duyệt.

## C5. Test

- Unit: thoát ký tự (dấu phẩy, ngoặc kép, xuống dòng trong ghi chú), chèn công thức với cả 6 ký tự đầu, BOM.
- Integration:
  - Bộ lọc giống hệt trang danh sách (cùng số dòng).
  - Không có key trong file.
  - Có 1 dòng nhật ký.
  - 51.000 dòng ⇒ 422.
  - Lần xuất thứ 11 trong giờ ⇒ 429.
- Cố ý phá: bỏ bước thoát `=` ⇒ test chèn công thức đỏ.

## C6. Ghi chú triển khai (02/12/2026, sau khi code PR-25)

**Đã duyệt trong chat 02/12: phương án A cho hạn mức xuất.**

| # | Thiết kế ban đầu | Thực tế | Lý do |
|---|---|---|---|
| 1 | `api/admin/sales/orders/export`, `…/sales/customers/export` | `api/admin/orders/export`, `api/admin/customers/export` | Đi cùng route thật của trang danh sách (`api/admin/orders`, `api/admin/customers`, PR-22). Đoạn literal `export` được ưu tiên hơn `{code}`, nên không đụng route chi tiết đơn |
| 2 | Hạn mức "10 lần / admin / giờ" dùng rate limiter của PR-8 | **Phương án A**: đếm dòng `export.*` của admin trong nhật ký 1 giờ qua (`IAdminAudit.CountSinceAsync`), dưới khoá `pg_advisory_xact_lock(hashtext('sales.export'), hashtext(adminId))`. Vượt thì trả 429 `sales.export_rate_limited` (`ErrorType.TooManyRequests` mới) | Rate limiter chạy **trước** bước xác thực (`Program.cs`) nên chỉ chia được theo IP: mọi admin trong một văn phòng sẽ dùng chung 10 lần, và bộ đếm mất khi restart. Đếm trên nhật ký thì đúng theo từng người và bền. Khoá advisory làm 2 request song song của cùng admin xếp hàng, nên không cùng lọt ở lần thứ 10 |
| 3 | Không nói về `from`/`to` của trang danh sách | Thêm `from`/`to` (ngày **tạo** đơn theo giờ VN, tính cả hai đầu) cho **cả** `GET orders` và file xuất, qua một hàm lọc dùng chung `AdminOrdersHandler.Filter`. `from > to` trả 400 `sales.bad_range` | "Xuất đúng những gì đang thấy" được bảo đảm bằng code. Danh sách khách dùng chung `UserDirectory.Filter` theo cùng cách |
| 4 | Hoá đơn VAT: công ty, MST, địa chỉ, email | Lấy từ `Order.VatInfo` (ảnh chụp lúc đặt) | Đúng như thiết kế. File khách hàng thì lấy công ty/MST của **tài khoản** (thêm `TaxCode` vào `UserDirectoryEntry`) |
| 5 | Thứ tự: kiểm tra rồi ghi file | Thứ tự cố định: khoá → hạn mức → đếm dòng → ghi nhật ký **và commit** → mới gửi byte đầu tiên | Khi đã gửi byte đầu tiên thì không còn đổi được mã HTTP thành lỗi. Ghi nhật ký trước khi dữ liệu rời server: file hỏng giữa chừng vẫn được tính là đã xuất (thà ghi thừa còn hơn mất dấu) |
| 6 | "Ghi thẳng ra `Response.Body` bằng `StreamWriter`" | `CsvWriter` gom từng dòng vào bộ nhớ rồi `WriteAsync` | Kestrel cấm ghi đồng bộ, mà `StreamWriter.Write` sẽ tự flush **đồng bộ** khi bộ đệm đầy, làm file lớn hỏng giữa chừng. Có unit test dùng luồng ném lỗi khi bị ghi đồng bộ |
| 7 | 51.000 dòng ⇒ 422 (test) | Giới hạn cấu hình được qua `Sales:MaxExportRows` (mặc định 50.000) và `Sales:ExportsPerAdminPerHour` (10). Test đặt giới hạn 2 dòng | Không phải tạo 51.000 đơn trong test |
| 8 | S6: `Take(200)` + `total` | `Take(200)` đã có sẵn từ PR-22. Thêm header `X-Total-Count`, giữ kiểu trả về là mảng. Cỡ trang đọc từ `Payments:UnresolvedPageSize` (mặc định 200, kẹp 1–1000) | Web đang chạy không hỏng. Test đặt cỡ trang 3 thay vì tạo 201 khoản lệch trong DB dùng chung. Badge trên web chuyển sang số `unresolvedPayments` của `overview` trong PR-C6. **Lưu ý:** danh sách xếp cũ nhất trước, nên khi tồn đọng quá 200 khoản thì các khoản mới nhất không hiện. Đề xuất thêm tìm kiếm `q` (theo nội dung chuyển khoản hoặc số tiền) ở PR sau |

**Mã lỗi PR-25:**
- 400: `sales.bad_status`, `sales.bad_range`, `identity.bad_role`.
- 422: `sales.export_too_large`.
- 429: `sales.export_rate_limited`.

Lỗi đầu vào và lỗi vượt giới hạn **không** ghi nhật ký và không tính vào hạn mức.

## C7. PR-25b — sửa theo code review PR #25 (03/12/2026)

Nguồn: `DXTechs-Code-review-PR25-02-12-2026`. Backend Lead chọn **hướng 2** cho lỗi MST: thêm định dạng `.xlsx`.

| Mục review | Đã sửa | Ghi chú / trade-off |
|---|---|---|
| **M2** MST mất số 0 khi mở CSV bằng Excel | Hai endpoint xuất nhận thêm `format=csv` (mặc định) hoặc `format=xlsx`. Trong XLSX, mọi ô văn bản là `inlineStr` nên Excel không tự đổi sang số. Tiền là ô số `#,##0`, ngày là ô ngày (giờ Việt Nam). Dòng tiêu đề in đậm, cố định khi cuộn | CSV giữ nguyên để tương thích ngược và cho công cụ đọc tự động. Trong XLSX, văn bản không bao giờ thành công thức, nên **không** thêm `'` như CSV (đồng thời hết luôn N4 khi dùng XLSX) |
| — cách ghi XLSX | **Không dùng Open XML SDK trong server.** Server tự ghi gói OOXML tối thiểu (6 phần) bằng `ZipArchive` chế độ Create và `XmlWriter`, đều có sẵn trong .NET | SDK cần đọc lại gói khi thêm phần, nên gói phải mở chế độ đọc-ghi. Khi đó `ZipArchive` giữ toàn bộ trang tính trong RAM. Đo cùng phương pháp (`GC.GetTotalMemory(true)`, 50.000 dòng × 22 cột): **SDK giữ 96,4 MB mỗi lượt xuất, cách tự ghi giữ 0,3 MB**. SDK `DocumentFormat.OpenXml` 3.5.1 (Microsoft) chỉ là phụ thuộc của **test**, dùng `OpenXmlValidator` để kiểm lược đồ. Đã đối chiếu thêm bằng openpyxl và LibreOffice: MST là chuỗi, ngày và tiền đúng kiểu |
| — luồng ghi | XLSX ghi vào file tạm (`DeleteOnClose`) rồi chép **bất đồng bộ** sang response | Zip chỉ hoàn chỉnh khi có mục lục ở cuối, và Kestrel cấm ghi đồng bộ. Lỗi giữa chừng thì **không byte nào được gửi**, client nhận 500 ProblemDetails thay vì một file hỏng. Đánh đổi: file tạm trên đĩa, cỡ vài MB cho 50.000 dòng |
| **M1** CORS | `WithExposedHeaders("Location", "X-Total-Count", "Content-Disposition", "Retry-After")` | Endpoint vẫn yêu cầu quyền admin; expose chỉ cho phép JS của origin hợp lệ **đọc** header. Có test CORS riêng |
| **L1** ngày biên trả 500 | `from`/`to` ngoài khoảng 2020-01-01 … 2100-12-31 trả 400 `sales.bad_range` | Áp dụng cho cả danh sách và file xuất (bộ lọc dùng chung) |
| **L3** thiếu `Retry-After` | 429 kèm header `Retry-After` (giây) và trường `retryAfterSeconds` | Thời điểm thử lại = lần xuất thứ *N* (N = hạn mức), tính từ mới nhất, cộng 1 giờ. Hợp đồng `IAdminAudit.CountSinceAsync` đổi thành `RecentAsync(…, take)`: một truy vấn lấy tối đa N mốc thời gian |
| **N1** trạng thái tiếng Anh | Nhãn giống web: trạng thái đơn theo `format.ts`, vai trò và trạng thái tài khoản theo `CustomersPanel.vue` | Kế toán lọc file bằng đúng chữ đang thấy trên màn hình |
| **N2** cỡ trang S6 đọc thẳng `IConfiguration` | Thêm `AdminPaymentsOptions` (`Payments:UnresolvedPageSize`, khoảng 1–1000) với `ValidateOnStart`. `SalesOptions` thêm `[Range]` cho `MaxExportRows` (1–1.000.000) và `ExportsPerAdminPerHour` (1–1000) | Cấu hình sai thì API **không khởi động**, thay vì mọi request trả 500 |
| **N3** danh sách khách tải cả entity `User` | `UserDirectory` chiếu đúng 9 cột hiển thị, không nạp `password_hash` | |
| **L2** index theo `created_at` | **Chưa làm**, dời sang Phase 5 | Cần migration. Hiện mới có vài trăm dòng nhật ký nên chưa cần |
| **N5** `rowCount` gần đúng | Giữ nguyên (chấp nhận) | |

**Mã lỗi thêm ở PR-25b:** 400 `sales.bad_format` (field `format`: `csv | xlsx`). `sales.bad_range` nay bao cả trường hợp ngày ngoài khoảng.

**Test:**
- Unit: 317 (thêm 19 cho `XlsxWriter`).
- Integration: 366 (thêm 11).
- 12 chỗ cố ý làm hỏng: 11 chỗ bị test bắt. Chỗ còn lại là điều kiện thừa (`XmlConvert.IsXmlChar` vốn đã loại nửa cặp surrogate), nên đã xoá điều kiện đó.

---

# Phần D — PR-26: Mã giảm giá

> **Chưa code trước khi có trả lời mục D9.** Đây là PR duy nhất đụng luồng tiền đang chạy production.
> Thiết kế dưới đây dùng các phương án đề xuất; trả lời khác thì sửa mục tương ứng trước khi code.

## D1. Kết quả sau khi merge

| Hạng mục | Thay đổi |
|---|---|
| Database | `sales.coupons`, `sales.coupon_redemptions`; cột mới `sales.orders.coupon_code` (bản chụp) |
| API khách | `POST api/cart/quote` nhận `couponCode`; `POST api/orders` nhận `couponCode` |
| API admin | `api/admin/sales/coupons…` (tạo, sửa, bật/tắt, xem lượt dùng) |
| Job | `OrderExpiry` trả lại lượt khi đơn hết hạn |
| Webhook | Tiền đến muộn mở lại đơn ⇒ lấy lại lượt (mục D6) |

## D2. Quy tắc mặc định đề xuất

| Quy tắc | Đề xuất | Lý do |
|---|---|---|
| Số mã mỗi đơn | **1** | Cộng dồn nhiều mã cần thứ tự áp dụng và trần tổng, dễ bị khai thác |
| Kiểu giảm | `percent` (1–100 %, có **trần số tiền**) hoặc `fixed` (số tiền) | Phổ biến nhất; trần tránh "giảm 20 %" trên đơn 50 triệu |
| Phạm vi | Toàn bộ, hoặc danh sách sản phẩm | Đủ cho khuyến mại theo hãng/sản phẩm; theo danh mục để sau |
| Đăng nhập | **Bắt buộc** (tạo đơn vốn đã cần đăng nhập) | Giới hạn "mỗi người N lượt" mới có ý nghĩa |
| Đơn tối thiểu | Tuỳ chọn | |
| Tổng tiền sau giảm | **≥ 10.000 ₫** | CHECK `total_vnd > 0` đã có; đơn 0 ₫ không có chuyển khoản để xác nhận, nên cần luồng riêng (không làm) |
| Hoàn tiền | **Không** trả lại lượt | Tránh vòng "mua – hoàn – mua lại" để dùng mã nhiều lần |

## D3. DDL

```sql
CREATE TABLE sales.coupons (
  id                     uuid        NOT NULL,
  code                   citext      NOT NULL,             -- so sánh không phân biệt hoa thường ngay ở UNIQUE
  description            text,
  kind                   text        NOT NULL,             -- percent | fixed
  value                  bigint      NOT NULL,             -- percent: 1..100 · fixed: số VND
  max_discount_vnd       bigint,                           -- trần cho percent
  min_subtotal_vnd       bigint      NOT NULL DEFAULT 0,
  product_ids            uuid[],                           -- null = mọi sản phẩm
  starts_at              timestamptz NOT NULL,
  ends_at                timestamptz NOT NULL,
  usage_limit            int,                              -- null = không giới hạn tổng
  per_user_limit         int         NOT NULL DEFAULT 1,
  used_count             int         NOT NULL DEFAULT 0,   -- bộ đếm cho câu UPDATE có điều kiện (mục D5)
  is_active              boolean     NOT NULL DEFAULT true,
  created_by             uuid        NOT NULL,
  created_at             timestamptz NOT NULL DEFAULT now(),
  updated_at             timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT pk_coupons PRIMARY KEY (id),
  CONSTRAINT uq_coupons_code UNIQUE (code),
  CONSTRAINT fk_coupons_users_created_by FOREIGN KEY (created_by) REFERENCES identity.users (id) ON DELETE RESTRICT,
  CONSTRAINT ck_coupons_code   CHECK (code ~ '^[A-Za-z0-9]{4,20}$'),
  CONSTRAINT ck_coupons_kind   CHECK (kind IN ('percent','fixed')),
  CONSTRAINT ck_coupons_value  CHECK ((kind = 'percent' AND value BETWEEN 1 AND 100) OR (kind = 'fixed' AND value >= 1000)),
  CONSTRAINT ck_coupons_cap    CHECK (max_discount_vnd IS NULL OR max_discount_vnd >= 1000),
  CONSTRAINT ck_coupons_window CHECK (ends_at > starts_at),
  CONSTRAINT ck_coupons_limits CHECK ((usage_limit IS NULL OR usage_limit >= 1) AND per_user_limit >= 1
                                      AND used_count >= 0 AND (usage_limit IS NULL OR used_count <= usage_limit))
);

CREATE TABLE sales.coupon_redemptions (
  id           uuid        NOT NULL,
  coupon_id    uuid        NOT NULL,
  order_id     uuid        NOT NULL,
  user_id      uuid        NOT NULL,
  discount_vnd bigint      NOT NULL,
  status       text        NOT NULL DEFAULT 'active',      -- active | released
  created_at   timestamptz NOT NULL DEFAULT now(),
  released_at  timestamptz,
  CONSTRAINT pk_coupon_redemptions PRIMARY KEY (id),
  CONSTRAINT uq_coupon_redemptions_order UNIQUE (order_id),  -- 1 mã mỗi đơn, ép ở DB
  CONSTRAINT fk_coupon_redemptions_coupon FOREIGN KEY (coupon_id) REFERENCES sales.coupons (id) ON DELETE RESTRICT,
  CONSTRAINT fk_coupon_redemptions_order  FOREIGN KEY (order_id)  REFERENCES sales.orders (id)  ON DELETE RESTRICT,
  CONSTRAINT fk_coupon_redemptions_user   FOREIGN KEY (user_id)   REFERENCES identity.users (id) ON DELETE RESTRICT,
  CONSTRAINT ck_coupon_redemptions_status CHECK ((status = 'released') = (released_at IS NOT NULL)),
  CONSTRAINT ck_coupon_redemptions_amount CHECK (discount_vnd > 0)
);
CREATE INDEX ix_coupon_redemptions_user ON sales.coupon_redemptions (coupon_id, user_id) WHERE status = 'active';

ALTER TABLE sales.orders ADD COLUMN coupon_code text;          -- bản chụp để hiển thị/xuất CSV kể cả khi mã bị sửa sau
```

- **Không xoá mã đã có lượt dùng:** chỉ tắt (`is_active = false`). Quyền DB (mục 5b của `roles.sql`) thêm
  `REVOKE DELETE, TRUNCATE ON sales.coupons, sales.coupon_redemptions`.
- Sửa mã đã có lượt dùng: **chỉ** sửa được `description`, `ends_at`, `usage_limit` (không nhỏ hơn `used_count`) và `is_active`.
  Không sửa `kind`/`value` sau khi đã có người dùng: hai khách dùng cùng một mã nhưng được giảm khác nhau là không giải thích được.
  Muốn đổi mức giảm thì tạo mã mới.

## D4. Tính tiền giảm (một hàm thuần, dùng chung cho báo giá và tạo đơn)

```
eligible = Σ lineTotal của các dòng thuộc product_ids (hoặc mọi dòng nếu null)
raw      = percent ? floor(eligible × value / 100) : value
discount = min(raw, max_discount_vnd ?? ∞, eligible, subtotal − 10.000)
```
- Làm tròn **xuống** đến đồng: có lệch thì lệch về phía khách trả nhiều hơn 1 đồng, không bao giờ âm.
- `discount` là **số của cả đơn**, không chia xuống từng dòng. Hoàn tiền ở dự án là hoàn cả đơn (PR-22), nên
  không cần phân bổ. Nếu sau này có hoàn từng phần, phân bổ theo tỉ lệ `lineTotal / eligible`.
- Hoá đơn VAT: khoản giảm ghi là **chiết khấu thương mại** trên hoá đơn. Kế toán cần biết điều này
  (đưa vào câu hỏi B13).

Báo giá giỏ trả thêm `coupon: { code, status, discountVnd, message }`, với `status` là một trong
`applied | not_found | expired | not_started | inactive | min_subtotal | not_applicable | used_up | user_limit`.
Mã sai **không** làm hỏng báo giá, chỉ báo lý do (giống dòng hết hàng ở PR-10).

**Chống dò mã:** `not_found` / `inactive` / `expired` trả cùng một thông báo "Mã không hợp lệ". Báo giá có mã
dùng rate limit riêng: **20 lần / người / 10 phút**.

## D5. Tranh chấp lượt dùng (điểm khó nhất)

Mã còn 1 lượt, 10 khách bấm "Đặt hàng" cùng giây. Đếm trước rồi ghi sau (`SELECT count` → `INSERT`) thì cả 10 đều
thấy "còn 1" ⇒ vượt giới hạn.

Trong transaction tạo đơn sẵn có (đã có advisory lock theo `userId`, nên **cùng một người** không đặt song song được):

```sql
-- 1. Lấy lượt tổng: nguyên tử, không có khoảng hở giữa kiểm tra và ghi
UPDATE sales.coupons
   SET used_count = used_count + 1, updated_at = now()
 WHERE id = @id AND is_active AND now() BETWEEN starts_at AND ends_at
   AND (usage_limit IS NULL OR used_count < usage_limit)
RETURNING id;                       -- 0 dòng ⇒ 422 sales.coupon_used_up (rollback cả đơn)

-- 2. Giới hạn mỗi người: an toàn vì advisory lock theo user đã xếp hàng các đơn của cùng người
SELECT count(*) FROM sales.coupon_redemptions WHERE coupon_id = @id AND user_id = @uid AND status = 'active';

-- 3. INSERT coupon_redemptions + order.discount_vnd + order.coupon_code
```

- Câu UPDATE khoá dòng coupon đến hết transaction, nên 10 đơn cùng mã **xếp hàng ở dòng đó**. Với mã "hot",
  chỗ này là điểm thắt cổ chai (mỗi transaction tạo đơn khoảng vài chục ms). Ở quy mô DXTechs (vài đơn/phút) thì
  chấp nhận được. Nếu chạy flash sale hàng nghìn đơn/phút thì cần đổi sang cấp phát lượt trước (pre-allocated tokens).
- CHECK `used_count <= usage_limit` là **lưới an toàn thứ hai** ở DB: kể cả code sai, DB cũng không cho vượt.
- Thứ tự khoá cố định trong transaction tạo đơn là **coupon trước, key sau**, để tránh deadlock với luồng giữ key.

## D6. Vòng đời lượt dùng

| Sự kiện | Lượt dùng |
|---|---|
| Tạo đơn có mã | `used_count + 1`, redemption `active` |
| Khách huỷ / admin huỷ đơn chờ | redemption `released`, `used_count − 1` (cùng transaction huỷ) |
| Đơn hết hạn (job `OrderExpiry`) | Như trên, trong cùng lô xử lý |
| **Tiền đến muộn ≤ 24 h, đơn được mở lại** (PR-12) | Lấy lại lượt: redemption `active`, `used_count + 1` **không kiểm tra giới hạn** (xem dưới) |
| Đơn trả tiền / giao | Giữ nguyên |
| Hoàn tiền | Giữ nguyên (không trả lượt, mục D2) |

**Tiền muộn và mã đã hết lượt:** khách đã chuyển đúng số tiền **sau giảm**. Từ chối mã lúc này nghĩa là đòi khách
chuyển thêm, hoặc hoàn tiền rồi bắt đặt lại, trong khi lỗi chỉ là chậm vài phút. Vì vậy **vẫn tôn trọng mã**, chấp nhận
vượt giới hạn tối đa bằng số đơn đến muộn (thường 0–1), và ghi cảnh báo vào log. Để CHECK `used_count <= usage_limit`
không chặn trường hợp này, đường mở lại tăng `usage_limit` lên bằng `used_count` khi cần, và ghi `IAdminAudit`
`coupon.limit_raised_late` với `actor_id = NULL` (hệ thống), nên admin thấy rõ vì sao giới hạn bị nâng. Có cách khác là không trả lượt cho đơn hết hạn cho tới khi qua cửa sổ 24 h,
nhưng như vậy mã có thể "hết lượt" trong khi 24 h đó chẳng ai dùng; đây là trade-off cần anh chọn (câu 6, mục D9).

## D7. API admin

| Method | Đường dẫn | Ghi chú |
|---|---|---|
| GET | `api/admin/sales/coupons?q=&state=active|scheduled|expired|inactive` | Kèm lượt đã dùng / giới hạn, tổng tiền đã giảm (từ redemption `active` của đơn đã trả) |
| GET | `…/coupons/{id}` | Kèm 20 đơn dùng gần nhất |
| POST | `…/coupons` | Mã do admin đặt, hoặc để trống ⇒ sinh 8 ký tự ngẫu nhiên (bỏ ký tự dễ nhầm `0 O 1 I L`) |
| PUT | `…/coupons/{id}` | Giới hạn trường như mục D3 |
| POST | `…/coupons/{id}/activate`, `/deactivate` | |

Trang Tổng quan (PR-22) thêm KPI "Tiền đã giảm" trong kỳ, và `SalesOverview` thêm `discountVnd`.
Doanh thu vẫn là `total_vnd`, tức **sau giảm**, đúng số tiền thực nhận.

## D8. Test

- Unit, hàm tính giảm:
  - percent có/không trần.
  - fixed lớn hơn eligible.
  - Phạm vi sản phẩm.
  - Sàn 10.000 ₫.
  - Làm tròn.
- Integration:
  - Báo giá: đủ 9 trạng thái mã.
  - Tạo đơn: đúng `discount_vnd`, `total_vnd`, `coupon_code`.
  - QR VietQR ra số sau giảm; webhook khớp đơn theo số sau giảm.
- **Đồng thời:** mã 5 lượt, 20 user đặt song song (`Task.WhenAll`, 20 kết nối) ⇒ đúng 5 đơn có mã, `used_count = 5`.
- Vòng đời: huỷ / hết hạn trả lượt; tiền muộn mở lại lấy lượt kể cả khi đã hết; hoàn tiền không trả.
- Cố ý phá:
  - Đổi câu UPDATE có điều kiện thành đếm-rồi-ghi ⇒ test đồng thời đỏ.
  - Bỏ trả lượt khi hết hạn.
  - Làm tròn lên.
  - Cho sửa `value` khi đã có lượt dùng.

## D9. Câu hỏi cần Backend Lead / công ty trả lời trước khi code PR-26

| # | Câu hỏi | Đề xuất của Claude |
|---|---|---|
| 1 | Một mã mỗi đơn, hay cho cộng dồn? | Một mã |
| 2 | Giảm theo %, theo số tiền, hay cả hai? Có cần trần cho %? | Cả hai, % luôn có trần |
| 3 | Mã giới hạn theo sản phẩm? Theo danh mục/hãng? | Theo sản phẩm; danh mục để sau |
| 4 | Hoàn tiền có trả lại lượt dùng không? | Không |
| 5 | **Pháp chế:** chương trình giảm giá có phải thông báo Sở Công Thương (Luật Thương mại, NĐ 81/2018/NĐ-CP và văn bản thay thế nếu có)? Mức giảm tối đa được phép? Ghi chiết khấu trên hoá đơn thế nào? | Gộp vào việc B9/B13 đang chờ pháp chế |
| 6 | Tiền đến muộn khi mã đã hết lượt: tôn trọng mã (vượt nhẹ giới hạn) hay giữ lượt 24 h sau hết hạn? | Tôn trọng mã |

Nếu đến **15/12** chưa có trả lời câu 5, đề xuất **đưa mã giảm giá ra sau ngày mở bán 22/02**, thay vì làm vội
sát kỳ đóng băng Tết (31/01).

---

# Phần E — Web (PR-C6, PR-C7)

Giữ hệ thiết kế của trang `/admin` hiện tại (token `.adm`, pill, thẻ navy, chart SVG) để không phải dựng lại.

| Patch | Màn hình | Điểm chính |
|---|---|---|
| PR-C6 | Tab **Sản phẩm & giá** | Bảng sản phẩm có tìm kiếm và lọc bật/tắt; ngăn kéo sửa sản phẩm và các gói; ô giá hiện ngay "giảm X %" so với giá gạch ngang; đổi giá > 50 % thì hỏi xác nhận (khớp 422 của server); lịch sử giá lấy từ `GET api/admin/audit` |
| PR-C6 | Tab **Khách hàng** | Nút Khoá/Mở kèm hộp nhập lý do; nhãn trạng thái; lịch sử thao tác của khách |
| PR-C6 | Đơn hàng, Khách hàng | Nút "Xuất CSV" dùng đúng bộ lọc đang chọn; tải bằng `fetch` + `Blob` (cần header `Authorization`, nên không dùng link `<a href>` thường) |
| PR-C6 | Giỏ hàng / thanh toán | Gửi `expectedTotalVnd`; nhận 409 `sales.price_changed` ⇒ hiện báo giá mới, yêu cầu bấm lại |
| PR-C7 | Tab **Mã giảm giá** | Danh sách theo trạng thái; form tạo có xem trước "đơn 500.000 ₫ ⇒ giảm …"; thanh lượt dùng |
| PR-C7 | Giỏ hàng | Ô "Mã giảm giá"; hiện lý do khi mã không áp được; dòng giảm giá trong tổng tiền |

---

# Phần F — Thứ tự, phụ thuộc và lịch

```
PR-23 (Audit + khoá TK) ──► PR-24 (catalog) ──► PR-25 (CSV) ──► PR-C6 (web)
         │                                                        
         └──────────────────────────────► PR-26 (coupon, chờ D9) ──► PR-C7 (web)
```
PR-24, PR-25 và PR-26 đều ghi nhật ký nên cần PR-23 trước. Ngoài điều đó, chúng độc lập với nhau.

| Tuần | Việc |
|---|---|
| 01/12 → 07/12 | PR-23, PR-24 |
| 08/12 → 14/12 | PR-25, PR-C6 |
| 15/12 → 21/12 | PR-26, PR-C7 (nếu D9 đã có trả lời), hoặc chuyển sang Phase 5 không bị chặn |

Hạn Phase 4 là 31/01: còn dư khoảng 5 tuần kể cả khi PR-26 phải lùi.
