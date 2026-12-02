namespace server.Modules.Catalog.Contracts;

/// <summary>Tra gói theo SKU cho việc quản trị (nhập key) — gồm cả gói đang tắt, trừ gói đã xoá mềm.</summary>
public interface IVariantDirectory
{
    Task<VariantRef?> FindBySkuAsync(string sku, CancellationToken ct);

    /// <summary>Mọi gói chưa xoá (kể cả đang tắt) của sản phẩm chưa xoá, kèm tên sản phẩm — trang kho của admin.</summary>
    Task<IReadOnlyList<VariantListing>> ListAsync(CancellationToken ct);

    /// <summary>
    /// Sản phẩm hiện tại của từng gói, KỂ CẢ gói/sản phẩm đã xoá mềm — báo cáo bán hàng gom doanh thu theo sản phẩm
    /// (code review Phase 4, S1: gom theo tên chụp lúc đặt thì đổi tên sản phẩm làm một sản phẩm tách thành hai dòng).
    /// </summary>
    Task<IReadOnlyDictionary<Guid, VariantProductRef>> GetProductsAsync(IReadOnlyCollection<Guid> variantIds, CancellationToken ct);
}

public sealed record VariantProductRef(Guid VariantId, Guid ProductId, string ProductName);

/// <param name="DeliveryType">license_key | account | manual.</param>
public sealed record VariantRef(Guid Id, string Sku, string Name, string DeliveryType, bool IsActive);

/// <param name="IsActive">Gói đang bán VÀ sản phẩm đang hiển thị.</param>
public sealed record VariantListing(Guid Id, string Sku, string ProductName, string VariantName, string DeliveryType, bool IsActive);
