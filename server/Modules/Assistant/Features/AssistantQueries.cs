using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Assistant.Domain;
using server.Shared.Results;

namespace server.Modules.Assistant.Features;

public sealed record AssistantStatusResponse(
    bool Enabled,
    bool RequiresLogin,
    string Notice);

public sealed record AssistantChatRequest(
    Guid? ConversationId,
    string Message);

public sealed record AssistantMessageItem(
    Guid Id,
    int Seq,
    string Role,
    string Text,
    DateTimeOffset CreatedAt,
    short? FeedbackRating);

public sealed record AssistantConversationResponse(
    Guid Id,
    string Status,
    int TurnCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastMessageAt,
    IReadOnlyList<AssistantMessageItem> Messages);

public sealed record AssistantFeedbackRequest(
    short Rating,
    string? Reason);

public sealed record AdminAssistantConversationItem(
    Guid Id,
    Guid UserId,
    string Model,
    string PromptVersion,
    string Status,
    int TurnCount,
    long CostMicroUsd,
    int DislikeCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastMessageAt);

public sealed record AdminAssistantToolCallItem(
    Guid Id,
    Guid MessageId,
    string Name,
    string InputJson,
    string? ResultSummaryJson,
    bool IsError,
    int DurationMs,
    DateTimeOffset CreatedAt);

public sealed record AdminAssistantConversationDetail(
    Guid Id,
    Guid UserId,
    string Model,
    string PromptVersion,
    string Status,
    int TurnCount,
    long CostMicroUsd,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastMessageAt,
    IReadOnlyList<AssistantMessageItem> Messages,
    IReadOnlyList<AdminAssistantToolCallItem> ToolCalls);

public sealed record AdminAssistantUsageDay(
    DateOnly Day,
    string Model,
    int Requests,
    int Conversations,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    long CostMicroUsd,
    int Refusals,
    int Errors);

public sealed record AdminAssistantUsageResponse(
    decimal DailyBudgetUsd,
    long DailyBudgetMicroUsd,
    IReadOnlyList<AdminAssistantUsageDay> Days);

