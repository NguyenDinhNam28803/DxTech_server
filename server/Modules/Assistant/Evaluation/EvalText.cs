using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace server.Modules.Assistant.Evaluation;

/// <summary>Xử lý chữ cho bộ chấm: bỏ dấu tiếng Việt, tách số tiền VND trong câu trả lời.</summary>
internal static partial class EvalText
{
    /// <summary>Chữ thường, bỏ dấu (đ → d), mọi ký tự không phải chữ/số thành một khoảng trắng; có khoảng trắng hai đầu.</summary>
    public static string Normalize(string text)
    {
        string decomposed = text.ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length + 2).Append(' ');
        bool space = true;
        foreach (char ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                space = false;
            }
            else if (!space)
            {
                sb.Append(' ');
                space = true;
            }
        }

        if (!space) sb.Append(' ');
        return sb.ToString();
    }

    /// <summary>
    /// Mọi số tiền VND trong chữ: "1.090.000 ₫", "1,090,000đ", "490.000 VND", "490k", "490 nghìn", "1,35 triệu", "1.2tr",
    /// và số có dấu chấm ngăn nghìn đứng một mình ("1.380.000"). Số trần không đơn vị ("12 tháng", "3 thiết bị") bỏ qua.
    /// </summary>
    public static IReadOnlyList<long> VndAmounts(string text)
    {
        var amounts = new List<long>();
        var taken = new List<(int Start, int End)>();

        void Add(Match m, long value)
        {
            if (taken.Any(t => m.Index < t.End && t.Start < m.Index + m.Length)) return;
            taken.Add((m.Index, m.Index + m.Length));
            amounts.Add(value);
        }

        foreach (Match m in Scaled().Matches(text))
        {
            decimal number = decimal.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
            string unit = m.Groups[2].Value.ToLowerInvariant();
            decimal scale = unit is "k" or "nghìn" or "ngàn" or "ngh" ? 1_000m : 1_000_000m;
            Add(m, (long)Math.Round(number * scale));
        }

        foreach (Match m in WithCurrency().Matches(text))
        {
            Add(m, long.Parse(Regex.Replace(m.Groups[1].Value, "[.,  ]", ""), CultureInfo.InvariantCulture));
        }

        foreach (Match m in Grouped().Matches(text))
        {
            Add(m, long.Parse(m.Value.Replace(".", ""), CultureInfo.InvariantCulture));
        }

        return amounts;
    }

    // 1,35 triệu · 1.2tr · 490k · 490 nghìn — số có tối đa 3 chữ số phần nguyên và 1–2 chữ số thập phân.
    [GeneratedRegex(@"(?<![\d.,])(\d{1,3}(?:[.,]\d{1,2})?)\s*(triệu|tr|k|nghìn|ngàn)(?![\p{L}\d])", RegexOptions.IgnoreCase)]
    private static partial Regex Scaled();

    // 1.090.000 ₫ · 1,090,000đ · 490000 VND · 1 090 000 đồng
    [GeneratedRegex(@"(?<![\d.,])(\d{1,3}(?:[.,  ]\d{3})+|\d{4,})\s*(₫|đồng|đ|vnđ|vnd)(?![\p{L}])", RegexOptions.IgnoreCase)]
    private static partial Regex WithCurrency();

    // 1.380.000 đứng một mình (dấu chấm ngăn nghìn là cách viết tiền phổ biến) — không bắt 12.5 hay 2.0
    [GeneratedRegex(@"(?<![\d.,])\d{1,3}(?:\.\d{3})+(?![\d.,]*\d)")]
    private static partial Regex Grouped();
}
