using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using server.Infrastructure.Persistence;
using server.Modules.Audit.Contracts;
using server.Modules.Catalog.Domain;
using server.Modules.Inventory.Contracts;
using server.Modules.Sales.Contracts;
using server.Shared.Paging;
using server.Shared.Results;
using server.Shared.Text;

namespace server.Modules.Catalog.Features.Admin;

/// <summary>
/// Quản lý sản phẩm, gói và giá từ trang admin (PR-24, thiết kế phần B). Nguyên tắc:
/// <list type="bullet">
/// <item>Đổi giá không ảnh hưởng đơn đã tạo — <c>order_items</c> chụp giá + tên lúc đặt (PR-11).</item>
/// <item>Không xoá cứng; xoá = xoá mềm, bị chặn khi còn key trong kho hoặc đơn chờ thanh toán.</item>
/// <item>Slug không đổi sau khi tạo (đã nằm trong URL được lập chỉ mục; Catalog chưa có bảng chuyển hướng 301).</item>
/// <item>Mọi thay đổi ghi <see cref="IAdminAudit"/> cùng transaction; đổi giá dùng thao tác riêng <c>variant.price_change</c>.</item>
/// <item>Ghi đè đồng thời: <c>xmin</c> ⇒ 409 <c>catalog.product_changed</c> / <c>catalog.variant_changed</c>.</item>
/// </list>
/// Không có cache sản phẩm/giá ở server ⇒ thay đổi có hiệu lực ở request kế tiếp.
/// </summary>
public sealed partial class AdminCatalogHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly AppDbContext _db;
    private readonly IStockQuery _stock;
    private readonly IOrderActivity _orders;
    private readonly IAdminAudit _audit;
    private readonly TimeProvider _time;

    internal AdminCatalogHandler(AppDbContext db, IStockQuery stock, IOrderActivity orders, IAdminAudit audit, TimeProvider time)
    {
        _db = db;
        _stock = stock;
        _orders = orders;
        _audit = audit;
        _time = time;
    }

    // ---------- Đọc ----------

    public async Task<IReadOnlyList<AdminCategoryOption>> CategoriesAsync(CancellationToken ct)
        => await _db.Set<Category>().AsNoTracking()
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Name)
            .Select(c => new AdminCategoryOption(c.Id, c.ParentId, c.Slug, c.Name, c.IsActive))
            .ToListAsync(ct);

    /// <summary>Gồm cả sản phẩm đang tắt. <c>q</c> khớp một phần tên, slug, hãng.</summary>
    public async Task<PagedResult<AdminProductRow>> ListAsync(AdminProductQuery query, PageRequest page, CancellationToken ct)
    {
        IQueryable<Product> q = _db.Set<Product>().AsNoTracking();
        string? term = CatalogRules.Clean(query.Q);
        if (term is not null)
        {
            string pattern = "%" + Like.Escape(term[..Math.Min(term.Length, 100)]) + "%";
            q = q.Where(p => EF.Functions.ILike(p.Name, pattern, Like.EscapeChar)
                             || EF.Functions.ILike(p.Slug, pattern, Like.EscapeChar)
                             || (p.Brand != null && EF.Functions.ILike(p.Brand, pattern, Like.EscapeChar)));
        }

        if (query.CategoryId is Guid categoryId)
        {
            q = q.Where(p => p.CategoryId == categoryId);
        }

        if (query.Active is bool active)
        {
            q = q.Where(p => p.IsActive == active);
        }

        int total = await q.CountAsync(ct);
        var rows = await q.OrderBy(p => p.Name).ThenBy(p => p.Id)
            .Skip(page.Skip).Take(page.PageSize)
            .Select(p => new
            {
                p.Id, p.Slug, p.Name, p.CategoryId, CategoryName = p.Category!.Name, p.Brand, p.IsActive, p.UpdatedAt,
                Variants = p.Variants.Select(v => new { v.Id, v.IsActive, v.PriceVnd }).ToList(),
            })
            .AsSplitQuery()
            .ToListAsync(ct);

        IReadOnlyDictionary<Guid, int> stock = await _stock.CountAvailableAsync(
            rows.SelectMany(r => r.Variants.Select(v => v.Id)).ToList(), CatalogRules.StockCap, ct);

        return new PagedResult<AdminProductRow>(
            rows.Select(r => new AdminProductRow(
                r.Id, r.Slug, r.Name, r.CategoryId, r.CategoryName, r.Brand, r.IsActive,
                r.Variants.Count, r.Variants.Count(v => v.IsActive),
                r.Variants.Count == 0 ? null : r.Variants.Min(v => v.PriceVnd),
                r.Variants.Count == 0 ? null : r.Variants.Max(v => v.PriceVnd),
                r.Variants.Sum(v => stock.GetValueOrDefault(v.Id)), r.UpdatedAt)).ToList(),
            page.Page, page.PageSize, total);
    }

    public async Task<Result<AdminProductDetail>> GetAsync(Guid id, CancellationToken ct)
    {
        AdminProductDetail? detail = await LoadDetailAsync(id, ct);
        return detail is null ? ProductNotFound() : detail;
    }

    // ---------- Sản phẩm ----------

    public async Task<Result<AdminProductDetail>> CreateProductAsync(Guid adminId, ProductInput input, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        ProductValues? values = CatalogRules.ValidateProduct(input, errors);
        string? slug = values is null ? null : CatalogRules.ValidateSlug(input.Slug, values.Name, errors);
        if (values is not null && !await _db.Set<Category>().AnyAsync(c => c.Id == values.CategoryId, ct))
        {
            errors["categoryId"] = ["Danh mục không tồn tại."];
        }

        if (errors.Count > 0 || values is null || slug is null)
        {
            return Invalid(errors);
        }

        if (await _db.Set<Product>().AnyAsync(p => p.Slug == slug, ct))
        {
            return SlugTaken(slug);
        }

        var product = new Product(values.CategoryId, slug, values.Name, values.LicenseType);
        Apply(product, values);
        _db.Add(product);
        _audit.Record(adminId, AuditActions.ProductCreate, AuditEntityTypes.Product, product.Id.ToString(),
            after: new { slug, name = values.Name, categoryId = values.CategoryId });

        Result saved = await SaveAsync(ct, "catalog.product_changed");
        return saved.IsFailure ? saved.Error : (await LoadDetailAsync(product.Id, ct))!;
    }

    public async Task<Result<AdminProductDetail>> UpdateProductAsync(Guid adminId, Guid id, ProductInput input, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        ProductValues? values = CatalogRules.ValidateProduct(input, errors);
        if (input.Version is null)
        {
            errors["version"] = ["Thiếu version — tải lại sản phẩm rồi sửa."];
        }

        Product? product = await _db.Set<Product>().SingleOrDefaultAsync(p => p.Id == id, ct);
        if (product is null)
        {
            return ProductNotFound();
        }

        if (CatalogRules.Clean(input.Slug) is { } requested && !string.Equals(requested, product.Slug, StringComparison.OrdinalIgnoreCase))
        {
            errors["slug"] = ["Slug không đổi được sau khi tạo (link cũ trên Google/quảng cáo sẽ hỏng)."];
        }

        if (values is not null && values.CategoryId != product.CategoryId
            && !await _db.Set<Category>().AnyAsync(c => c.Id == values.CategoryId, ct))
        {
            errors["categoryId"] = ["Danh mục không tồn tại."];
        }

        if (errors.Count > 0 || values is null)
        {
            return Invalid(errors);
        }

        Dictionary<string, object?> before = Snapshot(product);
        Apply(product, values);
        Dictionary<string, object?> after = Snapshot(product);
        (Dictionary<string, object?> changedBefore, Dictionary<string, object?> changedAfter) = Diff(before, after);
        if (changedAfter.Count == 0)
        {
            return (await LoadDetailAsync(id, ct))!;
        }

        _db.Entry(product).Property(p => p.Version).OriginalValue = input.Version!.Value;
        _audit.Record(adminId, AuditActions.ProductUpdate, AuditEntityTypes.Product, product.Id.ToString(),
            before: changedBefore, after: changedAfter);
        Result saved = await SaveAsync(ct, "catalog.product_changed");
        return saved.IsFailure ? saved.Error : (await LoadDetailAsync(id, ct))!;
    }

    /// <summary>Tắt = ẩn khỏi trang bán và giỏ hàng; đơn đã tạo vẫn thanh toán được. Đã ở trạng thái đó ⇒ không làm gì.</summary>
    public async Task<Result<AdminProductDetail>> SetProductActiveAsync(Guid adminId, Guid id, bool active, CancellationToken ct)
    {
        Product? product = await _db.Set<Product>().SingleOrDefaultAsync(p => p.Id == id, ct);
        if (product is null)
        {
            return ProductNotFound();
        }

        if (product.IsActive != active)
        {
            product.IsActive = active;
            _audit.Record(adminId, active ? AuditActions.ProductActivate : AuditActions.ProductDeactivate,
                AuditEntityTypes.Product, id.ToString(), before: new { isActive = !active }, after: new { isActive = active });
            Result saved = await SaveAsync(ct, "catalog.product_changed");
            if (saved.IsFailure)
            {
                return saved.Error;
            }
        }

        return (await LoadDetailAsync(id, ct))!;
    }

    /// <summary>
    /// Xoá mềm sản phẩm và mọi gói của nó. Chặn (422) khi còn key <c>available</c> — key đã nhập phải bán hết hoặc
    /// chuyển gói trước — hoặc còn đơn chờ thanh toán (khách đã nhận mã QR).
    /// </summary>
    public async Task<Result> DeleteProductAsync(Guid adminId, Guid id, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        Product? product = await _db.Set<Product>().Include(p => p.Variants).SingleOrDefaultAsync(p => p.Id == id, ct);
        if (product is null)
        {
            return ProductNotFound();
        }

        List<Guid> variantIds = product.Variants.Select(v => v.Id).ToList();
        Result inUse = await EnsureNotInUseAsync(variantIds, ct);
        if (inUse.IsFailure)
        {
            return inUse.Error;
        }

        DateTimeOffset now = _time.GetUtcNow();
        product.DeletedAt = now;
        product.IsActive = false;
        foreach (ProductVariant v in product.Variants)
        {
            v.DeletedAt = now;
            v.IsDefault = false;
        }

        _audit.Record(adminId, AuditActions.ProductDelete, AuditEntityTypes.Product, id.ToString(),
            before: new { slug = product.Slug, name = product.Name, variants = variantIds.Count });
        Result saved = await SaveAsync(ct, "catalog.product_changed");
        if (saved.IsFailure)
        {
            return saved.Error;
        }

        await tx.CommitAsync(ct);
        return Result.Success();
    }

    // ---------- Dùng chung ----------

    private async Task<Result> EnsureNotInUseAsync(IReadOnlyCollection<Guid> variantIds, CancellationToken ct)
    {
        IReadOnlyDictionary<Guid, int> stock = await _stock.CountAvailableAsync(variantIds, 1, ct);
        if (stock.Values.Any(n => n > 0))
        {
            return Error.BusinessRule("catalog.has_stock", "Còn key trong kho — bán hết hoặc thu hồi key trước khi xoá. Có thể tắt để ẩn khỏi trang bán.");
        }

        if (await _orders.HasPendingOrdersAsync(variantIds, ct))
        {
            return Error.BusinessRule("catalog.has_pending_orders", "Đang có đơn chờ thanh toán — chờ đơn hết hạn hoặc huỷ trước khi xoá. Có thể tắt để ẩn khỏi trang bán.");
        }

        return Result.Success();
    }

    private async Task<AdminProductDetail?> LoadDetailAsync(Guid id, CancellationToken ct)
    {
        var p = await _db.Set<Product>().AsNoTracking().Where(x => x.Id == id)
            .Select(x => new
            {
                x.Id, x.Slug, x.Name, x.CategoryId, x.ShortDescription, x.Description, x.Brand, x.LicenseType, x.Platforms,
                x.Features, x.ImageUrl, x.Badge, x.IsActive, x.Version, x.CreatedAt, x.UpdatedAt,
                Variants = x.Variants.OrderBy(v => v.SortOrder).ThenBy(v => v.PriceVnd).ToList(),
            })
            .AsSplitQuery()
            .SingleOrDefaultAsync(ct);
        if (p is null)
        {
            return null;
        }

        IReadOnlyDictionary<Guid, int> stock = await _stock.CountAvailableAsync(p.Variants.Select(v => v.Id).ToList(), CatalogRules.StockCap, ct);
        return new AdminProductDetail(
            p.Id, p.Slug, p.Name, p.CategoryId, p.ShortDescription, p.Description, p.Brand, CatalogRules.Name(p.LicenseType),
            p.Platforms, p.Features, p.ImageUrl, p.Badge, p.IsActive, p.Version, p.CreatedAt, p.UpdatedAt,
            p.Variants.Select(v => new AdminVariantView(
                v.Id, v.Sku, v.Name, v.TermMonths, v.Seats, v.PriceVnd, v.CompareAtPriceVnd, CatalogRules.Name(v.DeliveryType),
                v.IsDefault, v.SortOrder, v.IsActive, stock.GetValueOrDefault(v.Id), v.Version, v.UpdatedAt)).ToList());
    }

    private static void Apply(Product product, ProductValues values)
    {
        product.CategoryId = values.CategoryId;
        product.Name = values.Name;
        product.ShortDescription = values.ShortDescription;
        product.Description = values.Description;
        product.Brand = values.Brand;
        product.LicenseType = values.LicenseType;
        product.Platforms = values.Platforms;
        product.Features = values.Features;
        product.ImageUrl = values.ImageUrl;
        product.Badge = values.Badge;
    }

    private static Dictionary<string, object?> Snapshot(Product p) => new()
    {
        ["categoryId"] = p.CategoryId, ["name"] = p.Name, ["shortDescription"] = p.ShortDescription,
        ["description"] = p.Description, ["brand"] = p.Brand, ["licenseType"] = CatalogRules.Name(p.LicenseType),
        ["platforms"] = p.Platforms.ToList(), ["features"] = p.Features.ToList(), ["imageUrl"] = p.ImageUrl, ["badge"] = p.Badge,
    };

    /// <summary>Chỉ giữ các trường thực sự đổi — nhật ký đọc được "đổi gì", không chép lại cả bản ghi.</summary>
    private static (Dictionary<string, object?> Before, Dictionary<string, object?> After) Diff(
        Dictionary<string, object?> before, Dictionary<string, object?> after)
    {
        var b = new Dictionary<string, object?>();
        var a = new Dictionary<string, object?>();
        foreach ((string key, object? value) in after)
        {
            if (JsonSerializer.Serialize(before[key], Json) != JsonSerializer.Serialize(value, Json))
            {
                b[key] = before[key];
                a[key] = value;
            }
        }

        return (b, a);
    }

    private async Task<Result> SaveAsync(CancellationToken ct, string concurrencyCode)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return Result.Success();
        }
        catch (DbUpdateConcurrencyException)
        {
            return Error.Conflict(concurrencyCode, "Dữ liệu vừa được sửa ở nơi khác — tải lại rồi thử lại.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg)
        {
            return pg.ConstraintName switch
            {
                "ix_products_slug" => Error.Conflict("catalog.slug_taken", "Slug đã được dùng cho sản phẩm khác."),
                "ix_product_variants_sku" => Error.Conflict("catalog.sku_taken", "SKU đã được dùng cho gói khác."),
                _ => Error.Conflict("catalog.conflict", "Trùng dữ liệu với bản ghi khác — tải lại rồi thử lại."),
            };
        }
    }

    private static Error Invalid(Dictionary<string, string[]> errors)
        => Error.Validation("catalog.invalid", "Dữ liệu không hợp lệ.", errors);

    private static Error ProductNotFound() => Error.NotFound("catalog.product_not_found", "Không tìm thấy sản phẩm.");

    private static Error SlugTaken(string slug) => Error.Conflict("catalog.slug_taken", $"Slug '{slug}' đã được dùng cho sản phẩm khác.");
}
