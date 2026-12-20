# DXTechs Server

Backend modular monolith của DXTechs: ASP.NET Core 8, EF Core 8 và PostgreSQL 15. Một API phục vụ website, admin, thanh toán và tác vụ nền; code nghiệp vụ được chia theo module và dữ liệu được tách bằng schema PostgreSQL.

> **Tài liệu theo đối tượng**
>
> - Người mới phát triển backend: [Onboarding server](docs/server-onboarding.md)
> - Sơ đồ và giải thích luồng dữ liệu: [Luồng dữ liệu các module](docs/server-data-flows.md)
> - Biên tập viên sử dụng CMS: [Hướng dẫn quản trị nội dung](../docs/content-admin-guide.md)
> - Vận hành VPS: [Sổ tay deploy VPS](deploy/vps/README.md)
> - Quyết định kiến trúc: [ADRs](docs/adr/README.md)

## 1. Chạy nhanh ở máy phát triển

Các lệnh dưới đây chạy từ thư mục `server/` của repository:

```powershell
Set-Location D:\DXtechs\server
docker compose up -d postgres
dotnet tool restore
dotnet restore server/server.csproj

# Đưa schema của database local lên migration mới nhất.
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet tool run dotnet-ef database update --project server/server.csproj

# Chạy API; profile http đặt ASPNETCORE_ENVIRONMENT=Development và cổng 5043.
dotnet run --project server/server.csproj --launch-profile http
```

- Swagger: `http://localhost:5043/swagger`
- Liveness: `http://localhost:5043/api/health`
- Readiness (có kiểm tra PostgreSQL): `http://localhost:5043/api/health/ready`
- PostgreSQL local: `localhost:5432`, database `appdb`, user `appuser` (giá trị phát triển trong `docker-compose.yml`).

Đóng API bằng `Ctrl+C`; dừng PostgreSQL khi không dùng bằng `docker compose stop postgres`. `docker compose down` giữ volume; chỉ xoá dữ liệu local khi chủ động xoá volume.

> .NET SDK 8 không đọc `server.slnx` bằng CLI. Build, run và test trực tiếp qua `.csproj`. Các giá trị cấu hình/dev credential trong `appsettings.Development.json` chỉ dành cho máy dev/test, không dùng cho production.

## 2. Cấu trúc và quy tắc kiến trúc

```text
server/
├── server/
│   ├── Program.cs
│   ├── Infrastructure/
│   │   ├── Http/                 Result -> HTTP, xử lý lỗi
│   │   ├── Options/              kiểm tra cấu hình lúc khởi động
│   │   └── Persistence/          AppDbContext, convention, interceptor, migrations
│   ├── Shared/                   kiểu dùng chung, không chứa nghiệp vụ module
│   └── Modules/
│       ├── Assistant/
│       ├── Audit/
│       ├── Catalog/
│       ├── Content/
│       ├── Identity/
│       ├── Inventory/
│       ├── Payments/
│       └── Sales/
├── tests/
│   ├── server.UnitTests/
│   └── server.IntegrationTests/
├── tools/
│   ├── assistant-eval/           bộ case, catalog và script ước tính chi phí eval AI
│   └── content-export/           công cụ xuất dữ liệu nội dung tĩnh sang content-seed.json
├── docs/                         ADR, schema, migration SQL, thiết kế
├── deploy/
│   ├── postgres/                 role và quyền DB production
│   └── vps/                      script vận hành VPS
├── docker-compose.yml            PostgreSQL local
└── docker-compose.prod.yml       stack production
```

Module thường có `Api/`, `Features/`, `Domain/`, `Persistence/`, `Contracts/`, và lớp `XxxModule` để đăng ký dịch vụ. Không phải module nào cũng cần đủ mọi thư mục.

