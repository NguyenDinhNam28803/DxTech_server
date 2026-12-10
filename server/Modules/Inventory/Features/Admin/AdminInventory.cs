using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Audit.Contracts;
using server.Modules.Catalog.Contracts;
using server.Modules.Inventory.Domain;
using server.Modules.Inventory.Features.Import;
using server.Shared.Results;

namespace server.Modules.Inventory.Features.Admin;

/// <param name="LastImportAt">Lần nhập gần nhất (null: chưa nhập lần nào).</param>
public sealed record StockLevel(
    Guid VariantId, string Sku, string ProductName, string VariantName, bool IsActive,
    int Available, int Reserved, int Delivered, int Revoked, DateTimeOffset? LastImportAt);

/// <param name="Source">cli | admin.</param>
public sealed record ImportBatchView(
    Guid Id, string Sku, string ProductName, string VariantName, string Source, string FileName,
    int TotalRows, int InsertedRows, int DuplicateRows, int InvalidRows, string? Note, DateTimeOffset CreatedAt);

/// <param name="Keys">Mỗi dòng một key; dòng trống và dòng bắt đầu bằng <c>#</c> bị bỏ qua.</param>
/// <param name="DryRun">true: kiểm tra (đếm trùng/lỗi) rồi rollback — không ghi gì.</param>
public sealed record ImportKeysRequest(string? Sku, string? Keys, string? Note, bool DryRun);

/// <param name="InvalidLines">Số thứ tự dòng sai định dạng (tối đa 50) — không bao giờ trả nội dung dòng (là key).</param>
public sealed record ImportKeysResult(
    string Sku, int Total, int Inserted, int Duplicates, int Invalid, IReadOnlyList<int> InvalidLines, bool DryRun, Guid? BatchId);

/// <summary>
/// Kho key cho trang quản trị (Phase 4): tồn theo gói, lịch sử lô nhập, nhập key từ web.
/// Không có đường nào trả key rõ — admin chỉ thấy số lượng và 4 ký tự cuối (ở chi tiết đơn).
/// </summary>
public sealed class AdminInventoryHandler
{
    public const int MaxKeysBytes = 2 * 1024 * 1024;
    private readonly AppDbContext _db;
    private readonly IVariantDirectory _variants;
    private readonly KeyImporter _importer;
    private readonly IAdminAudit _audit;

    internal AdminInventoryHandler(AppDbContext db, IVariantDirectory variants, KeyImporter importer, IAdminAudit audit)
    {
        _db = db;
        _variants = variants;
        _importer = importer;
        _audit = audit;
    }

    /// <summary>Mọi gói giao bằng license key (kể cả đang tắt), ít hàng trước — admin thấy ngay gói sắp hết.</summary>
    public async Task<IReadOnlyList<StockLevel>> StockAsync(CancellationToken ct)
    {
        List<VariantListing> variants = (await _variants.ListAsync(ct)).Where(v => v.DeliveryType == DeliveryTypes.LicenseKey).ToList();
        Guid[] ids = variants.Select(v => v.Id).ToArray();
        var counts = (await _db.Set<LicenseKey>().AsNoTracking()
                .Where(k => ids.Contains(k.VariantId))
                .GroupBy(k => new { k.VariantId, k.Status })
                .Select(g => new { g.Key.VariantId, g.Key.Status, N = g.Count() })
                .ToListAsync(ct))
            .ToLookup(x => x.VariantId);
        Dictionary<Guid, DateTimeOffset> lastImport = await _db.Set<ImportBatch>().AsNoTracking()
            .Where(b => ids.Contains(b.VariantId))
            .GroupBy(b => b.VariantId)
            .Select(g => new { VariantId = g.Key, At = g.Max(b => b.CreatedAt) })
            .ToDictionaryAsync(x => x.VariantId, x => x.At, ct);

        int Count(Guid id, LicenseKeyStatus s) => counts[id].Where(c => c.Status == s).Sum(c => c.N);
        return variants
            .Select(v => new StockLevel(
                v.Id, v.Sku, v.ProductName, v.VariantName, v.IsActive,
                Count(v.Id, LicenseKeyStatus.Available), Count(v.Id, LicenseKeyStatus.Reserved),
                Count(v.Id, LicenseKeyStatus.Delivered), Count(v.Id, LicenseKeyStatus.Revoked),
                lastImport.TryGetValue(v.Id, out DateTimeOffset at) ? at : null))
            .OrderByDescending(s => s.IsActive).ThenBy(s => s.Available).ThenBy(s => s.ProductName)
            .ToList();
    }

