using System.Runtime.CompilerServices;
using server.Modules.Assistant.Llm;

namespace server.UnitTests.TestDoubles;

/// <summary>
/// Model giả cho test (AI-1a): trả các lượt đã soạn sẵn theo thứ tự, ghi lại mọi request nhận được. Không gọi mạng, không tốn tiền,
/// chạy được trong CI. File này được dùng chung với project integration test (liên kết file), nên chỉ phụ thuộc vào code của server.
/// </summary>
internal sealed class FakeLlmClient : ILlmClient
{
    private readonly Queue<Func<LlmRequest, CancellationToken, IAsyncEnumerable<LlmEvent>>> script = new();
    private readonly List<LlmRequest> requests = [];

    /// <summary>Các request đã nhận, theo thứ tự (lịch sử được CHỤP tại thời điểm gọi để so sánh tiền tố).</summary>
    public IReadOnlyList<LlmRequest> Requests => requests;

    public int Remaining => script.Count;

    public FakeLlmClient Then(params LlmEvent[] events)
    {
        script.Enqueue((_, _) => ToAsync(events));
        return this;
    }

    /// <summary>Một lượt kết thúc bình thường chỉ gồm chữ.</summary>
    public FakeLlmClient ThenText(string text, string stopReason = "end_turn", LlmUsage? usage = null, string model = "fake-model")
        => Then(new TextDelta(text), Turn($"[{{\"type\":\"text\",\"text\":{System.Text.Json.JsonSerializer.Serialize(text)}}}]", stopReason, usage, model));

    /// <summary>Một lượt model gọi tool (có thể nhiều tool song song).</summary>
    public FakeLlmClient ThenToolUses(params (string Id, string Name, string InputJson)[] calls)
    {
        var blocks = string.Join(",", calls.Select(c => $"{{\"type\":\"tool_use\",\"id\":\"{c.Id}\",\"name\":\"{c.Name}\",\"input\":{c.InputJson}}}"));
        var events = new List<LlmEvent>();
        events.AddRange(calls.Select(c => new ToolUseStarted(c.Id, c.Name)));
        events.Add(Turn($"[{{\"type\":\"thinking\",\"thinking\":\"\",\"signature\":\"c2ln\"}},{blocks}]", "tool_use", null, "fake-model"));
        return Then(events.ToArray());
    }

    public FakeLlmClient ThenThrow(LlmException ex)
    {
        script.Enqueue((_, _) => Throw(ex));
        return this;
    }

    /// <summary>Lượt chạy bằng hàm tuỳ ý (để chặn giữa chừng, kiểm tra huỷ…).</summary>
    public FakeLlmClient ThenCustom(Func<LlmRequest, CancellationToken, IAsyncEnumerable<LlmEvent>> factory)
    {
        script.Enqueue(factory);
        return this;
    }

    public static TurnCompleted Turn(string rawContentJson, string stopReason, LlmUsage? usage = null, string model = "fake-model")
        => new(rawContentJson, stopReason, model, usage ?? new LlmUsage(1000, 100, 0, 0), 5);

    public IAsyncEnumerable<LlmEvent> StreamAsync(LlmRequest request, CancellationToken ct)
    {
        // Chụp bản sao lịch sử: ChatService tiếp tục thêm vào danh sách của nó sau đó.
        requests.Add(request with { History = request.History.ToList() });
        if (script.Count == 0)
        {
            throw new InvalidOperationException("FakeLlmClient hết lượt đã soạn — code gọi model nhiều hơn dự kiến.");
        }

        return script.Dequeue()(request, ct);
    }

    private static async IAsyncEnumerable<LlmEvent> ToAsync(IEnumerable<LlmEvent> events, [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (LlmEvent e in events)
        {
            ct.ThrowIfCancellationRequested();
            yield return e;
            await Task.Yield();
        }
    }

    private static async IAsyncEnumerable<LlmEvent> Throw(LlmException ex)
    {
        await Task.Yield();
        throw ex;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }
}
