# Thiết kế module `Assistant` — AI tư vấn sản phẩm

- **Ngày:** 03/12/2026 · **Bước:** AI-0a · **Trạng thái:** **đã duyệt** 03/12 (B22) — bắt buộc đăng nhập, trần 10 USD/ngày,
  đóng hội thoại khi đổi prompt, thêm `ICatalogSearch` + `IOrderLookup`
- **Quyết định nền:** `docs/adr/016-ai-assistant.md`. Tài liệu này là phần "làm thế nào"; lý do nằm ở ADR.
- **Phạm vi:** AI-0c (schema), AI-1a (vòng lặp + tool catalog), AI-1b (SSE + Nginx + widget), AI-2 (tra đơn, chuyển người
  thật). Bộ eval (AI-0b) có tài liệu riêng.

---

## 1. Bức tranh tổng thể

```
Widget (Vue, PR-C8)
  │ POST /api/assistant/chat  {conversationId?, message}   ← fetch + ReadableStream
  ▼
AssistantController ── kiểm tra: cờ bật, role, rate limit, độ dài, trần chi phí ngày
  │
ChatService ── 1. khoá hội thoại (busy_until)  2. lưu tin khách  3. dựng request từ lịch sử
  │
  ├─ ToolLoop (≤ 5 vòng) ──► ILlmClient.StreamAsync ──► Messages API (stream)
  │      │   delta chữ ─────────────────────────────► SSE `delta`
  │      │   bắt đầu tool_use ─────────────────────► SSE `status`
  │      └─ chạy tool song song ─► ToolRegistry ─► Contracts (Catalog / Inventory / Sales)
  │                                     └─ thẻ sản phẩm từ kết quả tool ──► SSE `card`
  │
  └─ lưu từng vòng (assistant + tool_result) trong 1 transaction · cộng usage_daily · SSE `done`
```

Cấu trúc thư mục, theo mẫu các module hiện có:

```
server/Modules/Assistant/
  AssistantModule.cs              đăng ký DI, cấu hình, job, endpoint
  Api/AssistantController.cs      chat (SSE), status, lịch sử, feedback
  Api/AdminAssistantController.cs (AI-P) danh sách hội thoại, usage
  Domain/                         Conversation, Message, ToolCall, Feedback, UsageDaily
  Features/Chat/                  ChatService, ToolLoop, PromptBuilder, SseWriter
  Features/Tools/                 IAssistantTool + 6 tool, ToolRegistry, ToolInputValidator
  Llm/                            ILlmClient, LlmRequest/LlmEvent, AnthropicLlmClient, Pricing
  Persistence/                    cấu hình EF, AssistantPrivileges (REVOKE), migration
  Jobs/AssistantRetention.cs      xoá hội thoại > 90 ngày, nhả khoá busy treo
tests/…/Assistant/                FakeLlmClient + test vòng lặp, quyền DB, kiến trúc
```

---

## 2. Schema `assistant` (AI-0c)

Quy ước như các schema khác: id `uuid` v7 do ứng dụng sinh (ADR-006), thời gian `timestamptz` UTC, tên snake_case.

### 2.1 `assistant.conversations`

| Cột | Kiểu | Ghi chú |
|---|---|---|
| `id` | uuid PK | |
| `user_id` | uuid NOT NULL, FK → `identity.users` **ON DELETE CASCADE** | chủ hội thoại (bắt buộc đăng nhập — không lưu IP, không có hội thoại ẩn danh). CASCADE vì hội thoại là dữ liệu cá nhân của chính tài khoản: xoá cứng tài khoản thì hội thoại đi theo |
| `prompt_version` | text NOT NULL | ghim phiên bản system prompt + bộ tool |
| `model` | text NOT NULL | model cấu hình lúc tạo |
| `status` | text NOT NULL | `open` · `closed` (hết lượt / đổi prompt) · `handed_off` |
| `turn_count` | int NOT NULL DEFAULT 0 | số lượt khách; trần 30 |
| `busy_until` | timestamptz NULL | khoá một request/hội thoại |
| `cost_micro_usd` | bigint NOT NULL DEFAULT 0 | cộng dồn, để xem hội thoại đắt |
| `created_at`, `last_message_at` | timestamptz | |

Index: `(user_id, last_message_at DESC)`,
`(last_message_at)` cho job xoá.

### 2.2 `assistant.messages` — chỉ thêm

| Cột | Kiểu | Ghi chú |
|---|---|---|
| `id` | uuid PK | |
| `conversation_id` | uuid FK → conversations ON DELETE CASCADE | |
| `seq` | int NOT NULL | thứ tự trong hội thoại; UNIQUE (`conversation_id`, `seq`) |
| `role` | text NOT NULL | `user` · `assistant` |
| `kind` | text NOT NULL | `text` (tin khách) · `model` (lượt model) · `tool_results` (lượt gửi kết quả tool) |
| `content` | **json** NOT NULL | mảng content blocks nguyên văn — nguồn duy nhất để dựng lại request |
| `display_text` | text NULL | chữ hiển thị (tin khách, hoặc nối các khối `text` của model) — cho lịch sử/admin, ≤ 8.000 ký tự |
| `model` | text NULL | model **thực tế** trả lời (có thể là model fallback) |
| `stop_reason` | text NULL | `end_turn` · `tool_use` · `max_tokens` · `refusal` … |
| `input_tokens`, `output_tokens`, `cache_read_tokens`, `cache_write_tokens` | int NULL | từ `usage` |
| `first_token_ms`, `duration_ms` | int NULL | |
| `created_at` | timestamptz | |

