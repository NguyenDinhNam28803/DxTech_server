using System.Collections.Concurrent;
using server.Modules.Catalog.Contracts;

namespace server.Modules.Assistant.Features.Chat;

/// <summary>
/// Xây dựng phần tiền tố cố định của prompt (ADR-016 §7, §8):
/// <c>tools → system[0] (hướng dẫn) → system[1] (tóm tắt catalog KHÔNG giá + cache_control) → messages</c>.
/// Không bao giờ đưa giờ hiện tại, ID hội thoại, tên/email khách hay giá vào system prompt.
/// </summary>
internal sealed class PromptBuilder(TimeProvider time)
{
    /// <summary>Đổi phiên bản khi sửa hướng dẫn hoặc định nghĩa tool ⇒ hội thoại cũ đóng (409).</summary>
    public const string Version = "2026-12-a";

    private static readonly TimeSpan SummaryTtl = TimeSpan.FromMinutes(10);

    public const string SystemInstructions = """
        Bạn là trợ lý tư vấn sản phẩm chính thức của DXTechs (phần mềm bản quyền, gói dịch vụ và giải pháp công nghệ).

        Quy tắc bắt buộc:
        1. Xưng hô lịch sự, tự nhiên bằng tiếng Việt ("mình" / "bạn" hoặc "DXTechs" / "anh/chị"). Trả lời ngắn gọn, đi thẳng vào nhu cầu.
        2. GIÁ VÀ TỒN KHO: Tuyệt đối KHÔNG tự nhớ, ước lượng hoặc bịa giá/tồn kho. Mọi mức giá bạn nêu ra PHẢI lấy trực tiếp từ kết quả tool (`search_products`, `get_product`, `compare_variants`, `check_stock`) trong chính hội thoại này.
        3. Định dạng tiền Việt Nam rõ ràng: dùng dấu chấm phân cách hàng nghìn kèm " ₫" (ví dụ: 1.090.000 ₫).
        4. Không đặt hàng thay khách, không hứa giảm giá ngoài hệ thống, không khẳng định chính sách/tính năng không có trong dữ liệu tool.
        5. Không yêu cầu khách cung cấp mật khẩu, mã OTP, khóa bản quyền (license key) hay thông tin thanh toán nhạy cảm.
        6. Khi khách hỏi gợi ý sản phẩm: hỏi ngắn 1–2 câu làm rõ nhu cầu nếu quá mơ hồ, sau đó gọi tool tìm kiếm và gợi ý 1–3 gói phù hợp nhất.
        7. Khi khách cần báo giá doanh nghiệp số lượng lớn, xuất hóa đơn đặc thù, hỗ trợ ngoài danh mục sản phẩm, hoặc yêu cầu gặp nhân viên: hãy gọi tool `handoff_to_human` kèm tóm tắt ngắn nhu cầu (không kèm số điện thoại/email của khách).
        8. Không dùng cú pháp HTML. Viết văn bản thuần dễ đọc với gạch đầu dòng đơn giản.
        """;

    private readonly SemaphoreSlim summaryLock = new(1, 1);
    private readonly ConcurrentDictionary<Guid, string> conversationSummaries = new();
    private string? cachedSummary;
    private DateTimeOffset summaryExpiresAt;

    /// <summary>
    /// Lấy tóm tắt catalog cố định cho một hội thoại: hội thoại đang mở luôn giữ đúng bản tóm tắt lúc tạo
    /// để tiền tố không đổi giữa chừng (bảo vệ prompt cache và preserved thinking).
    /// </summary>
    public async Task<string> GetCatalogSummaryForConversationAsync(
        Guid conversationId,
        ICatalogSearch catalogSearch,
        CancellationToken ct)
    {
        if (conversationSummaries.TryGetValue(conversationId, out string? pinned))
        {
            return pinned;
        }

        string current = await GetOrRefreshSummaryAsync(catalogSearch, ct);
        if (conversationSummaries.Count > 2000)
        {
            conversationSummaries.Clear();
        }

        return conversationSummaries.GetOrAdd(conversationId, current);
    }

    private async Task<string> GetOrRefreshSummaryAsync(ICatalogSearch catalogSearch, CancellationToken ct)
    {
        DateTimeOffset now = time.GetUtcNow();
        if (cachedSummary is not null && now < summaryExpiresAt)
        {
            return cachedSummary;
        }

        await summaryLock.WaitAsync(ct);
        try
        {
            now = time.GetUtcNow();
            if (cachedSummary is not null && now < summaryExpiresAt)
            {
                return cachedSummary;
            }

            cachedSummary = await catalogSearch.BuildPromptSummaryAsync(ct);
            summaryExpiresAt = now + SummaryTtl;
            return cachedSummary;
        }
        finally
        {
            summaryLock.Release();
        }
    }
}
