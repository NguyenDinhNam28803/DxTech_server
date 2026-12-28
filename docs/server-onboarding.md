# Onboarding backend DXTechs

Hướng dẫn dành cho kỹ sư mới cần chạy, đọc và thay đổi backend. Lệnh terminal dùng PowerShell trên Windows, chạy từ thư mục `server/` trừ khi ghi khác.

## 1. Chuẩn bị môi trường

Cần có:

- Git.
- .NET 8 SDK.
- Docker Desktop có Docker Compose.
- VS Code hoặc Visual Studio phù hợp với .NET 8.
- `rg` (ripgrep) hữu ích để tìm route, handler và contract.

Xác nhận công cụ:

```powershell
dotnet --list-sdks
docker compose version
git --version
```

Mở repository và chuyển vào thư mục backend:

```powershell
Set-Location D:\DXtechs\server
```

Không dùng `server.slnx` cho lệnh dotnet CLI với SDK 8; dùng `server/server.csproj` hoặc các `.csproj` test.

## 2. Cài dependencies và khởi động local

```powershell
docker compose up -d postgres
dotnet tool restore
dotnet restore server/server.csproj
```

Áp migration vào PostgreSQL local. `appsettings.Development.json` chứa connection string dev. Đặt môi trường Development cho tiến trình EF:

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet tool run dotnet-ef database update --project server/server.csproj
Remove-Item Env:ASPNETCORE_ENVIRONMENT
```

Sau đó chạy API:

```powershell
dotnet run --project server/server.csproj --launch-profile http
```

Mở:

- Swagger: `http://localhost:5043/swagger`
- Readiness: `http://localhost:5043/api/health/ready`
- Liveness: `http://localhost:5043/api/health`

Dừng API bằng `Ctrl+C`. PostgreSQL local chạy bằng container `dxtechs-postgres`; dừng mà giữ dữ liệu bằng:

```powershell
docker compose stop postgres
```

Không dùng database production cho development/test. `docker-compose.yml` chứa credential phát triển cố định, chỉ dành local.

### Cấu hình local tuỳ nhu cầu

API chạy được với cấu hình dev hiện tại. Một số tích hợp cần cấu hình riêng mới hoạt động:

- **Đặt hàng:** chưa có tài khoản ngân hàng thì `POST /api/orders` trả `422 sales.ordering_unavailable`.
- **Webhook SePay:** chưa có secret thì route trả 404.
- **Lead Content:** `Content:Leads:ConsentVersion` để trống thì không nhận lead (422); không tự đặt giá trị giả để mở form thật.
- **Trợ lý AI (Assistant):** `Assistant:Enabled` mặc định `false` (các route `/api/assistant/chat*` trả 404). Khi bật (`true`), ứng dụng kiểm tra fail-fast bắt buộc có `Assistant:Model`, `Assistant:ApiKey` (hoặc `ANTHROPIC_API_KEY`) và `Assistant:Pricing:<Model>`.
- **Media upload trên Windows:** mặc định `MediaRoot` là đường dẫn container/Linux. Nếu test upload local, trỏ biến môi trường `Content__MediaRoot` tới một thư mục ghi được, ví dụ:

```powershell
$env:Content__MediaRoot = 'D:\DXtechs\server\.local-media'
dotnet run --project server/server.csproj --launch-profile http
```

Tắt PowerShell sẽ xóa biến môi trường của tiến trình; tránh commit file ảnh thử trong thư mục source.

## 3. Tạo dữ liệu và tài khoản local

Các lệnh sau chạy sau khi database đã migrate. Từ `server/`:

```powershell
# Tạo admin local. Nhập mật khẩu trong terminal; không truyền password trên dòng lệnh.
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --no-launch-profile --project server/server.csproj -- --create-admin admin@dxtechs.local --name "Admin Local"

# Tuỳ chọn: nạp danh mục/sản phẩm demo.
dotnet run --no-launch-profile --project server/server.csproj -- --seed-demo --dry-run
dotnet run --no-launch-profile --project server/server.csproj -- --seed-demo

# Tuỳ chọn: seed nội dung website; cần có admin trước.
dotnet run --no-launch-profile --project server/server.csproj -- --seed-content --dry-run
dotnet run --no-launch-profile --project server/server.csproj -- --seed-content

Remove-Item Env:ASPNETCORE_ENVIRONMENT
```

