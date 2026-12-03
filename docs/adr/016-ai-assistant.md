# ADR-016: Module Assistant — AI tư vấn sản phẩm chạy trong server, gọi Messages API qua `ILlmClient`

- **Trạng thái:** **Đã duyệt** (03/12/2026, Backend Lead — B22). Bốn điểm chốt khi duyệt: xem mục "Chốt khi duyệt" cuối ADR
- **Ngày:** 2026-12-03
- **Liên quan:** ADR-001 (modular monolith), ADR-002 (một DbContext), ADR-006 (id, thời gian), ADR-009 (role DB),
  ADR-011 (API ở subdomain riêng), ADR-012 (xác thực, role, policy), ADR-015 (Content — bảng `leads`);
  thiết kế chi tiết: `docs/design/ai-assistant-module.md`
- **Không chứa:** mã model cụ thể, giá chi tiết, API key. Mã model là **cấu hình** (`Assistant:Model`), giá nằm trong
  kế hoạch Phase 4 + AI (02/12) và phải kiểm tra lại trên trang giá chính thức trước khi chốt ngân sách (B10).

## Bối cảnh

Kế hoạch v1.0 mục 14 và kế hoạch 02/12 mục 3 đặt mục tiêu: một trợ lý trên web hỏi nhu cầu của khách, gợi ý 1–3 gói
**có giá thật**, so sánh gói, tra đơn của chính khách đã đăng nhập (AI-2) và chuyển sang người thật. Không báo giá ngoài
hệ thống, không hiện license key, không đặt hàng thay khách.

Từ khi viết v1.0, API của nhà cung cấp model đã đổi ở mấy điểm ảnh hưởng thẳng tới thiết kế (đối chiếu tài liệu API
hiện hành ngày 03/12/2026):

1. Model hạng Opus thế hệ hiện hành **không tắt được thinking**; hạng Sonnet không nhận `thinking: disabled` (phải dùng
   `between_tools`); mức `effort` mặc định khác nhau giữa các model.
2. Hạng Opus và Sonnet **không cho ép gọi tool** (`tool_choice` loại `any`/`tool` trả 400).
3. **Preserved thinking:** khối `thinking` gắn với model và với chính hội thoại đã sinh ra nó. Khi gửi lại lịch sử, phần
   tiền tố (tools → system → các lượt trước) phải giữ nguyên; sửa lịch sử, đổi system prompt hay thêm tool giữa chừng làm
   khối thinking cũ mất hiệu lực. Tài khoản tạo từ 31/08/2026 bị áp dụng mặc định.
4. Model có thể **từ chối** bằng `stop_reason: "refusal"` trong một response HTTP 200 (bộ phân loại an toàn). Hạng
   Opus/Sonnet có `fallbacks` phía server (beta); hạng Haiku **không** có.
5. Không còn "prefill" câu trả lời. Cache prompt tối thiểu 512 token trên các model mới.

## Quyết định

### 1. Vị trí: module `Assistant` trong server hiện có, schema PostgreSQL `assistant`

Theo ADR-001: thêm một module, không thêm dịch vụ. Module chỉ đọc dữ liệu module khác qua **Contracts** (như Sales đọc
Catalog). Test kiến trúc hiện có tiếp tục chặn việc chạm thẳng vào bảng `catalog.*`, `sales.*`.

Contracts cần dùng:

| Contract | Trạng thái | Dùng cho tool |
|---|---|---|
| `IVariantPricing` (Catalog) | có sẵn | `compare_variants`, giá cuối cùng |
| `IStockQuery` (Inventory) | có sẵn (đếm có trần `cap`) | `check_stock` |
| `ICatalogSearch` (Catalog) | **mới** — đọc, dùng lại truy vấn listing công khai + `catalog.f_unaccent` | `search_products`, `get_product` |
| `IOrderLookup` (Sales) | **mới**, AI-2 — chỉ nhận `userId` từ server | `get_my_orders` |
| *(không cần contract)* | AI-2 — tool chỉ phát sự kiện; khách tự điền form lead có sẵn của Content (họ tên + đồng ý NĐ 13) | `handoff_to_human` |

### 2. Gọi model: Messages API, vòng lặp tool do server mình điều khiển

