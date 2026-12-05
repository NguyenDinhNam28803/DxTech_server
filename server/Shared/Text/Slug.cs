using System.Globalization;
using System.Text;

namespace server.Shared.Text;

/// <summary>Sinh slug URL từ tên tiếng Việt: "Microsoft 365 Gia đình" → "microsoft-365-gia-dinh".</summary>
public static class Slug
{
    public const int MaxLength = 100;

    /// <summary>Bỏ dấu (kể cả đ/Đ), chữ thường, mọi ký tự khác chữ/số thành một dấu gạch ngang; rỗng nếu không còn gì.</summary>
    public static string From(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string decomposed = text.Replace('đ', 'd').Replace('Đ', 'D').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        bool dash = false;
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            char lower = char.ToLowerInvariant(c);
            if (lower is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                sb.Append(lower);
                dash = false;
            }
            else if (!dash && sb.Length > 0)
            {
                sb.Append('-');
                dash = true;
            }
        }

        string slug = sb.ToString().Trim('-');
        return slug.Length <= MaxLength ? slug : slug[..MaxLength].TrimEnd('-');
    }
}