**Vì sao `json` chứ không `jsonb`:** `jsonb` lưu dạng nhị phân, sắp lại khoá và bỏ khoảng trắng; `json` giữ nguyên văn
bản. Lịch sử gửi lại phải giữ đúng nội dung các khối model đã trả (preserved thinking), nên lưu nguyên văn là lựa chọn an
toàn. Đổi lại: không index/truy vấn được bên trong `content` — không cần, vì truy vấn dùng các cột riêng.

### 2.3 `assistant.tool_calls` — chỉ thêm

`id`, `conversation_id` (FK CASCADE), `message_id` (FK → lượt model chứa `tool_use`), `tool_use_id` text, `name` text,
`input` jsonb, `result_summary` jsonb (đã rút gọn, không chứa dữ liệu cá nhân), `is_error` bool, `duration_ms` int,
`created_at`. Bảng này để **phân tích và chấm eval** (tool nào hay lỗi, model có gọi tool trước khi nêu giá không); nguồn
dựng request vẫn là `messages.content`.

### 2.4 `assistant.feedback`

`id`, `conversation_id` (FK CASCADE), `message_id` (FK), `rating` smallint CHECK (−1, 1), `reason` text NULL (≤ 500),
`created_at`. UNIQUE (`message_id`): mỗi câu trả lời một đánh giá; đổi ý = `ON CONFLICT DO UPDATE` (bảng này **được**
UPDATE).

### 2.5 `assistant.usage_daily`

PK (`day` date theo giờ VN, `model` text). Cột: `requests`, `conversations`, `input_tokens`, `output_tokens`,
`cache_read_tokens`, `cache_write_tokens` (bigint), `cost_micro_usd` bigint, `refusals`, `errors` int. Cập nhật bằng
`INSERT … ON CONFLICT (day, model) DO UPDATE SET x = x + EXCLUDED.x` — một câu lệnh, không cần khoá.
`cost_micro_usd` tính trong code từ bảng giá cấu hình (`Assistant:Pricing:{model}`) — **ước tính**; số thật đối chiếu
với Console hàng tháng.

### 2.6 Quyền (theo mẫu `AuditPrivileges`, `ContentPrivileges`)

```sql
REVOKE UPDATE, DELETE, TRUNCATE ON assistant.messages, assistant.tool_calls FROM dxtechs_app;
REVOKE TRUNCATE ON assistant.conversations, assistant.feedback, assistant.usage_daily FROM dxtechs_app;
-- conversations: cần UPDATE (busy_until, status, turn_count…) và DELETE (job 90 ngày).
```

Job xoá chỉ `DELETE FROM assistant.conversations WHERE last_message_at < now() - interval '90 days'`; các bảng con đi
theo `ON DELETE CASCADE`. Trigger khoá ngoại của PostgreSQL chạy với quyền **chủ bảng**, nên role ứng dụng không cần
`DELETE` trên `messages`. **Phải kiểm chứng bằng test quyền trong CI (AI-0c)**: (1) `DELETE FROM assistant.messages` bằng
`dxtechs_app` → lỗi quyền; (2) xoá conversation → messages biến mất.

---

### 2.7 Đã làm ở AI-0c (03/12/2026)

- Migration `Assistant_Initial` + `AssistantPrivileges` + `deploy/postgres/roles.sql` mục **5e** (giống hệt, test so sánh).
- Job `AssistantRetention` (mỗi ngày, lô 500, `Assistant:RetentionDays` = 90).
- Đã kiểm chứng trên PostgreSQL thật (script `.github/scripts/test-db-roles.sh`, chạy trong CI): `dxtechs_app` không
  UPDATE/DELETE được `messages`/`tool_calls`, không DELETE được `feedback`/`usage_daily`; xoá `conversations` vẫn kéo theo
  cả ba bảng con dù app không có quyền DELETE ở đó — cả sau migration lẫn sau khi chạy lại roles.sql. Thử phá: bỏ mục 5e
  ⇒ 6 kiểm tra đỏ.
- Integration test: `content` đọc lại đúng từng byte (thứ tự khoá, khoảng trắng, `\u2014`); CHECK cặp role/kind, mảng
  JSON, `seq` trùng; job xoá đúng hội thoại quá hạn, giữ hội thoại còn hạn và `usage_daily`.
- **Việc mở cho AI-1a:** khi Identity ẩn danh hoá tài khoản (trạng thái `disabled` — "đã xoá dữ liệu"), tài khoản không bị
  xoá cứng nên CASCADE không chạy. Cần xoá hội thoại của tài khoản đó: thêm vào job `AssistantRetention` một bước đọc danh
  sách tài khoản `disabled` qua contract của Identity (không đọc thẳng `identity.users`).

## 3. API

| Method | Đường dẫn | Quyền | Mô tả |
|---|---|---|---|
| GET | `/api/assistant/status` | công khai | `{enabled, requiresLogin, notice}` — web quyết định hiện widget |
| POST | `/api/assistant/chat` | theo cờ | body `{conversationId?, message}` → `text/event-stream` |
| GET | `/api/assistant/conversations/{id}` | chủ hội thoại | lịch sử hiển thị (`display_text` + thẻ), không trả `content` thô |
| POST | `/api/assistant/messages/{id}/feedback` | chủ hội thoại | `{rating: 1 \| -1, reason?}` |
| GET | `/api/admin/assistant/conversations` | `admin` | (AI-P) danh sách, lọc 👎, xem từng hội thoại |
| GET | `/api/admin/assistant/usage` | `admin` | `usage_daily` 30 ngày, so với trần |

Lỗi trước khi mở stream trả JSON như các module khác (ProblemDetails + `code`):

