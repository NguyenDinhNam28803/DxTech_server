# Luồng dữ liệu các module server

Tài liệu này mô tả code đang có trong `server/server/Modules`, không phải kế hoạch tương lai. Các API route và quan hệ module được đối chiếu với controller, handler, `XxxModule` và Contracts.

## 1. Luồng HTTP dùng chung

```mermaid
flowchart LR
    Client["Website / admin / webhook"] --> Proxy["Nginx production"]
    Proxy --> FH["Forwarded headers"]
    FH --> Cors["CORS + Vary"]
    Cors --> Errors["Exception / status pages"]
    Errors --> Rate["Rate limiter"]
    Rate --> Auth["JWT authentication + authorization"]
    Auth --> Controller["Controller (Api/)"]
    Controller --> Handler["Use-case handler (Features/)"]
    Handler --> Contracts["Contracts của module khác, nếu cần"]
    Handler --> Db["AppDbContext"]
    Contracts --> Db
    Db --> Schema["Schema PostgreSQL của module"]
    Handler --> Result["Result<T>"]
    Result --> Http["HTTP status + ProblemDetails"]
```

`Program.cs` đăng ký một `AppDbContext`, modules, controller và middleware. Các endpoint public tự khai báo `[AllowAnonymous]`; còn lại mặc định phải đăng nhập. Controller chuyển lỗi `Result` bằng `ResultHttpExtensions`; exception chưa xử lý trả RFC 7807 `ProblemDetails`. Đường production đi qua Nginx; API container chỉ bind `127.0.0.1:8080`.

Mọi module dùng cùng `AppDbContext` và transaction PostgreSQL. Vì vậy khi handler gọi contract module khác trong cùng request transaction, thay đổi ở hai schema có thể commit hoặc rollback cùng nhau. `AppDbContext` nạp mapping EF từ assembly; mỗi module đặt bảng vào schema do chính module sở hữu.

## 2. Bản đồ phụ thuộc

```mermaid
flowchart LR
    Identity["Identity"] --> Audit["Audit"]
    Catalog["Catalog"] --> Inventory["Inventory: stock query"]
    Catalog --> Sales["Sales: order activity"]
    Catalog --> Audit
    Inventory --> Catalog
    Inventory --> Audit
    Sales --> Catalog
    Sales --> Identity["Identity: profile / directory"]
    Sales --> Inventory["Inventory: reserve / release / deliver"]
    Sales --> Payments["Payments: payment instructions / ledger"]
    Sales --> Audit
    Payments --> Sales["Sales: apply payment"]
    Payments --> Audit
    Content["Content"] --> Identity["Identity: content policy / seed author"]
    Content --> Catalog["Catalog: sitemap products"]
    Assistant["Assistant (AI)"] --> Catalog["Catalog: search / variant pricing"]
    Assistant --> Inventory
    Assistant --> Sales["Sales: my recent orders"]
```

Mũi tên là chiều sử dụng contract ở runtime. Không dùng entity nội bộ của module khác làm DTO.

| Contract | Chủ sở hữu | Consumer | Dữ liệu/ý nghĩa |
|---|---|---|---|
| `ICatalogSearch` | Catalog | Assistant | Tìm kiếm sản phẩm đang bán, chi tiết gói, so sánh gói và tóm tắt danh mục không kèm giá cho system prompt. |
| `IVariantPricing` | Catalog | Sales, Assistant | Snapshot SKU/tên/giá/loại giao hàng của các gói đang bán. |
| `IVariantDirectory` | Catalog | Inventory | Tra SKU và liệt kê gói để nhập/quản lý key. |
| `IProductSitemap` | Catalog | Content | Các URL sản phẩm để ghép vào sitemap website. |
| `IStockQuery` | Inventory | Catalog, Sales, Assistant | Số key còn dùng được; số lượng trả ra có trần `cap` để không lộ tồn thật. |
| `IKeyReservation` | Inventory | Sales | Giữ, trả, giao, thu hồi key theo dòng đơn. |
| `IUserProfiles` | Identity | Sales, Content seeder | Profile tối thiểu cho snapshot đơn; admin active sớm nhất làm tác giả seed content. |
| `IUserDirectory` | Identity | Sales admin, Audit | Danh bạ/đếm customer/tên actor; không trả hash hoặc token. |
| `IPaymentInstructions` | Payments | Sales | Sinh hướng dẫn chuyển khoản/VietQR từ cấu hình ngân hàng. |
| `IPaymentLedger` | Payments | Sales admin | Đọc khoản tiền phục vụ chi tiết/đối soát đơn. |
| `IOrderPayments` | Sales | Payments | Áp khoản tiền đã xác thực vào quy tắc trạng thái đơn. |
| `IOrderLookup` | Sales | Assistant | Đơn hàng gần đây của chính user đang đăng nhập (không email, không license key). |
| `IOrderActivity` | Sales | Catalog admin | Kiểm tra sản phẩm/gói còn đơn chờ thanh toán trước khi xoá mềm. |
| `IAdminAudit` | Audit | Identity, Catalog, Inventory, Sales, Payments | Thêm dòng audit vào `AppDbContext` của use case hiện hành; commit/rollback chung transaction. |

