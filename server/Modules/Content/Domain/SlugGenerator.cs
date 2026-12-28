using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace server.Modules.Content.Domain;

internal static partial class SlugGenerator
{
    [GeneratedRegex("-{2,}")]
    private static partial Regex MultiDashRegex();

    public static string FromText(string? input, string fallback = "bai-viet")
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return fallback;
        }

        string normalized = input.Trim()
            .Replace('đ', 'd')
            .Replace('Đ', 'd')
            .Normalize(NormalizationForm.FormD);

        var sb = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            char lower = char.ToLowerInvariant(c);
            if (lower is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                sb.Append(lower);
            }
            else
            {
                sb.Append('-');
            }
        }

        string slug = MultiDashRegex().Replace(sb.ToString(), "-").Trim('-');
        if (slug.Length > 135)
        {
            slug = slug[..135].TrimEnd('-');
        }

        return string.IsNullOrEmpty(slug) ? fallback : slug;
    }
}
