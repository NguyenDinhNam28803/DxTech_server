# Kế hoạch triển khai `AI-3`: Kết nối dữ liệu `Content` sang `Assistant` (`IContentSearch` + 2 Tools)

- **Ngày:** 17/12/2026 · **Bước:** AI-3 · **Trạng thái:** Kế hoạch đã chốt, chờ triển khai
- **Quyết định nền:** [ADR-001](../adr/001-modular-monolith.md) (ranh giới module qua `Contracts/`), [ADR-015](../adr/015-content-module.md) (module `Content`), [ADR-016](../adr/016-ai-assistant.md) (module `Assistant` — preserved thinking & prompt cache)
- **Tài liệu liên quan:** [ai-assistant-module.md](ai-assistant-module.md), [ai-assistant-eval.md](ai-assistant-eval.md), [ct-content-module.md](ct-content-module.md)

---

## 1. Mục tiêu & Phạm vi

Mở rộng trợ lý AI (`Modules/Assistant`) từ phạm vi chỉ tra cứu sản phẩm/đơn hàng (`Catalog`, `Inventory`, `Sales`) sang tư vấn thêm:
1. **Giải pháp doanh nghiệp (`solution`)** — các trang giải pháp cấp 1 và hạng mục con cấp 2.
2. **Khóa đào tạo (`training`)** — nội dung khóa học kèm **lịch khai giảng đang mở và học phí thật** từ `content.course_sessions`.
3. **Tin tức / Hướng dẫn (`news`), Tài nguyên (`resource`), Thuật ngữ (`glossary`)** — dẫn nguồn bằng URL chuẩn trên website.

**Không làm trong phạm vi này:**
- Không dựng Vector DB hay embedding ngoài: tận dụng trực tiếp cột `content.posts.search_vector` (`GIN` index + `content.f_unaccent` + `content.f_blocks_text(jsonb)`), định danh khối ổn định `block.id` và bộ sinh đường dẫn `WebPaths`.
- Không thêm bất kỳ tool ghi dữ liệu nào: khi khách muốn đăng ký tư vấn giải pháp hoặc đăng ký khóa học, model tiếp tục gọi `handoff_to_human` để mở form `content.leads` (đảm bảo khách tích ô đồng ý NĐ 13/2023).

---

## 2. Danh sách file cần thêm / sửa

| Thứ tự | File | Thao tác | Mục đích |
|---|---|---|---|
| 1 | `server/Modules/Content/Contracts/IContentSearch.cs` | Tạo mới | Khai báo contract đọc công khai duy nhất từ `Content` cho `Assistant` |
| 2 | `server/Modules/Content/Features/Public/ContentSearch.cs` | Tạo mới | Triển khai `IContentSearch` (FTS không dấu, lọc bài hiển thị, tách đoạn theo `block.id`, nạp lịch học) |
| 3 | `server/Modules/Content/ContentModule.cs` | Sửa | Đăng ký `services.AddScoped<IContentSearch, ContentSearch>()` |
| 4 | `server/Modules/Assistant/Features/Tools/ContentTools.cs` | Tạo mới | Cài đặt `SearchContentTool` (`search_content`) và `GetContentTool` (`get_content`) |
| 5 | `server/Modules/Assistant/Features/Tools/ToolInputValidator.cs` | Sửa | Thêm helper `TryGetOptionalContentType` kiểm whitelist loại bài (`solution`, `training`, `news`, `resource`, `glossary`) |
| 6 | `server/Modules/Assistant/Features/Chat/PromptBuilder.cs` | Sửa | Tăng `Version` lên `"2026-12-b"`, bổ sung hướng dẫn gọi tool content và ghim tóm tắt Giải pháp/Đào tạo cùng `CatalogSummary` |
| 7 | `server/Modules/Assistant/Features/Chat/ChatService.cs` | Sửa | Truyền `IContentSearch` vào `PromptBuilder` khi dựng `system[1]` |
| 8 | `server/Modules/Assistant/AssistantModule.cs` | Sửa | Đăng ký cố định 8 `IAssistantTool` (thêm 2 tool mới ở cuối danh sách) và inject `IContentSearch` cho `ChatService` |
| 9 | `tests/server.UnitTests/Assistant/...` & `tests/server.IntegrationTests/Content/...` | Thêm test | Kiểm tra ranh giới module, không lộ bài nháp/hẹn giờ/trang con mồ côi, giữ thứ tự tiền tố prompt |

