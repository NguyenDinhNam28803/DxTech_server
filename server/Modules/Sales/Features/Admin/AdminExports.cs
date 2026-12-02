using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using server.Infrastructure.Persistence;
using server.Infrastructure.Persistence.Conversions;
using server.Modules.Audit.Contracts;
using server.Modules.Identity.Contracts;
using server.Modules.Sales.Domain;
using server.Modules.Sales.Features.Orders;
using server.Shared.Csv;
using server.Shared.Paging;
using server.Shared.Results;

namespace server.Modules.Sales.Features.Admin;

/// <summary>
/// Xuất CSV đơn hàng / khách hàng cho admin (PR-25, thiết kế mục C). Mọi kiểm tra chạy TRƯỚC khi gửi byte đầu tiên:
/// <list type="number">
/// <item>Khoá advisory theo admin (2 request song song của cùng admin xếp hàng ⇒ không cùng lọt qua lần thứ 10).</item>
/// <item>Hạn mức <see cref="SalesOptions.ExportsPerAdminPerHour"/> đếm trên nhật ký admin ⇒ 429.</item>
/// <item>Đếm dòng; vượt <see cref="SalesOptions.MaxExportRows"/> ⇒ 422, admin thu hẹp bộ lọc.</item>
/// <item>Ghi nhật ký <c>export.*</c> ({filters, rowCount}) và COMMIT — nhật ký có trước khi dữ liệu rời server; file
///   hỏng giữa chừng thì vẫn tính là đã xuất (thà ghi thừa còn hơn mất dấu).</item>
/// </list>
/// Không bao giờ xuất: license key (kể cả 4 ký tự cuối), mật khẩu, token, ghi chú đối soát nội bộ.
/// </summary>
public sealed class AdminExportHandler
{
    private static readonly string[] ExportActions = [AuditActions.ExportOrders, AuditActions.ExportCustomers];

    private readonly AppDbContext _db;
    private readonly IUserDirectory _users;
    private readonly IAdminAudit _audit;
    private readonly SalesOptions _options;
    private readonly TimeProvider _time;

    internal AdminExportHandler(AppDbContext db, IUserDirectory users, IAdminAudit audit, IOptions<SalesOptions> options, TimeProvider time)
    {
        _db = db;
        _users = users;
        _audit = audit;
        _options = options.Value;
        _time = time;
    }

    internal static readonly string[] OrderHeader =
    [
        "Mã đơn", "Trạng thái", "Ngày tạo", "Ngày trả tiền", "Ngày giao", "Ngày huỷ", "Ngày hoàn tiền",
        "Email khách", "Tên khách", "Công ty (hoá đơn)", "Mã số thuế", "Địa chỉ hoá đơn", "Email nhận hoá đơn",
        "Sản phẩm", "Gói", "SKU", "Đơn giá (VND)", "Số lượng", "Thành tiền dòng (VND)",
        "Tạm tính đơn (VND)", "Giảm giá đơn (VND)", "Tổng đơn (VND)",
    ];

    internal static readonly string[] CustomerHeader =
    [
        "Email", "Họ tên", "Vai trò", "Trạng thái tài khoản", "Công ty", "Mã số thuế",
        "Ngày đăng ký", "Đăng nhập gần nhất", "Số đơn đã trả", "Tổng chi (VND)", "Đơn gần nhất",
    ];

    /// <summary>Mỗi dòng = một dòng hàng (đơn nhiều gói ⇒ nhiều dòng, lặp thông tin đơn). Thông tin hoá đơn là ảnh chụp lúc đặt.</summary>
    public async Task<Result<CsvFile>> OrdersAsync(Guid adminId, AdminOrderFilter filter, CancellationToken ct)
    {
        Result<IQueryable<Order>> filtered = AdminOrdersHandler.Filter(_db.Set<Order>().AsNoTracking(), filter);
        if (filtered.IsFailure)
        {
            return filtered.Error;
        }

        IQueryable<Order> orders = filtered.Value;
        Result<long> rows = await GuardAsync(adminId, async () => Result.Success(await orders.SelectMany(o => o.Items).LongCountAsync(ct)),
            AuditActions.ExportOrders, "orders", new { filter.Status, filter.Q, filter.From, filter.To }, ct);
        if (rows.IsFailure)
        {
            return rows.Error;
        }

        var lines = from o in orders
                    from i in o.Items
                    orderby o.CreatedAt descending, o.Id descending, i.Id
                    select new
                    {
                        o.Code, o.Status, o.CreatedAt, o.PaidAt, o.FulfilledAt, o.CancelledAt, o.RefundedAt,
                        o.CustomerEmail, o.CustomerName, o.VatInfo,
                        i.ProductNameSnapshot, i.VariantNameSnapshot, i.SkuSnapshot, i.UnitPriceVnd, i.Quantity, i.LineTotalVnd,
                        o.SubtotalVnd, o.DiscountVnd, o.TotalVnd,
                    };

        return new CsvFile(FileName("don-hang"), async (csv, token) =>
        {
            await csv.RowAsync(OrderHeader);
            await foreach (var l in lines.AsAsyncEnumerable().WithCancellation(token))
            {
                Vat vat = Vat.Parse(l.VatInfo);
                await csv.Text(l.Code).Text(SnakeCaseEnumConverter<OrderStatus>.ToProvider(l.Status))
                    .Time(l.CreatedAt).Time(l.PaidAt).Time(l.FulfilledAt).Time(l.CancelledAt).Time(l.RefundedAt)
                    .Text(l.CustomerEmail).Text(l.CustomerName)
                    .Text(vat.CompanyName).Text(vat.TaxCode).Text(vat.Address).Text(vat.Email)
                    .Text(l.ProductNameSnapshot).Text(l.VariantNameSnapshot).Text(l.SkuSnapshot)
                    .Number(l.UnitPriceVnd).Number(l.Quantity).Number(l.LineTotalVnd)
                    .Number(l.SubtotalVnd).Number(l.DiscountVnd).Number(l.TotalVnd)
                    .EndRowAsync();
            }
        });
    }