## 3. Identity — tài khoản, phiên và quyền

**Schema:** `identity` (`users`, `refresh_tokens`). **Điểm vào:** `AuthController`, `MeController`, `AdminUsersController`; `AuthSetup` đăng ký JWT, authorization và rate limits.

### Đăng ký/đăng nhập

```mermaid
sequenceDiagram
    participant C as Client
    participant A as AuthController
    participant H as Register/Login handler
    participant DB as identity schema
    participant S as SessionService
    C->>A: POST /api/auth/register hoặc /login
    A->>H: Validate request + ClientInfo
    H->>DB: Đọc/ghi user, kiểm password hash
    H->>S: Tạo refresh session và access JWT
    S->>DB: Lưu refresh token hash, expiry, metadata
    H-->>A: Access token + refresh token
    A-->>C: Access token body + HttpOnly refresh cookie
```

- Password được hash bằng `PasswordHasher<User>` của ASP.NET Core Identity; không dùng EF Identity stores.
- Access JWT được client giữ trong bộ nhớ; refresh token chỉ gửi trong cookie HttpOnly theo path auth.
- `/refresh` xoay refresh token; logout thu hồi phiên. Đổi mật khẩu thu hồi các phiên khác; logout-all thu hồi tất cả.
- Policy `admin`/`content` kiểm tra claim role và trạng thái/role/security stamp hiện hành trong DB. Khi hạ role hoặc khóa tài khoản, security stamp làm mất quyền quản trị ngay ở lần kiểm tra tiếp theo.
- Login/register/refresh và nhóm auth có rate limit theo IP. IP tin cậy là IP sau forwarded headers, proxy được cấu hình trong Program.

### Các API

- Public: `POST /api/auth/register`, `/login`, `/refresh`, `/logout`.
- Bearer: `GET /api/me`, `PUT /api/me/password`, `POST /api/me/logout-all`.
- Admin: `GET /api/admin/ping`, `POST /api/admin/users/{id}/lock`, `/unlock`.
- `--create-admin` tạo admin ban đầu và đọc mật khẩu từ stdin/terminal; `--set-role` đổi `customer|editor|admin` cho account đã đăng ký.
- Khóa/mở account là một transaction: kiểm tra actor còn là admin, sửa user/security stamp, thu hồi refresh session nếu khóa, thêm audit rồi commit.

**File chính:** [IdentityModule.cs](../server/Modules/Identity/IdentityModule.cs), [AuthSetup.cs](../server/Modules/Identity/Auth/AuthSetup.cs), [AuthController.cs](../server/Modules/Identity/Api/AuthController.cs), [SessionService.cs](../server/Modules/Identity/Auth/SessionService.cs), [AccountLock.cs](../server/Modules/Identity/Features/Admin/AccountLock.cs), [UserConfiguration.cs](../server/Modules/Identity/Persistence/UserConfiguration.cs).

## 4. Catalog — danh mục, sản phẩm, gói bán

**Schema:** `catalog` (`categories`, `products`, `product_variants`). Public API gồm `GET /api/categories`, `GET /api/products`, `/search`, `/products/{slug}`.

```mermaid
flowchart LR
    Web["Storefront"] --> Ctrl["ProductsController"]
    Ctrl --> List["ListProductsHandler"]
    List --> Query["catalog: active products, variants, category tree"]
    Web --> Detail["GET /api/products/{slug}"]
    Detail --> Get["GetProductBySlugHandler"]
    Get --> CatDb["catalog: product + breadcrumb + active variants"]
    Get --> Stock["IStockQuery"]
    Stock --> Inv["inventory: available key count"]
```

