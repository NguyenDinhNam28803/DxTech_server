using Microsoft.EntityFrameworkCore;
using server.Modules.Audit.Contracts;
using server.Modules.Catalog.Domain;
using server.Shared.Results;

namespace server.Modules.Catalog.Features.Admin;

/// <summary>Gói (variant) và giá — phần tiếp của <see cref="AdminCatalogHandler"/>.</summary>
public sealed partial class AdminCatalogHandler
{
    /// <summary>Tạo gói. Gói đầu tiên (chưa có gói nào) tự thành gói mặc định.</summary>
    public async Task<Result<AdminProductDetail>> CreateVariantAsync(Guid adminId, Guid productId, VariantInput input, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        VariantValues? values = CatalogRules.ValidateVariant(input, currentSku: null, errors);
        if (values is null)
        {
            return Invalid(errors);
        }

        if (!await _db.Set<Product>().AnyAsync(p => p.Id == productId, ct))
        {
            return ProductNotFound();
        }

        if (await _db.Set<ProductVariant>().AnyAsync(v => v.Sku == values.Sku, ct))
        {
            return SkuTaken(values.Sku);
        }

        bool first = !await _db.Set<ProductVariant>().AnyAsync(v => v.ProductId == productId, ct);
        var variant = new ProductVariant(productId, values.Sku, values.Name, values.PriceVnd, values.DeliveryType) { IsDefault = first };
        Apply(variant, values);
        _db.Add(variant);
        _audit.Record(adminId, AuditActions.VariantCreate, AuditEntityTypes.Variant, variant.Id.ToString(),
            after: new { productId, sku = values.Sku, name = values.Name, priceVnd = values.PriceVnd,
                         compareAtPriceVnd = values.CompareAtPriceVnd, deliveryType = CatalogRules.Name(values.DeliveryType) });

        Result saved = await SaveAsync(ct, "catalog.variant_changed");
        return saved.IsFailure ? saved.Error : (await LoadDetailAsync(productId, ct))!;
    }

    /// <summary>
    /// Sửa gói. Đổi giá ghi <c>variant.price_change</c> (lịch sử giá), các trường khác ghi <c>variant.update</c>.
    /// Đổi giá quá 50 % cần <c>confirmLargeChange</c>. Đổi cách giao khi còn key trong kho bị chặn (key sẽ không bao giờ được giao).
    /// </summary>
    public async Task<Result<AdminProductDetail>> UpdateVariantAsync(Guid adminId, Guid id, VariantInput input, CancellationToken ct)
    {
        ProductVariant? variant = await _db.Set<ProductVariant>().SingleOrDefaultAsync(v => v.Id == id, ct);
        if (variant is null)
        {
            return VariantNotFound();
        }

        var errors = new Dictionary<string, string[]>();
        VariantValues? values = CatalogRules.ValidateVariant(input, variant.Sku, errors);
        if (input.Version is null)
        {
            errors["version"] = ["Thiếu version — tải lại gói rồi sửa."];
        }

        if (values is null || errors.Count > 0)
        {
            return Invalid(errors);
        }

        if (values.PriceVnd != variant.PriceVnd && CatalogRules.IsLargePriceChange(variant.PriceVnd, values.PriceVnd) && !input.ConfirmLargeChange)
        {
            return Error.BusinessRule("catalog.price_change_large",
                $"Giá đổi hơn 50 % ({variant.PriceVnd} → {values.PriceVnd} ₫). Kiểm tra số 0 rồi xác nhận lại.");
        }

        if (values.Sku != variant.Sku && await _db.Set<ProductVariant>().AnyAsync(v => v.Sku == values.Sku && v.Id != id, ct))
        {
            return SkuTaken(values.Sku);
        }

        if (values.DeliveryType != variant.DeliveryType)
        {
            IReadOnlyDictionary<Guid, int> stock = await _stock.CountAvailableAsync([id], 1, ct);
            if (stock.GetValueOrDefault(id) > 0)
            {
                return Error.BusinessRule("catalog.delivery_has_stock", "Gói còn key trong kho — không đổi cách giao được.");
            }
        }

        var priceBefore = new { priceVnd = variant.PriceVnd, compareAtPriceVnd = variant.CompareAtPriceVnd };
        Dictionary<string, object?> before = Snapshot(variant);
        Apply(variant, values);
        var priceAfter = new { priceVnd = variant.PriceVnd, compareAtPriceVnd = variant.CompareAtPriceVnd };
        (Dictionary<string, object?> changedBefore, Dictionary<string, object?> changedAfter) = Diff(before, Snapshot(variant));

        bool priceChanged = !priceBefore.Equals(priceAfter); // anonymous type: Equals so theo giá trị, != so tham chiếu
        if (priceChanged)
        {
            _audit.Record(adminId, AuditActions.VariantPriceChange, AuditEntityTypes.Variant, id.ToString(),
                before: priceBefore, after: priceAfter);
        }

        if (changedAfter.Count > 0)
        {
            _audit.Record(adminId, AuditActions.VariantUpdate, AuditEntityTypes.Variant, id.ToString(),
                before: changedBefore, after: changedAfter);
        }

        if (!priceChanged && changedAfter.Count == 0)
        {
            return (await LoadDetailAsync(variant.ProductId, ct))!;
        }

        _db.Entry(variant).Property(v => v.Version).OriginalValue = input.Version!.Value;
        Result saved = await SaveAsync(ct, "catalog.variant_changed");
        return saved.IsFailure ? saved.Error : (await LoadDetailAsync(variant.ProductId, ct))!;
    }