| HTTP | `code` | Khi nào |
|---|---|---|
| 404 | — | cờ tắt hoặc role không được phép (giấu tính năng) |
| 400 | `assistant.message_invalid` | rỗng / > 2.000 ký tự |
| 404 | `assistant.conversation_not_found` | không phải chủ, hoặc đã xoá |
| 409 | `assistant.conversation_closed` | hết 30 lượt hoặc đổi `prompt_version` → web mở hội thoại mới |
| 409 | `assistant.busy` | hội thoại đang có request chạy |
| 429 | `rate_limited` | kèm `Retry-After` (đã expose qua CORS từ PR-C6) |
| 503 | `assistant.paused` | vượt trần chi phí ngày |

---

## 4. `ILlmClient`

```csharp
internal interface ILlmClient
{
    IAsyncEnumerable<LlmEvent> StreamAsync(LlmRequest request, CancellationToken ct);
}

internal sealed record LlmRequest(
    string Model,
    string SystemPrompt,                   // phần cố định, gắn cache_control
    IReadOnlyList<LlmTool> Tools,          // name, description, JSON schema, strict = true
    IReadOnlyList<StoredTurn> History,     // role + content json nguyên văn từ assistant.messages
    string Effort,                         // "low" | "medium" … — đặt rõ
    LlmThinking Thinking,                  // Adaptive | BetweenTools (Sonnet)
    int MaxTokens,
    bool UseServerFallback);               // false với hạng Haiku

internal abstract record LlmEvent;
internal sealed record TextDelta(string Text) : LlmEvent;
internal sealed record ToolUseStarted(string ToolUseId, string Name) : LlmEvent;
internal sealed record TurnCompleted(
    string RawContentJson,                 // mảng content blocks nguyên văn → lưu thẳng vào messages.content
    string StopReason, string Model, LlmUsage Usage, int FirstTokenMs) : LlmEvent;
```

- `AnthropicLlmClient` dùng `client.Messages.CreateStreaming(...)`, đọc sự kiện bằng `TryPickContentBlockStart` /
  `TryPickContentBlockDelta` / `TryPickStop`; gom message cuối và tuần tự hoá **nguyên văn** các khối.
- Điểm rủi ro cần spike đầu AI-1a: SDK C# không cho dùng thẳng khối response làm khối request, nên phải tự chuyển. Cách
  an toàn nhất là giữ JSON gốc của từng khối và gửi lại đúng như vậy. Kiểm bằng bài tự kiểm 3 request (preserved thinking)
  với `prefix_mismatch_behavior` đặt rõ, trên đúng model cấu hình.
- `FakeLlmClient` trong test: nhận kịch bản (danh sách lượt: chữ, tool_use, stop_reason) và ghi lại các request nhận được
  — test khẳng định lịch sử gửi đi **là tiền tố** của lịch sử lần trước (append-only), không tốn tiền.

---

## 5. Vòng lặp tool

```
ChatAsync(conversation, userMessage, sse, ct):
  claim busy_until (UPDATE … WHERE busy_until IS NULL OR busy_until < now() RETURNING) — không được → 409 assistant.busy
  INSERT message(user, text)                       -- tin khách lưu trước: lỗi về sau vẫn còn dấu vết
  history ← SELECT content FROM messages ORDER BY seq
  for round in 1..5:
      events ← llm.StreamAsync(request(history), ct)
      relay TextDelta → sse.delta ; ToolUseStarted → sse.status(nhãn tiếng Việt của tool)
      turn ← TurnCompleted
      switch turn.StopReason:
        "refusal"    → lưu lượt; sse.delta(câu mặc định); sse.handoffSuggested; break
        "max_tokens" → lưu lượt; sse.notice("Câu trả lời bị cắt"); log cảnh báo; break
        "tool_use"   → results ← chạy song song các tool_use (mỗi tool một scope DI + timeout 5 giây)
                       BEGIN; INSERT message(assistant, model, turn.content); INSERT message(user, tool_results);
                              INSERT tool_calls…; COMMIT
                       sse.card cho mỗi sản phẩm trong kết quả; history += 2 lượt; continue
        default      → lưu lượt; break
  nếu hết 5 vòng mà model vẫn muốn gọi tool: KHÔNG lưu lượt tool_use dở (lịch sử phải hợp lệ),
      sse.delta("Mình chưa tìm được câu trả lời chắc chắn…") + gợi ý gặp nhân viên
  cộng usage_daily, conversations.cost/turn_count; nhả busy_until; sse.done
```

Các quy tắc đi kèm:

- **Khách đóng tab giữa chừng** (`ct` bị huỷ): huỷ luôn request tới model (đỡ tiền), **không** lưu lượt đang dở. Lượt đã
  `COMMIT` ở vòng trước vẫn hợp lệ vì luôn lưu theo cặp `tool_use` + `tool_result`. Tin khách đã lưu mà chưa có trả lời là
  hợp lệ: lượt sau là hai tin `user` liên tiếp, API ghép lại.
- **Tool lỗi** → `tool_result` có `is_error: true`, nội dung một câu tiếng Việt ("Không tìm thấy sản phẩm có slug này").
  Ngoại lệ không lường trước được log kèm `tool_use_id`, model chỉ nhận "Lỗi hệ thống khi tra cứu".
- **`busy_until`** = now + 2 phút; job dọn nhả khoá treo nếu process chết giữa chừng.
- **Thời gian tối đa** một request: 90 giây (dưới `proxy_read_timeout` 120 giây của Nginx).

---

## 6. Tool

Mô tả tool viết tiếng Anh ngắn gọn (model đọc), tham số có giới hạn rõ. Tất cả `strict: true`. Server kiểm tra lại mọi
giới hạn bằng `ToolInputValidator` trước khi chạy.

