namespace server.Shared.Csv;

/// <summary>
/// File CSV ghi theo luồng (PR-25). Handler trả cái này SAU khi đã kiểm tra quyền, hạn mức, số dòng và ghi nhật ký:
/// khi byte đầu tiên đã gửi thì không còn đổi được mã HTTP sang lỗi nữa.
/// </summary>
/// <param name="FileName">Chỉ ký tự ASCII an toàn (handler tự sinh, không lấy từ người dùng).</param>
public sealed record CsvFile(string FileName, Func<CsvWriter, CancellationToken, Task> WriteAsync);
