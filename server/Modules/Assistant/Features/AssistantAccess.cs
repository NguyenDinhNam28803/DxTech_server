using System.Security.Claims;
using Microsoft.Extensions.Options;

namespace server.Modules.Assistant.Features;

/// <summary>
/// Ai được thấy trợ lý. Một chỗ duy nhất quyết định cho cả endpoint chat, lịch sử, feedback và <c>status</c>, để widget
/// (hiện/ẩn) và server (cho/không cho) không thể lệch nhau.
/// </summary>
internal sealed class AssistantAccess(IOptions<AssistantOptions> options)
{
    private const string RoleClaim = "role";

    public bool Enabled => options.Value.Enabled;

    /// <summary>Khách ẩn danh không bao giờ dùng được (B22: bắt buộc đăng nhập); <c>AllowedRoles</c> rỗng = mọi vai trò.</summary>
    public bool Allows(ClaimsPrincipal? user)
    {
        AssistantOptions o = options.Value;
        if (!o.Enabled || user?.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        if (o.AllowedRoles.Length == 0)
        {
            return true;
        }

        string? role = user.FindFirstValue(RoleClaim);
        return role is not null && o.AllowedRoles.Contains(role, StringComparer.Ordinal);
    }

    /// <summary>
    /// Khách chưa đăng nhập: chỉ báo "bật" khi mọi vai trò đều được dùng — nếu giới hạn theo vai trò thì chưa biết được, ẩn widget cho tới khi đăng nhập
    /// (web hỏi lại <c>status</c> sau khi đăng nhập).
    /// </summary>
    public bool EnabledForAnonymous => options.Value.Enabled && options.Value.AllowedRoles.Length == 0;

    public string Notice()
        => $"Trợ lý AI có thể trả lời chưa chính xác — hãy kiểm tra giá và điều kiện trên trang sản phẩm. Nội dung trò chuyện được lưu {options.Value.RetentionDays} ngày để cải thiện chất lượng, rồi tự động xoá.";
}
