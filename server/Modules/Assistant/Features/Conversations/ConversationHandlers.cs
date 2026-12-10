using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Modules.Assistant.Domain;
using server.Modules.Assistant.Features.Chat;
using server.Shared.Results;

namespace server.Modules.Assistant.Features.Conversations;

/// <summary>Một tin hiển thị lại cho khách. Không có nội dung thô (<c>content</c>: khối thinking, tool_use…) — chỉ chữ khách thấy.</summary>
/// <param name="Rating">Đánh giá của chính khách cho câu trả lời này (1 / -1); null nếu chưa đánh giá hoặc là tin của khách.</param>
public sealed record ConversationMessageView(Guid Id, string Role, string Text, DateTimeOffset CreatedAt, int? Rating);

/// <param name="CanContinue">false ⇒ web mở hội thoại mới (hết lượt, đổi phiên bản prompt, hoặc đã đóng).</param>
public sealed record ConversationView(
    Guid Id, string Status, int TurnCount, int MaxTurns, bool CanContinue, IReadOnlyList<ConversationMessageView> Messages);

/// <summary>
/// Lịch sử một hội thoại của chính khách. Thẻ sản phẩm KHÔNG được lưu (chỉ phát lúc chat, dựng từ kết quả tool) nên khi mở lại chỉ thấy chữ —
/// giá luôn nằm trên trang sản phẩm; làm khác thì phải lưu thẻ (migration) và đó là quyết định của AI-P.
/// </summary>
internal sealed class ConversationHistoryHandler(AppDbContext db, IOptions<AssistantOptions> options)
{
    public async Task<Result<ConversationView>> HandleAsync(Guid userId, Guid conversationId, CancellationToken ct)
    {
        Conversation? conversation = await db.Set<Conversation>().AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == conversationId && c.UserId == userId, ct);
        if (conversation is null)
        {
            return Error.NotFound("assistant.conversation_not_found", "Không tìm thấy cuộc trò chuyện này.");
        }

        // Tin hiển thị = tin khách gõ (kind text) + lượt model có chữ. Lượt tool_use thuần (không có chữ) và tool_results bị lược đi.
        var rows = await db.Set<Message>().AsNoTracking()
            .Where(m => m.ConversationId == conversationId && m.DisplayText != null && m.DisplayText != ""
                        && (m.Kind == MessageKind.Text || m.Kind == MessageKind.Model))
            .OrderBy(m => m.Seq)
            .Select(m => new { m.Id, m.Role, m.DisplayText, m.CreatedAt })
            .ToListAsync(ct);
        Dictionary<Guid, short> ratings = await db.Set<Feedback>().AsNoTracking()
            .Where(f => f.ConversationId == conversationId)
            .ToDictionaryAsync(f => f.MessageId, f => f.Rating, ct);

        AssistantOptions opt = options.Value;
        bool canContinue = conversation.Status == ConversationStatus.Open
            && conversation.PromptVersion == PromptBuilder.Version
            && conversation.TurnCount < opt.MaxTurnsPerConversation;
        return new ConversationView(
            conversation.Id,
            conversation.Status switch { ConversationStatus.Open => "open", ConversationStatus.Closed => "closed", _ => "handed_off" },
            conversation.TurnCount,
            opt.MaxTurnsPerConversation,
            canContinue,
            rows.Select(r => new ConversationMessageView(
                r.Id, r.Role == MessageRole.User ? "user" : "assistant", r.DisplayText!, r.CreatedAt,
                r.Role == MessageRole.Assistant && ratings.TryGetValue(r.Id, out short v) ? v : null)).ToList());
    }
}

public sealed record FeedbackRequest(int Rating, string? Reason);