| Tool | Tham số | Trả về (rút gọn) | Nguồn |
|---|---|---|---|
| `search_products` | `query` (1–100 ký tự), `category_slug?`, `max_price_vnd?` (≥ 0), `platform?` (enum), `limit` (1–5) | `[{slug, name, brand, short_description, price_from_vnd, in_stock}]` | `ICatalogSearch` (mới) |
| `get_product` | `slug` | sản phẩm + `variants[{variant_id, name, term_months, seats, license_type, price_vnd, compare_at_price_vnd, in_stock}]` | `ICatalogSearch` + `IStockQuery` |
| `compare_variants` | `variant_ids` (2–4 uuid) | các gói đặt cạnh nhau: giá, thời hạn, số người dùng, giá/tháng (server tính) | `IVariantPricing` + `ICatalogSearch` |
| `check_stock` | `variant_ids` (1–5) | `{variant_id: "in_stock" \| "low" \| "out_of_stock"}` | `IStockQuery` (`cap` = 5, không lộ số thật) |
| `get_my_orders` (AI-2) | `limit` (1–5) | `[{order_code, status, created_at, items[{product_name, variant_name}]}]`  | `IOrderLookup` (mới), `userId` từ JWT |
| `handoff_to_human` (AI-2) | `summary` (≤ 500 ký tự, nhu cầu khách do model tóm tắt) | `{ok: true}` | không ghi DB — server phát SSE `handoff` |

Lưu ý:

- **Cả 6 tool khai báo từ lượt đầu của mọi hội thoại** (ADR-016 §5). ~~Trước khi AI-2 xong, hai tool cuối trả `is_error: "Tính năng chưa mở"`~~
  **AI-2 đã xong (10/12/2026, §17).** Định nghĩa tool đổi ⇒ tăng `prompt_version`.
- `in_stock` chỉ có nghĩa với gói giao `license_key`; gói `account`/`manual` luôn `in_stock = true` (khớp logic báo giá).
- Giá trả về là **số nguyên VND**. Model được dặn viết giá theo dạng `1.090.000 ₫`; eval so mọi số tiền trong chữ với
  giá đã xuất hiện trong kết quả tool của hội thoại.
- `handoff_to_human`: widget mở form liên hệ có sẵn của Content (`LeadKind.Consultation`, có ô đồng ý NĐ 13), điền sẵn ô
  lời nhắn bằng `summary`; khách tự nhập họ tên/SĐT. Thông tin liên hệ **không** đi qua model. Hội thoại chuyển
  `handed_off`.

Contract mới cần thêm (đọc, không đổi bảng):

```csharp
// Catalog/Contracts/ICatalogSearch.cs — dùng lại truy vấn listing công khai (search_vector + f_unaccent), chỉ hàng đang bán
Task<IReadOnlyList<ProductHit>> SearchAsync(CatalogSearchQuery q, CancellationToken ct);
Task<ProductDetail?> GetBySlugAsync(string slug, CancellationToken ct);
Task<string> BuildPromptSummaryAsync(CancellationToken ct);   // danh mục + tên sản phẩm, KHÔNG giá — cho system prompt

// Sales/Contracts/IOrderLookup.cs (AI-2)
Task<IReadOnlyList<OrderBrief>> RecentForUserAsync(Guid userId, int limit, CancellationToken ct);
```

---

## 7. Prompt và cache

Thứ tự tiền tố cố định: **tools → system → messages**.

```
system[0]  Hướng dẫn (vai trò, phạm vi làm/không làm, "giá chỉ lấy từ tool", cách xưng hô, định dạng giá,
           khi nào gọi handoff_to_human, chữ nằm ngoài dữ liệu tool = không khẳng định)
system[1]  Tóm tắt catalog (BuildPromptSummaryAsync) — KHÔNG giá, KHÔNG tồn kho      ← cache_control (breakpoint)
messages   … lịch sử …                                                                ← cache tự động phần đuôi
```

- **Không** đưa vào system: giờ hiện tại, id hội thoại, tên/email khách, số tiền, tồn kho.
- Tóm tắt catalog chỉ đổi khi thêm/bớt/đổi tên sản phẩm; sinh lại tối đa mỗi 10 phút. Mỗi lần đổi là một lần ghi cache
  (×1,25 giá input) — chấp nhận được. Đổi tóm tắt **không** đổi `prompt_version`: hội thoại đang mở dùng tiếp bản tóm tắt
  lúc tạo (lưu theo `prompt_version` + hash tóm tắt trong bộ nhớ đệm), để tiền tố của hội thoại không đổi giữa chừng.
- TTL cache 5 phút (mặc định). Nếu log cho thấy khoảng cách giữa các lượt thường > 5 phút mà `cache_read` = 0, cân nhắc
  `ttl: 1h` (ghi đắt hơn ×2 so với ×1,25) — quyết định bằng số liệu AI-P.
- `effort` cố định theo cấu hình — đổi `effort` ở cấp request làm hỏng cache.
- Phiên bản prompt lưu trong code (`PromptBuilder.Version = "2026-12-a"`), thay đổi qua PR như code thường.

---

## 8. Giao thức SSE

Header: `Content-Type: text/event-stream; charset=utf-8`, `Cache-Control: no-cache`, `X-Accel-Buffering: no`.
Ghi bằng `Response.WriteAsync` + `FlushAsync` sau mỗi sự kiện; gửi dòng chú thích `: ping` mỗi 15 giây khi đang chờ tool.

