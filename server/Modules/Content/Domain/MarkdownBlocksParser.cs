using System.Text.Json;
using System.Text.RegularExpressions;

namespace server.Modules.Content.Domain;

/// <summary>
/// Chuyển đổi văn bản Markdown (từ API tích hợp ngoài như n8n, Make, AI agent hoặc phản hồi dự phòng)
/// sang mảng khối JSON hợp lệ theo whitelist của <see cref="ContentBlocks"/> (không HTML).
/// Hỗ trợ: <c>## H2</c>, <c>### H3</c>, danh sách <c>- </c> / <c>1. </c>, trích dẫn <c>&gt; </c>,
/// ghi chú <c>&gt; [!INFO]</c> / <c>&gt; [!WARN]</c>, hỏi đáp <c>Q: ... / A: ...</c>, và định dạng inline
/// <c>**đậm**</c>, <c>*nghiêng*</c>, <c>[chữ](/duong-dan)</c> hoặc <c>[chữ](https://...)</c>.
/// </summary>
internal static partial class MarkdownBlocksParser
{
    [GeneratedRegex(@"^(\d+)\.\s+(.+)$")]
    private static partial Regex OrderedItemRegex();

    [GeneratedRegex(@"^[-*+]\s+(.+)$")]
    private static partial Regex UnorderedItemRegex();

    [GeneratedRegex(@"(\*\*[^*\n]+\*\*|\*[^*\n]+\*|\[[^\]\n]+\]\([^)\s]+\))")]
    private static partial Regex InlineTokenRegex();