    /// <summary>Mỗi dòng = một tài khoản, cùng bộ lọc và thứ tự với trang Khách hàng.</summary>
    public async Task<Result<CsvFile>> CustomersAsync(Guid adminId, string? query, string? role, CancellationToken ct)
    {
        // Trang 1 cỡ 1: vừa kiểm tra role (400 identity.bad_role) vừa lấy tổng số dòng bằng đúng bộ lọc của trang danh sách.
        Result<long> rows = await GuardAsync(adminId, async () =>
            {
                Result<PagedResult<UserDirectoryEntry>> probe = await _users.ListAsync(query, role, new PageRequest(1, 1), ct);
                return probe.IsFailure ? probe.Error : Result.Success(probe.Value.Total);
            },
            AuditActions.ExportCustomers, "customers", new { q = query, role }, ct);
        if (rows.IsFailure)
        {
            return rows.Error;
        }

        return new CsvFile(FileName("khach-hang"), async (csv, token) =>
        {
            // Số liệu mua hàng của MỌI người đã từng đặt đơn: một truy vấn gom nhóm (số người mua ≪ số đơn), rồi ghép
            // trong bộ nhớ khi đọc tài khoản theo luồng — mỗi module chỉ đọc bảng của mình (ADR-001).
            Dictionary<Guid, (int Paid, long Spent, DateTimeOffset Last)> stats = (await _db.Set<Order>().AsNoTracking()
                    .GroupBy(o => o.UserId)
                    .Select(g => new
                    {
                        UserId = g.Key,
                        Paid = g.Count(o => o.Status == OrderStatus.Paid || o.Status == OrderStatus.Fulfilled),
                        Spent = g.Sum(o => o.Status == OrderStatus.Paid || o.Status == OrderStatus.Fulfilled ? o.TotalVnd : 0),
                        Last = g.Max(o => o.CreatedAt),
                    })
                    .ToListAsync(token))
                .ToDictionary(x => x.UserId, x => (x.Paid, x.Spent, x.Last));

            await csv.RowAsync(CustomerHeader);
            await foreach (UserDirectoryEntry u in _users.StreamAsync(query, role, token))
            {
                bool has = stats.TryGetValue(u.Id, out var s);
                await csv.Text(u.Email).Text(u.FullName).Text(u.Role).Text(u.Status).Text(u.CompanyName).Text(u.TaxCode)
                    .Time(u.CreatedAt).Time(u.LastLoginAt)
                    .Number(has ? s.Paid : 0).Number(has ? s.Spent : 0).Time(has ? s.Last : (DateTimeOffset?)null)
                    .EndRowAsync();
            }
        });
    }

    /// <summary>Khoá theo admin → hạn mức → đếm dòng → nhật ký + commit. Trả số dòng sẽ xuất.</summary>
    private async Task<Result<long>> GuardAsync(
        Guid adminId, Func<Task<Result<long>>> countRows, string action, string entityId, object filters, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        string key = adminId.ToString();
        await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext('sales.export'), hashtext({key}))", ct);

        DateTimeOffset now = _time.GetUtcNow();
        int recent = await _audit.CountSinceAsync(adminId, ExportActions, now.AddHours(-1), ct);
        if (recent >= _options.ExportsPerAdminPerHour)
        {
            return Error.TooManyRequests("sales.export_rate_limited",
                $"Đã xuất {_options.ExportsPerAdminPerHour} lần trong 1 giờ qua — thử lại sau.");
        }

        Result<long> rows = await countRows();
        if (rows.IsFailure)
        {
            return rows.Error;
        }

        if (rows.Value > _options.MaxExportRows)
        {
            return Error.BusinessRule("sales.export_too_large",
                $"Kết quả có {rows.Value} dòng, vượt giới hạn {_options.MaxExportRows} dòng mỗi file — thu hẹp bộ lọc (ví dụ theo khoảng ngày).");
        }

        _audit.Record(adminId, action, AuditEntityTypes.Export, entityId, after: new { filters, rowCount = rows.Value });
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return rows.Value;
    }

    private string FileName(string kind)
        => string.Create(CultureInfo.InvariantCulture, $"dxtechs-{kind}-{_time.GetUtcNow().ToOffset(CsvWriter.VietnamOffset):yyyy-MM-dd-HHmm}.csv");

    /// <summary>Ảnh chụp thông tin hoá đơn trên đơn (<c>Order.VatInfo</c>: {companyName, taxCode, address, email}).</summary>
    private readonly record struct Vat(string? CompanyName, string? TaxCode, string? Address, string? Email)
    {
        public static Vat Parse(string? json)
        {
            if (json is null)
            {
                return default;
            }

            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement r = doc.RootElement;
            return new Vat(Get(r, "companyName"), Get(r, "taxCode"), Get(r, "address"), Get(r, "email"));
        }

        private static string? Get(JsonElement e, string name)
            => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }
}
