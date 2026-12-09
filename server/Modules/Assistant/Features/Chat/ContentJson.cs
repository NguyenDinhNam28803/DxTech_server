using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using server.Modules.Assistant.Domain;
using server.Modules.Assistant.Features.Tools;

namespace server.Modules.Assistant.Features.Chat;

/// <summary>
/// Dựng và đọc content blocks (mảng JSON theo Messages API). Lượt do model trả được lưu NGUYÊN VĂN và không bao giờ đi qua đây
/// để ghi lại — chỉ ĐỌC (tìm <c>tool_use</c>, gom chữ hiển thị). Lượt do server dựng (tin khách, kết quả tool) mới được tạo ở đây.
/// </summary>
internal static class ContentJson
{
    private static readonly JsonWriterOptions Writer = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Tin khách: <c>[{"type":"text","text":"…"}]</c>. Luôn dạng mảng để mọi lượt có cùng hình dạng.</summary>
    public static string UserText(string text)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, Writer))
        {
            w.WriteStartArray();
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", text);
            w.WriteEndObject();
            w.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Lượt gửi kết quả tool: mỗi <c>tool_use</c> đúng một <c>tool_result</c>, cùng thứ tự; <c>is_error</c> chỉ ghi khi true.</summary>
    public static string ToolResults(IEnumerable<ToolRun> runs)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, Writer))
        {
            w.WriteStartArray();
            foreach (ToolRun run in runs)
            {
                w.WriteStartObject();
                w.WriteString("type", "tool_result");
                w.WriteString("tool_use_id", run.ToolUseId);
                w.WriteString("content", run.Outcome.ResultJson);
                if (run.Outcome.IsError)
                {
                    w.WriteBoolean("is_error", true);
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Các khối <c>tool_use</c> của một lượt model, theo thứ tự xuất hiện. Không phải mảng / hỏng ⇒ danh sách rỗng.</summary>
    public static IReadOnlyList<ToolUseBlock> ToolUses(string rawContentJson)
    {
        var result = new List<ToolUseBlock>();
        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawContentJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (JsonElement block in doc.RootElement.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object
                    && block.TryGetProperty("type", out JsonElement type) && type.GetString() == "tool_use"
                    && block.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String
                    && block.TryGetProperty("name", out JsonElement name) && name.ValueKind == JsonValueKind.String)
                {
                    JsonElement input = block.TryGetProperty("input", out JsonElement i) ? i.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
                    result.Add(new ToolUseBlock(id.GetString()!, name.GetString()!, input));
                }
            }
        }
        catch (JsonException)
        {
            // Nội dung không đọc được: coi như không có tool_use; vòng lặp xử lý như lượt thường.
        }

        return result;
    }

    /// <summary>Nối các khối <c>text</c> để hiển thị lại lịch sử (không bao giờ dựng request từ đây). Cắt ở <see cref="Message.DisplayTextMaxLength"/>.</summary>
    public static string? DisplayText(string rawContentJson)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawContentJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var sb = new StringBuilder();
            foreach (JsonElement block in doc.RootElement.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object
                    && block.TryGetProperty("type", out JsonElement type) && type.GetString() == "text"
                    && block.TryGetProperty("text", out JsonElement text) && text.ValueKind == JsonValueKind.String)
                {
                    sb.Append(text.GetString());
                }
            }

            if (sb.Length == 0)
            {
                return null;
            }

            return sb.Length > Message.DisplayTextMaxLength ? sb.ToString(0, Message.DisplayTextMaxLength) : sb.ToString();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal sealed record ToolUseBlock(string Id, string Name, JsonElement Input);