- Product listing lọc category descendants, platform, loại license, giá và full-text search tiếng Việt không dấu; giá/tên hiển thị trên thẻ lấy nhất quán từ gói đang bán rẻ nhất.
- Chi tiết ghép breadcrumb và các variant active. `IStockQuery` chỉ xác định gói license còn ít nhất một key; account/manual không phụ thuộc kho license.
- Sản phẩm ẩn hoặc xoá được trả như không tồn tại (404), không làm lộ trạng thái.
- `CatalogModule` đăng ký `ICatalogSearch`, `IVariantPricing`, `IVariantDirectory`, `IProductSitemap` cho consumer khác.
- `--seed-demo [--dry-run]` nạp danh mục/sản phẩm demo theo slug, không chạy tự động khi API khởi động.
- **Quản trị Catalog (PR-24):** `AdminCatalogController` (`/api/admin/catalog/*`, policy `admin`) cung cấp CRUD sản phẩm và gói bán, bật/tắt hiển thị, đặt gói mặc định, kiểm tra concurrency bằng `xmin`, yêu cầu xác nhận `confirmLargeChange` khi đổi giá > 50%, chặn xoá mềm khi còn key trong kho hoặc đơn chờ (`IOrderActivity`) và ghi `IAdminAudit` (gồm lịch sử đổi giá `variant.price_change`).

**File chính:** [CatalogModule.cs](../server/Modules/Catalog/CatalogModule.cs), [ProductsController.cs](../server/Modules/Catalog/Api/ProductsController.cs), [CategoriesController.cs](../server/Modules/Catalog/Api/CategoriesController.cs), [AdminCatalogController.cs](../server/Modules/Catalog/Api/AdminCatalogController.cs), [CatalogSearch.cs](../server/Modules/Catalog/Features/Products/CatalogSearch.cs), [ListProducts.cs](../server/Modules/Catalog/Features/Products/ListProducts.cs), [GetProductBySlug.cs](../server/Modules/Catalog/Features/Products/GetProductBySlug.cs), [VariantPricing.cs](../server/Modules/Catalog/Features/Products/VariantPricing.cs).

## 5. Inventory — kho license key

**Schema:** `inventory` (`license_keys`, `import_batches`). Các key được mã hóa AES-256-GCM; key encryption/HMAC nằm trong cấu hình, không nằm trong database.

### Nhập key

1. Admin gửi SKU và từng key vào `POST /api/admin/inventory/import`, hoặc operator chạy `--import-keys <SKU>` với key qua stdin.
2. `IVariantDirectory` tra SKU và loại giao hàng trong Catalog.
3. Importer chuẩn hóa/kiểm đầu vào, phát hiện duplicate qua HMAC, mã hóa key và ghi batch + key trong transaction.
4. Response/log chỉ chứa số lượng, lỗi theo số dòng và gợi ý key; không trả/ghi key rõ.

### Giữ và giao key theo đơn

```mermaid
stateDiagram-v2
    [*] --> available: import
    available --> reserved: tạo đơn thành công
    reserved --> available: khách huỷ / hết hạn / rollback
    reserved --> delivered: tiền về, giao tự động
    delivered --> revoked: admin hoàn tiền và thu hồi key
```

`ReserveAsync` dùng `FOR UPDATE SKIP LOCKED`, lấy FIFO và chỉ chạy trong transaction của Sales. Nếu số key lấy được thấp hơn số lượng yêu cầu, Sales rollback giao dịch tạo đơn, bao gồm cả các key vừa giữ. Khi đơn hủy/hết hạn, key `reserved` được trả kho. Khi đơn đã giao, chỉ customer sở hữu đơn mới nhận key rõ; admin chỉ thấy 4 ký tự cuối và trạng thái.

**File chính:** [InventoryModule.cs](../server/Modules/Inventory/InventoryModule.cs), [KeyImporter.cs](../server/Modules/Inventory/Features/Import/KeyImporter.cs), [KeyReservation.cs](../server/Modules/Inventory/Features/KeyReservation.cs), [LicenseKeyProtector.cs](../server/Modules/Inventory/Crypto/LicenseKeyProtector.cs), [AdminInventoryController.cs](../server/Modules/Inventory/Api/AdminInventoryController.cs).