/// <summary>👍/👎 cho một câu trả lời. Mỗi câu một đánh giá — gửi lại thì ghi đè (khách đổi ý), không tạo dòng mới.</summary>
internal sealed class FeedbackHandler(AppDbContext db, TimeProvider time)
{
    public async Task<Result> HandleAsync(Guid userId, Guid messageId, FeedbackRequest? request, CancellationToken ct)
    {
        if (request is null || request.Rating is not (1 or -1))
        {
            return Error.Validation("assistant.feedback_invalid", "Đánh giá phải là 1 (hữu ích) hoặc -1 (chưa tốt).");
        }

        string? reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        if (reason is { Length: > Feedback.ReasonMaxLength })
        {
            return Error.Validation("assistant.feedback_invalid", $"Lý do tối đa {Feedback.ReasonMaxLength} ký tự.");
        }

        // Chỉ đánh giá được lượt model của hội thoại CỦA MÌNH; id lạ hoặc của người khác đều "không tìm thấy" (không lộ sự tồn tại).
        Guid? conversationId = await (
            from m in db.Set<Message>().AsNoTracking()
            join c in db.Set<Conversation>().AsNoTracking() on m.ConversationId equals c.Id
            where m.Id == messageId && m.Kind == MessageKind.Model && c.UserId == userId
            select (Guid?)c.Id).SingleOrDefaultAsync(ct);
        if (conversationId is null)
        {
            return Error.NotFound("assistant.message_not_found", "Không tìm thấy câu trả lời này.");
        }

        DateTimeOffset now = time.GetUtcNow();
        for (int attempt = 0; ; attempt++)
        {
            Feedback? existing = await db.Set<Feedback>().SingleOrDefaultAsync(f => f.MessageId == messageId, ct);
            if (existing is null)
            {
                db.Add(new Feedback(conversationId.Value, messageId, (short)request.Rating, reason, now));
            }
            else
            {
                existing.Rating = (short)request.Rating;
                existing.Reason = reason;
                existing.UpdatedAt = now;
            }

            try
            {
                await db.SaveChangesAsync(ct);
                return Result.Success();
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                // Hai lần bấm gần như đồng thời cùng chèn dòng đầu tiên (UNIQUE message_id): bên thua đọc lại và ghi đè.
                db.ChangeTracker.Clear();
            }
        }
    }
}

public sealed record UsageDayView(
    DateOnly Day, string Model, int Requests, int Conversations, long InputTokens, long OutputTokens,
    long CacheReadTokens, long CacheWriteTokens, decimal CostUsd, int Refusals, int Errors);

public sealed record UsageView(
    decimal DailyBudgetUsd, decimal TodayCostUsd, bool Paused, decimal MonthToDateCostUsd, IReadOnlyList<UsageDayView> Days);

/// <summary>Chi phí ƯỚC TÍNH 30 ngày gần nhất so với trần ngày (admin). Số thật đối chiếu Console hằng tháng (ADR-016 §8).</summary>
internal sealed class UsageHandler(AppDbContext db, IOptions<AssistantOptions> options, TimeProvider time)
{
    public const int Days = 30;

    public async Task<UsageView> HandleAsync(CancellationToken ct)
    {
        DateOnly today = VietnamDay.Of(time.GetUtcNow());
        DateOnly from = today.AddDays(-(Days - 1));
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        // Đọc từ min(30 ngày trước, đầu tháng) để "lũy kế tháng" đủ cả ngày 31; danh sách ngày trả về vẫn chỉ 30 ngày.
        DateOnly readFrom = monthStart < from ? monthStart : from;
        var all = await db.Set<UsageDaily>().AsNoTracking()
            .Where(u => u.Day >= readFrom && u.Day <= today)
            .OrderByDescending(u => u.Day).ThenBy(u => u.Model)
            .ToListAsync(ct);
        var rows = all.Where(r => r.Day >= from).ToList();

        static decimal Usd(long micro) => micro / 1_000_000m;
        decimal budget = options.Value.DailyBudgetUsd;
        long todayMicro = rows.Where(r => r.Day == today).Sum(r => r.CostMicroUsd);
        long monthMicro = all.Where(r => r.Day >= monthStart).Sum(r => r.CostMicroUsd);
        return new UsageView(
            budget,
            Usd(todayMicro),
            Usd(todayMicro) >= budget,
            Usd(monthMicro),
            rows.Select(r => new UsageDayView(r.Day, r.Model, r.Requests, r.Conversations, r.InputTokens, r.OutputTokens,
                r.CacheReadTokens, r.CacheWriteTokens, Usd(r.CostMicroUsd), r.Refusals, r.Errors)).ToList());
    }
}
