using System.Text.Json;

namespace server.Modules.Assistant.Features.Tools;

/// <summary>
/// Kiểm tra lại tham số tool ở server (ADR-016 §6): <c>strict: true</c> đảm bảo đúng schema JSON,
/// còn lớp này đảm bảo giới hạn nghiệp vụ (độ dài, khoảng giá trị, enum, số phần tử, UUID).
/// </summary>
internal static class ToolInputValidator
{
    private static readonly HashSet<string> ValidPlatforms = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "macos", "linux", "ios", "android", "web",
    };

    public static bool TryGetRequiredString(
        JsonElement input,
        string propertyName,
        int minLength,
        int maxLength,
        out string value,
        out string? error)
    {
        value = "";
        error = null;

        if (!input.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.String)
        {
            error = $"Thiếu tham số '{propertyName}'.";
            return false;
        }

        string trimmed = (prop.GetString() ?? "").Trim();
        if (trimmed.Length < minLength || trimmed.Length > maxLength)
        {
            error = $"Tham số '{propertyName}' phải dài từ {minLength} đến {maxLength} ký tự.";
            return false;
        }

        value = trimmed;
        return true;
    }

    public static bool TryGetOptionalString(
        JsonElement input,
        string propertyName,
        int maxLength,
        out string? value,
        out string? error)
    {
        value = null;
        error = null;

        if (!input.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.String)
        {
            error = $"Tham số '{propertyName}' phải là chuỗi.";
            return false;
        }

        string trimmed = (prop.GetString() ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        if (trimmed.Length > maxLength)
        {
            error = $"Tham số '{propertyName}' không được vượt quá {maxLength} ký tự.";
            return false;
        }

        value = trimmed;
        return true;
    }

    public static bool TryGetOptionalPlatform(
        JsonElement input,
        string propertyName,
        out string? value,
        out string? error)
    {
        if (!TryGetOptionalString(input, propertyName, 20, out value, out error))
        {
            return false;
        }

        if (value is not null && !ValidPlatforms.Contains(value))
        {
            error = $"Nền tảng '{value}' không hợp lệ (chỉ chấp nhận windows, macos, linux, ios, android, web).";
            value = null;
            return false;
        }

        value = value?.ToLowerInvariant();
        return true;
    }

    public static bool TryGetOptionalNonNegativeLong(
        JsonElement input,
        string propertyName,
        out long? value,
        out string? error)
    {
        value = null;
        error = null;

        if (!input.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt64(out long parsed) || parsed < 0)
        {
            error = $"Tham số '{propertyName}' phải là số nguyên không âm.";
            return false;
        }

        value = parsed;
        return true;
    }

    public static bool TryGetBoundedInt(
        JsonElement input,
        string propertyName,
        int min,
        int max,
        int defaultValue,
        out int value,
        out string? error)
    {
        value = defaultValue;
        error = null;

        if (!input.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out int parsed) || parsed < min || parsed > max)
        {
            error = $"Tham số '{propertyName}' phải nằm trong khoảng {min}..{max}.";
            return false;
        }

        value = parsed;
        return true;
    }

    public static bool TryGetGuidList(
        JsonElement input,
        string propertyName,
        int minCount,
        int maxCount,
        out List<Guid> ids,
        out string? error)
    {
        ids = [];
        error = null;

        if (!input.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind != JsonValueKind.Array)
        {
            error = $"Thiếu danh sách '{propertyName}'.";
            return false;
        }

        int count = prop.GetArrayLength();
        if (count < minCount || count > maxCount)
        {
            error = $"Danh sách '{propertyName}' phải có từ {minCount} đến {maxCount} phần tử.";
            return false;
        }

        foreach (JsonElement item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out Guid id) || id == Guid.Empty)
            {
                error = $"Phần tử trong '{propertyName}' phải là UUID hợp lệ.";
                return false;
            }

            ids.Add(id);
        }

        return true;
    }
}