## 6. Sales — báo giá, đơn hàng và trạng thái

**Schema:** `sales` (`orders`, `order_items`, `order_status_history`). Giỏ trên trình duyệt chỉ giữ variant ID/số lượng; server là nguồn duy nhất tính tiền và kiểm hàng.

### Quote và create order

```mermaid
sequenceDiagram
    participant W as Website
    participant Sales as Sales handler
    participant Catalog as IVariantPricing
    participant Stock as IStockQuery
    participant User as IUserProfiles
    participant Inv as IKeyReservation
    participant Pay as IPaymentInstructions
    participant DB as PostgreSQL
    W->>Sales: POST /api/cart/quote (variant IDs, quantities)
    Sales->>Catalog: Lấy gói/giá đang bán
    Sales->>Stock: Đếm key sẵn có
    Sales-->>W: Giá/tổng/trạng thái do server tính
    W->>Sales: POST /api/orders + Idempotency-Key
    Sales->>User: Kiểm tra active và lấy snapshot profile
    Sales->>DB: Mở transaction + advisory lock theo user
    Sales->>Catalog: Tính lại quote hiện tại
    Sales->>DB: Ghi order, items, status history
    Sales->>Inv: Giữ key cho từng dòng license_key
    alt giữ thiếu key
        Sales->>DB: Rollback toàn transaction
        Sales-->>W: Conflict / hết hàng
    else giữ đủ key
        Sales->>DB: Commit
        Sales->>Pay: Tạo hướng dẫn VietQR
        Sales-->>W: Đơn pending_payment + hạn thanh toán
    end
```

- `POST /api/cart/quote` không giữ hàng; tạo đơn tính lại giá/tồn để chống giá cũ/giả mạo từ client.
- Tạo đơn cần Bearer token, `Idempotency-Key` UUID, tài khoản active và tài khoản nhận tiền đã cấu hình.
- Một advisory lock theo user tuần tự hóa tạo đơn của cùng user; idempotency key trả lại đơn cũ khi client gửi lại.
- Order, items, lịch sử và reservation key nằm trong một transaction. Đơn pending có hạn 30 phút; rate limit và giới hạn số đơn được áp dụng.
- Customer chỉ xem/hủy đơn của mình. Đơn người khác hoặc không tồn tại đều 404.

### Trạng thái sau khi tạo

- Webhook Payments gọi `IOrderPayments`: đơn pending đủ/thừa tiền chuyển paid; nếu mọi dòng là license key và giao đủ thì fulfilled.
- `OrderExpiry` mỗi phút khóa các đơn hết hạn, đổi trạng thái sang cancelled, thêm history và trả key về kho trong cùng transaction.
- Khách/admin hủy đơn pending cũng trả reservation key.
- Gói account/manual có thể dừng ở paid để admin xác nhận giao tay. Admin có thể fulfill/refund theo các transition hợp lệ; thao tác admin được kiểm tra concurrency bằng `xmin`.
- Thanh toán đến muộn trong 24h sau khi job hết hạn có thể mở lại đơn nếu giữ lại được đủ key; nếu thiếu key thì được đánh dấu để đối soát/hoàn tiền.

**File chính:** [SalesModule.cs](../server/Modules/Sales/SalesModule.cs), [QuoteCart.cs](../server/Modules/Sales/Features/Cart/QuoteCart.cs), [OrderHandlers.cs](../server/Modules/Sales/Features/Orders/OrderHandlers.cs), [OrderPayments.cs](../server/Modules/Sales/Features/Orders/OrderPayments.cs), [OrderExpiry.cs](../server/Modules/Sales/Jobs/OrderExpiry.cs), [OrdersController.cs](../server/Modules/Sales/Api/OrdersController.cs), [AdminSalesController.cs](../server/Modules/Sales/Api/AdminSalesController.cs).

## 7. Payments — chuyển khoản và webhook SePay

**Schema:** `payments` (`payments`, `webhook_events`). `IPaymentInstructions` tạo thông tin chuyển khoản/VietQR; cấu hình tài khoản trống thì đặt hàng bị đóng.