- Controller nhận HTTP, gọi handler và chuyển kết quả sang HTTP; không đặt nghiệp vụ trong controller.
- Handler thực hiện một use case, thao tác `AppDbContext` và trả `Result` / `Result<T>`. Không có mediator/CQRS framework.
- Entity, mapping EF và phần triển khai nội bộ của module không được module khác tham chiếu trực tiếp. Tích hợp module qua `Contracts/`.
- Mỗi module sở hữu schema PostgreSQL riêng. Tất cả dùng **một `AppDbContext`**, nhờ vậy một transaction có thể cập nhật nhiều module khi nghiệp vụ cần tính nguyên tử.
- Thêm bảng bằng `IEntityTypeConfiguration<T>` trong `Modules/<Module>/Persistence`; tên bảng ghi rõ schema. Convention dùng `snake_case`.
- Các quy ước chung: UUID v7, thời gian UTC (`DateTimeOffset`/`TimeProvider`), tiền VND dạng `bigint`, enum lưu dạng `snake_case`, lỗi nghiệp vụ dùng `ProblemDetails`.

Đọc [ADR-001](docs/adr/001-modular-monolith.md), [ADR-002](docs/adr/002-single-dbcontext-schema-per-module.md), [ADR-003](docs/adr/003-handlers-dbcontext-manual-mapping.md) và [ADR-004](docs/adr/004-result-problem-details.md) trước khi thêm module/use case.

## 3. Module và chức năng hiện có

| Module | Schema | Nhiệm vụ / điểm vào chính | Tích hợp liên module |
| --- | --- | --- | --- |
| **Identity** | `identity` | Đăng ký, đăng nhập, refresh/logout, hồ sơ, đổi mật khẩu, khóa/mở khóa user, policy và rate limit. | Cấp `IUserProfiles`, `IUserDirectory`, `Policies`, `CurrentUser`; ghi Audit. |
| **Catalog** | `catalog` | Danh mục, sản phẩm và gói bán; API đọc công khai, tìm kiếm, CRUD quản trị sản phẩm/gói (PR-24), seed demo. | Cấp `ICatalogSearch`, `IVariantPricing`, `IVariantDirectory`, `IProductSitemap`; đọc tồn qua `IStockQuery`; ghi Audit. |
| **Inventory** | `inventory` | Nhập và quản lý license key đã mã hóa; số lượng tồn; giữ, trả, giao, thu hồi key. | Cấp `IStockQuery`, `IKeyReservation`; tra SKU qua `IVariantDirectory`; ghi Audit. |
| **Sales** | `sales` | Báo giá giỏ, tạo/xem/hủy đơn, lịch sử trạng thái, admin sales, xuất CSV/XLSX và hết hạn đơn. | Dùng giá Catalog, profile Identity, kho Inventory, hướng dẫn Payments; cấp `IOrderPayments`, `IOrderLookup`, `IOrderActivity`; ghi Audit. |
| **Payments** | `payments` | Hướng dẫn chuyển khoản VietQR, nhận webhook SePay, hộp thư sự kiện, đối soát. | Cấp `IPaymentInstructions`, `IPaymentLedger`; gọi `IOrderPayments` của Sales; ghi Audit. |
| **Content** | `content` | Bài viết/chủ đề (6 loại), nội dung công khai, CMS API, media sanitizer, lịch khóa học, đăng ký tư vấn, sitemap. | Dùng Identity cho policy `content` và tác giả seed; ghép sitemap với `IProductSitemap` của Catalog. |
| **Assistant** | `assistant` | Trợ lý AI tư vấn sản phẩm/đơn hàng qua luồng SSE, vòng lặp 6 tool, preserved thinking, trần ngân sách ngày và bộ chấm `EvalGrader`. | Đọc `ICatalogSearch`, `IVariantPricing` (Catalog), `IStockQuery` (Inventory), `IOrderLookup` (Sales); chuyển form lead qua sự kiện `handoff`. |
| **Audit** | `audit` | Nhật ký thao tác quản trị append-only và API đọc nhật ký. | Cấp `IAdminAudit` cho Identity, Catalog, Inventory, Sales, Payments; tra tên actor qua `IUserDirectory`. |

Chi tiết từng luồng HTTP, tác vụ nền, giao tiếp qua Contracts và file triển khai nằm trong [server-data-flows.md](docs/server-data-flows.md). Kế hoạch mở rộng `IContentSearch` nối dữ liệu Content sang Assistant nằm tại [ai-content-search-plan.md](docs/design/ai-content-search-plan.md).