| Phương án | Ưu | Nhược | Chọn |
|---|---|---|---|
| **Messages API + vòng lặp tool trong module** | Tool đọc DB qua Contracts, `userId` lấy từ JWT nên quyền nằm ở server mình; không cần sandbox; lịch sử lưu ở DB mình với thời hạn mình đặt (NĐ 13/2023) | Tự viết vòng lặp (~150–200 dòng) và tự lưu lịch sử đúng quy tắc preserved thinking | ✅ |
| Managed Agents | Không tự viết vòng lặp | Beta; tính thêm phí theo thời gian phiên; lịch sử phiên lưu ở nhà cung cấp tới khi xoá — khó trả lời pháp chế (B9); tool vẫn phải gọi ngược về API mình; sandbox thừa với bot tư vấn | ✗ |

### 3. Thư viện: SDK C# chính thức (`Anthropic` trên NuGet) đặt sau interface nội bộ `ILlmClient`

- SDK có streaming, tool use, kiểu lỗi (`AnthropicRateLimitException`, `Anthropic5xxException`), tự retry 429/5xx. Đây là
  **ngoại lệ duy nhất** với quy tắc "chỉ dùng gói Microsoft" — cần B10 duyệt.
- **Không** dùng `IChatClient` (Microsoft.Extensions.AI) làm interface chính: nó không có chỗ cho `cache_control`,
  `output_config.effort`, `strict` trên tool, `fallbacks`, và không giữ nguyên khối `thinking` — đúng những thứ quyết định
  chi phí, chất lượng và tính hợp lệ của lịch sử.
- `ILlmClient` nhỏ, chỉ chứa thứ dự án dùng (xem thiết kế §4). Test dùng `FakeLlmClient` theo kịch bản — không tốn tiền,
  chạy được trong CI.
- Nếu B10 không duyệt ngoại lệ: triển khai `ILlmClient` bằng `HttpClient` + `System.Text.Json` (+~3 ngày công: parser SSE,
  retry, kiểu dữ liệu). Interface giữ nguyên nên phần còn lại không đổi.

### 4. Model là cấu hình; chọn bằng eval

- `Assistant:Model`, `Assistant:Effort`, `Assistant:Thinking` đọc từ cấu hình; **không** viết cứng trong code.
- Mặc định khi bắt đầu: hạng Opus, `effort: low` (đặt rõ — không dựa vào mặc định của API). Chạy **cùng bộ eval AI-0b**
  cho Opus/Sonnet/Haiku ở `low` và `medium`; hạ xuống model rẻ hơn **chỉ khi** đạt ngưỡng ở kế hoạch 02/12 mục 3.4.
  Người quyết định: Backend Lead (**B21**).
- Cấu hình thinking theo hạng model (sai là 400 ngay):

| Hạng | `thinking` | Ghi chú |
|---|---|---|
| Opus | `adaptive` (không tắt được) | `effort` là cần gạt duy nhất |
| Sonnet | `adaptive` ở `low`, hoặc `between_tools` (effort ≤ `high`) | `disabled` → 400 |
| Haiku | `adaptive` ở `low` | không có `fallbacks` phía server |

- `max_tokens` tính cả thinking: bắt đầu 8.192, đo lại trong eval. Đọc khối nội dung theo `type`, không theo vị trí.

### 5. Lịch sử hội thoại: lưu nguyên khối nội dung, chỉ nối thêm (append-only)

Đây là hệ quả trực tiếp của preserved thinking, và là quyết định dễ làm sai nhất:

- Mỗi lượt của model lưu **nguyên mảng content blocks** (kể cả `thinking` có `signature`, `tool_use`) vào cột kiểu
  PostgreSQL **`json`** (giữ nguyên văn bản), **không** dùng `jsonb` (sắp lại khoá, bỏ khoảng trắng). Lượt gửi kèm
  `tool_result` cũng lưu nguyên.
- Lịch sử **chỉ nối thêm**: không sửa, không xoá, không rút gọn lượt cũ. DB ép bằng quyền: role ứng dụng không có
  `UPDATE`/`DELETE` trên `assistant.messages`, `assistant.tool_calls`.
- System prompt + bộ tool có **phiên bản** (`prompt_version`). Hội thoại ghim phiên bản lúc tạo; khi deploy phiên bản mới,
  hội thoại cũ **đóng** và khách bắt đầu hội thoại mới (không trộn tiền tố).
- **Khai báo đủ tool ngay từ lượt đầu**, kể cả 2 tool của AI-2 (trước khi AI-2 xong, tool trả `is_error: "Tính năng
  chưa mở"`). Thêm tool giữa hội thoại làm mất hiệu lực thinking cũ.
