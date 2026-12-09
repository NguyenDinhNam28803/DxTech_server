using server.Modules.Assistant.Features.Chat;
using server.Modules.Assistant.Features.Tools;

namespace server.UnitTests.TestDoubles;

/// <summary>Nơi nhận sự kiện của test: ghi lại theo thứ tự để so sánh.</summary>
internal sealed class RecordingChatSink : IChatSink
{
    public List<string> Events { get; } = [];
    public List<ProductCard> Cards { get; } = [];
    public string Text => string.Concat(Events.Where(e => e.StartsWith("delta:", StringComparison.Ordinal)).Select(e => e[6..]));
    public Guid? ConversationId { get; private set; }

    public Task StartedAsync(Guid conversationId, Guid userMessageId, CancellationToken ct)
    {
        ConversationId = conversationId;
        Events.Add("started");
        return Task.CompletedTask;
    }

    public Task StatusAsync(string text, CancellationToken ct) { Events.Add("status:" + text); return Task.CompletedTask; }

    public Task DeltaAsync(string text, CancellationToken ct) { Events.Add("delta:" + text); return Task.CompletedTask; }

    public Task CardAsync(ProductCard card, CancellationToken ct) { Cards.Add(card); Events.Add("card:" + card.Slug); return Task.CompletedTask; }

    public Task HandoffAsync(string summary, CancellationToken ct) { Events.Add("handoff:" + summary); return Task.CompletedTask; }

    public Task NoticeAsync(string code, string text, CancellationToken ct) { Events.Add("notice:" + code); return Task.CompletedTask; }
}