**Lưu ý vận hành mặc định:** trợ lý AI (`Assistant:Enabled`), form đăng ký tư vấn (`Content:Leads:ConsentVersion`), đặt hàng chuyển khoản (`Payments:BankTransfer:*`) và webhook SePay (`Payments:Sepay:WebhookSecret`) đều **đóng an toàn mặc định** cho tới khi được cấu hình đầy đủ trên môi trường tương ứng.

## 4. HTTP API

Mọi route bắt đầu bằng `/api/`. MVC yêu cầu xác thực mặc định; endpoint public phải khai báo `[AllowAnonymous]`. API production đặt tại `https://api.dxtechs.com`; website là `https://dxtechs.com`.

### Public

| Nhóm | Endpoint chính | Mục đích |
| --- | --- | --- |
| Health | `GET /api/health`, `GET /api/health/ready` | Process sống / process và database sẵn sàng. |
| Catalog | `GET /api/categories`, `GET /api/products`, `GET /api/products/search`, `GET /api/products/{slug}` | Cây danh mục, danh sách/tìm kiếm, chi tiết sản phẩm và các gói đang bán. |
| Content | `GET /api/content/topics`, `GET /api/content/posts`, `GET /api/content/posts/{type}/{slug}`, `GET /api/content/featured`, `GET /api/content/courses/{slug}/sessions`, `GET /api/content/sitemap.xml` | Đọc nội dung đã đăng; GET nội dung thường cache 60 giây, sitemap cache 1 giờ. |
| Lead | `POST /api/content/leads` | Nhận đăng ký; đóng nếu chưa cấu hình phiên bản văn bản đồng ý. |
| Assistant status | `GET /api/assistant/status` | Cờ hiển thị widget trợ lý AI, yêu cầu đăng nhập và thông báo pháp lý. |
| Cart | `POST /api/cart/quote` | Báo giá/tồn theo dữ liệu server tính. |
| Orders | `POST /api/orders`, `GET /api/orders/{code}`, `POST /api/orders/{code}/cancel`, `GET /api/me/orders` | Tạo và quản lý đơn của tài khoản hiện tại. |
| Auth | `POST /api/auth/register`, `/login`, `/refresh`, `/logout` | Quản lý phiên. |

### Authenticated / Admin

| Nhóm | Endpoint chính | Quyền |
| --- | --- | --- |
| Hồ sơ | `GET /api/me`, `PUT /api/me/password`, `POST /api/me/logout-all` | Bearer token. |
| Assistant chat | `POST /api/assistant/chat` (SSE), `GET /api/assistant/conversations/{id}`, `POST /api/assistant/messages/{id}/feedback` | Bearer token (khi `Assistant:Enabled = true` và thuộc `AllowedRoles`). |
| Identity admin | `GET /api/admin/ping`, `POST /api/admin/users/{id}/lock`, `/unlock` | Admin đang hoạt động. |
| Catalog admin | `/api/admin/catalog/categories`, `/products*`, `/variants*` | Admin; kiểm `xmin`, cảnh báo đổi giá > 50% và ghi Audit. |
| Content admin | `/api/admin/content/*` (`summary`, `posts`, `topics`, `courses`, `leads`, `media`) | `editor` hoặc `admin`; bài, revision, ảnh, chủ đề, khóa học và leads. |
| Sales admin | `/api/admin/sales/overview`, `/api/admin/orders*`, `/api/admin/customers`, `/api/admin/exports/*` | Admin đang hoạt động. |
| Inventory admin | `GET /api/admin/inventory`, `/batches`, `POST /api/admin/inventory/import` | Admin; endpoint không trả license key rõ. |
| Payment admin | `GET /api/admin/payments/unresolved`, `POST /api/admin/payments/{id}/resolve` | Admin. |
| Assistant admin | `GET /api/admin/assistant/conversations*`, `GET /api/admin/assistant/usage` | Admin; lọc hội thoại bị 👎 và đối soát token/chi phí ngày. |
| Audit admin | `GET /api/admin/audit` | Admin. |
| SePay | `POST /api/payments/webhooks/sepay` | Không dùng Bearer; kiểm tra IP, HMAC và timestamp khi bật. |

