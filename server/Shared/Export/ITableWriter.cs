namespace server.Shared.Export;

/// <summary>
/// Ghi một bảng theo từng dòng, dùng chung cho CSV và XLSX (PR-25b). Handler chỉ biết "ô văn bản / số / thời điểm",
/// không biết định dạng file ⇒ hai định dạng luôn cùng cột, cùng thứ tự, cùng dữ liệu.
/// </summary>
public interface ITableWriter : IAsyncDisposable
{
    /// <summary>Ô văn bản (null ⇒ ô trống).</summary>
    ITableWriter Text(string? value);

    /// <summary>Ô số nguyên (tiền VND, số lượng). null ⇒ ô trống.</summary>
    ITableWriter Number(long? value);

    /// <summary>Thời điểm, hiển thị theo giờ Việt Nam. null ⇒ ô trống.</summary>
    ITableWriter Time(DateTimeOffset? value);

    Task EndRowAsync();

    /// <summary>Dòng tiêu đề (XLSX: chữ đậm, cố định khi cuộn).</summary>
    Task HeaderAsync(IReadOnlyList<string> titles);

    /// <summary>
    /// Kết thúc file và gửi phần còn lại tới luồng đích. Chỉ gọi khi đã ghi xong mọi dòng: lỗi giữa chừng thì KHÔNG gọi
    /// ⇒ XLSX không gửi file hỏng (chưa byte nào rời server), CSV dừng ở dòng đang ghi và kết nối bị cắt.
    /// </summary>
    Task CompleteAsync();
}
