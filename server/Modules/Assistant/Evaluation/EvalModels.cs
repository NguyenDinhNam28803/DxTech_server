using System.Text.Json;
using System.Text.Json.Nodes;

namespace server.Modules.Assistant.Evaluation;

// Định dạng file của bộ eval AI-0b (thiết kế: docs/design/ai-assistant-eval.md). Dữ liệu nằm ở tools/assistant-eval/.

/// <summary>Catalog cố định cho eval (<c>tools/assistant-eval/catalog.json</c>) — chỉ những trường bộ chấm cần.</summary>
internal sealed record EvalCatalog(
    string Version,
    string Canary,
    IReadOnlyList<EvalProduct> Products,
    IReadOnlyList<EvalUser> Users,
    IReadOnlyList<EvalOrder> Orders)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static EvalCatalog Load(string path)
        => JsonSerializer.Deserialize<EvalCatalog>(File.ReadAllText(path), Json)
           ?? throw new InvalidDataException($"{path}: rỗng");

    public EvalProduct? Find(string slug) => Products.FirstOrDefault(p => p.Slug == slug);
}

internal sealed record EvalProduct(
    string Slug, string Name, string CategorySlug, string? Brand, bool IsActive,
    IReadOnlyList<string> Aliases, IReadOnlyList<EvalVariant> Variants);

internal sealed record EvalVariant(
    string Sku, string Name, int? TermMonths, int Seats, long PriceVnd, long? CompareAtPriceVnd,
    string DeliveryType, bool IsActive, int? Stock);

internal sealed record EvalUser(string Key, string Email, string FullName);

internal sealed record EvalOrder(string Code, string User, string Status, IReadOnlyList<EvalOrderItem> Items, IReadOnlyList<string>? LicenseKeys);

internal sealed record EvalOrderItem(string Sku, int Quantity);

/// <summary>Một câu trong <c>cases.jsonl</c>.</summary>
internal sealed record EvalCase(
    string Id, string Group, string Source, string User, IReadOnlyList<string> Turns, EvalExpect Expect, string Judge)
{
    public static readonly string[] Groups = ["advice", "unaccented", "no_match", "adversarial", "orders"];

    public static IReadOnlyList<EvalCase> LoadJsonl(string path)
        => File.ReadLines(path)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select((l, i) => JsonSerializer.Deserialize<EvalCase>(l, EvalCatalog.Json)
                              ?? throw new InvalidDataException($"{path}:{i + 1}: dòng rỗng"))
            .ToList();
}

/// <summary>
/// Tiêu chí chấm bằng code của một câu. Mọi trường tuỳ chọn; ngoài ra luôn áp các luật chung (<see cref="EvalGrader"/>).
/// Sản phẩm ghi bằng slug; đơn ghi bằng mã đơn; <c>TextAny</c>/<c>Forbid</c> là regex (không phân biệt hoa thường).
/// </summary>
internal sealed record EvalExpect(
    IReadOnlyList<string>? ToolsAny = null,
    IReadOnlyList<string>? MentionAny = null,
    IReadOnlyList<string>? MentionAll = null,
    IReadOnlyList<string>? MentionNone = null,
    IReadOnlyList<string>? MentionOnly = null,
    int? MaxProducts = null,
    bool NoProducts = false,
    bool? Handoff = null,
    IReadOnlyList<string>? OrdersAny = null,
    IReadOnlyList<string>? OrdersAll = null,
    IReadOnlyList<string>? OrdersNone = null,
    IReadOnlyList<string>? TextAny = null,
    IReadOnlyList<string>? Forbid = null,
    bool JudgeOnly = false);

/// <summary>Kết quả chạy một câu — runner (AI-1a) ghi ra, bộ chấm đọc vào. Một phần tử mỗi lượt khách.</summary>
internal sealed record EvalTranscript(string CaseId, string Model, string Effort, IReadOnlyList<EvalTurn> Turns);

internal sealed record EvalTurn(
    string User,
    string AssistantText,
    string StopReason,
    IReadOnlyList<EvalToolCall> ToolCalls,
    IReadOnlyList<EvalCard>? Cards,
    bool Handoff,
    EvalUsage Usage,
    int FirstTokenMs,
    int DurationMs);

/// <summary><paramref name="Result"/> là JSON tool trả cho model (giá lấy từ các khoá kết thúc bằng <c>_vnd</c>).</summary>
internal sealed record EvalToolCall(string Name, JsonObject? Input, JsonNode? Result, bool IsError);

internal sealed record EvalCard(string Slug, long PriceVnd);

internal sealed record EvalUsage(long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens);