Chi tiết query/body và mã lỗi nằm trên controller tương ứng; môi trường Development bật Swagger để tra response thực tế. Lỗi nghiệp vụ/validation chuẩn hóa thành RFC 7807 `ProblemDetails`, thường có `code` và `errors`.

## 5. Xác thực, quyền và dữ liệu nhạy cảm

- Access token JWT có thời hạn ngắn và client giữ trong bộ nhớ; refresh token chỉ ở cookie HttpOnly, xoay vòng khi refresh.
- Policy `admin` yêu cầu tài khoản active và role admin; policy `content` chấp nhận editor/admin. Policy kiểm tra trạng thái/role/security stamp từ DB, không chỉ tin role claim cũ.
- `editor` không có quyền trên API đơn hàng, thanh toán, kho key hoặc quản lý người dùng.
- API dùng `UseForwardedHeaders` sau proxy, CORS allowlist, rate limiter, exception handler và ProblemDetails. Thứ tự middleware được cấu hình tại [Program.cs](server/Program.cs).
- License key lưu mã hóa AES-256-GCM; khóa mã hóa/HMAC không nằm trong database backup. Không ghi key rõ vào log, response admin hoặc test snapshot.
- Audit append-only theo use case hiện được nối; tránh đưa email, tên, điện thoại hoặc dữ liệu cá nhân vào JSON before/after.
- Không commit `.env`, private signing/encryption keys, dữ liệu thật hoặc file chứa license keys.

## 6. Cấu hình

Nguồn cấu hình là `appsettings*.json`, User Secrets và biến môi trường theo quy tắc ASP.NET Core. Ví dụ biến `Content:Leads:ConsentVersion` tương ứng `Content__Leads__ConsentVersion`.

| Cấu hình | Dùng cho | Trạng thái khi chưa đặt |
| --- | --- | --- |
| `ConnectionStrings:DefaultConnection` | Kết nối PostgreSQL | API/migration không thể truy cập DB. |
| `Cors:AllowedOrigins` | Origin website được phép gọi API | Sai cấu hình (rỗng, `*`, URL có path hoặc HTTP ngoài localhost) làm API fail-fast. |
| `Auth:SigningKeys:0` / `AUTH_SIGNING_KEY` | Ký JWT | Bắt buộc production. `AUTH_SIGNING_KEY_PREVIOUS` chỉ dùng trong giai đoạn xoay khóa. |
| `License:EncryptionKeys:<version>`, `License:HmacKey` | Bảo vệ license key | Bắt buộc để API production khởi động. Khóa không nằm trong DB. |
| `Payments:BankTransfer:*` | Tài khoản in trên VietQR | Có thể để trống; đặt hàng trả `422 sales.ordering_unavailable`. |
| `Payments:Sepay:WebhookSecret` | Bật webhook SePay | Trống thì endpoint webhook trả 404. |
| `Content:Leads:ConsentVersion` | Phiên bản nội dung đồng ý trên form lead | Trống thì lead trả `422 content.leads_unavailable`. |
| `Content:MediaRoot`, `CONTENT_MEDIA_DIR` | Lưu file ảnh và mount thư mục host vào container | Không ghi được thì riêng upload ảnh thất bại; API còn hoạt động. |
| `Assistant:Enabled`, `Assistant:AllowedRoles` | Bật trợ lý AI và giới hạn role (vd. `admin`, `editor` ở giai đoạn Pilot) | Mặc định `false` ⇒ endpoint chat trả 404, widget ẩn. |
| `Assistant:Model`, `Assistant:ApiKey` (`ANTHROPIC_API_KEY`), `Assistant:Pricing:*` | Model Anthropic Messages API, khóa API và bảng giá USD/1M token | Bắt buộc (fail-fast khi khởi động) nếu `Assistant:Enabled = true`. |
| `Assistant:DailyBudgetUsd` | Trần chi phí AI ước tính mỗi ngày (giờ VN) | Mặc định `10` USD; chạm trần ⇒ `503 assistant.paused` tới hết ngày. |

