namespace server.Modules.Catalog.Contracts;

/// <summary>Tra gói theo SKU cho việc quản trị (nhập key) — gồm cả gói đang tắt, trừ gói đã xoá mềm.</summary>
public interface IVariantDirectory
{
    Task<VariantRef?> FindBySkuAsync(string sku, CancellationToken ct);

    /// <summary>Mọi gói chưa xoá (kể cả đang tắt) của sản phẩm chưa xoá, kèm tên sản phẩm — trang kho của admin.</summary>
    Task<IReadOnlyList<VariantListing>> ListAsync(CancellationToken ct);
}

/// <param name="DeliveryType">license_key | account | manual.</param>
public sealed record VariantRef(Guid Id, string Sku, string Name, string DeliveryType, bool IsActive);

/// <param name="IsActive">Gói đang bán VÀ sản phẩm đang hiển thị.</param>
public sealed record VariantListing(Guid Id, string Sku, string ProductName, string VariantName, string DeliveryType, bool IsActive);