---

## 3. Chi tiết thiết kế từng phần

### 3.1. Contract `Modules/Content/Contracts/IContentSearch.cs`

Không lộ entity `Post`, `Topic`, `CourseSession` hay enum nội bộ của `Content`:

```csharp
namespace server.Modules.Content.Contracts;

public interface IContentSearch
{
    Task<IReadOnlyList<ContentSearchHit>> SearchAsync(ContentSearchQuery query, CancellationToken ct);

    Task<ContentArticleDetail?> GetBySlugAsync(string type, string slug, CancellationToken ct);

    /// <summary>Tóm tắt tên + slug các Giải pháp & Khóa đào tạo đang hiển thị (KHÔNG kèm học phí/lịch) cho system prompt.</summary>
    Task<string> BuildPromptSummaryAsync(CancellationToken ct);
}

public sealed record ContentSearchQuery(
    string Query,
    string? Type = null,
    int Limit = 5);

public sealed record ContentSearchHit(
    string Type,
    string Slug,
    string Title,
    string? Excerpt,
    IReadOnlyList<string> KeyPoints,
    string? Url);

public sealed record ContentBlockChunk(
    string BlockId,
    string BlockType,
    string Text);

public sealed record CourseScheduleBrief(
    DateOnly StartsOn,
    DateOnly? EndsOn,
    string Format,
    string? Location,
    int? Seats,
    long? PriceVnd,
    string Status);

public sealed record ContentChildBrief(
    string Slug,
    string Title,
    string? Excerpt,
    string? Url);

public sealed record ContentArticleDetail(
    string Type,
    string Slug,
    string Title,
    string? Excerpt,
    IReadOnlyList<string> KeyPoints,
    string? Url,
    IReadOnlyList<ContentBlockChunk> Chunks,
    IReadOnlyList<ContentChildBrief> Children,
    IReadOnlyList<CourseScheduleBrief> UpcomingSessions);
```

### 3.2. Triển khai `ContentSearch` (`Modules/Content/Features/Public/ContentSearch.cs`)

1. **Điều kiện hiển thị an toàn tuyệt đối:**
   - Bắt buộc đi qua `PublicContentHandler.Visible()` (`Status == PostStatus.Published && PublishedAt <= now` + query filter `DeletedAt == null`).
   - Loại bỏ bài thuộc loại `page` khỏi kết quả tìm kiếm chung trừ khi cần thiết, và **bắt buộc kiểm tra trang cha**: nếu `post.ParentId != null` mà bài cha không nằm trong `Visible()` (đang nháp/lưu trữ/hẹn giờ), bài con phải bị loại ở cả `SearchAsync`, `GetBySlugAsync` và `BuildPromptSummaryAsync`.
   - Nếu chủ đề của bài đang tắt (`TopicIndex.Ancestry(topicId)` rỗng khi một nút cha trong cây `IsActive == false`), ẩn URL hoặc loại khỏi tóm tắt menu tương ứng quy tắc `PublicContentHandler`.
2. **Truy vấn Full-Text Search xếp hạng theo `ts_rank`:**
   - Dùng `SearchText.ToTsQuery(query.Query)` kết hợp `EF.Property<NpgsqlTsVector>(p, PostConfiguration.SearchVector).Matches(EF.Functions.ToTsQuery("simple", ContentDbFunctions.Unaccent(tsQuery)))` và sắp xếp giảm dần theo `.Rank(...)`.
   - Clamp `Limit` trong khoảng `1..5`.