Production bắt buộc thêm `POSTGRES_USER`, `POSTGRES_PASSWORD`, `POSTGRES_DB`, `DB_OWNER_PASSWORD`, `DB_APP_PASSWORD`. Tạo giá trị theo [docker-compose.prod.yml](docker-compose.prod.yml) và các hướng dẫn vận hành; không sao chép secret production vào tài liệu/issue. Nginx phục vụ `/media/` trực tiếp từ thư mục media host.

## 7. Dữ liệu demo và thao tác one-shot

Các lệnh dưới đây chạy API một lần rồi thoát, không khởi động HTTP server:

```powershell
# Tạo admin; mật khẩu nhập qua terminal, không truyền làm tham số.
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --no-launch-profile --project server/server.csproj -- --create-admin admin@dxtechs.local --name "Admin Local"

# Seed danh mục và sản phẩm demo; dry-run trước nếu cần.
dotnet run --no-launch-profile --project server/server.csproj -- --seed-demo --dry-run
dotnet run --no-launch-profile --project server/server.csproj -- --seed-demo

# Đổi role tài khoản đã đăng ký.
dotnet run --no-launch-profile --project server/server.csproj -- --set-role editor@dxtechs.local editor

# Seed nội dung site hiện có (cần admin đã tồn tại).
dotnet run --no-launch-profile --project server/server.csproj -- --seed-content --dry-run
dotnet run --no-launch-profile --project server/server.csproj -- --seed-content

Remove-Item Env:ASPNETCORE_ENVIRONMENT
```

Các seed thêm dữ liệu còn thiếu theo định danh/slug; không dùng để reset DB hoặc ghi đè nội dung đã biên tập. `--import-keys <SKU>` đọc từng key qua stdin; trước khi chạy thật phải đọc [ADR-014](docs/adr/014-license-key-encryption.md) và hướng dẫn tại mục **License key** trong onboarding, không đặt key vào command argument.

## 8. Migration và database

- EF model của mọi module nằm trong cùng project, migration tập trung ở `server/Infrastructure/Persistence/Migrations`.
- Migration local:

```powershell
dotnet tool run dotnet-ef migrations add <Module>_<TenMigration> `
  --project server/server.csproj `
  --output-dir Infrastructure/Persistence/Migrations
dotnet tool run dotnet-ef migrations script --project server/server.csproj `
  --output docs/migrations/<ten-migration>.sql
dotnet tool run dotnet-ef database update --project server/server.csproj
```

- Commit migration và SQL để review. Migration phải tương thích với API version trước khi deploy.
- Production tách quyền: `db-roles` tạo role/quyền; `migrate` chạy EF bundle với `dxtechs_owner`; `api` chạy `dxtechs_app` chỉ có quyền DML, không DDL. Migration không tự tạo extension cần superuser; phần đó đặt trong [roles.sql](deploy/postgres/roles.sql).
- Không sửa migration đã deploy; tạo migration mới để thay đổi schema. Không chạy migration bằng `dxtechs_app`.
- SQL thiết kế/đã duyệt: [docs/database](docs/database), [docs/migrations](docs/migrations).

## 9. Build và test

Chạy từ `server/`:

```powershell
dotnet build server/server.csproj
dotnet test tests/server.UnitTests/server.UnitTests.csproj