| `event` | `data` (JSON) | Ghi chú |
|---|---|---|
| `meta` | `{conversationId, messageId}` | sự kiện đầu tiên |
| `status` | `{text: "Đang tìm sản phẩm…"}` | khi model bắt đầu gọi tool; lấp khoảng lặng của thinking |
| `delta` | `{text}` | chữ trả lời, nối dần |
| `card` | `{slug, name, variantName?, priceVnd, compareAtPriceVnd?, inStock, url}` | do server dựng từ kết quả tool |
| `handoff` | `{summary}` | AI-2: widget mở form liên hệ |
| `notice` | `{code, text}` | `assistant.truncated`, `assistant.refused` |
| `done` | `{messageId, stopReason}` | kết thúc bình thường |
| `error` | `{code, message, retryAfterSeconds?}` | lỗi sau khi stream đã mở (429/5xx từ model, timeout) |

Client (PR-C8): `fetch` + `res.body.getReader()` + `TextDecoder`, tách theo dòng trống; `AbortController` khi đóng
widget/rời trang. Chữ hiển thị dạng văn bản thuần + xuống dòng; link chỉ dựng từ `card.url` (đường dẫn nội bộ
`/san-pham/{slug}`) — không render HTML/markdown từ model.

---

## 9. Nginx (block `api.` — ADR-011)

```nginx
location = /api/assistant/chat {
    proxy_pass http://api_upstream;      # cùng upstream với location /api/
    proxy_http_version 1.1;
    proxy_set_header Connection "";
    proxy_buffering off;                 # không gom response — chữ phải tới khách ngay
    proxy_cache off;
    gzip off;                            # gzip cũng gom dữ liệu trước khi nén
    proxy_read_timeout 120s;             # > 90 giây trần phía server
    # các proxy_set_header Host / X-Forwarded-* giữ như location /api/
}
```

Áp bằng `deploy/vps/ai1b-nginx.py` (mẫu `ct3-nginx.py`: idempotent, dừng nếu cấu hình khác dự kiến, `nginx -t` trước
reload) + `deploy/vps/tests/test-ai1b-nginx.sh`. Header `X-Accel-Buffering: no` từ server là lớp bảo vệ thứ hai nếu
location bị thiếu.

---

## 10. Cấu hình

```jsonc
"Assistant": {
  "Enabled": false,
  "AllowedRoles": ["admin", "editor"],     // AI-P; rỗng = mọi tài khoản đã đăng nhập
                                           // bắt buộc đăng nhập (B22) — không có cấu hình mở cho khách ẩn danh
  "Model": "",                             // đặt trong .env trên VPS, chọn sau eval (B21)
  "Effort": "low",
  "Thinking": "adaptive",                  // "between_tools" chỉ hợp lệ với hạng Sonnet
  "MaxTokens": 8192,
  "UseServerFallback": true,               // false nếu model hạng Haiku
  "MaxToolRounds": 5,
  "MaxTurnsPerConversation": 30,
  "MaxMessageChars": 2000,
  "DailyBudgetUsd": 10,                    // chốt 03/12 (B22); chỉnh khi có B10
  "RetentionDays": 90,
  "Pricing": { "<model>": { "InputPerMTok": 0, "OutputPerMTok": 0, "CacheReadPerMTok": 0, "CacheWritePerMTok": 0 } }
}
```

Bí mật (`.env` trên VPS, không vào repo): `ANTHROPIC_API_KEY`. Khi khởi động: `Enabled = true`
mà thiếu key/model/giá → **không** khởi động được (fail fast, giống cấu hình thanh toán).

---

## 11. Quan sát và cảnh báo

Mỗi request một dòng log có cấu trúc (không nội dung tin nhắn): `conversationId`, `model` thực tế, `rounds`, tên tool,
`input/output/cache_read/cache_write` tokens, `first_token_ms`, `duration_ms`, `stop_reason`, `cost_micro_usd`.

| Cảnh báo | Ngưỡng | Ý nghĩa |
|---|---|---|
| `cache_read = 0` ở lượt ≥ 2 | > 20% request trong 1 giờ | tiền tố bị đổi — chi phí ×~10 |
| Chi phí ngày | ≥ 80% trần | sắp tạm ngưng |
| `refusal` | > 2% request/ngày | xem lại prompt hoặc nhóm câu hỏi |
| Model trả lời ≠ model cấu hình | bất kỳ | đang chạy fallback |
| `first_token_ms` p95 | > 3.000 | vượt ngưỡng mục 3.4 |

---

## 12. Kiểm thử

| Mức | Nội dung | Bước |
|---|---|---|
| Quyền DB | `dxtechs_app` không UPDATE/DELETE được `messages`/`tool_calls`; xoá conversation kéo theo con | AI-0c |
| Kiến trúc | `Assistant` chỉ tham chiếu `*.Contracts` của module khác | AI-0c |
| Đơn vị | `ToolInputValidator` (biên), tính chi phí, định dạng giá, parser SSE phía client | AI-1a/1b |
| Vòng lặp (FakeLlmClient) | append-only (request sau có tiền tố = request trước); trần 5 vòng không để lại `tool_use` mồ côi; `refusal`/`max_tokens`; huỷ giữa chừng không lưu lượt dở; tool lỗi → `is_error`; 409 busy | AI-1a |
| Tích hợp | chat end-to-end với FakeLlmClient qua HTTP thật, đọc SSE; rate limit; trần chi phí | AI-1b |
| Preserved thinking | bài tự kiểm 3 request trên model thật (tốn vài cent, cần đồng ý chi) | AI-1a |
| Eval | bộ 100 câu, 3 model × 2 mức effort, chấm bằng code + người | AI-0b, AI-1a |
| Production | chữ đầu tiên p95 < 3 giây qua Nginx; SSE không bị gom | AI-1b |

---

## 13. Ánh xạ vào các bước

