using System.Text.Json;
using System.Text.Json.Nodes;
using server.Modules.Assistant.Llm;

namespace server.Modules.Assistant.Features.Tools;

internal enum ToolParamKind
{
    /// <summary>Chuỗi; <c>Min</c>/<c>Max</c> là độ dài.</summary>
    String,

    /// <summary>Số nguyên; <c>Min</c>/<c>Max</c> là khoảng giá trị.</summary>
    Integer,

    /// <summary>Mảng uuid; <c>Min</c>/<c>Max</c> là số phần tử.</summary>
    UuidArray,
}

/// <summary>
/// Một tham số của tool. MỘT nguồn cho cả hai việc: dựng JSON Schema gửi model và kiểm tra lại ở server
/// (<see cref="ToolDefinition.Validate"/>) — để schema và bộ kiểm tra không bao giờ lệch nhau.
/// </summary>
internal sealed record ToolParam(
    string Name,
    ToolParamKind Kind,
    string Description,
    bool Required = false,
    long? Min = null,
    long? Max = null,
    string[]? Enum = null);

/// <summary>
/// Định nghĩa tool (ADR-016 §6). Schema chỉ dùng tập con JSON Schema mà chế độ <c>strict</c> chấp nhận (type, enum, items,
/// required, additionalProperties) — các giới hạn độ dài/khoảng giá trị được ghi vào mô tả cho model đọc và ÉP lại ở server.
/// <c>strict</c> đảm bảo đúng dạng, không đảm bảo đúng nghiệp vụ.
/// </summary>
internal sealed record ToolDefinition(string Name, string Description, IReadOnlyList<ToolParam> Params)
{
    public const int MaxNameLength = 64;

    public LlmTool ToLlmTool() => new(Name, Description, BuildSchema().ToJsonString());