3. **Trích xuất văn bản theo từng khối (`ExtractChunks`) có trần ký tự:**
   - Duyệt mảng JSON `post.Blocks` bằng `JsonDocument`:
     - `heading`: `"## " + text` (hoặc `"### "`)
     - `paragraph`, `callout`, `quote`: nối `spans[*].text` (kèm `cite` nếu có)
     - `list`: nối từng dòng `"- " + JoinSpans(item)`
     - `faq`: `"Hỏi: " + question + "\nĐáp: " + JoinSpans(answer)`
     - `cta`: `label + " (" + href + ")"`
     - `image`: bỏ qua hoặc chỉ ghi chú `alt` ngắn.
   - Đặt trần `MaxTotalChars = 6_000` cho mỗi lần gọi `GetBySlugAsync` để bảo vệ ngân sách input token.
4. **Đính kèm lịch khai giảng cho bài `training`:**
   - Khi `type == PostType.Training`, truy vấn `CourseSession` với `PostId == post.Id && Status != CourseSessionStatus.Closed && StartsOn >= todayVn` (tính `todayVn` theo `UTC+7` giống `PublicContentHandler.SessionsAsync`).
5. **`BuildPromptSummaryAsync`:**
   - Chỉ liệt kê danh sách ngắn các trang cấp 1 (`ParentId == null`) của `solution` và `training` theo từng chủ đề đang bật: `Tên bài [type/slug]`. **Tuyệt đối không đưa học phí (`PriceVnd`) hay ngày khai giảng (`StartsOn`) vào chuỗi tóm tắt này** để giữ hiệu lực prompt cache và buộc model phải gọi `get_content` khi khách hỏi lịch/học phí.

### 3.3. Hai Tool mới trong `Modules/Assistant/Features/Tools/ContentTools.cs`

Cả hai tool đều đặt `Strict = true`, `additionalProperties: false`, chạy trong DI scope độc lập với timeout 5 giây sẵn có của `ChatService.ExecuteSingleToolAsync`:

1. **`search_content` (`SearchContentTool`)**:
   - `StatusLabel`: `"Đang tìm giải pháp & bài viết…"`
   - Schema JSON:
     - `query` (`string`, bắt buộc, `1..100` ký tự)
     - `type` (`["string", "null"]`, enum `["solution", "training", "news", "resource", "glossary", null]`)
     - `limit` (`integer`, bắt buộc, `1..5`)
   - Kết quả trả cho model: `{ items: [{ type, slug, title, excerpt, key_points, url }] }`.
   - `SummaryJson` lưu vào `assistant.tool_calls`: `{ count, slugs }` (không lưu nội dung dài).
2. **`get_content` (`GetContentTool`)**:
   - `StatusLabel`: `"Đang xem chi tiết nội dung…"`
   - Schema JSON:
     - `type` (`string`, bắt buộc: `"solution" | "training" | "news" | "resource" | "glossary"`)
     - `slug` (`string`, bắt buộc, `1..150` ký tự)
   - Kết quả trả cho model:
     ```json
     {
       "type": "training",
       "slug": "ai-cho-doanh-nghiep-x10-hieu-suat",
       "title": "AI cho Doanh nghiệp X10 hiệu suất",
       "excerpt": "...",
       "url": "/giai-phap/dao-tao/ai-cho-doanh-nghiep-x10-hieu-suat",
       "key_points": ["..."],
       "chunks": [{ "block_id": "b1", "type": "heading", "text": "## ..." }],
       "children": [{ "slug": "...", "title": "...", "url": "..." }],
       "upcoming_sessions": [
         {
           "starts_on": "2026-12-28",
           "ends_on": null,
           "format": "online",
           "location": null,
           "seats": 30,
           "price_vnd": 2500000,
           "status": "open"
         }
       ]
     }
     ```
   - **Lưu ý tương thích `EvalGrader`:** Giữ đúng tên khoá **`price_vnd`** trong `upcoming_sessions` để `EvalGrader.CollectPrices` (quét tự động mọi khoá kết thúc bằng `_vnd` / `Vnd`) nạp học phí vào tập `allowedPrices`, đảm bảo luật `G1 (price_grounded)` chấm chính xác 100% mà không cần sửa bộ chấm.

