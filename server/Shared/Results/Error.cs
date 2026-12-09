namespace server.Shared.Results;

/// <summary>
/// Loại lỗi nghiệp vụ dự đoán được. Mỗi loại ứng với đúng một mã HTTP
/// (xem <c>Infrastructure/Http/ResultHttpExtensions</c>), để mọi module trả lỗi thống nhất.
/// </summary>
public enum ErrorType
{
    /// <summary>400 — dữ liệu đầu vào sai.</summary>
    Validation,
    /// <summary>401 — chưa đăng nhập.</summary>
    Unauthorized,
    /// <summary>403 — đăng nhập rồi nhưng không đủ quyền.</summary>
    Forbidden,
    /// <summary>404 — không tìm thấy (hoặc đã bị ẩn).</summary>
    NotFound,
    /// <summary>
    /// 409 — xung đột với trạng thái HIỆN TẠI của tài nguyên, thường do người/luồng khác vừa đổi nó: trùng khoá,
    /// ghi đè đồng thời (<c>xmin</c>), và <b>sai trạng thái</b> (huỷ đơn đã thanh toán, khoá tài khoản đã bị khoá).
    /// Client nên tải lại tài nguyên rồi cho người dùng quyết định lại.
    /// </summary>
    Conflict,
    /// <summary>
    /// 422 — vi phạm quy tắc nghiệp vụ KHÔNG phụ thuộc thời điểm: tải lại cũng không đổi kết quả (hết hạn mức đơn/ngày,
    /// tài khoản đã ẩn danh hoá, coupon hết hạn, cửa hàng chưa mở thanh toán).
    /// Quy ước này ghi lại thực tế từ PR-11 (code review Phase 4, N1); trước đó chú thích xếp "chuyển trạng thái sai" vào 422.
    /// </summary>
    BusinessRule,
    /// <summary>423 — tài nguyên đang bị khoá tạm (tài khoản bị khoá sau nhiều lần đăng nhập sai — ADR-012).</summary>
    Locked,
    /// <summary>
    /// 429 — vượt hạn mức theo NGƯỜI DÙNG mà nghiệp vụ tự đếm (ví dụ số lần xuất CSV / admin / giờ, PR-25).
    /// Hạn mức theo IP của rate limiter (PR-8) chạy trước xác thực nên không phân biệt được người dùng.
    /// </summary>
    TooManyRequests,
    /// <summary>
    /// 503 — tính năng tạm ngưng theo chủ đích (ví dụ trợ lý AI vượt trần chi phí ngày, ADR-016 §8). Khác 422: tự hết khi điều kiện
    /// tạm thời qua đi (sang ngày mới, nâng trần), không do dữ liệu của người gọi.
    /// </summary>
    ServiceUnavailable,
}

/// <summary>
/// Một lỗi nghiệp vụ.
/// <paramref name="Code"/> là mã ổn định cho client xử lý (ví dụ <c>catalog.product_not_found</c>);
/// <paramref name="Message"/> là thông báo cho người dùng.
/// </summary>
public sealed record Error(
    string Code,
    string Message,
    ErrorType Type,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null)
{
    /// <summary>
    /// Với <see cref="ErrorType.TooManyRequests"/> và <see cref="ErrorType.ServiceUnavailable"/>: bao lâu nữa thì thử lại được ⇒ header <c>Retry-After</c> (giây, làm tròn lên)
    /// và phần mở rộng <c>retryAfterSeconds</c> của ProblemDetails (PR-25b, review PR #25 mục L3).
    /// </summary>
    public TimeSpan? RetryAfter { get; init; }

    public static Error Validation(string code, string message, IReadOnlyDictionary<string, string[]>? fieldErrors = null)
        => new(code, message, ErrorType.Validation, fieldErrors);

    public static Error Unauthorized(string code, string message) => new(code, message, ErrorType.Unauthorized);

    public static Error Forbidden(string code, string message) => new(code, message, ErrorType.Forbidden);

    public static Error NotFound(string code, string message) => new(code, message, ErrorType.NotFound);

    public static Error Conflict(string code, string message) => new(code, message, ErrorType.Conflict);

    public static Error BusinessRule(string code, string message) => new(code, message, ErrorType.BusinessRule);

    public static Error Locked(string code, string message) => new(code, message, ErrorType.Locked);

    public static Error ServiceUnavailable(string code, string message, TimeSpan? retryAfter = null)
        => new(code, message, ErrorType.ServiceUnavailable) { RetryAfter = retryAfter };

    public static Error TooManyRequests(string code, string message, TimeSpan? retryAfter = null)
        => new(code, message, ErrorType.TooManyRequests) { RetryAfter = retryAfter };
}