```mermaid
sequenceDiagram
    participant Sepay as SePay
    participant Webhook as PaymentWebhooksController
    participant Handler as SepayWebhookHandler
    participant Inbox as payments.webhook_events
    participant Processor as WebhookProcessor
    participant Sales as IOrderPayments
    participant Inv as IKeyReservation (qua Sales)
    participant DB as PostgreSQL
    Sepay->>Webhook: POST raw body + signature + timestamp
    Webhook->>Handler: body, headers, source IP
    Handler->>Handler: Kiểm IP + HMAC + timestamp + payload
    Handler->>Inbox: Lưu event trước (UNIQUE provider/event key)
    Handler->>Processor: Xử lý event mới
    Processor->>Inbox: Lock event FOR UPDATE SKIP LOCKED
    Processor->>Sales: Áp nội dung chuyển khoản/số tiền
    Sales->>DB: Lock order; áp payment state
    Sales->>Inv: Deliver/re-reserve key khi cần
    Processor->>DB: Ghi payment + đánh dấu processed
    Processor-->>Sepay: 200 sau khi nhận/đã xử lý
```

- Chưa có secret thì webhook trả 404. Khi bật, xác thực IP allowlist, chữ ký HMAC-SHA256 trên raw body và timestamp trong tolerance.
- Ghi inbox trước khi xử lý. `provider + event_key` unique khiến webhook gửi lại không áp thanh toán lần hai.
- `WebhookProcessor` xử lý event trong transaction; `IOrderPayments` giữ quy tắc đơn trong Sales, Payments chỉ điều phối khoản tiền đã xác thực.
- Lỗi xử lý trả 500 cho provider gửi lại và được `WebhookMaintenance` retry mỗi phút, tối đa 10 lần. Event cũ không gắn payment bị dọn sau thời gian lưu giữ.
- Khoản mismatch/chưa giải quyết được admin xem tại `GET /api/admin/payments/unresolved` và ghi nhận xử lý tại `/api/admin/payments/{id}/resolve`.
- SePay chưa cấu hình secret thì endpoint tắt; thông tin kết nối thật không để trong source/config được commit.

**File chính:** [PaymentsModule.cs](../server/Modules/Payments/PaymentsModule.cs), [PaymentsControllers.cs](../server/Modules/Payments/Api/PaymentsControllers.cs), [SepayWebhookHandler.cs](../server/Modules/Payments/Features/Sepay/SepayWebhookHandler.cs), [WebhookProcessor.cs](../server/Modules/Payments/Features/Sepay/WebhookProcessor.cs), [WebhookMaintenance.cs](../server/Modules/Payments/Jobs/WebhookMaintenance.cs), [OrderPayments.cs](../server/Modules/Sales/Features/Orders/OrderPayments.cs).

## 8. Content — bài, ảnh, lịch khóa học và leads

**Schema:** `content` (topics, posts, revisions, slug redirects, media metadata, course sessions, leads). File ảnh lưu trên volume riêng; DB giữ metadata và đường dẫn tương đối.

```mermaid
flowchart LR
    Editor["Editor / admin"] --> AdminApi["AdminContentController"]
    AdminApi --> Policy["Policies.Content"]
    Policy --> AdminHandlers["AdminPosts / AdminContent / AdminMedia"]
    AdminHandlers --> Db["content schema"]
    AdminHandlers --> Files["MediaRoot (sanitized file)"]
    Visitor["Website visitor"] --> PublicApi["ContentController"]
    PublicApi --> PublicHandler["PublicContent / SubmitLead"]
    PublicHandler --> Db
    PublicHandler --> ProductSitemap["IProductSitemap"]
    ProductSitemap --> Catalog["catalog schema"]
    PublicHandler --> Client["Published post JSON / lead response"]
```

- Admin yêu cầu role editor/admin. Bài hỗ trợ draft/published/archived, đăng lịch bằng `published_at`, revision và ETag/`If-Match` chống ghi đè đồng thời.
- Server kiểm block theo danh sách trắng; không lưu HTML tùy ý. Link chỉ đường dẫn nội bộ hoặc HTTPS; ảnh phải tham chiếu media còn hoạt động.
- Media: nhận JPEG/PNG/WebP theo nội dung thực, tối đa 5 MB và 6000×6000, làm sạch metadata; trùng nội dung dùng lại file. Không xoá được ảnh còn được bài sử dụng.
- Public content chỉ trả bài đã đăng tới thời điểm hiện tại; đổi slug ghi redirect 301. GET nội dung thường cache 60 giây; sitemap cache 1 giờ.
- Lead form cần cấu hình consent version, có honeypot/min-fill-time và rate limit. Khi chưa có consent version, endpoint không nhận đăng ký; khi nhận, không gửi email tự động trong handler hiện tại.
- `ContentMaintenance` hàng ngày giữ tối đa 50 revision/bài và ẩn danh hóa dữ liệu cá nhân của leads cũ hơn 24 tháng.
- `/api/content/sitemap.xml` ghép nội dung và URL Catalog. Media production được Nginx phục vụ từ thư mục host mount, không tải qua API đọc file.

