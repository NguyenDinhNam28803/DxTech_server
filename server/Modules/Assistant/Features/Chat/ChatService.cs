using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Modules.Assistant.Domain;
using server.Modules.Assistant.Features.Tools;
using server.Modules.Assistant.Llm;
using server.Modules.Catalog.Contracts;
using server.Shared.Results;

namespace server.Modules.Assistant.Features.Chat;

/// <summary>
/// Một lượt chat: khoá hội thoại → lưu tin khách → vòng lặp model ⇄ tool → lưu từng cặp lượt → cộng chi phí (thiết kế mục 5).
/// Các bất biến giữ cho lịch sử LUÔN hợp lệ với Messages API (và với "preserved thinking" — ADR-016 §5):
/// <list type="bullet">
/// <item>Lượt model lưu nguyên văn; không sửa, không xoá, không sắp lại.</item>
/// <item>Lượt <c>tool_use</c> và <c>tool_result</c> tương ứng được lưu trong CÙNG một lần SaveChanges (cùng thành công hoặc cùng không có) —
/// không bao giờ có <c>tool_use</c> mồ côi.</item>
/// <item>Một lượt model không kết thúc bằng <c>tool_use</c> mà vẫn chứa khối <c>tool_use</c> (cụt do <c>max_tokens</c>) thì KHÔNG được lưu.</item>
/// <item>Khách đóng tab giữa chừng: huỷ request tới model, bỏ lượt dở; các cặp đã lưu ở vòng trước vẫn hợp lệ.</item>
/// </list>
/// </summary>
internal sealed class ChatService(
    AppDbContext db,
    ILlmClient llm,
    ToolExecutor tools,
    ICatalogSearch catalog,
    CatalogSummaryCache summaries,
    DailyBudget budget,
    IOptions<AssistantOptions> options,
    TimeProvider time,
    ILogger<ChatService> logger)
{
    /// <summary>Khoá "một request mỗi hội thoại" tự hết hạn để process chết giữa chừng không khoá hội thoại mãi.</summary>
    public static readonly TimeSpan BusyLease = TimeSpan.FromMinutes(2);

    public const string RefusedText = "Xin lỗi, mình không thể trả lời câu này. Bạn có thể để lại thông tin để nhân viên hỗ trợ trực tiếp nhé.";
    public const string ToolLimitText = "Mình chưa tìm được câu trả lời chắc chắn cho yêu cầu này. Bạn thử hỏi cụ thể hơn, hoặc để nhân viên hỗ trợ trực tiếp nhé.";
    public const string TruncatedText = "Câu trả lời bị cắt do quá dài. Bạn có thể hỏi lại ngắn gọn hơn.";

    public async Task<Result<ChatOutcome>> ChatAsync(ChatCommand command, IChatSink sink, CancellationToken ct)
    {
        AssistantOptions opt = options.Value;
        string message = command.Message?.Trim() ?? "";
        if (message.Length == 0 || message.Length > opt.MaxMessageChars)
        {
            return Error.Validation("assistant.message_invalid", $"Tin nhắn phải có từ 1 đến {opt.MaxMessageChars} ký tự.");
        }

        if (await budget.IsExhaustedAsync(ct))
        {
            return Error.ServiceUnavailable("assistant.paused", "Trợ lý tạm nghỉ hôm nay. Bạn vui lòng liên hệ nhân viên hoặc quay lại vào ngày mai.",
                VietnamDay.NextStart(time.GetUtcNow()) - time.GetUtcNow());
        }

        DateTimeOffset now = time.GetUtcNow();
        Conversation conversation;
        bool created = false;
        if (command.ConversationId is { } id)
        {
            Conversation? existing = await db.Set<Conversation>().SingleOrDefaultAsync(c => c.Id == id && c.UserId == command.UserId, ct);
            if (existing is null)
            {
                return Error.NotFound("assistant.conversation_not_found", "Không tìm thấy cuộc trò chuyện này.");
            }

            if (existing.Status != ConversationStatus.Open || existing.PromptVersion != PromptBuilder.Version || existing.TurnCount >= opt.MaxTurnsPerConversation)
            {
                if (existing.Status == ConversationStatus.Open)
                {
                    existing.Status = ConversationStatus.Closed;
                    await db.SaveChangesAsync(ct);
                }

                return Error.Conflict("assistant.conversation_closed", "Cuộc trò chuyện này đã kết thúc. Bạn hãy bắt đầu cuộc trò chuyện mới.");
            }

            // Giành khoá bằng MỘT câu UPDATE có điều kiện — hai request đồng thời thì chỉ một bên thấy "1 dòng bị đổi".
            int claimed = await db.Set<Conversation>()
                .Where(c => c.Id == id && (c.BusyUntil == null || c.BusyUntil < now))
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.BusyUntil, now + BusyLease), ct);
            if (claimed == 0)
            {
                return Error.Conflict("assistant.busy", "Trợ lý đang trả lời câu trước của bạn. Vui lòng đợi một chút.");
            }

            conversation = existing;
        }
        else
        {
            conversation = new Conversation(command.UserId, PromptBuilder.Version, opt.Model, now) { BusyUntil = now + BusyLease };
            db.Add(conversation);
            created = true;
        }

        var accounting = new Accounting();
        try
        {
            return await RunAsync(conversation, created, message, sink, accounting, opt, ct);
        }
        finally
        {
            await FinishAsync(conversation, created, accounting);
        }
    }

    private async Task<Result<ChatOutcome>> RunAsync(
        Conversation conversation, bool created, string message, IChatSink sink, Accounting acc, AssistantOptions opt, CancellationToken ct)
    {
        // Lịch sử dựng request: đúng như đã lưu (nguyên văn), theo seq.
        var history = new List<StoredTurn>();
        int seq = 0;
        if (!created)
        {
            // ExecuteUpdate đã đổi BusyUntil ngoài change tracker — đọc lại để thực thể khớp database.
            await db.Entry(conversation).ReloadAsync(ct);
            var rows = await db.Set<Message>().AsNoTracking()
                .Where(m => m.ConversationId == conversation.Id)
                .OrderBy(m => m.Seq)
                .Select(m => new { m.Seq, m.Role, m.Content })
                .ToListAsync(ct);
            history.AddRange(rows.Select(r => new StoredTurn(RoleName(r.Role), r.Content)));
            seq = rows.Count == 0 ? 0 : rows[^1].Seq;
        }

        DateTimeOffset now = time.GetUtcNow();
        string userContent = ContentJson.UserText(message);
        var userMessage = new Message(conversation.Id, ++seq, MessageRole.User, MessageKind.Text, userContent, message, now);
        db.Add(userMessage);
        conversation.TurnCount++;
        conversation.LastMessageAt = now;
        // Tin khách lưu TRƯỚC: lỗi về sau vẫn còn dấu vết. Hai tin user liên tiếp là hợp lệ (API ghép lại).
        await db.SaveChangesAsync(ct);
        history.Add(new StoredTurn("user", userContent));

        await sink.StartedAsync(conversation.Id, userMessage.Id, ct);

        using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        requestCts.CancelAfter(TimeSpan.FromSeconds(opt.RequestTimeoutSeconds));
        string summary = await summaries.GetAsync(conversation.Id, catalog.BuildPromptSummaryAsync, ct);
        var thinking = opt.Thinking == "between_tools" ? LlmThinking.BetweenTools : LlmThinking.Adaptive;
        var toolContext = new ToolContext(conversation.UserId);
        var sentCards = new HashSet<(string, string?)>();

        Guid? lastAssistantMessage = null;
        string stop = "end_turn";
        int round = 0;
        try
        {
            while (true)
            {
                round++;
                var request = new LlmRequest(opt.Model, PromptBuilder.Build(summary), ToolRegistry.LlmTools, history,
                    opt.Effort, thinking, opt.MaxTokens, opt.UseServerFallback);

                long start = Stopwatch.GetTimestamp();
                TurnCompleted turn = await CallModelAsync(request, sink, requestCts.Token);
                int durationMs = (int)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                acc.Add(turn);
                acc.Rounds = round;
                stop = turn.StopReason;

                IReadOnlyList<ToolUseBlock> toolUses = ContentJson.ToolUses(turn.RawContentJson);
                bool wantsTools = turn.StopReason == ChatStop.ToolUse && toolUses.Count > 0;

                if (turn.StopReason != ChatStop.ToolUse && toolUses.Count > 0)
                {
                    // Lượt cụt có khối tool_use mà không có tool_result tương ứng: lưu vào lịch sử sẽ làm MỌI request sau đó bị API từ chối.
                    logger.LogWarning("Bỏ lượt model {Reason} có {Count} khối tool_use (hội thoại {Conversation}) — không lưu", turn.StopReason, toolUses.Count, conversation.Id);
                    await sink.NoticeAsync("assistant.truncated", TruncatedText, ct);
                    stop = ChatStop.MaxTokens;
                    break;
                }

                if (wantsTools && round >= opt.MaxToolRounds)
                {
                    // Hết vòng mà model vẫn đòi tool: KHÔNG lưu lượt tool_use dở (lịch sử phải hợp lệ).
                    await sink.DeltaAsync(ToolLimitText, ct);
                    await sink.NoticeAsync("assistant.tool_limit", ToolLimitText, ct);
                    stop = ChatStop.ToolLimit;
                    break;
                }

                var modelMessage = new Message(conversation.Id, ++seq, MessageRole.Assistant, MessageKind.Model, turn.RawContentJson,
                    ContentJson.DisplayText(turn.RawContentJson), time.GetUtcNow())
                {
                    Model = turn.Model,
                    StopReason = turn.StopReason,
                    InputTokens = turn.Usage.InputTokens,
                    OutputTokens = turn.Usage.OutputTokens,
                    CacheReadTokens = turn.Usage.CacheReadTokens,
                    CacheWriteTokens = turn.Usage.CacheWriteTokens,
                    FirstTokenMs = turn.FirstTokenMs,
                    DurationMs = durationMs,
                };

                if (!wantsTools)
                {
                    db.Add(modelMessage);
                    await db.SaveChangesAsync(ct);
                    lastAssistantMessage = modelMessage.Id;
                    if (turn.StopReason == ChatStop.Refusal)
                    {
                        acc.Refusals++;
                        await sink.DeltaAsync(RefusedText, ct);
                        await sink.NoticeAsync("assistant.refused", RefusedText, ct);
                    }
                    else if (turn.StopReason == ChatStop.MaxTokens)
                    {
                        logger.LogWarning("Lượt model bị cắt do max_tokens (hội thoại {Conversation}, MaxTokens {Max}) — cân nhắc tăng Assistant:MaxTokens", conversation.Id, opt.MaxTokens);
                        await sink.NoticeAsync("assistant.truncated", TruncatedText, ct);
                    }

                    break;
                }

                // Chạy các tool song song (mỗi tool một scope DI + hạn giờ riêng — xem ToolExecutor).
                ToolRun[] runs = await Task.WhenAll(toolUses.Select(t => tools.RunAsync(t.Id, t.Name, t.Input, toolContext, requestCts.Token)));

                string resultsJson = ContentJson.ToolResults(runs);
                var resultsMessage = new Message(conversation.Id, ++seq, MessageRole.User, MessageKind.ToolResults, resultsJson, null, time.GetUtcNow());
                db.Add(modelMessage);
                db.Add(resultsMessage);
                foreach (ToolRun run in runs)
                {
                    db.Add(new ToolCall(conversation.Id, modelMessage.Id, run.ToolUseId, Truncate(run.Name, ToolCall.NameMaxLength),
                        run.InputJson, run.Outcome.SummaryJson, run.Outcome.IsError, run.DurationMs, time.GetUtcNow()));
                }

                // MỘT lần lưu cho cả cặp (+ tool_calls): cùng có hoặc cùng không.
                await db.SaveChangesAsync(ct);
                lastAssistantMessage = modelMessage.Id;
                history.Add(new StoredTurn("assistant", turn.RawContentJson));
                history.Add(new StoredTurn("user", resultsJson));

                foreach (ToolRun run in runs)
                {
                    foreach (ProductCard card in run.Outcome.CardList)
                    {
                        if (sentCards.Add((card.Slug, card.VariantName)))
                        {
                            await sink.CardAsync(card, ct);
                        }
                    }

                    if (run.Outcome.HandoffSummary is { } handoff)
                    {
                        conversation.Status = ConversationStatus.HandedOff;
                        await sink.HandoffAsync(handoff, ct);
                    }
                }
            }
        }
        catch (LlmException ex)
        {
            acc.Errors++;
            logger.LogWarning(ex, "Gọi model lỗi ({Kind}) — hội thoại {Conversation}", ex.Kind, conversation.Id);
            return Outcome(ex.Kind switch
            {
                LlmErrorKind.RateLimited => ("assistant.llm_rate_limited", "Trợ lý đang quá tải, bạn vui lòng thử lại sau ít phút."),
                LlmErrorKind.Unavailable => ("assistant.llm_unavailable", "Trợ lý tạm thời không phản hồi, bạn vui lòng thử lại sau."),
                _ => ("assistant.llm_error", "Trợ lý gặp sự cố. Bạn vui lòng liên hệ nhân viên."),
            }, ex.RetryAfter);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            acc.Errors++;
            logger.LogWarning("Quá {Seconds}s xử lý một tin — hội thoại {Conversation}", opt.RequestTimeoutSeconds, conversation.Id);
            return Outcome(("assistant.timeout", "Trợ lý trả lời quá lâu. Bạn vui lòng thử lại với câu hỏi ngắn gọn hơn."), null);
        }

        return new ChatOutcome(conversation.Id, userMessage.Id, lastAssistantMessage, stop, round, acc.CostMicroUsd(opt));

        Result<ChatOutcome> Outcome((string Code, string Message) error, TimeSpan? retryAfter)
            => new ChatOutcome(conversation.Id, userMessage.Id, lastAssistantMessage, ChatStop.Error, round, acc.CostMicroUsd(opt),
                error.Code, error.Message, retryAfter is { } w ? (int)Math.Max(1, Math.Ceiling(w.TotalSeconds)) : null);
    }

    private async Task<TurnCompleted> CallModelAsync(LlmRequest request, IChatSink sink, CancellationToken ct)
    {
        TurnCompleted? turn = null;
        await foreach (LlmEvent ev in llm.StreamAsync(request, ct))
        {
            switch (ev)
            {
                case TextDelta d:
                    await sink.DeltaAsync(d.Text, ct);
                    break;
                case ToolUseStarted s:
                    await sink.StatusAsync(PromptBuilder.StatusText(s.Name), ct);
                    break;
                case TurnCompleted t:
                    turn = t;
                    break;
            }
        }

        return turn ?? throw new LlmException(LlmErrorKind.Invalid, "Model kết thúc stream mà không có TurnCompleted.");
    }

    private async Task FinishAsync(Conversation conversation, bool created, Accounting acc)
    {
        // Chạy cả khi khách đóng tab / lỗi: chi phí đã tiêu phải được ghi, khoá phải được nhả. Không để lỗi ở đây che lỗi gốc.
        AssistantOptions opt = options.Value;
        try
        {
            conversation.CostMicroUsd += acc.CostMicroUsd(opt);
            conversation.BusyUntil = null;
            await db.SaveChangesAsync(CancellationToken.None);

            // Từ chối và lỗi được tính cho model đầu tiên trả lời (hoặc model cấu hình nếu chưa lượt nào hoàn tất).
            string primary = acc.FirstModel ?? opt.Model;
            if (!acc.ByModel.TryGetValue(primary, out ModelUsage? first))
            {
                acc.ByModel[primary] = first = new ModelUsage();
            }

            first.Refusals += acc.Refusals;
            first.Errors += acc.Errors;

            DateOnly day = VietnamDay.Of(time.GetUtcNow());
            foreach (KeyValuePair<string, ModelUsage> kv in acc.ByModel)
            {
                bool nothing = kv.Value.Requests == 0 && kv.Value.Refusals == 0 && kv.Value.Errors == 0 && !(created && kv.Key == primary);
                if (!nothing)
                {
                    await UpsertUsageAsync(day, kv.Key, kv.Value, created && kv.Key == primary ? 1 : 0, opt);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Không ghi được chi phí/nhả khoá của hội thoại {Conversation}", conversation.Id);
        }
    }

    private Task UpsertUsageAsync(DateOnly day, string model, ModelUsage u, int newConversations, AssistantOptions opt)
    {
        long cost = LlmPricing.CostMicroUsd(opt, model, new LlmUsage(u.Input, u.Output, u.CacheRead, u.CacheWrite));
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO assistant.usage_daily
                (day, model, requests, conversations, input_tokens, output_tokens, cache_read_tokens, cache_write_tokens, cost_micro_usd, refusals, errors)
            VALUES ({day}, {model}, {u.Requests}, {newConversations}, {(long)u.Input}, {(long)u.Output}, {(long)u.CacheRead}, {(long)u.CacheWrite}, {cost}, {u.Refusals}, {u.Errors})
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

    private static string RoleName(MessageRole role) => role == MessageRole.User ? "user" : "assistant";

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>Số liệu cộng dồn của một request (có thể gồm nhiều vòng và, khi fallback, nhiều model).</summary>
    private sealed class ModelUsage
    {
        public int Requests;
        public int Input;
        public int Output;
        public int CacheRead;
        public int CacheWrite;
        public int Refusals;
        public int Errors;
    }

    private sealed class Accounting
    {
        public Dictionary<string, ModelUsage> ByModel { get; } = [];

        public string? FirstModel { get; private set; }

        public int Rounds { get; set; }

        public int Refusals { get; set; }

        public int Errors { get; set; }

        public void Add(TurnCompleted turn)
        {
            FirstModel ??= turn.Model;
            if (!ByModel.TryGetValue(turn.Model, out ModelUsage? u))
            {
                ByModel[turn.Model] = u = new ModelUsage();
            }

            u.Requests++;
            u.Input += turn.Usage.InputTokens;
            u.Output += turn.Usage.OutputTokens;
            u.CacheRead += turn.Usage.CacheReadTokens;
            u.CacheWrite += turn.Usage.CacheWriteTokens;
        }

        public long CostMicroUsd(AssistantOptions opt)
            => ByModel.Sum(kv => LlmPricing.CostMicroUsd(opt, kv.Key, new LlmUsage(kv.Value.Input, kv.Value.Output, kv.Value.CacheRead, kv.Value.CacheWrite)));
    }
}