- Hội thoại giới hạn 30 lượt khách; quá thì mời mở hội thoại mới (không nén/tóm tắt lịch sử ở giai đoạn này).
- Ghi `model` thực tế của từng response: fallback sang model khác thì model đó chạy **không có** thinking của model gốc —
  cần biết khi đọc log và khi chấm eval.
- Kiểm chứng trong AI-1a: chạy bài tự kiểm 3 request của tài liệu preserved thinking với
  `prefix_mismatch_behavior` đặt rõ, trước khi viết phần còn lại.

### 6. Tool: `auto` + `strict: true` + kiểm tra lại ở server

- Vì không ép được tool: `tool_choice: auto`, mọi tool `strict: true`, system prompt nói rõ "giá chỉ lấy từ tool".
- Server **vẫn kiểm tra lại** từng tham số (độ dài, khoảng giá trị, số phần tử) — `strict` đảm bảo đúng schema, không đảm
  bảo đúng nghiệp vụ.
- Lỗi tool trả `tool_result` với `is_error: true` và câu ngắn để model tự xử lý; không ném lỗi ra ngoài vòng lặp.
- Tối đa **5 vòng** tool mỗi lượt khách; model gọi nhiều tool trong một vòng thì chạy song song (mỗi tool một scope DB).
- Tool **không bao giờ** nhận `userId`, email, mã đơn của người khác từ model: danh tính lấy từ JWT trong server.
- **Không có tool nào ghi dữ liệu.** `handoff_to_human` (AI-2) chỉ làm server phát sự kiện `handoff`; widget mở form
  liên hệ của module Content (`content.leads`, có ô đồng ý), khách tự nhập họ tên/SĐT. Thông tin liên hệ không đi qua model.

### 7. Từ chối và lỗi

- Kiểm tra `stop_reason` **trước** khi đọc nội dung. `refusal` → câu trả lời mặc định + nút "Gặp nhân viên".
- Hạng Opus/Sonnet: bật `fallbacks` phía server (dạng `"default"`, beta) ngay từ đầu. Hạng Haiku: không có, dùng câu
  mặc định. Loại `reasoning_extraction` không được thử lại trên model dự phòng — cũng dùng câu mặc định.
- 429/5xx: SDK tự retry; hết retry → sự kiện SSE `error` có `retryAfterSeconds` nếu có.
- `max_tokens` → lưu lượt, báo khách "câu trả lời bị cắt", ghi cảnh báo để chỉnh `max_tokens`.

### 8. Chi phí: cache tiền tố, trần chi phí ngày, rate limit

- Thứ tự tiền tố cố định: tools → system (hướng dẫn + tóm tắt catalog **không kèm giá**) → messages. Phần cố định không
  chứa giá trị đổi theo request (giờ, id, tên khách). Một breakpoint `cache_control` ở cuối system + cache tự động cho
  phần đuôi hội thoại.
- Ghi `cache_read_input_tokens` mỗi request; cảnh báo khi bằng 0 trên lượt thứ 2 trở đi của một hội thoại.
- Đổi `effort` ở cấp request làm hỏng cache → `effort` cố định theo cấu hình, không đổi theo lượt.
- **Trần chi phí ngày** (`Assistant:DailyBudgetUsd`): vượt trần → trợ lý trả "tạm ngưng" + nút gặp nhân viên tới hết ngày
  (giờ VN). Có thể vượt trần một chút (bằng số request đang chạy song song) — chấp nhận, đổi lại không cần khoá toàn cục.
- Rate limit: 10 tin/phút, 60 tin/giờ cho mỗi tài khoản (bắt buộc đăng nhập); tin nhắn ≤ 2.000 ký tự; mỗi hội
  thoại chỉ một request đang chạy (409 `assistant.busy`).
- Message Batches (giảm 50%) chỉ dùng cho eval.

### 9. Trả kết quả: SSE qua `POST /api/assistant/chat`

- `POST` (cần body + header `Authorization`) nên client dùng `fetch` + `ReadableStream`, không dùng `EventSource`.
- Sự kiện: `meta`, `status` ("Đang tìm sản phẩm…"), `delta` (chữ), `card` (thẻ sản phẩm do **server** dựng từ kết quả
  tool — giá trên thẻ là giá DB, không phải chữ model viết), `done`, `error`.
- Không hiện thinking cho khách. Chữ model viết giữa các lần gọi tool có thể nằm trong khối thinking (bị ẩn) → khoảng
  lặng đó được lấp bằng sự kiện `status`.
