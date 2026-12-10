namespace server.Modules.Audit.Contracts;

/// <summary>
/// Ghi nhật ký thao tác quản trị (thiết kế PR-23 mục A5): "ai, lúc nào, đổi gì, vì sao".
/// Chỉ thêm dòng vào <c>AppDbContext</c> của request hiện tại, KHÔNG tự <c>SaveChanges</c>: dòng nhật ký được ghi
/// cùng transaction với thay đổi của handler gọi nó (ADR-002 — một DbContext cho mọi module). Vì vậy handler phải
/// gọi <see cref="Record"/> TRƯỚC <c>SaveChangesAsync</c>; thao tác bị rollback thì nhật ký cũng không còn.
/// </summary>
public interface IAdminAudit
{
    /// <param name="actorId">Admin thực hiện; <c>null</c> = hệ thống (job, webhook).</param>
    /// <param name="action">Một giá trị trong <see cref="AuditActions"/>.</param>
    /// <param name="entityType">Một giá trị trong <see cref="AuditEntityTypes"/>.</param>
    /// <param name="entityId">Id đối tượng (uuid, mã đơn, mã coupon…), tối đa 100 ký tự.</param>
    /// <param name="reason">Lý do do admin nhập (3–500 ký tự sau khi bỏ khoảng trắng) hoặc <c>null</c>.</param>
    /// <param name="before">Trạng thái trước, tuần tự hoá JSON. KHÔNG đưa dữ liệu cá nhân (email, tên, SĐT, MST) vào đây.</param>
    /// <param name="after">Trạng thái sau, cùng quy tắc với <paramref name="before"/>.</param>
    /// <exception cref="ArgumentException">Giá trị ngoài danh sách cho phép — lỗi lập trình, không phải lỗi người dùng.</exception>
    void Record(Guid? actorId, string action, string entityType, string entityId,
                string? reason = null, object? before = null, object? after = null);

    /// <summary>
    /// Thời điểm của tối đa <paramref name="take"/> dòng MỚI NHẤT của <paramref name="actorId"/> thuộc <paramref name="actions"/>
    /// từ <paramref name="since"/>, mới nhất trước (PR-25: hạn mức xuất file / admin / giờ; PR-25b: tính luôn <c>Retry-After</c>).
    /// Đếm trên chính nhật ký ⇒ đúng theo từng admin, không mất khi API khởi động lại.
    /// Lọc theo index <c>ix_admin_actions_actor</c> (actor_id) rồi theo thời gian — thêm index theo created_at ở Phase 5 (review L2).
    /// </summary>
    Task<IReadOnlyList<DateTimeOffset>> RecentAsync(Guid actorId, IReadOnlyCollection<string> actions, DateTimeOffset since, int take, CancellationToken ct);
}

/// <summary>Loại thao tác — trùng CHECK <c>ck_admin_actions_action</c>. Thêm giá trị = 1 migration nhỏ.</summary>
public static class AuditActions
{
    public const string UserLock = "user.lock";
    public const string UserUnlock = "user.unlock";

    // PR-24 → PR-26 (khai báo sẵn để các PR đó không cần migration chỉ để mở rộng CHECK).
    public const string ProductCreate = "product.create";
    public const string ProductUpdate = "product.update";
    public const string ProductActivate = "product.activate";
    public const string ProductDeactivate = "product.deactivate";
    public const string ProductDelete = "product.delete";
    public const string VariantCreate = "variant.create";
    public const string VariantUpdate = "variant.update";
    public const string VariantPriceChange = "variant.price_change";
    public const string VariantSetDefault = "variant.set_default";
    public const string VariantActivate = "variant.activate";
    public const string VariantDeactivate = "variant.deactivate";
    public const string VariantDelete = "variant.delete";
    public const string ExportOrders = "export.orders";
    public const string ExportCustomers = "export.customers";
    public const string CouponCreate = "coupon.create";
    public const string CouponUpdate = "coupon.update";
    public const string CouponActivate = "coupon.activate";
    public const string CouponDeactivate = "coupon.deactivate";
    public const string CouponLimitRaisedLate = "coupon.limit_raised_late";

    // PR-33: thao tác tiền và kho — trước đó chỉ có vết rải ở lịch sử đơn / ghi chú đối soát / lô nhập (NT-4, Q-NT4-1).
    public const string OrderCancel = "order.cancel";
    public const string OrderRefund = "order.refund";
    public const string OrderFulfill = "order.fulfill";
    public const string PaymentResolve = "payment.resolve";
    public const string InventoryImport = "inventory.import";

    public static readonly IReadOnlyList<string> All =
    [
        UserLock, UserUnlock,
        ProductCreate, ProductUpdate, ProductActivate, ProductDeactivate, ProductDelete,
        VariantCreate, VariantUpdate, VariantPriceChange, VariantSetDefault, VariantActivate, VariantDeactivate, VariantDelete,
        ExportOrders, ExportCustomers,
        CouponCreate, CouponUpdate, CouponActivate, CouponDeactivate, CouponLimitRaisedLate,
        OrderCancel, OrderRefund, OrderFulfill, PaymentResolve, InventoryImport,
    ];
}

/// <summary>Loại đối tượng — trùng CHECK <c>ck_admin_actions_entity_type</c>.</summary>
public static class AuditEntityTypes
{
    public const string User = "user";
    public const string Product = "product";
    public const string Variant = "variant";
    public const string Export = "export";
    public const string Coupon = "coupon";
    public const string Order = "order";
    public const string Payment = "payment";
    public const string Inventory = "inventory";

    public static readonly IReadOnlyList<string> All = [User, Product, Variant, Export, Coupon, Order, Payment, Inventory];
}

/// <summary>Giới hạn độ dài lý do — dùng chung cho kiểm tra đầu vào ở handler và CHECK trong DB.</summary>
public static class AuditReason
{
    public const int MinLength = 3;
    public const int MaxLength = 500;

    /// <summary>Bỏ khoảng trắng hai đầu; <c>null</c> nếu rỗng hoặc ngoài 3–500 ký tự.</summary>
    public static string? Normalize(string? reason)
    {
        string? r = reason?.Trim();
        return r is { Length: >= MinLength and <= MaxLength } ? r : null;
    }
}