    /// <summary>Các lô nhập gần nhất (mới trước).</summary>
    public async Task<IReadOnlyList<ImportBatchView>> BatchesAsync(int take, CancellationToken ct)
    {
        Dictionary<Guid, VariantListing> variants = (await _variants.ListAsync(ct)).ToDictionary(v => v.Id);
        List<ImportBatch> rows = await _db.Set<ImportBatch>().AsNoTracking()
            .OrderByDescending(b => b.CreatedAt).ThenByDescending(b => b.Id)
            .Take(Math.Clamp(take, 1, 100))
            .ToListAsync(ct);
        return rows.Select(b =>
        {
            variants.TryGetValue(b.VariantId, out VariantListing? v);
            return new ImportBatchView(
                b.Id, v?.Sku ?? "(đã xoá)", v?.ProductName ?? "(đã xoá)", v?.VariantName ?? "", SnakeCaseEnumConverter<ImportSource>.ToProvider(b.Source),
                b.FileName, b.TotalRows, b.InsertedRows, b.DuplicateRows, b.InvalidRows, b.Note, b.CreatedAt);
        }).ToList();
    }

    /// <summary>Nhập key dán từ web. Cùng lõi với lệnh CLI (HMAC chống trùng, mã hoá AES-GCM, một transaction).</summary>
    public async Task<Result<ImportKeysResult>> ImportAsync(Guid adminId, ImportKeysRequest request, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        string sku = request.Sku?.Trim() ?? "";
        if (sku.Length is < 1 or > 64)
        {
            errors["sku"] = ["Chọn gói cần nhập key."];
        }

        if (string.IsNullOrWhiteSpace(request.Keys))
        {
            errors["keys"] = ["Dán ít nhất một key (mỗi dòng một key)."];
        }
        else if (request.Keys.Length > MaxKeysBytes)
        {
            errors["keys"] = ["Tối đa 2 MB mỗi lần nhập — chia nhỏ danh sách."];
        }

        string? note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > 500 })
        {
            errors["note"] = ["Ghi chú tối đa 500 ký tự."];
        }

        if (errors.Count > 0)
        {
            return Error.Validation("inventory.import_invalid", "Dữ liệu nhập key không hợp lệ.", errors);
        }

        try
        {
            ImportReport r = await _importer.RunAsync(
                sku, request.Keys!.Split('\n'), "web", note, request.DryRun, ct, ImportSource.Admin, adminId,
                // Nhật ký chung (PR-33), cùng transaction với lô key; "Kiểm tra" (dry-run) không ghi gì. Chỉ SKU và số đếm —
                // không bao giờ có nội dung key.
                beforeCommit: batch => _audit.Record(adminId, AuditActions.InventoryImport, AuditEntityTypes.Inventory,
                    batch.Id.ToString(), AuditReason.Normalize(note),
                    after: new { sku, total = batch.TotalRows, inserted = batch.InsertedRows, duplicates = batch.DuplicateRows, invalid = batch.InvalidRows }));
            return new ImportKeysResult(r.Sku, r.Total, r.Inserted, r.Duplicates, r.Invalid.Count, r.Invalid.Take(50).ToList(), r.DryRun, r.BatchId);
        }
        catch (KeyImportRejectedException ex)
        {
            // Chỉ bắt ngoại lệ do KeyImporter tự ném (thông báo chỉ chứa SKU/giới hạn, không chứa key). Lỗi EF/Npgsql
            // (InvalidOperationException, DbUpdateException) đi tiếp ⇒ 500 + log, không bị trình bày như lỗi nghiệp vụ.
            return Error.BusinessRule("inventory.import_rejected", ex.Message);
        }
    }
}