**File chính:** [ContentModule.cs](../server/Modules/Content/ContentModule.cs), [AdminContentController.cs](../server/Modules/Content/Api/AdminContentController.cs), [ContentController.cs](../server/Modules/Content/Api/ContentController.cs), [AdminPosts.cs](../server/Modules/Content/Features/Admin/AdminPosts.cs), [AdminMedia.cs](../server/Modules/Content/Features/Admin/AdminMedia.cs), [PublicContent.cs](../server/Modules/Content/Features/Public/PublicContent.cs), [SubmitLead.cs](../server/Modules/Content/Features/Public/SubmitLead.cs), [ContentBlocks.cs](../server/Modules/Content/Domain/ContentBlocks.cs), [ContentMaintenance.cs](../server/Modules/Content/Jobs/ContentMaintenance.cs).

## 9. Audit — nhật ký admin

**Schema:** `audit` (`admin_actions`), append-only. `IAdminAudit.Record` thêm entity vào cùng `AppDbContext`, không tự gọi `SaveChanges`; caller phải gọi trước khi lưu thay đổi nghiệp vụ.

```mermaid
sequenceDiagram
    participant Admin as Admin API
    participant Handler as Identity admin handler
    participant Audit as IAdminAudit
    participant DB as AppDbContext / DB transaction
    Admin->>Handler: Lock/unlock account + reason
    Handler->>Handler: Validate actor, target, reason
    Handler->>Audit: Record(before, after, actor, IP)
    Audit->>DB: db.Add(AdminAction)
    Handler->>DB: SaveChanges + commit
    Note over DB: User change and audit row commit/rollback together
    Admin->>DB: GET /api/admin/audit
```

Admin audit API lọc loại đối tượng, ID, actor và action; phân trang; tên actor được tra qua `IUserDirectory`. IP không được trả trong API list. Luồng ghi audit đã được nối cho Identity (khóa/mở khóa user), Catalog (tạo/sửa/xoá sản phẩm, đổi giá gói), Inventory (nhập lô key), Sales (fulfill/cancel/refund đơn) và Payments (xử lý khoản lệch).

**File chính:** [AuditModule.cs](../server/Modules/Audit/AuditModule.cs), [AdminAudit.cs](../server/Modules/Audit/Features/AdminAudit.cs), [AdminAuditQuery.cs](../server/Modules/Audit/Features/AdminAuditQuery.cs), [IAdminAudit.cs](../server/Modules/Audit/Contracts/IAdminAudit.cs), [AdminAuditController.cs](../server/Modules/Audit/Api/AdminAuditController.cs).

## 10. Assistant — trợ lý AI tư vấn sản phẩm (ADR-016)

**Schema:** `assistant` (`conversations`, `messages`, `tool_calls`, `feedback`, `usage_daily`). Mặc định `Assistant:Enabled = false` (mọi route chat trả 404).

```mermaid
sequenceDiagram
    participant W as AssistantWidget (Vue)
    participant API as AssistantController
    participant CS as ChatService
    participant LLM as AnthropicLlmClient (Messages API)
    participant Tools as 6 Read-Only Tools (Contracts)
    participant DB as assistant schema
    W->>API: POST /api/assistant/chat (Bearer JWT)
    API->>CS: Rate limit (10/m, 60/h) + PrepareAsync
    CS->>DB: Kiểm DailyBudgetUsd + PromptVersion + TurnCount + UPDATE busy_until
    CS->>DB: INSERT user message (json array)
    CS-->>W: SSE meta (conversationId, messageId)
    loop Tối đa 5 vòng tool
        CS->>LLM: StreamAsync (tools -> system + cache_control -> raw history)
        LLM-->>W: SSE delta / status
        opt stop_reason == tool_use
            CS->>Tools: Task.WhenAll (scope riêng + timeout 5s)
            Tools-->>CS: Kết quả DB + ProductCards
            CS->>DB: Transaction: INSERT assistant msg + tool_results + tool_calls
            CS-->>W: SSE card (giá từ DB) / handoff
        end
    end
    CS->>DB: INSERT final message + nhả busy_until + UPSERT usage_daily
    CS-->>W: SSE done
```

