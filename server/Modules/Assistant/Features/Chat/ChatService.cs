using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Modules.Assistant.Domain;
using server.Modules.Assistant.Features.Tools;
using server.Modules.Assistant.Llm;
using server.Modules.Catalog.Contracts;
using server.Shared.Results;

namespace server.Modules.Assistant.Features.Chat;

/// <summary>Kênh đẩy sự kiện ra client (SSE ở HTTP controller, hoặc ghi lại trong test).</summary>
internal interface IChatStreamSink
{
    Task OnMetaAsync(Guid conversationId, Guid userMessageId, CancellationToken ct);
    Task OnStatusAsync(string text, CancellationToken ct);
    Task OnDeltaAsync(string text, CancellationToken ct);
    Task OnCardAsync(AssistantProductCard card, CancellationToken ct);
    Task OnHandoffAsync(string summary, CancellationToken ct);
    Task OnNoticeAsync(string code, string text, CancellationToken ct);
    Task OnDoneAsync(Guid? assistantMessageId, string stopReason, CancellationToken ct);
    Task OnErrorAsync(string code, string message, int? retryAfterSeconds, CancellationToken ct);
}

internal sealed record PreparedChatSession(
    Guid ConversationId,
    Guid UserId,
    string UserMessage,
    string ConfiguredModel,
    bool IsNewConversation,
    int ExistingTurnCount);

/// <summary>
/// Điều phối một lượt chat với trợ lý AI (ADR-016, thiết kế mục 5):
/// 1. <see cref="PrepareAsync"/> kiểm tra điều kiện trước khi mở stream (cờ bật, độ dài, trần chi phí ngày,
///    quyền sở hữu, phiên bản prompt, trần lượt, giành khóa <c>busy_until</c>).
/// 2. <see cref="ExecuteStreamAsync"/> chạy vòng lặp tool ≤ 5 vòng, lưu lịch sử append-only và cộng <c>usage_daily</c>.
/// </summary>
public sealed class ChatService
{
    private readonly AppDbContext db;
    private readonly IServiceScopeFactory scopes;
    private readonly ILlmClient llm;
    private readonly ToolRegistry tools;
    private readonly PromptBuilder promptBuilder;
    private readonly ICatalogSearch catalogSearch;
    private readonly IOptions<AssistantOptions> options;
    private readonly TimeProvider time;
    private readonly ILogger<ChatService> logger;

    internal ChatService(
        AppDbContext db,
        IServiceScopeFactory scopes,
        ILlmClient llm,
        ToolRegistry tools,
        PromptBuilder promptBuilder,
        ICatalogSearch catalogSearch,
        IOptions<AssistantOptions> options,
        TimeProvider time,
        ILogger<ChatService> logger)
    {
        this.db = db;
        this.scopes = scopes;
        this.llm = llm;
        this.tools = tools;
        this.promptBuilder = promptBuilder;
        this.catalogSearch = catalogSearch;
        this.options = options;
        this.time = time;
        this.logger = logger;
    }
    private static readonly TimeSpan BusyLockDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    private const string RefusalFallbackText =
        "Mình chưa thể hỗ trợ yêu cầu này trực tiếp. Bạn có thể bấm nút \"Gặp nhân viên\" để đội ngũ DXTechs hỗ trợ chi tiết hơn nhé.";

    private const string MaxRoundsFallbackText =
        "Mình đã tra cứu nhiều bước nhưng chưa chốt được câu trả lời chắc chắn. Bạn có thể mô tả cụ thể hơn hoặc bấm \"Gặp nhân viên\" để được tư vấn trực tiếp nhé.";

    private const string TruncatedNoticeText =
        "Câu trả lời hơi dài nên đã bị cắt bớt. Bạn có thể hỏi tiếp phần còn thiếu nhé.";

    public static DateOnly GetVietnamDate(DateTimeOffset utcNow)
        => DateOnly.FromDateTime(utcNow.ToOffset(VietnamOffset).DateTime);