    internal JsonObject BuildSchema()
    {
        var properties = new JsonObject();
        foreach (ToolParam p in Params)
        {
            var prop = new JsonObject();
            switch (p.Kind)
            {
                case ToolParamKind.String:
                    prop["type"] = "string";
                    if (p.Enum is not null)
                    {
                        prop["enum"] = new JsonArray(p.Enum.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray());
                    }

                    break;
                case ToolParamKind.Integer:
                    prop["type"] = "integer";
                    break;
                case ToolParamKind.UuidArray:
                    prop["type"] = "array";
                    prop["items"] = new JsonObject { ["type"] = "string", ["format"] = "uuid" };
                    break;
            }

            prop["description"] = p.Description + RangeHint(p);
            properties[p.Name] = prop;
        }

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray(Params.Where(p => p.Required).Select(p => (JsonNode)JsonValue.Create(p.Name)!).ToArray()),
            ["additionalProperties"] = false,
        };
    }

    private static string RangeHint(ToolParam p) => (p.Kind, p.Min, p.Max) switch
    {
        (ToolParamKind.String, { } lo, { } hi) => $" ({lo}-{hi} characters)",
        (ToolParamKind.Integer, { } lo, { } hi) => $" (integer {lo}-{hi})",
        (ToolParamKind.Integer, { } lo, null) => $" (integer >= {lo})",
        (ToolParamKind.UuidArray, { } lo, { } hi) => $" ({lo}-{hi} items)",
        _ => "",
    };

    /// <summary>
    /// Kiểm tra lại tham số do model gửi — không tin <c>strict</c>. Trả lỗi bằng tiếng Việt (một câu mỗi lỗi) để đưa lại cho
    /// model qua <c>tool_result</c> với <c>is_error</c>; model tự sửa tham số và gọi lại.
    /// </summary>
    public ToolInputResult Validate(JsonElement input)
    {
        var errors = new List<string>();
        if (input.ValueKind != JsonValueKind.Object)
        {
            return new ToolInputResult(null, ["Tham số của tool phải là một đối tượng JSON."]);
        }

        HashSet<string> known = Params.Select(p => p.Name).ToHashSet();
        foreach (JsonProperty prop in input.EnumerateObject())
        {
            if (!known.Contains(prop.Name))
            {
                errors.Add($"Tham số '{prop.Name}' không tồn tại.");
            }
        }

        var values = new Dictionary<string, object>();
        foreach (ToolParam p in Params)
        {
            if (!input.TryGetProperty(p.Name, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
            {
                if (p.Required)
                {
                    errors.Add($"Thiếu tham số bắt buộc '{p.Name}'.");
                }

                continue;
            }

            switch (p.Kind)
            {
                case ToolParamKind.String:
                    ValidateString(p, el, values, errors);
                    break;
                case ToolParamKind.Integer:
                    ValidateInteger(p, el, values, errors);
                    break;
                case ToolParamKind.UuidArray:
                    ValidateUuidArray(p, el, values, errors);
                    break;
            }
        }

        return errors.Count > 0 ? new ToolInputResult(null, errors) : new ToolInputResult(new ValidatedInput(values), []);
    }

    private static void ValidateString(ToolParam p, JsonElement el, Dictionary<string, object> values, List<string> errors)
    {
        if (el.ValueKind != JsonValueKind.String)
        {
            errors.Add($"'{p.Name}' phải là chuỗi.");
            return;
        }

        string s = el.GetString()!.Trim();
        if (p.Min is { } lo && s.Length < lo)
        {
            errors.Add($"'{p.Name}' phải có ít nhất {lo} ký tự.");
        }
        else if (p.Max is { } hi && s.Length > hi)
        {
            errors.Add($"'{p.Name}' tối đa {hi} ký tự.");
        }
        else if (p.Enum is not null && !p.Enum.Contains(s))
        {
            errors.Add($"'{p.Name}' phải là một trong: {string.Join(", ", p.Enum)}.");
        }
        else
        {
            values[p.Name] = s;
        }
    }

    private static void ValidateInteger(ToolParam p, JsonElement el, Dictionary<string, object> values, List<string> errors)
    {
        // Model đôi khi gửi 3.0 — chấp nhận nếu đúng là số nguyên; 3.5 thì không.
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDecimal(out decimal d) || d != decimal.Truncate(d) || d < long.MinValue || d > long.MaxValue)
        {
            errors.Add($"'{p.Name}' phải là số nguyên.");
            return;
        }

        long n = (long)d;
        if (p.Min is { } lo && n < lo)
        {
            errors.Add($"'{p.Name}' phải từ {lo} trở lên.");
        }
        else if (p.Max is { } hi && n > hi)
        {
            errors.Add($"'{p.Name}' tối đa {hi}.");
        }
        else
        {
            values[p.Name] = n;
        }
    }

    private static void ValidateUuidArray(ToolParam p, JsonElement el, Dictionary<string, object> values, List<string> errors)
    {
        if (el.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"'{p.Name}' phải là mảng.");
            return;
        }

        var ids = new List<Guid>();
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out Guid id) || id == Guid.Empty)
            {
                errors.Add($"'{p.Name}' chỉ được chứa uuid hợp lệ.");
                return;
            }

            if (!ids.Contains(id))
            {
                ids.Add(id);
            }
        }

        // Đếm SAU khi bỏ trùng: gửi hai lần cùng một id không tính là "so sánh hai gói".
        if (p.Min is { } lo && ids.Count < lo)
        {
            errors.Add($"'{p.Name}' phải có ít nhất {lo} phần tử khác nhau.");
        }
        else if (p.Max is { } hi && ids.Count > hi)
        {
            errors.Add($"'{p.Name}' tối đa {hi} phần tử.");
        }
        else
        {
            values[p.Name] = ids;
        }
    }
}

/// <summary>Kết quả kiểm tra: <see cref="Input"/> khác null ⇔ <see cref="Errors"/> rỗng.</summary>
internal sealed record ToolInputResult(ValidatedInput? Input, IReadOnlyList<string> Errors)
{
    public bool IsValid => Input is not null;
}

/// <summary>Tham số đã qua kiểm tra, kiểu hoá sẵn — tool không phải đọc JSON thô.</summary>
internal sealed class ValidatedInput(IReadOnlyDictionary<string, object> values)
{
    public string? String(string name) => values.TryGetValue(name, out object? v) ? (string)v : null;

    public long? Long(string name) => values.TryGetValue(name, out object? v) ? (long)v : null;

    public IReadOnlyList<Guid> Guids(string name) => values.TryGetValue(name, out object? v) ? (IReadOnlyList<Guid>)v : [];
}