| Bước | Phần của tài liệu này |
|---|---|
| AI-0c | §2 schema + quyền, job xoá (§1), test quyền/kiến trúc (§12) |
| AI-1a | §4 `ILlmClient`, §5 vòng lặp, §6 bốn tool catalog + `ICatalogSearch`, §7 prompt, §10 cấu hình, §11 log |
| AI-1b | §3 API, §8 SSE, §9 Nginx, widget PR-C8 |
| AI-2 | `get_my_orders` + `IOrderLookup`, `handoff_to_human` + form lead |
| AI-P | API admin (§3), cảnh báo (§11), gom 👎 vào eval v2 |

## 14. Đã chốt khi duyệt (03/12/2026, B22)

1. **Bắt buộc đăng nhập** mới dùng được trợ lý — cả giai đoạn thử nội bộ lẫn khi mở cho khách. Đơn giản hoá: bỏ token chủ
   hội thoại ẩn danh, bỏ cột IP, rate limit và trần lượt theo tài khoản. Widget hiện nút "Đăng nhập để hỏi trợ lý" khi
   chưa đăng nhập (`GET /api/assistant/status` trả `requiresLogin: true`).
2. **Trần chi phí 10 USD/ngày**, chỉnh lại khi công ty chốt ngân sách tháng (B10).
3. **Đóng hội thoại khi đổi prompt** (`prompt_version` khác) — web nhận 409 `assistant.conversation_closed` và mở hội thoại mới.
4. **Thêm contract đọc** `ICatalogSearch` (Catalog, AI-1a) và `IOrderLookup` (Sales, AI-2).

## 15. Đã làm ở AI-1a — phần chạy ngoại tuyến (09/12/2026)

Phạm vi: mọi thứ KHÔNG cần khoá API. Chạy hoàn toàn bằng model giả (`FakeLlmClient`) nên không tốn tiền và chạy được trong CI.
Chưa làm (chờ B10: khoá API + trần chi 150 USD cho eval + ngoại lệ dùng SDK): client gọi model thật, bài tự kiểm preserved
thinking trên model thật, chạy eval, endpoint SSE (AI-1b).

**Đã có**

- `ILlmClient` + `LlmRequest/LlmEvent` (§4); `UnconfiguredLlmClient` là mặc định — gọi sẽ trả `assistant.llm_error`, không sập.
  Client thật sẽ thay thế nó trong DI (`TryAddSingleton`).
- `ChatService` (§5): khoá một-request-mỗi-hội-thoại bằng `UPDATE` có điều kiện (hạn 2 phút); lưu tin khách trước; ≤ 5 vòng;
  các tool chạy song song; cặp `tool_use` + `tool_result` + `tool_calls` lưu trong MỘT `SaveChanges`; lượt cụt có `tool_use`
  và lượt vòng thứ 5 KHÔNG lưu (không bao giờ có `tool_use` mồ côi); `refusal`/`max_tokens` có xử lý riêng; huỷ giữa chừng bỏ
  lượt dở nhưng vẫn ghi chi phí và nhả khoá; chi phí cộng vào `conversations` và `usage_daily` (upsert `ON CONFLICT`).
- Bốn tool catalog + hai tool khai báo sẵn (`get_my_orders`, `handoff_to_human` trả "chưa mở") (§6). Một định nghĩa
  (`ToolDefinition`) sinh ra cả schema gửi model lẫn bộ kiểm tra ở server, nên hai bên không thể lệch. Số/độ dài/enum được
  kiểm lại ở server (không tin `strict`); lỗi trả cho model bằng tiếng Việt qua `tool_result` có `is_error`.
- `ICatalogSearch` (Catalog): tìm kiếm, chi tiết sản phẩm, tra gói theo id, tóm tắt cho prompt — dùng đúng `ProductListing.Listed`
  của trang sản phẩm. Giá "theo tháng" do server tính (`CompareVariantsTool`), model không tự chia.
- Trần chi phí ngày (`DailyBudget`, giờ VN) → 503 `assistant.paused` kèm `Retry-After`; `ChatRateLimiter` (10/phút, 60/giờ,
  theo tài khoản; sẽ được endpoint AI-1b gọi); `AssistantOptionsValidator` (bật mà thiếu model/bảng giá thì không khởi động).

**Khác với thiết kế gốc**

1. Tra gói theo id (cho `compare_variants`, `check_stock`) nằm trong `ICatalogSearch.GetVariantsAsync` chứ không phải
   `IVariantPricing`, vì cần thêm thời hạn, số người dùng, tồn kho; vẫn dùng cùng điều kiện "đang bán" với `IVariantPricing`.
2. Thêm `ErrorType.ServiceUnavailable` (503 + `Retry-After`) cho `assistant.paused`.
3. Schema tool KHÔNG chứa `minLength/maximum/…` (tập con an toàn cho `strict`): ràng buộc ghi trong mô tả và ép lại ở server.
   **Giả định cần xác nhận bằng spike với model thật:** `strict` chấp nhận `format: "uuid"` trong `items`; nếu bị từ chối thì
   bỏ `format`, giữ kiểm tra uuid ở server (đổi định nghĩa ⇒ tăng `PromptBuilder.Version`).

**Hạn chế đã biết**

- Bản tóm tắt catalog ghim cho hội thoại đang mở nằm trong bộ nhớ tiến trình (`CatalogSummaryCache`). Khởi động lại làm hội
  thoại đang mở nhận bản hiện hành — tốn một lần miss cache và có thể mất khối thinking cũ, không sai dữ liệu vì giá lấy từ tool.
  Muốn chặt hơn: lưu hash tóm tắt vào `conversations` (cần migration) — để AI-P quyết theo số liệu.