# Cần PostgreSQL local đang chạy; integration test áp migrations vào DB test.
dotnet test tests/server.IntegrationTests/server.IntegrationTests.csproj
```

Integration test dùng PostgreSQL thật, mặc định `appdb` / `appuser`; có thể đổi bằng `TEST_CONNECTION_STRING`. Không chạy integration test trên database có dữ liệu cần giữ. Test cấu trúc module ở `tests/server.UnitTests/Architecture`; test API/DB theo module ở `tests/server.IntegrationTests`.

## 10. Production và vận hành

`docker-compose.prod.yml` mô tả thứ tự triển khai:

1. `postgres` healthy.
2. `db-roles` áp quyền database.
3. `migrate` chạy migration bundle; nếu lỗi, API mới không khởi động.
4. `api` chạy sau khi migrate thành công, publish duy nhất ở `127.0.0.1:8080`; Nginx terminate HTTPS và proxy.

Log production là JSON trên stdout, Docker rotation giới hạn dung lượng. Health checks:

- `/api/health`: liveness, không phụ thuộc DB.
- `/api/health/ready`: readiness, trả lỗi nếu DB không sẵn sàng.

Hướng dẫn deploy/rollback, firewall, SSH, Nginx và backup nằm trong [deploy/vps/README.md](deploy/vps/README.md), [backup/README.md](deploy/vps/backup/README.md) và workflow CI/CD. Rollback image API không tự rollback migration đã chạy.

Rollback API về tag còn giữ (sau khi đã đánh giá tương thích schema, trên VPS bằng user `deploy`):

```bash
cd ~/dxtechs-server
docker image ls dxtechs-api
API_TAG=<tag> docker compose -p dxtechs-server --env-file .env \
  -f src/docker-compose.prod.yml up -d --no-build api
```

## 11. Thao tác production dành cho operator

Các lệnh dưới đây chỉ chạy trên VPS bằng tài khoản `deploy`, sau khi đã xác nhận environment/release đúng. Không chạy bằng database/API production từ máy cá nhân. Mọi secret nhập hoặc sửa trực tiếp theo quy trình được duyệt; không đưa secret vào command argument, shell history, chat hoặc log.

Ví dụ lấy compose command và tag đang chạy:

```bash
cd ~/dxtechs-server
C="docker compose -p dxtechs-server --env-file .env -f src/docker-compose.prod.yml"
export API_TAG=$(docker inspect -f '{{.Config.Image}}' dxtechs-server-api-1 | cut -d: -f2)
```

### Admin, editor và seed

```bash
# Tạo admin đầu tiên; command cần TTY để nhập mật khẩu ẩn 2 lần.
$C run --rm --no-deps api --create-admin admin@dxtechs.com --name "Quản trị viên"

# Người dùng tự đăng ký trước trên website; sau đó cấp/thu hồi role.
$C run --rm --no-deps api --set-role editor@dxtechs.com editor
$C run --rm --no-deps api --set-role editor@dxtechs.com customer

