using System.Text.Encodings.Web;
using System.Text.Json;

namespace server.Modules.Assistant.Features.Tools;

/// <summary>
/// JSON trả cho model: khoá snake_case (số tiền kết thúc bằng <c>_vnd</c> — bộ chấm eval dựa vào quy ước này), bỏ giá trị null,
/// KHÔNG escape tiếng Việt (escape <c>\uXXXX</c> làm tốn token và khó đọc khi xem log).
/// </summary>
internal static class ToolJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}