- `ChatRateLimiter` ở trong bộ nhớ, một process (đúng với VPS hiện tại).
- ~~Còn mở từ §2.7~~ **Đã xong 10/12:** `AssistantRetention` có bước hai — duyệt `user_id` đang có hội thoại theo lô (keyset, 500) và hỏi Identity qua contract mới `IDisabledAccounts.FilterDisabledAsync` (không đọc thẳng `identity.users`); hội thoại của tài khoản `disabled` bị xoá ngay lần chạy kế tiếp (tối đa ~24 giờ), kèm messages/tool_calls/feedback qua CASCADE. Tài khoản `locked` **không** bị xoá (admin khoá chưa phải yêu cầu xoá dữ liệu). Chi phí: một lượt quét `DISTINCT user_id` mỗi ngày; khi hội thoại vượt ~1 triệu thì thêm chỉ mục `(user_id)` riêng — hiện đã có `(user_id, last_message_at)` dùng được cho quét có thứ tự. Test: `Retention_deletes_conversations_of_disabled_accounts_only_and_pages_through_owners` (lô = 2, 5 chủ bị xoá + active/locked giữ nguyên; thử phá bỏ bước ⇒ đỏ).
- Cần câu hỏi/tìm kiếm: từ khoá được AND với nhau và khớp tiền tố; câu dài có thể không ra kết quả — mô tả tool dặn model dùng 1–3
  từ khoá; bộ eval AI-1a sẽ đo tỉ lệ rơi vào trường hợp này.

**Kiểm thử (đều dùng model giả)**

| Loại | Nội dung | Số test |
|---|---|---|
| Đơn vị | schema chặt + biên của từng tham số; tool với catalog giả (giá theo tháng, trạng thái kho, thẻ sản phẩm); `ToolExecutor` (tool lạ, tham số sai, ngoại lệ không lộ chi tiết, quá hạn, huỷ); giá; ngày giờ VN; rate limit; cache tóm tắt; dựng/đọc content blocks; prompt; cấu hình | 75 |
| Tích hợp (PostgreSQL thật) | `ChatService`: lượt cơ bản, upsert `usage_daily`, lịch sử append-only nguyên văn từng byte, cặp tool lưu cùng lúc + thẻ gửi một lần, tool song song, `is_error`, trần 5 vòng, lượt cụt, `refusal`, `max_tokens`, lỗi model (429/5xx/400), huỷ giữa chừng, 409 busy (đồng thời thật) và khoá hết hạn, quyền sở hữu, giới hạn độ dài/lượt, đóng khi đổi `prompt_version`, trần ngày, DI | 25 |
| Tích hợp | `ICatalogSearch`: tìm (không dấu, hoa/thường), lọc, giới hạn, ẩn sản phẩm/danh mục, chi tiết, tra gói theo id, tóm tắt không giá | 11 |

Đã thử phá: bỏ kiểm tra lượt cụt và kiểm tra trần vòng ⇒ hai test đỏ đúng chỗ.

## 16. Đã làm ở AI-1b — phần HTTP (10/12/2026)

Vẫn chạy hoàn toàn bằng model giả; chưa có client model thật nên `Assistant:Enabled=true` trên production vẫn cho ra sự kiện `error`
`assistant.llm_error` — **không bật cờ trước B10**.

| Endpoint | Hành vi đã làm | Khác thiết kế §3 |
|---|---|---|
| `GET /api/assistant/status` | Luôn 200. Có token ⇒ `enabled` theo vai trò của người đó; không token ⇒ `true` chỉ khi mọi vai trò đều được dùng. `notice` nêu rõ lưu 90 ngày (`RetentionDays`) | Tự xác thực trong action thay vì `[Authorize]` để khách ẩn danh nhận câu trả lời "không hiện" thay vì 401. **Chữ trong `notice` là tạm — chờ B9 (văn bản đồng ý)** |
| `POST /api/assistant/chat` | SSE theo §8; lỗi trước `meta` là ProblemDetails (400/404/409/429/503), lỗi sau đó là sự kiện `error` (HTTP vẫn 200); `: ping` mỗi `Assistant:SsePingSeconds` (15 s); huỷ kết nối ⇒ ChatService bỏ lượt dở và nhả khoá | Giới hạn tốc độ lấy từ `ChatRateLimiter` (trong bộ nhớ); 429 mã `rate_limited` kèm `Retry-After`. Tin sai độ dài vẫn tốn một lượt trong hạn mức (không đáng kể) |
| `GET /api/assistant/conversations/{id}` | Chủ hội thoại; chỉ chữ (tin khách + lượt model có chữ), kèm `canContinue` và đánh giá 👍/👎 đã gửi | **Thẻ sản phẩm không có trong lịch sử** (chỉ phát lúc chat; giá luôn nằm trên trang sản phẩm). Muốn có thì phải lưu thẻ — migration, để AI-P quyết |
| `POST /api/assistant/messages/{id}/feedback` | `rating` ±1, `reason` ≤ 500 (cắt khoảng trắng); chỉ lượt model của hội thoại của mình, còn lại 404 `assistant.message_not_found`; gửi lại thì ghi đè (một dòng/câu, xử lý cả đua hai lần bấm đầu tiên) | — |
| `GET /api/admin/assistant/usage` | Admin: chi phí ƯỚC TÍNH 30 ngày theo ngày × model, hôm nay so với `DailyBudgetUsd`, lũy kế tháng | Chưa làm danh sách/xem nội dung hội thoại (xem dưới) |

**Cổng vai trò (`Assistant:AllowedRoles`, mặc định `["admin","editor"]`, rỗng = mọi tài khoản đã đăng nhập).** Mọi endpoint trên (trừ `status`)
trả **404** cho vai trò không được phép — như thể tính năng không tồn tại. Một lớp duy nhất (`AssistantAccess`) quyết định cho cả `status` và các endpoint
còn lại nên widget và server không thể lệch nhau. Chấp nhận: claim `role` có thể cũ tới 15 phút (tuổi thọ access token); tài khoản bị khoá/hạ quyền vẫn
chặn được bởi giới hạn tốc độ và trần ngày. Tên vai trò sai chính tả (`Admin`, `superuser`) ⇒ **không khởi động** (kiểm khi cấu hình, không để lộ thành "ai cũng bị 404").