- `AnthropicLlmClient` gọi trực tiếp Messages API qua `HttpClient` + SSE parser, giữ nguyên mảng content blocks (kể cả `thinking` + `signature`) trong cột kiểu `json` (không dùng `jsonb`) và quyền DB append-only trên `messages`, `tool_calls` để bảo toàn **Preserved Thinking**.
- 6 tool chỉ đọc qua Contracts: `search_products`, `get_product`, `compare_variants` (`ICatalogSearch`), `check_stock` (`IVariantPricing` + `IStockQuery`), `get_my_orders` (`IOrderLookup` với `userId` lấy từ JWT), và `handoff_to_human` (phát sự kiện SSE để client mở form `content.leads`).
- Giá trên thẻ `card` do server tự dựng từ kết quả DB, không lấy từ chữ model viết; `EvalGrader` chấm offline tính trung thực giá (`G1 price_grounded`) và rò rỉ dữ liệu (`G2–G8`).

**File chính:** [AssistantModule.cs](../server/Modules/Assistant/AssistantModule.cs), [AssistantController.cs](../server/Modules/Assistant/Api/AssistantController.cs), [AdminAssistantController.cs](../server/Modules/Assistant/Api/AdminAssistantController.cs), [ChatService.cs](../server/Modules/Assistant/Features/Chat/ChatService.cs), [AnthropicLlmClient.cs](../server/Modules/Assistant/Llm/AnthropicLlmClient.cs), [CatalogTools.cs](../server/Modules/Assistant/Features/Tools/CatalogTools.cs), [OrderTools.cs](../server/Modules/Assistant/Features/Tools/OrderTools.cs), [EvalGrader.cs](../server/Modules/Assistant/Evaluation/EvalGrader.cs).

## 11. Job nền và one-shot command

| Tác vụ | Nhịp chạy | Dữ liệu thay đổi |
|---|---|---|
| `OrderExpiry` (Sales) | Mỗi phút, batch tối đa 100 | Hủy đơn pending hết hạn, ghi order history, trả key. |
| `WebhookMaintenance` (Payments) | Retry mỗi phút; cleanup khoảng mỗi ngày | Xử lý lại event hợp lệ chưa xong; dọn event cũ không còn payment. |
| `RefreshTokenCleanup` (Identity) | Hàng ngày, sau lần delay ban đầu | Xóa refresh token hết hạn hoặc thu hồi quá 30 ngày theo lô. |
| `ContentMaintenance` (Content) | Hàng ngày, sau lần delay ban đầu | Giữ 50 revision/bài; ẩn danh hóa lead quá 24 tháng. |
| `AssistantRetention` (Assistant) | Hàng ngày, sau 15 phút khởi động | Nhả khóa `busy_until` treo quá hạn; xóa hội thoại quá 90 ngày theo lô 500 (`CASCADE`). |

Các command `--seed-demo`, `--seed-content`, `--create-admin`, `--set-role`, `--import-keys` được xử lý trong `Program.cs` trước khi map HTTP routes; command kết thúc process sau khi chạy.

## 12. Đọc code theo một luồng

Để thay đổi nghiệp vụ, lần theo thứ tự:

1. **Route/authorization:** controller trong `Modules/<Module>/Api`.
2. **Use case:** handler được controller gọi trong `Features`.
3. **Cross-module boundary:** interface/DTO ở `Modules/<OtherModule>/Contracts`.
4. **Domain:** entity, enum và quy tắc trạng thái trong `Domain`.
5. **DB:** mapping trong `Persistence`, schema trong migration và SQL review.
6. **Registration/job:** `XxxModule.cs` và thư mục `Jobs`.
7. **Tests:** unit test domain/handler và integration test API/database.

Lệnh tìm route và dependency:

```powershell
rg "\[Route|\[Http" server/Modules -g "*.cs"
rg "I[A-Z]\w+" server/Modules -g "*.cs"
```
