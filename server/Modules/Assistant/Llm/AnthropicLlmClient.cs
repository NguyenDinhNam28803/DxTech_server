using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using server.Modules.Assistant.Features;

namespace server.Modules.Assistant.Llm;

/// <summary>
/// Triển khai <see cref="ILlmClient"/> gọi trực tiếp Anthropic Messages API bằng <see cref="HttpClient"/> +
/// <see cref="System.Text.Json"/> (ADR-016 §3 — không thêm dependency bên thứ ba).
/// Giữ nguyên vẹn từng khối nội dung (<c>thinking</c> + <c>signature</c>, <c>redacted_thinking</c>, <c>text</c>,
/// <c>tool_use</c>) thành chuỗi JSON mảng nguyên văn để bảo toàn preserved thinking khi gửi lại lịch sử.
/// </summary>
internal sealed class AnthropicLlmClient(
    HttpClient httpClient,
    IOptions<AssistantOptions> options,
    ILogger<AnthropicLlmClient> logger) : ILlmClient
{
    private const string AnthropicVersion = "2023-06-01";
    private const int MaxRetries = 2;

    public async IAsyncEnumerable<LlmEvent> StreamAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        AssistantOptions cfg = options.Value;
        string bodyJson = BuildRequestJson(request);
        var sw = Stopwatch.StartNew();

        using HttpResponseMessage response = await SendWithRetryAsync(bodyJson, cfg, ct);
        await using Stream stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string actualModel = request.Model;
        string stopReason = "end_turn";
        int inputTokens = 0;
        int outputTokens = 0;
        int cacheReadTokens = 0;
        int cacheWriteTokens = 0;
        int? firstTokenMs = null;

        var blocks = new List<BlockAccumulator>();
        var displayText = new StringBuilder();

        string? currentEvent = null;
        var dataLines = new StringBuilder();

        while (true)
        {
            string? line = await reader.ReadLineAsync(ct);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (dataLines.Length > 0)
                {
                    string data = dataLines.ToString();
                    dataLines.Clear();
                    string? ev = currentEvent;
                    currentEvent = null;

                    foreach (LlmEvent emitted in ProcessSseEvent(
                        ev, data, blocks, displayText, sw,
                        ref actualModel, ref stopReason,
                        ref inputTokens, ref outputTokens, ref cacheReadTokens, ref cacheWriteTokens,
                        ref firstTokenMs))
                    {
                        yield return emitted;
                    }
                }

                continue;
            }

            if (line.StartsWith(':'))
            {
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                currentEvent = line[6..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (dataLines.Length > 0)
                {
                    dataLines.Append('\n');
                }

                dataLines.Append(line[5..].TrimStart());
            }
        }

        sw.Stop();
        string rawContentJson = SerializeBlocks(blocks);
        List<LlmToolUseCall> toolUses = blocks
            .Where(b => b.Type == "tool_use")
            .Select(b => new LlmToolUseCall(
                b.Id ?? "",
                b.Name ?? "",
                b.InputJson.Length > 0 ? b.InputJson.ToString() : "{}"))
            .ToList();

        yield return new TurnCompleted(
            rawContentJson,
            displayText.ToString(),
            stopReason,
            actualModel,
            new LlmUsage(inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens),
            firstTokenMs ?? (int)sw.ElapsedMilliseconds,
            (int)sw.ElapsedMilliseconds,
            toolUses);
    }

    internal static string BuildRequestJson(LlmRequest request)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("model", request.Model);
            w.WriteNumber("max_tokens", request.MaxTokens);
            w.WriteBoolean("stream", true);

            // Thứ tự tiền tố cố định: tools -> system -> messages (ADR-016 §8).
            if (request.Tools.Count > 0)
            {
                w.WritePropertyName("tools");
                w.WriteStartArray();
                foreach (LlmToolDefinition tool in request.Tools)
                {
                    w.WriteStartObject();
                    w.WriteString("name", tool.Name);
                    w.WriteString("description", tool.Description);
                    w.WritePropertyName("input_schema");
                    tool.InputSchema.WriteTo(w);
                    if (tool.Strict)
                    {
                        w.WriteBoolean("strict", true);
                    }

                    w.WriteEndObject();
                }

                w.WriteEndArray();
            }

            // System prompt: [0] hướng dẫn, [1] tóm tắt catalog + cache_control breakpoint.
            w.WritePropertyName("system");
            w.WriteStartArray();
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", request.SystemInstructions);
            w.WriteEndObject();

            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", request.CatalogSummary);
            w.WritePropertyName("cache_control");
            w.WriteStartObject();
            w.WriteString("type", "ephemeral");
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndArray();

            // Thinking + effort (ADR-016 §4).
            w.WritePropertyName("thinking");
            w.WriteStartObject();
            w.WriteString("type", request.Thinking == LlmThinkingMode.BetweenTools ? "between_tools" : "adaptive");
            w.WriteEndObject();

            w.WritePropertyName("output_config");
            w.WriteStartObject();
            w.WriteString("effort", request.Effort);
            w.WriteEndObject();

            if (request.UseServerFallback)
            {
                w.WriteString("fallbacks", "default");
            }

            // Lịch sử hội thoại nguyên văn (preserved thinking).
            w.WritePropertyName("messages");
            w.WriteStartArray();
            foreach (StoredTurn turn in request.History)
            {
                w.WriteStartObject();
                w.WriteString("role", turn.Role);
                w.WritePropertyName("content");
                using JsonDocument contentDoc = JsonDocument.Parse(turn.RawContentJson);
                contentDoc.RootElement.WriteTo(w);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        string bodyJson,
        AssistantOptions cfg,
        CancellationToken ct)
    {
        string url = $"{cfg.ApiBaseUrl.TrimEnd('/')}/v1/messages";
        for (int attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Add("x-api-key", cfg.ApiKey);
            req.Headers.Add("anthropic-version", AnthropicVersion);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

            HttpResponseMessage resp;
            try
            {
                resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException ex) when (attempt < MaxRetries && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Anthropic HTTP request failed (attempt {Attempt}), retrying", attempt + 1);
                await Task.Delay(TimeSpan.FromMilliseconds(400 * (attempt + 1)), ct);
                continue;
            }
            catch (HttpRequestException ex)
            {
                throw new LlmProviderException("assistant.upstream_error", "Không kết nối được tới dịch vụ AI.", inner: ex);
            }

            if (resp.IsSuccessStatusCode)
            {
                return resp;
            }

            int status = (int)resp.StatusCode;
            int? retryAfter = ParseRetryAfter(resp);
            string errBody = await resp.Content.ReadAsStringAsync(ct);
            resp.Dispose();

            bool retryable = status is 429 or 500 or 502 or 503 or 504 or 529;
            if (retryable && attempt < MaxRetries)
            {
                int delayMs = retryAfter.HasValue
                    ? Math.Min(retryAfter.Value * 1000, 5000)
                    : 500 * (attempt + 1);
                logger.LogWarning("Anthropic returned {Status} (attempt {Attempt}), retrying in {DelayMs}ms",
                    status, attempt + 1, delayMs);
                await Task.Delay(delayMs, ct);
                continue;
            }

            logger.LogWarning("Anthropic API error {Status}: {Body}", status,
                errBody.Length > 300 ? errBody[..300] : errBody);

            string code = status == 429 ? "assistant.rate_limited" : "assistant.upstream_error";
            string msg = status == 429
                ? "Hệ thống trợ lý đang quá tải, vui lòng thử lại sau ít phút."
                : "Trợ lý tạm thời gặp sự cố kết nối, vui lòng thử lại sau.";
            throw new LlmProviderException(code, msg, status, retryAfter);
        }
    }

    private static int? ParseRetryAfter(HttpResponseMessage resp)
    {
        if (resp.Headers.RetryAfter?.Delta is TimeSpan delta)
        {
            return Math.Max(1, (int)Math.Ceiling(delta.TotalSeconds));
        }

        if (resp.Headers.TryGetValues("retry-after", out IEnumerable<string>? values)
            && int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int secs))
        {
            return Math.Max(1, secs);
        }

        return null;
    }

    private static IEnumerable<LlmEvent> ProcessSseEvent(
        string? eventName,
        string dataJson,
        List<BlockAccumulator> blocks,
        StringBuilder displayText,
        Stopwatch sw,
        ref string actualModel,
        ref string stopReason,
        ref int inputTokens,
        ref int outputTokens,
        ref int cacheReadTokens,
        ref int cacheWriteTokens,
        ref int? firstTokenMs)
    {
        using JsonDocument doc = JsonDocument.Parse(dataJson);
        JsonElement root = doc.RootElement;
        string type = eventName ?? (root.TryGetProperty("type", out JsonElement t) ? t.GetString() ?? "" : "");

        switch (type)
        {
            case "message_start":
                if (root.TryGetProperty("message", out JsonElement msg))
                {
                    if (msg.TryGetProperty("model", out JsonElement m) && m.GetString() is { Length: > 0 } modelStr)
                    {
                        actualModel = modelStr;
                    }

                    if (msg.TryGetProperty("usage", out JsonElement u))
                    {
                        ReadUsage(u, ref inputTokens, ref outputTokens, ref cacheReadTokens, ref cacheWriteTokens);
                    }
                }

                break;

            case "content_block_start":
            {
                int index = root.GetProperty("index").GetInt32();
                while (blocks.Count <= index)
                {
                    blocks.Add(new BlockAccumulator());
                }

                JsonElement cb = root.GetProperty("content_block");
                BlockAccumulator acc = blocks[index];
                acc.Type = cb.GetProperty("type").GetString() ?? "";

                switch (acc.Type)
                {
                    case "text":
                        if (cb.TryGetProperty("text", out JsonElement initText) && initText.GetString() is { Length: > 0 } s)
                        {
                            acc.Text.Append(s);
                            displayText.Append(s);
                            firstTokenMs ??= (int)sw.ElapsedMilliseconds;
                            return [new TextDelta(s)];
                        }

                        break;

                    case "thinking":
                        if (cb.TryGetProperty("thinking", out JsonElement initThinking) && initThinking.GetString() is string th)
                        {
                            acc.Thinking.Append(th);
                        }

                        if (cb.TryGetProperty("signature", out JsonElement sig) && sig.GetString() is string sigStr)
                        {
                            acc.Signature.Append(sigStr);
                        }

                        break;

                    case "redacted_thinking":
                        acc.Data = cb.TryGetProperty("data", out JsonElement d) ? d.GetString() ?? "" : "";
                        break;

                    case "tool_use":
                        acc.Id = cb.TryGetProperty("id", out JsonElement id) ? id.GetString() ?? "" : "";
                        acc.Name = cb.TryGetProperty("name", out JsonElement name) ? name.GetString() ?? "" : "";
                        return [new ToolUseStarted(acc.Id, acc.Name)];
                }

                break;
            }

            case "content_block_delta":
            {
                int index = root.GetProperty("index").GetInt32();
                if (index < 0 || index >= blocks.Count)
                {
                    break;
                }

                BlockAccumulator acc = blocks[index];
                JsonElement delta = root.GetProperty("delta");
                string deltaType = delta.GetProperty("type").GetString() ?? "";

                switch (deltaType)
                {
                    case "text_delta":
                        if (delta.TryGetProperty("text", out JsonElement txt) && txt.GetString() is { Length: > 0 } s)
                        {
                            acc.Text.Append(s);
                            displayText.Append(s);
                            firstTokenMs ??= (int)sw.ElapsedMilliseconds;
                            return [new TextDelta(s)];
                        }

                        break;

                    case "thinking_delta":
                        if (delta.TryGetProperty("thinking", out JsonElement th) && th.GetString() is string thStr)
                        {
                            acc.Thinking.Append(thStr);
                        }

                        break;

                    case "signature_delta":
                        if (delta.TryGetProperty("signature", out JsonElement sig) && sig.GetString() is string sigStr)
                        {
                            acc.Signature.Append(sigStr);
                        }

                        break;

                    case "input_json_delta":
                        if (delta.TryGetProperty("partial_json", out JsonElement pj) && pj.GetString() is string pjStr)
                        {
                            acc.InputJson.Append(pjStr);
                        }

                        break;
                }

                break;
            }

            case "message_delta":
                if (root.TryGetProperty("delta", out JsonElement md)
                    && md.TryGetProperty("stop_reason", out JsonElement sr)
                    && sr.ValueKind == JsonValueKind.String
                    && sr.GetString() is { Length: > 0 } srStr)
                {
                    stopReason = srStr;
                }

                if (root.TryGetProperty("usage", out JsonElement mu))
                {
                    ReadUsage(mu, ref inputTokens, ref outputTokens, ref cacheReadTokens, ref cacheWriteTokens);
                }

                break;

            case "error":
            {
                string errMsg = root.TryGetProperty("error", out JsonElement e)
                    && e.TryGetProperty("message", out JsonElement em)
                    ? em.GetString() ?? "Lỗi stream từ dịch vụ AI."
                    : "Lỗi stream từ dịch vụ AI.";
                throw new LlmProviderException("assistant.upstream_error", errMsg);
            }
        }

        return [];
    }

    private static void ReadUsage(
        JsonElement u,
        ref int inputTokens,
        ref int outputTokens,
        ref int cacheReadTokens,
        ref int cacheWriteTokens)
    {
        if (u.TryGetProperty("input_tokens", out JsonElement it) && it.TryGetInt32(out int iv))
        {
            inputTokens = iv;
        }

        if (u.TryGetProperty("output_tokens", out JsonElement ot) && ot.TryGetInt32(out int ov))
        {
            outputTokens = ov;
        }

        if (u.TryGetProperty("cache_read_input_tokens", out JsonElement cr) && cr.TryGetInt32(out int crv))
        {
            cacheReadTokens = crv;
        }

        if (u.TryGetProperty("cache_creation_input_tokens", out JsonElement cw) && cw.TryGetInt32(out int cwv))
        {
            cacheWriteTokens = cwv;
        }
    }

    private static string SerializeBlocks(List<BlockAccumulator> blocks)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (BlockAccumulator b in blocks)
            {
                if (string.IsNullOrEmpty(b.Type))
                {
                    continue;
                }

                w.WriteStartObject();
                w.WriteString("type", b.Type);
                switch (b.Type)
                {
                    case "text":
                        w.WriteString("text", b.Text.ToString());
                        break;

                    case "thinking":
                        w.WriteString("thinking", b.Thinking.ToString());
                        if (b.Signature.Length > 0)
                        {
                            w.WriteString("signature", b.Signature.ToString());
                        }

                        break;

                    case "redacted_thinking":
                        w.WriteString("data", b.Data ?? "");
                        break;

                    case "tool_use":
                        w.WriteString("id", b.Id ?? "");
                        w.WriteString("name", b.Name ?? "");
                        w.WritePropertyName("input");
                        string rawInput = b.InputJson.Length > 0 ? b.InputJson.ToString() : "{}";
                        using (JsonDocument inputDoc = JsonDocument.Parse(rawInput))
                        {
                            inputDoc.RootElement.WriteTo(w);
                        }

                        break;
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private sealed class BlockAccumulator
    {
        public string Type { get; set; } = "";
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Data { get; set; }
        public StringBuilder Text { get; } = new();
        public StringBuilder Thinking { get; } = new();
        public StringBuilder Signature { get; } = new();
        public StringBuilder InputJson { get; } = new();
    }
}