- Nginx: thêm `location = /api/assistant/chat` trong block API với `proxy_buffering off`, `gzip off`,
  `proxy_read_timeout 120s`; server gửi thêm `X-Accel-Buffering: no` và `Cache-Control: no-cache`. Áp bằng script kiểu
  `deploy/vps/ct3-nginx.py` (idempotent, có test).

### 10. Dữ liệu cá nhân (chờ B9)

- Prompt không chứa tên, email, số điện thoại, MST của khách. `get_my_orders` chỉ trả mã đơn, trạng thái, tên sản phẩm,
  ngày — không email, không key.
- **Không lưu IP** trong schema `assistant`: bắt buộc đăng nhập nên rate limit và truy vết theo tài khoản; bớt một loại dữ
  liệu cá nhân phải giải trình (nguyên tắc tối thiểu hoá dữ liệu, NĐ 13).
- Hội thoại (kèm messages, tool_calls, feedback) xoá sau **90 ngày** bằng job nền, như `RefreshTokenCleanup`.
  `usage_daily` là số tổng hợp, không có dữ liệu cá nhân — giữ lâu dài để đối chiếu hoá đơn.
- Log ứng dụng **không** ghi nội dung tin nhắn; chỉ id, model, số token, độ trễ, `stop_reason`, tên tool.
- Widget ghi rõ là trợ lý AI, nội dung được xử lý bởi nhà cung cấp ở nước ngoài, không nhập thông tin nhạy cảm (câu chữ
  do pháp chế duyệt).

### 11. Bật theo cờ

`Assistant:Enabled` (mặc định `false`) + `Assistant:AllowedRoles` (giai đoạn AI-P: `admin`, `editor`). Endpoint trả 404
khi tắt — web ẩn widget theo `GET /api/assistant/status`.

## Hệ quả

**Tốt**
- Quyền, dữ liệu và thời hạn lưu nằm trong server mình; pháp chế có câu trả lời rõ cho "lưu ở đâu, bao lâu".
- Giá khách thấy trên thẻ luôn là giá DB; eval chấm được "giá trong chữ khớp DB" bằng code.
- Đổi model / đổi SDK chỉ chạm `ILlmClient` và cấu hình.

**Phải trả**
- Một gói ngoài Microsoft (B10). Tự viết vòng lặp tool và tự giữ đúng quy tắc preserved thinking — sai là mất chất lượng
  âm thầm (không báo lỗi), nên phải có bài tự kiểm trong AI-1a và chỉ số `cache_read`.
- Cột `json` lớn dần (khối thinking có `signature`); 90 ngày + giới hạn 30 lượt giữ kích thước trong tầm kiểm soát.
- Hội thoại bị đóng khi deploy đổi prompt — chấp nhận ở quy mô hiện tại.

**Không làm ở giai đoạn này**
- Vector DB / RAG trên bài Content (nếu nhóm "không dấu/viết tắt" < 85% thì làm `search_keywords` trước).
- Nén/tóm tắt lịch sử dài, đổi model theo từng lượt, trợ lý cho admin, bản tin (Phase 6).

## Việc mở

| Mã | Việc | Ai |
|---|---|---|
| B9 | Pháp chế: chuyển dữ liệu ra nước ngoài, câu chữ thông báo/đồng ý | Công ty |
| B10 | Ngân sách AI/tháng + ngoại lệ gói SDK + hạn mức chi tiêu trên Console | Công ty |
| B21 | Chọn model sau eval AI-0b/AI-1a | Backend Lead |
| AI-1a | Bài tự kiểm preserved thinking (3 request) trước khi viết tiếp vòng lặp | Claude |

## Chốt khi duyệt (03/12/2026)

| # | Câu hỏi | Quyết định | Hệ quả thiết kế |
|---|---|---|---|
| 1 | Cho khách chưa đăng nhập dùng? | **Không — bắt buộc đăng nhập** | `conversations.user_id` NOT NULL; bỏ token chủ hội thoại ẩn danh và cột IP; rate limit theo tài khoản |
| 2 | Trần chi phí ngày ban đầu | **10 USD/ngày** (`Assistant:DailyBudgetUsd`), chỉnh khi có B10 | Vượt trần → "tạm ngưng" tới hết ngày giờ VN |
| 3 | Đổi prompt thì sao? | **Đóng hội thoại** (409 `assistant.conversation_closed`, web mở hội thoại mới) | Không giữ nhiều phiên bản prompt song song |
| 4 | Thêm contract đọc | **Đồng ý** `ICatalogSearch` (Catalog), `IOrderLookup` (Sales) | Không đổi bảng của Catalog/Sales; test kiến trúc giữ nguyên |