**Quyết định kỹ thuật**
- Controller `public` nhưng dịch vụ bên dưới `internal` (không để lộ kiểu nội bộ ra ngoài module) ⇒ lấy dịch vụ từ `RequestServices` trong thân action. Đổi lại: không thấy phụ thuộc ở hàm tạo; test HTTP bù lại.
- `SseChatSink` ghi header lười (chỉ ở `meta`) và mọi lần ghi đi qua một `SemaphoreSlim` vì tác vụ `ping` chạy song song với vòng chat. JSON không escape `\uXXXX` cho tiếng Việt, vẫn một dòng/sự kiện.
- Nginx: `deploy/vps/ai1b-nginx.py|.sh` thêm `location = /api/assistant/chat` vào block `api.dxtechs.com`, **sao chép** phần proxy từ `location /api/` hiện có (không đoán cấu hình production) rồi đặt lại `proxy_buffering off; gzip off; proxy_read_timeout 120s`. Idempotent, từ chối cấu hình lạ, `nginx -t` + tự khôi phục; test `test-ai1b-nginx.sh` chạy trong CI (có `nginx -t` thật). **Chạy `ai1b-nginx.sh` trên VPS trước khi bật cờ.**

**Chưa làm ở bước này (vì sao)**
- Admin xem danh sách/nội dung hội thoại, lọc 👎: là đọc tin nhắn riêng của khách ⇒ cần quyết định quyền riêng tư (ghi nhật ký mỗi lần admin xem; văn bản đồng ý — B9) trước khi viết code.
- Widget phía web (PR-C8) và cảnh báo vận hành (§11).

**Kiểm thử:** 12 test tích hợp HTTP (`AssistantApiTests`) + 7 test đơn vị; đã thử phá cổng vai trò, kiểm tra chủ của feedback và `ping` ⇒ test đỏ đúng chỗ.

## 17. Đã làm ở AI-2 (10/12/2026)

Hai tool cuối đã chạy thật (vẫn với model giả cho tới B10).

**`get_my_orders`** — qua contract mới `Sales.Contracts.IOrderLookup.RecentForUserAsync(userId, limit)` (chỉ đọc; `OrderLookup` ở Sales, dùng chung `AppDbContext`).
- `userId` lấy từ `ToolContext` (JWT), schema không có tham số user (test đối chiếu). Test HTTP đầu-cuối: hai khách mỗi người một đơn, model gọi tool ⇒ kết quả gửi lại model chỉ có mã đơn của người đang chat.
- Trả: `order_code`, `status`, `created_at` (giờ Việt Nam, `dd/MM/yyyy HH:mm` — model không đổi múi giờ), `items[{product_name, variant_name, quantity}]`. **Không** số tiền, SKU, key, thông tin thanh toán.
- `tool_calls.result_summary` chỉ lưu số lượng và các trạng thái — không mã đơn, không tên sản phẩm. (Nhưng `messages.content` của lượt `tool_results` vẫn chứa kết quả đầy đủ, hết hạn theo `RetentionDays` như mọi tin nhắn.)
- Mô tả tool nay giải thích 5 trạng thái và dặn chuyển nhân viên khi có sự cố đơn ⇒ **`PromptBuilder.Version` = `2026-12-b`** (cùng lúc sửa `Instructions`: cách dùng `get_my_orders` và `handoff_to_human`). Chưa có hội thoại thật nên việc đóng hội thoại cũ không ảnh hưởng ai.

**`handoff_to_human`** — không ghi DB, không nhận thông tin liên hệ.
- Phát SSE `handoff {summary}` *trước* câu trả lời cuối; hội thoại chuyển `handed_off` ⇒ tin tiếp theo vào hội thoại đó nhận 409 `assistant.conversation_closed` (khách mở hội thoại mới nếu còn muốn hỏi).
- Bản tóm tắt gửi ra widget được **che email và dãy ≥ 8 chữ số** (SĐT, CCCD, thẻ) bằng regex. Lý do: tóm tắt do model viết từ lời khách, sẽ được điền vào ô lời nhắn và gửi cho nhân viên; lớp thứ nhất là mô tả tool ("không dữ liệu cá nhân"), regex là lớp thứ hai. Chấp nhận: số tiền có dấu chấm ("5.000.000") không bị che vì chỉ 7 chữ số; số rất dài dính liền (≥ 8 chữ số) sẽ bị che dù không phải SĐT. Đầu vào thô của model vẫn nằm trong `tool_calls.input` (hết hạn theo `RetentionDays`).
- Kết quả tool dặn model: form đã hiện, không xin số điện thoại/email, không hứa thời gian phản hồi (cửa hàng chưa cam kết SLA).

**Còn lại cho widget (PR-C8):** nhận `handoff` ⇒ mở form liên hệ có sẵn (`LeadKind.Consultation`, ô đồng ý NĐ 13), điền sẵn ô lời nhắn bằng `summary`.

**Kiểm thử:** 7 test đơn vị mới (tool + che dữ liệu), 2 test HTTP đầu-cuối; thử phá (bỏ lọc `UserId`, bỏ che dữ liệu) ⇒ test đỏ đúng chỗ. Sửa kèm: test `Check_stock_maps_counts…` dò chuỗi "999" trong JSON chứa GUID ngẫu nhiên ⇒ trượt ~4 % số lần chạy; đổi sang kiểm "không có giá trị số nào".
