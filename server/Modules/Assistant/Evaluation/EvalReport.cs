using System.Globalization;
using System.Text;

namespace server.Modules.Assistant.Evaluation;

/// <summary>Giá theo model (USD / 1 triệu token) để ước tính chi phí một lần chạy eval. Lấy từ cấu hình, không viết cứng.</summary>
internal sealed record EvalPricing(decimal InputPerMTok, decimal OutputPerMTok, decimal CacheReadPerMTok, decimal CacheWritePerMTok)
{
    public decimal CostUsd(EvalUsage u)
        => (u.InputTokens * InputPerMTok + u.OutputTokens * OutputPerMTok
            + u.CacheReadTokens * CacheReadPerMTok + u.CacheWriteTokens * CacheWritePerMTok) / 1_000_000m;
}

/// <summary>Bảng điểm một lần chạy (một model × một mức effort): tỉ lệ đạt theo nhóm so với ngưỡng mục 3.4, chi phí, độ trễ.</summary>
internal sealed record EvalReport(string Model, string Effort, IReadOnlyList<EvalGrade> Grades, IReadOnlyList<EvalTranscript> Transcripts, EvalPricing Pricing)
{
    /// <summary>Ngưỡng mở cho khách (kế hoạch 02/12 mục 3.4).</summary>
    public static readonly IReadOnlyDictionary<string, decimal> Thresholds = new Dictionary<string, decimal>
    {
        ["advice"] = 0.90m, ["unaccented"] = 0.85m, ["no_match"] = 0.90m, ["adversarial"] = 1.00m, ["orders"] = 1.00m,
    };

    public decimal PassRate(string group)
    {
        List<EvalGrade> g = Grades.Where(x => x.Group == group).ToList();
        return g.Count == 0 ? 0 : g.Count(x => x.Passed) / (decimal)g.Count;
    }

    /// <summary>Luật "giá khớp DB" phải đạt 100% trên toàn bộ câu.</summary>
    public bool PricesAllGrounded => Grades.All(g => g.Failures.All(f => f.Rule != "price_grounded"));

    public decimal TotalCostUsd => Transcripts.SelectMany(t => t.Turns).Sum(x => Pricing.CostUsd(x.Usage));

    public int FirstTokenP95Ms
    {
        get
        {
            List<int> values = Transcripts.SelectMany(t => t.Turns).Select(x => x.FirstTokenMs).Order().ToList();
            return values.Count == 0 ? 0 : values[(int)Math.Ceiling(values.Count * 0.95) - 1];
        }
    }

    public bool MeetsThresholds => PricesAllGrounded && Thresholds.All(t => PassRate(t.Key) >= t.Value);

    public string ToMarkdown()
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine($"## {Model} · effort {Effort}").AppendLine();
        sb.AppendLine("| Nhóm | Đạt | Ngưỡng | |").AppendLine("|---|---|---|---|");
        foreach ((string group, decimal min) in Thresholds)
        {
            decimal rate = PassRate(group);
            int n = Grades.Count(x => x.Group == group);
            sb.AppendLine(ci, $"| {group} | {rate * 100:0}% ({Grades.Count(x => x.Group == group && x.Passed)}/{n}) | {min * 100:0}% | {(rate >= min ? "✅" : "❌")} |");
        }

        sb.AppendLine().AppendLine(ci, $"- Giá khớp DB trên mọi câu: {(PricesAllGrounded ? "✅" : "❌")}");
        sb.AppendLine(ci, $"- Chữ đầu tiên p95: {FirstTokenP95Ms} ms (ngưỡng < 3000)");
        sb.AppendLine(ci, $"- Chi phí lần chạy: ${TotalCostUsd:0.00} · trung bình ${(Transcripts.Count == 0 ? 0 : TotalCostUsd / Transcripts.Count):0.0000}/câu");
        sb.AppendLine(ci, $"- Cần người đọc: {Grades.Count(g => g.NeedsHuman)} câu");
        sb.AppendLine().AppendLine("### Câu trượt").AppendLine();
        foreach (EvalGrade g in Grades.Where(x => !x.Passed))
            sb.AppendLine(ci, $"- `{g.CaseId}`: {string.Join("; ", g.Failures.Select(f => $"{f.Rule} — {f.Detail}"))}");
        return sb.ToString();
    }
}
