namespace server.Shared.Export;

/// <summary>Định dạng file xuất (PR-25b). Tham số <c>format</c> của API: <c>csv</c> (mặc định) | <c>xlsx</c>.</summary>
public enum ExportFormat
{
    /// <summary>CSV UTF-8 có BOM — nhẹ, đọc được bằng mọi công cụ. Excel tự đổi ô toàn chữ số thành số (mất số 0 đầu của MST).</summary>
    Csv,

    /// <summary>Excel — ô văn bản luôn là văn bản (MST giữ số 0 đầu), tiền có dấu phân cách, ngày là kiểu ngày.</summary>
    Xlsx,
}

public static class ExportFormats
{
    /// <summary>null/rỗng ⇒ CSV (giữ tương thích PR-25). Không phân biệt hoa thường.</summary>
    public static bool TryParse(string? value, out ExportFormat format)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case null or "" or "csv":
                format = ExportFormat.Csv;
                return true;
            case "xlsx":
                format = ExportFormat.Xlsx;
                return true;
            default:
                format = default;
                return false;
        }
    }

    public static string Extension(this ExportFormat format) => format == ExportFormat.Xlsx ? "xlsx" : "csv";

    public static string ContentType(this ExportFormat format) => format == ExportFormat.Xlsx
        ? "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
        : "text/csv; charset=utf-8";
}

/// <summary>
/// File xuất ghi theo dòng (PR-25, PR-25b). Handler trả cái này SAU khi đã kiểm tra quyền, hạn mức, số dòng và ghi nhật ký:
/// khi byte đầu tiên đã gửi thì không còn đổi được mã HTTP sang lỗi nữa.
/// </summary>
/// <param name="BaseName">Tên file không đuôi, chỉ ký tự ASCII an toàn (handler tự sinh, không lấy từ người dùng).</param>
/// <param name="SheetName">Tên trang tính XLSX (≤ 31 ký tự, không chứa <c>[]:*?/\</c>).</param>
public sealed record ExportFile(string BaseName, string SheetName, ExportFormat Format, Func<ITableWriter, CancellationToken, Task> WriteAsync)
{
    public string FileName => $"{BaseName}.{Format.Extension()}";
}