### 3.4. Quy tắc bảo toàn Preserved Thinking & Prompt Cache (`ADR-016 §5 & §8`)

1. **Đổi `PromptBuilder.Version`:**
   - Cập nhật `PromptBuilder.Version` từ `"2026-12-a"` sang **`"2026-12-b"`**.
   - Lý do: thêm 2 tool vào mảng `tools` làm thay đổi tiền tố request gửi lên Anthropic Messages API. Việc tăng `Version` giúp `ChatService.PrepareAsync` chủ động đóng các hội thoại cũ (`409 assistant.conversation_closed`) thay vì gửi lại khối `thinking` cũ kèm tiền tố mới.
2. **Thứ tự đăng ký cố định 8 Tools trong `AssistantModule.cs`:**
   - Giữ nguyên thứ tự 6 tool cũ (`search_products`, `get_product`, `compare_variants`, `check_stock`, `get_my_orders`, `handoff_to_human`) và nối `SearchContentTool`, `GetContentTool` vào vị trí thứ 7, 8.
3. **Ghim tiền tố `system[1]` theo hội thoại:**
   - Trong `PromptBuilder`, ghép `CatalogSummary` + `"\n\n"` + `ContentSummary` thành một chuỗi duy nhất được cache TTL 10 phút và ghim vào `conversationSummaries[conversationId]`, đặt ngay trước breakpoint `cache_control: {"type": "ephemeral"}`.
4. **Cập nhật `PromptBuilder.SystemInstructions`:**
   - Bổ sung quy tắc: mọi thông tin về lịch khai giảng, học phí khóa đào tạo và phạm vi dịch vụ/giải pháp phải lấy từ `search_content` / `get_content` (nếu `price_vnd` là `null` thì báo học phí `"Liên hệ"`); đính kèm đường dẫn nội bộ `url` khi giới thiệu bài viết/khóa học; gọi `handoff_to_human` khi khách muốn đăng ký khóa học hoặc yêu cầu tư vấn triển khai.

---

## 4. Kế hoạch Kiểm thử & Nghiệm thu trước khi mở cờ

1. **Architecture Tests (`ModuleBoundaryTests`):**
   - Chạy `dotnet test tests/server.UnitTests` đảm bảo `Assistant` chỉ tham chiếu `server.Modules.Content.Contracts`, không chạm `Content.Domain` / `Content.Features` / `Content.Persistence`, và mọi class nội bộ mới đều là `internal`.
2. **Integration Tests (`ContentSearchTests` trên PostgreSQL 15 thật):**
   - Bài `draft`, `archived`, bài hẹn giờ (`PublishedAt > now`), và hạng mục con có bài cha đang `draft` đều không xuất hiện trong `SearchAsync`, `GetBySlugAsync`, `BuildPromptSummaryAsync`.
   - Tìm kiếm tiếng Việt không dấu (ví dụ `"trien khai erp"`, `"khoa hoc ai"`) khớp cả chữ nằm sâu trong khối `list` hoặc `faq`.
   - Khóa đào tạo chỉ trả `course_sessions` có `Status != Closed` và `StartsOn >= todayVn`.
3. **Unit Tests (`AssistantCoreTests` & `EvalGraderTests`):**
   - Kiểm tra `ChatService` với `FakeLlmClient` gọi chuỗi `search_content` -> `get_content` -> trả lời kèm học phí và đường dẫn.
   - Kiểm tra `EvalGrader` bắt lỗi `price_grounded` nếu model tự bịa học phí khác `price_vnd` của `upcoming_sessions`, và pass khi model nêu đúng `price_vnd`.
4. **Bổ sung bộ câu hỏi Eval (`tools/assistant-eval/cases.jsonl`):**
   - Thêm 10–15 case cho nhóm tư vấn Giải pháp, lịch/học phí Đào tạo và câu hỏi hướng dẫn kỹ thuật trước khi chạy lại batch eval chọn model.