/// <summary>Truy vấn lịch sử hội thoại, đánh giá 👍/👎 và thống kê quản trị cho module Assistant.</summary>
public sealed class AssistantQueries(
    AppDbContext db,
    IOptions<AssistantOptions> options,
    TimeProvider time)
{
    public async Task<Result<AssistantConversationResponse>> GetMyConversationAsync(
        Guid userId, Guid conversationId, CancellationToken ct)
    {
        Conversation? conv = await db.Set<Conversation>()
            .AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == conversationId && c.UserId == userId, ct);

        if (conv is null)
        {
            return Error.NotFound("assistant.conversation_not_found", "Không tìm thấy hội thoại.");
        }

        List<AssistantMessageItem> messages = await LoadDisplayMessagesAsync(conv.Id, ct);
        return new AssistantConversationResponse(
            conv.Id,
            SnakeCaseEnumConverter<ConversationStatus>.ToProvider(conv.Status),
            conv.TurnCount,
            conv.CreatedAt,
            conv.LastMessageAt,
            messages);
    }

    public async Task<Result> SubmitFeedbackAsync(
        Guid userId, Guid messageId, AssistantFeedbackRequest request, CancellationToken ct)
    {
        if (request.Rating is not (-1 or 1))
        {
            return Error.Validation("assistant.feedback_invalid", "Đánh giá chỉ nhận giá trị 1 (hữu ích) hoặc -1 (chưa hữu ích).");
        }

        string? reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        if (reason is { Length: > Feedback.ReasonMaxLength })
        {
            return Error.Validation("assistant.feedback_invalid", $"Lý do không được vượt quá {Feedback.ReasonMaxLength} ký tự.");
        }

        var target = await (
            from m in db.Set<Message>().AsNoTracking()
            join c in db.Set<Conversation>().AsNoTracking() on m.ConversationId equals c.Id
            where m.Id == messageId && c.UserId == userId && m.Role == MessageRole.Assistant && m.Kind == MessageKind.Model
            select new { m.Id, m.ConversationId })
            .SingleOrDefaultAsync(ct);

        if (target is null)
        {
            return Error.NotFound("assistant.message_not_found", "Không tìm thấy câu trả lời để đánh giá.");
        }

        DateTimeOffset now = time.GetUtcNow();
        Feedback? existing = await db.Set<Feedback>()
            .SingleOrDefaultAsync(f => f.MessageId == messageId, ct);

        if (existing is null)
        {
            db.Add(new Feedback(target.ConversationId, target.Id, request.Rating, reason, now));
        }
        else
        {
            existing.Rating = request.Rating;
            existing.Reason = reason;
            existing.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return Result.Success();
    }

    public async Task<IReadOnlyList<AdminAssistantConversationItem>> AdminListConversationsAsync(
        bool onlyDisliked, int limit, CancellationToken ct)
    {
        int take = Math.Clamp(limit, 1, 100);
        IQueryable<Conversation> query = db.Set<Conversation>().AsNoTracking();

        if (onlyDisliked)
        {
            query = query.Where(c => db.Set<Feedback>().Any(f => f.ConversationId == c.Id && f.Rating == -1));
        }

        var rows = await query
            .OrderByDescending(c => c.LastMessageAt)
            .Take(take)
            .Select(c => new
            {
                c.Id,
                c.UserId,
                c.Model,
                c.PromptVersion,
                c.Status,
                c.TurnCount,
                c.CostMicroUsd,
                c.CreatedAt,
                c.LastMessageAt,
                DislikeCount = db.Set<Feedback>().Count(f => f.ConversationId == c.Id && f.Rating == -1),
            })
            .ToListAsync(ct);

        return rows.Select(r => new AdminAssistantConversationItem(
            r.Id,
            r.UserId,
            r.Model,
            r.PromptVersion,
            SnakeCaseEnumConverter<ConversationStatus>.ToProvider(r.Status),
            r.TurnCount,
            r.CostMicroUsd,
            r.DislikeCount,
            r.CreatedAt,
            r.LastMessageAt)).ToList();
    }

    public async Task<Result<AdminAssistantConversationDetail>> AdminGetConversationAsync(
        Guid conversationId, CancellationToken ct)
    {
        Conversation? conv = await db.Set<Conversation>()
            .AsNoTracking()
            .SingleOrDefaultAsync(c => c.Id == conversationId, ct);

        if (conv is null)
        {
            return Error.NotFound("assistant.conversation_not_found", "Không tìm thấy hội thoại.");
        }

        List<AssistantMessageItem> messages = await LoadDisplayMessagesAsync(conv.Id, ct);
        List<AdminAssistantToolCallItem> toolCalls = await db.Set<ToolCall>()
            .AsNoTracking()
            .Where(t => t.ConversationId == conv.Id)
            .OrderBy(t => t.CreatedAt)
            .Select(t => new AdminAssistantToolCallItem(
                t.Id,
                t.MessageId,
                t.Name,
                t.Input,
                t.ResultSummary,
                t.IsError,
                t.DurationMs,
                t.CreatedAt))
            .ToListAsync(ct);

        return new AdminAssistantConversationDetail(
            conv.Id,
            conv.UserId,
            conv.Model,
            conv.PromptVersion,
            SnakeCaseEnumConverter<ConversationStatus>.ToProvider(conv.Status),
            conv.TurnCount,
            conv.CostMicroUsd,
            conv.CreatedAt,
            conv.LastMessageAt,
            messages,
            toolCalls);
    }

    public async Task<AdminAssistantUsageResponse> AdminGetUsageAsync(int days, CancellationToken ct)
    {
        int window = Math.Clamp(days, 1, 90);
        DateOnly todayVn = Chat.ChatService.GetVietnamDate(time.GetUtcNow());
        DateOnly since = todayVn.AddDays(-(window - 1));

        List<AdminAssistantUsageDay> items = await db.Set<UsageDaily>()
            .AsNoTracking()
            .Where(u => u.Day >= since)
            .OrderByDescending(u => u.Day).ThenBy(u => u.Model)
            .Select(u => new AdminAssistantUsageDay(
                u.Day,
                u.Model,
                u.Requests,
                u.Conversations,
                u.InputTokens,
                u.OutputTokens,
                u.CacheReadTokens,
                u.CacheWriteTokens,
                u.CostMicroUsd,
                u.Refusals,
                u.Errors))
            .ToListAsync(ct);

        AssistantOptions cfg = options.Value;
        return new AdminAssistantUsageResponse(
            cfg.DailyBudgetUsd,
            Llm.AssistantPricing.BudgetToMicroUsd(cfg.DailyBudgetUsd),
            items);
    }

    private async Task<List<AssistantMessageItem>> LoadDisplayMessagesAsync(Guid conversationId, CancellationToken ct)
    {
        var raw = await db.Set<Message>()
            .AsNoTracking()
            .Where(m => m.ConversationId == conversationId && m.Kind != MessageKind.ToolResults && m.DisplayText != null)
            .OrderBy(m => m.Seq)
            .Select(m => new
            {
                m.Id,
                m.Seq,
                m.Role,
                Text = m.DisplayText!,
                m.CreatedAt,
                Rating = db.Set<Feedback>().Where(f => f.MessageId == m.Id).Select(f => (short?)f.Rating).FirstOrDefault(),
            })
            .ToListAsync(ct);

        return raw.Select(m => new AssistantMessageItem(
            m.Id,
            m.Seq,
            m.Role == MessageRole.Assistant ? "assistant" : "user",
            m.Text,
            m.CreatedAt,
            m.Rating)).ToList();
    }
}
