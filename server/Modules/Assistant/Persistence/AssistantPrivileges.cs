namespace server.Modules.Assistant.Persistence;

/// <summary>
/// Thu hồi quyền thừa của role <c>dxtechs_app</c> trên schema <c>assistant</c> (ADR-016 §5, thiết kế mục 2.6):
/// <list type="bullet">
/// <item><c>messages</c>, <c>tool_calls</c>: chỉ thêm — lịch sử hội thoại không được sửa/xoá từng dòng (sửa lịch sử làm hỏng
/// preserved thinking và xoá dấu vết). Xoá theo hạn đi qua <c>DELETE</c> trên <c>conversations</c> + <c>ON DELETE CASCADE</c>.</item>
/// <item><c>feedback</c>, <c>usage_daily</c>: được sửa (đổi đánh giá, cộng dồn), không xoá lẻ.</item>
/// <item><c>conversations</c>: được UPDATE (khoá busy, trạng thái, đếm lượt) và DELETE (job xoá theo hạn).</item>
/// </list>
/// Chạy ở migration (lần tạo bảng) VÀ ở <c>deploy/postgres/roles.sql</c> mục 5e (mỗi lần deploy, vì mục 5 cấp lại quyền cho mọi
/// bảng). Hai bản phải giống hệt — test so sánh.
/// </summary>
internal static class AssistantPrivileges
{
    public const string Sql = """
        DO $assistant$
        BEGIN
          IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dxtechs_app') THEN
            REVOKE UPDATE, DELETE, TRUNCATE ON assistant.messages, assistant.tool_calls FROM dxtechs_app;
            REVOKE DELETE, TRUNCATE ON assistant.feedback, assistant.usage_daily FROM dxtechs_app;
            REVOKE TRUNCATE ON assistant.conversations FROM dxtechs_app;
          END IF;
        END
        $assistant$;
        """;
}