    public static string ToBlocksJson(string markdown)
    {
        var blocks = new List<object>();
        int nextId = 1;
        string NextBlockId() => $"b{nextId++}";

        string normalized = (markdown ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        int i = 0;
        while (i < lines.Length)
        {
            string trimmed = lines[i].Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith("```"))
            {
                i++;
                continue;
            }

            // Tiêu đề H1/H2/H3 (H1 tự hạ xuống H2 vì bài viết đã có H1 ở tiêu đề chính)
            if (trimmed.StartsWith('#'))
            {
                int hashes = 0;
                while (hashes < trimmed.Length && trimmed[hashes] == '#')
                {
                    hashes++;
                }

                string headingText = StripInlineMarkers(trimmed[hashes..].Trim());
                if (!string.IsNullOrWhiteSpace(headingText))
                {
                    int level = hashes >= 3 ? 3 : 2;
                    blocks.Add(new
                    {
                        id = NextBlockId(),
                        type = "heading",
                        level,
                        text = Truncate(headingText, 200),
                    });
                }

                i++;
                continue;
            }

            // Callout hoặc Quote (> ...)
            if (trimmed.StartsWith('>'))
            {
                var quoteLines = new List<string>();
                while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                {
                    string qLine = lines[i].TrimStart()[1..].Trim();
                    if (!string.IsNullOrEmpty(qLine))
                    {
                        quoteLines.Add(qLine);
                    }

                    i++;
                }

                if (quoteLines.Count > 0)
                {
                    string first = quoteLines[0];
                    if (first.StartsWith("[!INFO]", StringComparison.OrdinalIgnoreCase)
                        || first.StartsWith("[!TIP]", StringComparison.OrdinalIgnoreCase)
                        || first.StartsWith("[!NOTE]", StringComparison.OrdinalIgnoreCase)
                        || first.StartsWith("[!WARN", StringComparison.OrdinalIgnoreCase))
                    {
                        bool warn = first.StartsWith("[!WARN", StringComparison.OrdinalIgnoreCase);
                        int closeBracket = first.IndexOf(']');
                        string restFirst = closeBracket >= 0 ? first[(closeBracket + 1)..].Trim() : "";
                        string body = string.Join(" ", new[] { restFirst }.Concat(quoteLines.Skip(1)).Where(s => s.Length > 0));
                        if (!string.IsNullOrWhiteSpace(body))
                        {
                            blocks.Add(new
                            {
                                id = NextBlockId(),
                                type = "callout",
                                tone = warn ? "warn" : "info",
                                spans = ParseSpans(Truncate(body, 4000)),
                            });
                        }
                    }
                    else
                    {
                        string? cite = null;
                        if (quoteLines.Count > 1 && (quoteLines[^1].StartsWith("—") || quoteLines[^1].StartsWith("--")))
                        {
                            cite = Truncate(quoteLines[^1].TrimStart('—', '-', ' '), 200);
                            quoteLines.RemoveAt(quoteLines.Count - 1);
                        }

                        string quoteBody = string.Join(" ", quoteLines);
                        if (!string.IsNullOrWhiteSpace(quoteBody))
                        {
                            blocks.Add(new
                            {
                                id = NextBlockId(),
                                type = "quote",
                                spans = ParseSpans(Truncate(quoteBody, 4000)),
                                cite = string.IsNullOrWhiteSpace(cite) ? null : cite,
                            });
                        }
                    }
                }

                continue;
            }

            // Danh sách không thứ tự
            Match ulMatch = UnorderedItemRegex().Match(trimmed);
            if (ulMatch.Success)
            {
                var items = new List<IReadOnlyList<object>>();
                while (i < lines.Length)
                {
                    Match m = UnorderedItemRegex().Match(lines[i].Trim());
                    if (!m.Success)
                    {
                        break;
                    }

                    string itemText = m.Groups[1].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(itemText) && items.Count < ContentBlocks.MaxListItems)
                    {
                        items.Add(ParseSpans(Truncate(itemText, 2000)));
                    }

                    i++;
                }

                if (items.Count > 0)
                {
                    blocks.Add(new { id = NextBlockId(), type = "list", ordered = false, items });
                }

                continue;
            }

            // Danh sách đánh số
            Match olMatch = OrderedItemRegex().Match(trimmed);
            if (olMatch.Success)
            {
                var items = new List<IReadOnlyList<object>>();
                while (i < lines.Length)
                {
                    Match m = OrderedItemRegex().Match(lines[i].Trim());
                    if (!m.Success)
                    {
                        break;
                    }

                    string itemText = m.Groups[2].Value.Trim();
                    if (!string.IsNullOrWhiteSpace(itemText) && items.Count < ContentBlocks.MaxListItems)
                    {
                        items.Add(ParseSpans(Truncate(itemText, 2000)));
                    }

                    i++;
                }

                if (items.Count > 0)
                {
                    blocks.Add(new { id = NextBlockId(), type = "list", ordered = true, items });
                }

                continue;
            }

            // Hỏi - Đáp nhanh dạng "Q: ... / A: ..." hoặc "Hỏi: ... / Đáp: ..."
            if ((trimmed.StartsWith("Q:", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("Hỏi:", StringComparison.OrdinalIgnoreCase))
                && i + 1 < lines.Length)
            {
                string nextLine = lines[i + 1].Trim();
                if (nextLine.StartsWith("A:", StringComparison.OrdinalIgnoreCase) || nextLine.StartsWith("Đáp:", StringComparison.OrdinalIgnoreCase))
                {
                    string q = StripInlineMarkers(trimmed[(trimmed.IndexOf(':') + 1)..].Trim());
                    string a = nextLine[(nextLine.IndexOf(':') + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(q) && !string.IsNullOrWhiteSpace(a))
                    {
                        blocks.Add(new
                        {
                            id = NextBlockId(),
                            type = "faq",
                            question = Truncate(q, 300),
                            answer = ParseSpans(Truncate(a, 4000)),
                        });
                        i += 2;
                        continue;
                    }
                }
            }

            // Đoạn văn thường: gộp các dòng liền nhau tới dòng trống hoặc khối đặc biệt
            var paraLines = new List<string> { trimmed };
            i++;
            while (i < lines.Length)
            {
                string peek = lines[i].Trim();
                if (string.IsNullOrEmpty(peek)
                    || peek.StartsWith('#')
                    || peek.StartsWith('>')
                    || peek.StartsWith("```")
                    || UnorderedItemRegex().IsMatch(peek)
                    || OrderedItemRegex().IsMatch(peek))
                {
                    break;
                }

                paraLines.Add(peek);
                i++;
            }

            string paraText = string.Join(" ", paraLines);
            if (!string.IsNullOrWhiteSpace(paraText))
            {
                blocks.Add(new
                {
                    id = NextBlockId(),
                    type = "paragraph",
                    spans = ParseSpans(Truncate(paraText, 4500)),
                });
            }
        }

        return JsonSerializer.Serialize(blocks);
    }

    public static IReadOnlyList<object> ParseSpans(string input)
    {
        var spans = new List<object>();
        if (string.IsNullOrWhiteSpace(input))
        {
            spans.Add(new { text = " " });
            return spans;
        }

        int pos = 0;
        foreach (Match m in InlineTokenRegex().Matches(input))
        {
            if (m.Index > pos)
            {
                AddTextSpan(spans, input[pos..m.Index]);
            }

            string tok = m.Value;
            if (tok.StartsWith("**") && tok.EndsWith("**") && tok.Length > 4)
            {
                string inner = tok[2..^2];
                if (inner.Length > 0)
                {
                    spans.Add(new { text = Truncate(inner, ContentBlocks.MaxSpanChars), bold = true });
                }
            }
            else if (tok.StartsWith('*') && tok.EndsWith('*') && tok.Length > 2)
            {
                string inner = tok[1..^1];
                if (inner.Length > 0)
                {
                    spans.Add(new { text = Truncate(inner, ContentBlocks.MaxSpanChars), italic = true });
                }
            }
            else if (tok.StartsWith('['))
            {
                int closeText = tok.IndexOf("](", StringComparison.Ordinal);
                if (closeText > 1 && tok.EndsWith(')'))
                {
                    string linkText = tok[1..closeText];
                    string href = tok[(closeText + 2)..^1].Trim();
                    if (linkText.Length > 0 && ContentBlocks.IsSafeHref(href))
                    {
                        spans.Add(new { text = Truncate(linkText, ContentBlocks.MaxSpanChars), href });
                    }
                    else
                    {
                        AddTextSpan(spans, linkText);
                    }
                }
            }

            pos = m.Index + m.Length;
            if (spans.Count >= ContentBlocks.MaxSpans - 1)
            {
                break;
            }
        }

        if (pos < input.Length && spans.Count < ContentBlocks.MaxSpans)
        {
            AddTextSpan(spans, input[pos..]);
        }

        if (spans.Count == 0)
        {
            spans.Add(new { text = Truncate(input.Trim(), ContentBlocks.MaxSpanChars) });
        }

        return spans;
    }

    private static void AddTextSpan(List<object> spans, string raw)
    {
        if (raw.Length == 0)
        {
            return;
        }

        spans.Add(new { text = Truncate(raw, ContentBlocks.MaxSpanChars) });
    }

    private static string StripInlineMarkers(string text)
        => text.Replace("**", "").Replace("*", "").Trim();

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..max].TrimEnd();
}