Các lệnh one-shot chạy DI/handler rồi thoát thay vì mở HTTP server. Seed có dry-run; seed không phải reset database và không ghi đè nội dung đã thay đổi. Người dùng editor đăng ký trước trên web rồi admin cấp role bằng `--set-role <email> editor`.

Không dùng `--import-keys` với license key thật khi làm onboarding. Nếu được giao tác vụ inventory, đọc [ADR-014](adr/014-license-key-encryption.md) và kiểm tra cách nhập an toàn trong [README server](../README.md#7-dữ-liệu-demo-và-thao-tác-one-shot).

## 4. Build và test

```powershell
dotnet build server/server.csproj
dotnet test tests/server.UnitTests/server.UnitTests.csproj
dotnet test tests/server.IntegrationTests/server.IntegrationTests.csproj
```

- Unit tests không cần PostgreSQL.
- Integration tests cần PostgreSQL thật. Mặc định dùng DB `appdb` local và tự áp migrations; có thể chỉ định `TEST_CONNECTION_STRING`.
- Không chạy integration tests trên database có dữ liệu cần giữ.
- Test migration/schema/authorization/API/transactions nằm dưới `tests/server.IntegrationTests`; test domain, validation, conversion, architecture nằm dưới `tests/server.UnitTests`.
- Nếu build báo restore/package lỗi, xác nhận .NET 8 SDK và quyền truy cập NuGet; chỉ restore lại sau lỗi restore thực tế hoặc khi dependency thay đổi.

Một số lệnh lựa chọn:

```powershell
dotnet test tests/server.UnitTests/server.UnitTests.csproj --filter FullyQualifiedName~Content
dotnet test tests/server.IntegrationTests/server.IntegrationTests.csproj --filter FullyQualifiedName~Orders
```

## 5. Đọc kiến trúc và codebase

Thứ tự đọc khuyến nghị:

1. [README server](../README.md): lệnh local, module map, route, deploy và migration.
2. [ADR index](adr/README.md): quyết định kiến trúc đã áp dụng; không xem tài liệu design/proposal là bằng chứng code đã triển khai.
3. [Luồng dữ liệu các module](server-data-flows.md): sequence flow và giao tiếp giữa module.
4. [Program.cs](../server/Program.cs): DI composition root, middleware, health checks và command one-shot.
5. [AppDbContext](../server/Infrastructure/Persistence/AppDbContext.cs): cách module map schema vào một context.
6. Một vertical slice: controller → handler → contract → domain → persistence → test.

### Quy tắc cần giữ

- Đặt nghiệp vụ trong `Features/` handler, không biến controller thành service.
- Module khác chỉ gọi interface/DTO ở `Contracts/`; không phụ thuộc entity hoặc handler nội bộ.
- Entity/configuration nội bộ để `internal` nếu không có lý do kiến trúc khác.
- Handler trả `Result<T>` cho lỗi nghiệp vụ; controller map bằng `ToActionResult`/`ToProblem`.
- API cần authentication theo mặc định. Chỉ controller/action public chủ đích mới dùng `[AllowAnonymous]`.
- Dùng `TimeProvider` thay vì gọi trực tiếp đồng hồ hệ thống trong nghiệp vụ cần kiểm thử thời gian.
- Ghi transaction/concurrency rõ ràng. Một DbContext chung cho phép gọi contract trong cùng transaction; không tạo context thứ hai tùy tiện.
- Tìm kiếm symbols và usages trước khi thay đổi interface dùng chung; cập nhật mọi consumer và test contract.
- Không ghi dữ liệu nhạy cảm vào log; không log key rõ, password, token, license, payment secret hoặc thông tin cá nhân không cần thiết.

## 6. Bản đồ module và test nên xem

| Module | Tìm hiểu trước | Test khởi điểm |
|---|---|---|
| Identity | `Modules/Identity/IdentityModule.cs`, `Auth/AuthSetup.cs`, `Api/AuthController.cs` | `tests/server.UnitTests/Identity`, `tests/server.IntegrationTests/Identity` |
| Catalog | `Modules/Catalog/CatalogModule.cs`, `Features/Products`, `Contracts/` | `tests/server.UnitTests/Catalog`, `tests/server.IntegrationTests/Catalog` |
| Inventory | `Modules/Inventory/InventoryModule.cs`, `Crypto/LicenseKeyProtector.cs`, `Features/KeyReservation.cs` | `tests/server.UnitTests/Phase3`, `tests/server.IntegrationTests/Phase3` |
| Sales | `Modules/Sales/SalesModule.cs`, `Features/Cart`, `Features/Orders` | `tests/server.UnitTests/Phase3`, `tests/server.IntegrationTests/Phase3` |
| Payments | `Modules/Payments/PaymentsModule.cs`, `Features/Sepay`, `Jobs/WebhookMaintenance.cs` | `tests/server.UnitTests/Phase3/SepayTests.cs`, `tests/server.IntegrationTests/Phase3/PaymentWebhookTests.cs` |
| Content | `Modules/Content/ContentModule.cs`, `Domain/ContentBlocks.cs`, `Api/` | `tests/server.UnitTests/Content`, `tests/server.IntegrationTests/Content` |
| Assistant | `Modules/Assistant/AssistantModule.cs`, `Features/Chat/ChatService.cs`, `Llm/AnthropicLlmClient.cs`, `Evaluation/EvalGrader.cs` | `tests/server.UnitTests/Assistant`, `tests/server.IntegrationTests/Assistant` |
| Audit | `Modules/Audit/AuditModule.cs`, `Contracts/IAdminAudit.cs`, `Features/` | `tests/server.UnitTests/Phase4/AuditTests.cs`, `tests/server.IntegrationTests/Phase4/AdminUsersAuditApiTests.cs` |

Mọi mapping đều được nạp trong cùng assembly qua `ApplyConfigurationsFromAssembly`. Schema và migrations tập trung ở `server/Infrastructure/Persistence/Migrations`; SQL review ở `docs/migrations`.

## 7. Thực hành thay đổi nhỏ

Ví dụ thêm validation cho endpoint hiện có:

1. Xác định request DTO và handler đang xử lý route (tìm route bằng `rg "\[Http" server/Modules -g "*.cs"`).
2. Thêm test cho input hợp lệ, sai biên và lỗi HTTP tương ứng.
3. Thêm validation tại handler/domain; không chỉ kiểm tra ở Vue/client.
4. Đảm bảo lỗi trả bằng `Error.Validation` với code và field errors có ý nghĩa.
5. Chạy test module liên quan, rồi build.

Ví dụ thêm cột/bảng:

1. Xác định owner module/schema, entity và `IEntityTypeConfiguration<T>`.
2. Tạo migration; kiểm tra SQL sinh ra và cập nhật `docs/migrations`.
3. Đảm bảo migration tương thích ngược với API đang phục vụ trong deploy rolling/restart.
4. Viết test schema/constraint; không sửa migration đã deploy.
5. Đọc [hướng dẫn migration](../README.md#8-migration-và-database) và [ADR-009](adr/009-database-roles.md) về quyền DB.

## 8. Tích hợp module: luồng tạo đơn

Đây là ví dụ điển hình về ranh giới module:

1. `QuoteCartHandler` nhận variant ID/số lượng; bỏ qua mọi giá client gửi.
2. `IVariantPricing` từ Catalog trả các gói đang bán và giá hiện tại.
3. `IStockQuery` từ Inventory báo còn đủ key ở mức giới hạn; quote chưa giữ hàng.
4. Khi tạo đơn, Sales mở transaction, advisory lock theo customer, kiểm idempotency và quote lại.
5. Sales ghi snapshot order/items/history rồi gọi `IKeyReservation` giữ key.
6. Nếu giữ thiếu key, rollback cả đơn và reservation; nếu đủ thì commit.
7. `IPaymentInstructions` từ Payments tạo nội dung chuyển khoản/VietQR.
8. Webhook hợp lệ được Payments ghi inbox, rồi gọi `IOrderPayments` để Sales cập nhật trạng thái và yêu cầu giao key.

Đọc sequence đầy đủ tại mục Sales/Payments trong [server-data-flows.md](server-data-flows.md), contract chính tại:
[IVariantPricing](../server/Modules/Catalog/Contracts/IVariantPricing.cs), [IKeyReservation](../server/Modules/Inventory/Contracts/IKeyReservation.cs), [IOrderPayments](../server/Modules/Sales/Contracts/IOrderPayments.cs).

## 9. Debug và lỗi thường gặp

| Triệu chứng | Kiểm tra |
|---|---|
| API không khởi động vì không có connection string | Chọn launch profile `http` hoặc đặt `ASPNETCORE_ENVIRONMENT=Development`; xác nhận PostgreSQL đang healthy. |
| Swagger không mở | Swagger chỉ bật trong Development; kiểm tra profile và cổng 5043. |
| `/api/health` 200 nhưng `/ready` lỗi | Process còn sống nhưng PostgreSQL/migration/connection chưa sẵn sàng; xem log API và container DB. |
| `401` | Thiếu/sai/expired access token; client gọi refresh qua cookie khi phù hợp. |
| `403` ở admin | Đăng nhập không đồng nghĩa role admin/editor; kiểm tra policy và account active. |
| Lỗi CORS trên trình duyệt | So khớp chính xác origin với `Cors:AllowedOrigins`; không dùng wildcard cùng credentials. |
| Bài đã đăng nhưng chưa xuất hiện | Public Content API cache tối đa 60 giây; xác nhận status/publishedAt và route web tương ứng. |
| Hết hàng dù quote báo còn | Quote không reservation; đơn khác có thể giữ key trước. Tạo đơn luôn kiểm lại trong transaction. |
| Webhook trả 404 | Secret SePay chưa được cấu hình; đây là trạng thái disabled có chủ ý. |
| Migration bị từ chối quyền | Local dùng cấu hình local; production migration chạy user `dxtechs_owner`, không dùng `dxtechs_app`. |

Xem lỗi đầy đủ dưới dạng ProblemDetails, log development và test case liên quan trước khi thay đổi. Không “sửa” lỗi bằng cách bỏ qua validation/authorization hoặc mở rộng quyền DB/API.

## 10. Cấu hình và dữ liệu an toàn

- Không dùng tài khoản, dữ liệu, secret hoặc license key production để debug local.
- Không commit `.env`, backup, file `keys.txt`, private GPG key hay file media có thông tin cá nhân.
- Production `AUTH_SIGNING_KEY`, license AES/HMAC keys và SePay secret phải được lưu trong secret store/VPS `.env` theo quy trình vận hành.
- Mất encryption key license có thể khiến key trong DB không giải mã được; khóa không nằm trong backup DB và phải được bảo vệ riêng.
- Backup/restore và thay đổi VPS chỉ theo [backup guide](../deploy/vps/backup/README.md) và [VPS guide](../deploy/vps/README.md), không thử trên production khi chưa được giao quyền.

## 11. Trước khi gửi PR

- Build thành công; test liên quan chạy được.
- Không có file secret, build output, log hoặc dữ liệu local trong diff.
- Các thay đổi API có authorization/validation và không lộ dữ liệu module khác.
- Migration có SQL review và tương thích ngược.
- Cập nhật README, data-flow, schema/ADR khi contract hoặc kiến trúc thay đổi.
- Ghi rõ những test đã chạy và giới hạn chưa kiểm thử trong PR.