    internal async Task<Result<PreparedChatSession>> PrepareAsync(
        Guid userId,
        Guid? conversationId,
        string? rawMessage,
        CancellationToken ct)
    {
        AssistantOptions cfg = options.Value;
        string trimmed = (rawMessage ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > cfg.MaxMessageChars)
        {
            return Error.Validation(
                "assistant.message_invalid",
                $"Tin nhắn phải có từ 1 đến {cfg.MaxMessageChars} ký tự.");
        }

        DateTimeOffset now = time.GetUtcNow();
        DateOnly todayVn = GetVietnamDate(now);
        long budgetMicroUsd = AssistantPricing.BudgetToMicroUsd(cfg.DailyBudgetUsd);
        long todaySpent = await db.Set<UsageDaily>()
            .AsNoTracking()
            .Where(u => u.Day == todayVn)
            .SumAsync(u => (long?)u.CostMicroUsd, ct) ?? 0L;

        if (todaySpent >= budgetMicroUsd)
        {
            return new Error(
                "assistant.paused",
                "Trợ lý AI tạm ngưng do đã chạm giới hạn vận hành trong ngày. Vui lòng liên hệ nhân viên tư vấn.",
                ErrorType.BusinessRule);
        }

        if (todaySpent >= (long)(budgetMicroUsd * 0.8m))
        {
            logger.LogWarning("Assistant daily budget >= 80%: spent={SpentMicroUsd} budget={BudgetMicroUsd}",
                todaySpent, budgetMicroUsd);
        }

        DateTimeOffset busyUntil = now + BusyLockDuration;
        if (conversationId is null)
        {
            var conv = new Conversation(userId, PromptBuilder.Version, cfg.Model, now)
            {
                BusyUntil = busyUntil,
            };
            db.Add(conv);
            await db.SaveChangesAsync(ct);

            return new PreparedChatSession(conv.Id, userId, trimmed, cfg.Model, IsNewConversation: true, ExistingTurnCount: 0);
        }

        Conversation? existing = await db.Set<Conversation>()
            .SingleOrDefaultAsync(c => c.Id == conversationId.Value && c.UserId == userId, ct);

        if (existing is null)
        {
            return Error.NotFound("assistant.conversation_not_found", "Không tìm thấy hội thoại.");
        }

        if (existing.Status != ConversationStatus.Open
            || existing.PromptVersion != PromptBuilder.Version
            || existing.TurnCount >= cfg.MaxTurnsPerConversation)
        {
            if (existing.Status == ConversationStatus.Open)
            {
                existing.Status = ConversationStatus.Closed;
                await db.SaveChangesAsync(ct);
            }

            return Error.Conflict(
                "assistant.conversation_closed",
                "Hội thoại này đã kết thúc hoặc phiên bản trợ lý đã được cập nhật. Vui lòng bắt đầu hội thoại mới.");
        }

        int claimed = await db.Database.ExecuteSqlAsync($"""
            UPDATE assistant.conversations
               SET busy_until = {busyUntil}
             WHERE id = {existing.Id}
               AND user_id = {userId}
               AND status = 'open'
               AND (busy_until IS NULL OR busy_until < {now})
            """, ct);

        if (claimed == 0)
        {
            return Error.Conflict(
                "assistant.busy",
                "Trợ lý đang xử lý câu hỏi trước trong hội thoại này. Vui lòng đợi vài giây.");
        }

        return new PreparedChatSession(
            existing.Id,
            userId,
            trimmed,
            existing.Model,
            IsNewConversation: false,
            ExistingTurnCount: existing.TurnCount);
    }

