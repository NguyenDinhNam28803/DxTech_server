namespace server.Shared.Text;

/// <summary>
/// Thoát ký tự đặc biệt của LIKE/ILIKE (<c>% _ \</c>) trong chuỗi người dùng gõ — để "50%" tìm đúng "50%"
/// chứ không khớp mọi thứ bắt đầu bằng "50". Dùng cùng <see cref="EscapeChar"/> trong <c>EF.Functions.ILike</c>.
/// </summary>
public static class Like
{
    public const string EscapeChar = "\\";

    public static string Escape(string input)
        => input.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