    /// <summary>
    /// Đặt gói mặc định. Hai câu UPDATE theo thứ tự cố định trong một transaction (thiết kế B4): bỏ mặc định mọi gói
    /// của sản phẩm TRƯỚC, rồi mới đặt gói mới — để EF tự sắp thứ tự có thể đặt gói mới trước và vi phạm
    /// <c>ux_product_variants_one_default</c>.
    /// </summary>
    public async Task<Result<AdminProductDetail>> SetDefaultVariantAsync(Guid adminId, Guid id, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        var target = await _db.Set<ProductVariant>().AsNoTracking().Where(v => v.Id == id)
            .Select(v => new { v.ProductId, v.IsActive, v.IsDefault }).SingleOrDefaultAsync(ct);
        if (target is null)
        {
            return VariantNotFound();
        }

        if (target.IsDefault)
        {
            return (await LoadDetailAsync(target.ProductId, ct))!;
        }

        if (!target.IsActive)
        {
            return Error.BusinessRule("catalog.variant_inactive", "Gói đang tắt không thể là gói mặc định — bật gói trước.");
        }

        Guid? previous = await _db.Set<ProductVariant>().Where(v => v.ProductId == target.ProductId && v.IsDefault)
            .Select(v => (Guid?)v.Id).FirstOrDefaultAsync(ct);
        DateTimeOffset now = _time.GetUtcNow();
        await _db.Set<ProductVariant>().Where(v => v.ProductId == target.ProductId && v.IsDefault)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.IsDefault, false).SetProperty(v => v.UpdatedAt, now), ct);
        await _db.Set<ProductVariant>().Where(v => v.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(v => v.IsDefault, true).SetProperty(v => v.UpdatedAt, now), ct);

        _audit.Record(adminId, AuditActions.VariantSetDefault, AuditEntityTypes.Variant, id.ToString(),
            before: new { defaultVariantId = previous }, after: new { defaultVariantId = id });
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (await LoadDetailAsync(target.ProductId, ct))!;
    }

    public async Task<Result<AdminProductDetail>> SetVariantActiveAsync(Guid adminId, Guid id, bool active, CancellationToken ct)
    {
        ProductVariant? variant = await _db.Set<ProductVariant>().SingleOrDefaultAsync(v => v.Id == id, ct);
        if (variant is null)
        {
            return VariantNotFound();
        }

        if (variant.IsActive != active)
        {
            variant.IsActive = active;
            _audit.Record(adminId, active ? AuditActions.VariantActivate : AuditActions.VariantDeactivate,
                AuditEntityTypes.Variant, id.ToString(), before: new { isActive = !active }, after: new { isActive = active });
            Result saved = await SaveAsync(ct, "catalog.variant_changed");
            if (saved.IsFailure)
            {
                return saved.Error;
            }
        }

        return (await LoadDetailAsync(variant.ProductId, ct))!;
    }

    /// <summary>Xoá mềm một gói — cùng điều kiện chặn như xoá sản phẩm. SKU được giải phóng (index unique chỉ trên gói chưa xoá).</summary>
    public async Task<Result<AdminProductDetail>> DeleteVariantAsync(Guid adminId, Guid id, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        ProductVariant? variant = await _db.Set<ProductVariant>().SingleOrDefaultAsync(v => v.Id == id, ct);
        if (variant is null)
        {
            return VariantNotFound();
        }

        Result inUse = await EnsureNotInUseAsync([id], ct);
        if (inUse.IsFailure)
        {
            return inUse.Error;
        }

        variant.DeletedAt = _time.GetUtcNow();
        variant.IsDefault = false;
        _audit.Record(adminId, AuditActions.VariantDelete, AuditEntityTypes.Variant, id.ToString(),
            before: new { sku = variant.Sku, name = variant.Name, priceVnd = variant.PriceVnd });
        Result saved = await SaveAsync(ct, "catalog.variant_changed");
        if (saved.IsFailure)
        {
            return saved.Error;
        }

        await tx.CommitAsync(ct);
        return (await LoadDetailAsync(variant.ProductId, ct))!;
    }

    private static void Apply(ProductVariant v, VariantValues values)
    {
        v.Sku = values.Sku;
        v.Name = values.Name;
        v.TermMonths = values.TermMonths;
        v.Seats = values.Seats;
        v.PriceVnd = values.PriceVnd;
        v.CompareAtPriceVnd = values.CompareAtPriceVnd;
        v.DeliveryType = values.DeliveryType;
        v.SortOrder = values.SortOrder;
    }

    /// <summary>Các trường KHÔNG phải giá (giá có thao tác riêng <c>variant.price_change</c>).</summary>
    private static Dictionary<string, object?> Snapshot(ProductVariant v) => new()
    {
        ["sku"] = v.Sku, ["name"] = v.Name, ["termMonths"] = v.TermMonths, ["seats"] = v.Seats,
        ["deliveryType"] = CatalogRules.Name(v.DeliveryType), ["sortOrder"] = v.SortOrder,
    };

    private static Error VariantNotFound() => Error.NotFound("catalog.variant_not_found", "Không tìm thấy gói.");

    private static Error SkuTaken(string sku) => Error.Conflict("catalog.sku_taken", $"SKU '{sku}' đã được dùng cho gói khác.");
}