# Seed luôn thử dry-run trước. Seed thêm phần thiếu, không reset/ghi đè nội dung đã biên tập.
$C run --rm --no-deps api --seed-demo --dry-run
$C run --rm --no-deps api --seed-demo
$C run --rm --no-deps api --seed-content --dry-run
$C run --rm --no-deps api --seed-content
# seed-content từ DXTechs@1c90ff8: chủ đề +9 (bỏ qua 0), bài +119 (bỏ qua 0), tác giả admin@dxtechs.com
```

Dữ liệu nằm trong `server/Modules/Content/Seeding/content-seed.json`, sinh lại từ repo client bằng
`node --experimental-strip-types --no-warnings tools/content-export/export-content.mjs <repo-client> > server/Modules/Content/Seeding/content-seed.json`.
Ảnh bìa vẫn là URL ngoài (`cover_image_url`) cho tới CT-3 (nhập vào thư viện ảnh). Web chưa đọc từ API cho tới CT-C1.

## API nội dung công khai (ADR-015, CT-2)

Chỉ bài **đã đăng** (`status = published` và `published_at <= now`) — bản nháp, lưu trữ, hẹn giờ chưa tới giờ đều 404.
GET trả `Cache-Control: public, max-age=60` ⇒ bài mới đăng hiện trên web sau tối đa 1 phút. `type`: `news · solution · training · resource · glossary · page`.

| Method · Path | Kết quả |
|---|---|
| `GET /api/content/topics?type=solution` | Cây chủ đề + các trang cấp 1 (ý chính, ghi chú nổi bật, hạng mục con) — đủ để web dựng menu, không cần gọi từng trang |
| `GET /api/content/posts?type=news&topic=&q=&cursor=&limit=&sort=&include=` | Mới nhất trước + `nextCursor`; `topic` gồm chủ đề con; `q` tìm không dấu cả chữ trong khối; `sort=order` theo thứ tự biên tập; `include=blocks` kèm khối nội dung (thẻ thuật ngữ, sách, tài liệu) |
| `GET /api/content/posts/{type}/{slug}` | Chi tiết: khối nội dung, ý chính, breadcrumb, trang cha/con, ảnh. Slug cũ ⇒ **301**. Trang cha chưa đăng ⇒ hạng mục con cũng 404 |
| `GET /api/content/featured?type=training&limit=6` | Bài nổi bật (thẻ trang chủ) |
| `GET /api/content/courses/{slug}/sessions` | Lịch khai giảng còn mở/đã đủ chỗ từ hôm nay (giờ Việt Nam) |
| `POST /api/content/leads` | Đăng ký tư vấn/khoá học: 202 · 400 thiếu/sai · 422 chưa mở · 429 quá 5 lần/giờ/IP |
| `GET /api/content/sitemap.xml` | Trang tĩnh + bài có trang riêng + chủ đề + sản phẩm đang bán |

**Form lead đóng mặc định**: `CONTENT_LEADS_CONSENT_VERSION` trong `.env` trống ⇒ 422 `content.leads_unavailable`. Khi pháp chế duyệt
văn bản đồng ý (NĐ 13/2023), đặt mã phiên bản (ví dụ `2026-12-v1`) — mỗi lead lưu kèm phiên bản + thời điểm đồng ý. Lọc bot rẻ:
trường bẫy `website` và `elapsedMs` < 3 giây ⇒ trả 202 nhưng không ghi.

## API quản trị nội dung (ADR-015, CT-3a)

Policy `content`: **editor hoặc admin** đang hoạt động (editor không vào được API đơn hàng/thanh toán/người dùng).
Chống ghi đè: GET trả `ETag`; mọi thao tác sửa bài/chủ đề gửi `If-Match: <ETag>` — thiếu ⇒ 400 `content.if_match_required`,
đã có người sửa ⇒ 409 `content.edit_conflict` (tải lại rồi sửa tiếp).

| Method · Path | Ghi chú |
|---|---|
| `GET /api/admin/content/summary` | Số liệu tổng quan: bản nháp, hẹn giờ, đang hiện, lưu trữ và lead mới |
| `GET /api/admin/content/posts?type=&status=&topicId=&q=&cursor=` · `GET …/posts/{id}` | Gồm cả nháp; lọc cả trạng thái ảo `scheduled` / `live`; sửa gần nhất trước |
| `POST /api/admin/content/posts` `{type, slug, content}` | Tạo **nháp** + revision đầu. Slug cố định (đổi bằng thao tác riêng) |
| `PUT …/posts/{id}` | Lưu nội dung (khối được kiểm theo danh sách trắng, ảnh phải tồn tại) ⇒ revision mới |
| `POST …/{id}/publish` `{publishedAt?}` · `…/unpublish` · `…/archive` | `publishedAt` tương lai = hẹn giờ |
| `PUT …/{id}/slug` `{slug}` | Slug cũ ⇒ 301 trên web; đổi về slug cũ thì lấy lại URL |
| `GET …/{id}/revisions` · `POST …/{id}/revisions/{rev}/restore` | 50 bản gần nhất; khôi phục cũng tạo một bản mới |
| `DELETE …/posts/{id}` | Xoá mềm; trang còn hạng mục con ⇒ 409 |
| `GET/POST /api/admin/content/topics` · `PUT/DELETE …/topics/{id}` | Chặn vòng cha–con; chủ đề còn bài/chủ đề con ⇒ 409 (tắt thay vì xoá) |
| `GET/POST /api/admin/content/courses/{postId}/sessions` · `PUT …/sessions/{id}` | Lịch khai giảng |
| `GET /api/admin/content/leads?status=&cursor=` · `PUT …/leads/{id}` `{status, note}` | Hàng chờ đăng ký tư vấn |

Job `ContentMaintenance` mỗi ngày: giữ 50 revision/bài; ẩn danh hoá lead quá 24 tháng (xoá tên, liên hệ, nội dung, IP).

**Ảnh (CT-3b)**: `POST /api/admin/content/media` (multipart `file`, `alt`) · `GET …/media?cursor=` · `DELETE …/media/{id}`.
Chỉ JPEG/PNG/WebP **theo nội dung file** (không tin đuôi/Content-Type), ≤ 5 MB, ≤ 6000×6000 px. Metadata (EXIF, GPS, XMP, IPTC,
comment) bị bỏ trước khi lưu — **ảnh điện thoại mất thông tin xoay**, cần xoay đúng trước khi tải. Ảnh trùng nội dung ⇒ 200 trả ảnh đã có.
Ảnh đang được bài dùng ⇒ xoá bị chặn (409). Lần đầu trên VPS (root, sau khi deploy CT-3b):

```bash
# keys.txt: một license key mỗi dòng. Dry-run không ghi dữ liệu.
$C run --rm --no-deps -T api --import-keys SKU --note "Hoá đơn NPP" --dry-run < keys.txt
$C run --rm --no-deps -T api --import-keys SKU --note "Hoá đơn NPP" < keys.txt
shred -u keys.txt
```

Chỉ chạy sau khi kiểm tra SKU, nguồn key và quyền truy cập file; command chỉ in số lượng/dòng lỗi, không in key rõ. Không lưu file key trong repo, image hoặc thư mục dùng chung.

### Payments, Content và media

- Tài khoản ngân hàng là thông tin công khai hiển thị trên trang thanh toán; đặt `PAYMENTS_BANK_BIN`, `PAYMENTS_BANK_NAME`, `PAYMENTS_ACCOUNT_NUMBER`, `PAYMENTS_ACCOUNT_NAME`. Để trống thì tạo đơn trả 422.
- Webhook SePay chỉ bật khi đã cấu hình `PAYMENTS_SEPAY_WEBHOOK_SECRET` và dashboard SePay trỏ tới `https://api.dxtechs.com/api/payments/webhooks/sepay`. API kiểm IP, HMAC-SHA256 và timestamp; endpoint trả 404 khi chưa bật. Không gõ secret vào lệnh `printf` có secret literal.
- `CONTENT_LEADS_CONSENT_VERSION` chỉ đặt sau khi nội dung đồng ý được duyệt; để trống thì website không nhận lead.
- Media production cần quyền ghi cho user container ở host mount. Sau deploy CT-3 media, script kiểm tra thiết lập là `deploy/vps/ct3-media.sh`; vận hành theo [VPS runbook](deploy/vps/README.md).

Sau thay đổi `.env`, triển khai theo pipeline đã duyệt và kiểm tra `/api/health/ready`; không restart API bằng tay trước khi xác nhận cấu hình.

## 12. Thêm use case mới

1. Xác định module sở hữu nghiệp vụ và schema; xem ADR/schema hiện hữu trước khi sửa.
2. Thêm DTO/handler trong `Features/`, giữ controller mỏng và trả lỗi qua `Result<T>`.
3. Thêm/đổi entity mapping trong `Persistence/`, tạo migration và SQL review.
4. Nếu module khác cần dùng, khai báo interface/DTO tối thiểu ở `Contracts/`; không tham chiếu Domain/Features nội bộ của module kia.
5. Đăng ký DI trong `XxxModule.AddXxxModule`; route/controller trong `Api/`; policy explicit và mặc định phải yêu cầu đăng nhập.
6. Viết unit test cho quy tắc nghiệp vụ, integration test cho HTTP, DB constraints và transaction/concurrency.
7. Cập nhật [module-data-flows](docs/server-data-flows.md), endpoint README và ADR khi có thay đổi kiến trúc/contract.

Xem [onboarding](docs/server-onboarding.md) cho lộ trình đọc code và các tình huống thực hành đầu tiên.