    internal async Task ExecuteStreamAsync(
        PreparedChatSession session,
        IChatStreamSink sink,
        CancellationToken ct)
    {
        AssistantOptions cfg = options.Value;
        var totalSw = Stopwatch.StartNew();
        DateTimeOffset now = time.GetUtcNow();

        int totalRounds = 0;
        int totalInputTokens = 0;
        int totalOutputTokens = 0;
        int totalCacheReadTokens = 0;
        int totalCacheWriteTokens = 0;
        long totalCostMicroUsd = 0;
        int totalRefusals = 0;
        int totalErrors = 0;
        int firstTokenMs = 0;
        string lastModel = session.ConfiguredModel;
        string lastStopReason = "end_turn";
        Guid? lastAssistantMessageId = null;
        bool handedOff = false;
        bool turnSucceeded = false;
        var executedToolNames = new List<string>();
        var emittedCardSlugs = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            // 1. Lưu tin nhắn khách trước (append-only): nếu lỗi về sau vẫn còn dấu vết.
            int nextSeq = (await db.Set<Message>()
                .AsNoTracking()
                .Where(m => m.ConversationId == session.ConversationId)
                .MaxAsync(m => (int?)m.Seq, ct) ?? 0) + 1;

            string userContentJson = SerializeTextBlockArray(session.UserMessage);
            var userMsg = new Message(
                session.ConversationId,
                nextSeq++,
                MessageRole.User,
                MessageKind.Text,
                userContentJson,
                TruncateDisplay(session.UserMessage),
                now);
            db.Add(userMsg);
            await db.SaveChangesAsync(ct);

            await sink.OnMetaAsync(session.ConversationId, userMsg.Id, ct);

            // 2. Đọc toàn bộ lịch sử nguyên văn (preserved thinking).
            List<StoredTurn> history = await db.Set<Message>()
                .AsNoTracking()
                .Where(m => m.ConversationId == session.ConversationId)
                .OrderBy(m => m.Seq)
                .Select(m => new StoredTurn(
                    m.Role == MessageRole.Assistant ? "assistant" : "user",
                    m.Content))
                .ToListAsync(ct);

            string catalogSummary = await promptBuilder.GetCatalogSummaryForConversationAsync(
                session.ConversationId, catalogSearch, ct);

            LlmThinkingMode thinkingMode = cfg.Thinking == "between_tools"
                ? LlmThinkingMode.BetweenTools
                : LlmThinkingMode.Adaptive;

            // 3. Vòng lặp tool ≤ MaxToolRounds (mặc định 5).
            for (int round = 1; round <= cfg.MaxToolRounds; round++)
            {
                totalRounds = round;
                var llmRequest = new LlmRequest(
                    session.ConfiguredModel,
                    PromptBuilder.SystemInstructions,
                    catalogSummary,
                    tools.Definitions,
                    history.ToList(),
                    cfg.Effort,
                    thinkingMode,
                    cfg.MaxTokens,
                    cfg.UseServerFallback);

                TurnCompleted? completed = null;
                await foreach (LlmEvent ev in llm.StreamAsync(llmRequest, ct))
                {
                    switch (ev)
                    {
                        case TextDelta delta:
                            await sink.OnDeltaAsync(delta.Text, ct);
                            break;

                        case ToolUseStarted toolStart:
                            await sink.OnStatusAsync(tools.GetStatusLabel(toolStart.Name), ct);
                            break;

                        case TurnCompleted done:
                            completed = done;
                            break;
                    }
                }

                if (completed is null)
                {
                    throw new LlmProviderException("assistant.upstream_error", "Dịch vụ AI đóng kết nối bất ngờ.");
                }

                if (round == 1)
                {
                    firstTokenMs = completed.FirstTokenMs;
                }

                lastModel = completed.Model;
                lastStopReason = completed.StopReason;
                totalInputTokens += completed.Usage.InputTokens;
                totalOutputTokens += completed.Usage.OutputTokens;
                totalCacheReadTokens += completed.Usage.CacheReadTokens;
                totalCacheWriteTokens += completed.Usage.CacheWriteTokens;
                long roundCost = AssistantPricing.EstimateMicroUsd(
                    completed.Usage, completed.Model, session.ConfiguredModel, cfg.Pricing);
                totalCostMicroUsd += roundCost;

                if (!string.Equals(completed.Model, session.ConfiguredModel, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning("Assistant fallback model used: configured={Configured} actual={Actual} conversation={ConversationId}",
                        session.ConfiguredModel, completed.Model, session.ConversationId);
                }

                if ((session.ExistingTurnCount > 0 || round > 1) && completed.Usage.CacheReadTokens == 0)
                {
                    logger.LogWarning("Assistant cache_read=0 on subsequent turn: conversation={ConversationId} round={Round}",
                        session.ConversationId, round);
                }

                if (completed.StopReason == "refusal")
                {
                    totalRefusals++;
                    Message saved = await SaveSingleModelTurnAsync(session.ConversationId, nextSeq++, completed, ct);
                    lastAssistantMessageId = saved.Id;
                    if (string.IsNullOrWhiteSpace(completed.DisplayText))
                    {
                        await sink.OnDeltaAsync(RefusalFallbackText, ct);
                    }

                    await sink.OnNoticeAsync("assistant.refused", RefusalFallbackText, ct);
                    turnSucceeded = true;
                    break;
                }

                if (completed.StopReason == "max_tokens")
                {
                    logger.LogWarning("Assistant hit max_tokens: conversation={ConversationId} maxTokens={MaxTokens}",
                        session.ConversationId, cfg.MaxTokens);
                    Message saved = await SaveSingleModelTurnAsync(session.ConversationId, nextSeq++, completed, ct);
                    lastAssistantMessageId = saved.Id;
                    await sink.OnNoticeAsync("assistant.truncated", TruncatedNoticeText, ct);
                    turnSucceeded = true;
                    break;
                }

                if (completed.StopReason == "tool_use" && completed.ToolUses.Count > 0)
                {
                    // Hết 5 vòng mà model vẫn muốn gọi tool ⇒ KHÔNG lưu lượt tool_use mồ côi (ADR-016 §5).
                    if (round == cfg.MaxToolRounds)
                    {
                        logger.LogWarning("Assistant reached MaxToolRounds={MaxRounds}: conversation={ConversationId}",
                            cfg.MaxToolRounds, session.ConversationId);
                        await sink.OnDeltaAsync(MaxRoundsFallbackText, ct);
                        await sink.OnNoticeAsync("assistant.max_rounds", MaxRoundsFallbackText, ct);
                        turnSucceeded = true;
                        break;
                    }

                    // Chạy song song các tool trong vòng, mỗi tool một scope DI + timeout 5 giây.
                    var toolContext = new ToolExecutionContext(session.UserId, session.ConversationId);
                    ToolRunOutcome[] outcomes = await Task.WhenAll(
                        completed.ToolUses.Select(call => ExecuteSingleToolAsync(call, toolContext, ct)));

                    executedToolNames.AddRange(outcomes.Select(o => o.Call.Name));

                    string toolResultsJson = SerializeToolResultsArray(outcomes);
                    DateTimeOffset turnNow = time.GetUtcNow();

                    // Lưu cặp assistant(model) + user(tool_results) + tool_calls trong 1 transaction.
                    await using var tx = await db.Database.BeginTransactionAsync(ct);
                    var assistantMsg = new Message(
                        session.ConversationId,
                        nextSeq++,
                        MessageRole.Assistant,
                        MessageKind.Model,
                        completed.RawContentJson,
                        TruncateDisplay(completed.DisplayText),
                        turnNow)
                    {
                        Model = completed.Model,
                        StopReason = completed.StopReason,
                        InputTokens = completed.Usage.InputTokens,
                        OutputTokens = completed.Usage.OutputTokens,
                        CacheReadTokens = completed.Usage.CacheReadTokens,
                        CacheWriteTokens = completed.Usage.CacheWriteTokens,
                        FirstTokenMs = completed.FirstTokenMs,
                        DurationMs = completed.DurationMs,
                    };

                    var toolResultsMsg = new Message(
                        session.ConversationId,
                        nextSeq++,
                        MessageRole.User,
                        MessageKind.ToolResults,
                        toolResultsJson,
                        displayText: null,
                        turnNow);

                    db.Add(assistantMsg);
                    db.Add(toolResultsMsg);

                    foreach (ToolRunOutcome o in outcomes)
                    {
                        db.Add(new ToolCall(
                            session.ConversationId,
                            assistantMsg.Id,
                            o.Call.ToolUseId,
                            o.Call.Name,
                            o.Call.InputJson,
                            o.Result.SummaryJson,
                            o.Result.IsError,
                            o.DurationMs,
                            turnNow));
                    }

                    await db.SaveChangesAsync(ct);
                    await tx.CommitAsync(ct);

                    lastAssistantMessageId = assistantMsg.Id;

                    // Đẩy thẻ sản phẩm (giá thật từ DB) và sự kiện handoff nếu có.
                    foreach (ToolRunOutcome o in outcomes)
                    {
                        foreach (AssistantProductCard card in o.Result.Cards)
                        {
                            if (emittedCardSlugs.Add(card.Slug))
                            {
                                await sink.OnCardAsync(card, ct);
                            }
                        }

                        if (o.Result.HandoffSummary is { Length: > 0 } summary)
                        {
                            handedOff = true;
                            await sink.OnHandoffAsync(summary, ct);
                        }
                    }

                    history.Add(new StoredTurn("assistant", completed.RawContentJson));
                    history.Add(new StoredTurn("user", toolResultsJson));
                    continue;
                }

                // Kết thúc bình thường (end_turn hoặc stop_reason khác).
                Message finalMsg = await SaveSingleModelTurnAsync(session.ConversationId, nextSeq++, completed, ct);
                lastAssistantMessageId = finalMsg.Id;
                turnSucceeded = true;
                break;
            }

            if (turnSucceeded)
            {
                await sink.OnDoneAsync(lastAssistantMessageId, lastStopReason, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Khách đóng tab / ngắt kết nối: không lưu lượt dở, nhả khóa trong finally.
            logger.LogInformation("Assistant stream cancelled by client: conversation={ConversationId}", session.ConversationId);
        }
        catch (LlmProviderException ex)
        {
            totalErrors++;
            await sink.OnErrorAsync(ex.Code, ex.Message, ex.RetryAfterSeconds, CancellationToken.None);
        }
        catch (Exception ex)
        {
            totalErrors++;
            logger.LogError(ex, "Assistant chat failed unexpectedly: conversation={ConversationId}", session.ConversationId);
            await sink.OnErrorAsync(
                "assistant.internal_error",
                "Trợ lý gặp sự cố ngoài ý muốn. Vui lòng thử lại sau.",
                retryAfterSeconds: null,
                CancellationToken.None);
        }
        finally
        {
            totalSw.Stop();
            await FinalizeConversationAndUsageAsync(
                session,
                lastModel,
                totalInputTokens,
                totalOutputTokens,
                totalCacheReadTokens,
                totalCacheWriteTokens,
                totalCostMicroUsd,
                totalRefusals,
                totalErrors,
                handedOff,
                turnSucceeded);

            // Structured log KHÔNG chứa nội dung tin nhắn (ADR-016 §10, thiết kế mục 11).
            logger.LogInformation(
                "Assistant turn completed: conversationId={ConversationId} model={Model} rounds={Rounds} tools={Tools} " +
                "inputTokens={InputTokens} outputTokens={OutputTokens} cacheRead={CacheRead} cacheWrite={CacheWrite} " +
                "firstTokenMs={FirstTokenMs} durationMs={DurationMs} stopReason={StopReason} costMicroUsd={CostMicroUsd}",
                session.ConversationId,
                lastModel,
                totalRounds,
                string.Join(',', executedToolNames),
                totalInputTokens,
                totalOutputTokens,
                totalCacheReadTokens,
                totalCacheWriteTokens,
                firstTokenMs,
                (int)totalSw.ElapsedMilliseconds,
                lastStopReason,
                totalCostMicroUsd);
        }
    }

    private async Task<Message> SaveSingleModelTurnAsync(
        Guid conversationId,
        int seq,
        TurnCompleted completed,
        CancellationToken ct)
    {
        var msg = new Message(
            conversationId,
            seq,
            MessageRole.Assistant,
            MessageKind.Model,
            completed.RawContentJson,
            TruncateDisplay(completed.DisplayText),
            time.GetUtcNow())
        {
            Model = completed.Model,
            StopReason = completed.StopReason,
            InputTokens = completed.Usage.InputTokens,
            OutputTokens = completed.Usage.OutputTokens,
            CacheReadTokens = completed.Usage.CacheReadTokens,
            CacheWriteTokens = completed.Usage.CacheWriteTokens,
            FirstTokenMs = completed.FirstTokenMs,
            DurationMs = completed.DurationMs,
        };
        db.Add(msg);
        await db.SaveChangesAsync(ct);
        return msg;
    }

    private async Task<ToolRunOutcome> ExecuteSingleToolAsync(
        LlmToolUseCall call,
        ToolExecutionContext context,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        IAssistantTool? tool = tools.Find(call.Name);
        if (tool is null)
        {
            sw.Stop();
            return new ToolRunOutcome(call, ToolExecutionResult.Error($"Không tồn tại tool '{call.Name}'."), (int)sw.ElapsedMilliseconds);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ToolTimeout);

        try
        {
            using JsonDocument inputDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.InputJson) ? "{}" : call.InputJson);
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            ToolExecutionResult result = await tool.ExecuteAsync(inputDoc.RootElement, context, scope.ServiceProvider, cts.Token);
            sw.Stop();
            return new ToolRunOutcome(call, result, (int)sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            logger.LogWarning("Assistant tool timeout: tool={Tool} toolUseId={ToolUseId}", call.Name, call.ToolUseId);
            return new ToolRunOutcome(call, ToolExecutionResult.Error("Tra cứu dữ liệu quá thời gian chờ."), (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            logger.LogError(ex, "Assistant tool failed: tool={Tool} toolUseId={ToolUseId}", call.Name, call.ToolUseId);
            return new ToolRunOutcome(call, ToolExecutionResult.Error("Lỗi hệ thống khi tra cứu."), (int)sw.ElapsedMilliseconds);
        }
    }

    private async Task FinalizeConversationAndUsageAsync(
        PreparedChatSession session,
        string actualModel,
        int inputTokens,
        int outputTokens,
        int cacheReadTokens,
        int cacheWriteTokens,
        long costMicroUsd,
        int refusals,
        int errors,
        bool handedOff,
        bool turnSucceeded)
    {
        try
        {
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            AppDbContext cleanupDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            DateTimeOffset now = time.GetUtcNow();
            int turnIncrement = turnSucceeded ? 1 : 0;
            if (handedOff)
            {
                await cleanupDb.Database.ExecuteSqlAsync($"""
                    UPDATE assistant.conversations
                       SET busy_until = NULL,
                           turn_count = turn_count + {turnIncrement},
                           cost_micro_usd = cost_micro_usd + {costMicroUsd},
                           last_message_at = {now},
                           status = 'handed_off'
                     WHERE id = {session.ConversationId}
                    """, CancellationToken.None);
            }
            else
            {
                await cleanupDb.Database.ExecuteSqlAsync($"""
                    UPDATE assistant.conversations
                       SET busy_until = NULL,
                           turn_count = turn_count + {turnIncrement},
                           cost_micro_usd = cost_micro_usd + {costMicroUsd},
                           last_message_at = {now}
                     WHERE id = {session.ConversationId}
                    """, CancellationToken.None);
            }

            DateOnly dayVn = GetVietnamDate(now);
            int convIncrement = session.IsNewConversation ? 1 : 0;
            string modelKey = string.IsNullOrWhiteSpace(actualModel) ? session.ConfiguredModel : actualModel;

            await cleanupDb.Database.ExecuteSqlAsync($"""
                INSERT INTO assistant.usage_daily
                    (day, model, requests, conversations, input_tokens, output_tokens,
                     cache_read_tokens, cache_write_tokens, cost_micro_usd, refusals, errors)
                VALUES
                    ({dayVn}, {modelKey}, 1, {convIncrement}, {(long)inputTokens}, {(long)outputTokens},
                     {(long)cacheReadTokens}, {(long)cacheWriteTokens}, {costMicroUsd}, {refusals}, {errors})
                ON CONFLICT (day, model) DO UPDATE SET
                    requests = assistant.usage_daily.requests + EXCLUDED.requests,
                    conversations = assistant.usage_daily.conversations + EXCLUDED.conversations,
                    input_tokens = assistant.usage_daily.input_tokens + EXCLUDED.input_tokens,
                    output_tokens = assistant.usage_daily.output_tokens + EXCLUDED.output_tokens,
                    cache_read_tokens = assistant.usage_daily.cache_read_tokens + EXCLUDED.cache_read_tokens,
                    cache_write_tokens = assistant.usage_daily.cache_write_tokens + EXCLUDED.cache_write_tokens,
                    cost_micro_usd = assistant.usage_daily.cost_micro_usd + EXCLUDED.cost_micro_usd,
                    refusals = assistant.usage_daily.refusals + EXCLUDED.refusals,
                    errors = assistant.usage_daily.errors + EXCLUDED.errors
                """, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to finalize assistant conversation/usage: conversation={ConversationId}",
                session.ConversationId);
        }
    }

    private static string SerializeTextBlockArray(string text)
        => JsonSerializer.Serialize(new[] { new { type = "text", text } });

    private static string SerializeToolResultsArray(ToolRunOutcome[] outcomes)
    {
        var blocks = outcomes.Select(o => new
        {
            type = "tool_result",
            tool_use_id = o.Call.ToolUseId,
            content = o.Result.ContentJson,
            is_error = o.Result.IsError,
        });
        return JsonSerializer.Serialize(blocks);
    }

    private static string? TruncateDisplay(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return text.Length <= Message.DisplayTextMaxLength
            ? text
            : text[..Message.DisplayTextMaxLength];
    }

    private sealed record ToolRunOutcome(LlmToolUseCall Call, ToolExecutionResult Result, int DurationMs);
}
