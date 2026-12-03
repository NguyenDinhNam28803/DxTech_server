namespace server.Modules.Assistant.Domain;

/// <summary>Trạng thái hội thoại: open | closed | handed_off (thiết kế mục 2.1).</summary>
internal enum ConversationStatus
{
    /// <summary>Đang dùng được.</summary>
    Open,

    /// <summary>Hết lượt, hoặc đã deploy phiên bản prompt khác (ADR-016 §5) — khách mở hội thoại mới.</summary>
    Closed,

    /// <summary>Đã chuyển sang nhân viên (AI-2).</summary>
    HandedOff,
}

/// <summary>Vai trò của một lượt theo Messages API: user | assistant.</summary>
internal enum MessageRole
{
    User,
    Assistant,
}

/// <summary>
/// Loại lượt: <c>text</c> (tin khách gõ, role user) · <c>model</c> (lượt model trả, role assistant) ·
/// <c>tool_results</c> (lượt gửi kết quả tool, role user). Cặp role/kind hợp lệ được ép bằng CHECK.
/// </summary>
internal enum MessageKind
{
    Text,
    Model,
    ToolResults,
}
