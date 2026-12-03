using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using server.Infrastructure.Persistence;
using server.Modules.Assistant.Domain;
using server.Modules.Assistant.Persistence;

namespace server.UnitTests.Assistant;

/// <summary>AI-0c (ADR-016): schema <c>assistant</c> — quyền DB và các điểm thiết kế không được lệch.</summary>
public class AssistantSchemaTests
{
    private static string RepoRoot()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "server.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Không tìm thấy thư mục gốc repo.");
        }

        return root;
    }

    private static string Norm(string s) => Regex.Replace(s, @"\s+", " ").Trim();

    private static IModel Model()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=unused;Database=unused").Options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    /// <summary>
    /// roles.sql chạy lại ở mỗi lần deploy và mục 5 cấp lại UPDATE/DELETE cho mọi bảng ⇒ mục 5e phải thu hồi ĐÚNG như
    /// migration. Lệch nhau ⇒ lần deploy thứ hai âm thầm cho API quyền sửa lịch sử hội thoại.
    /// </summary>
    [Fact]
    public void Privileges_match_roles_sql_and_the_migration()
    {
        string root = RepoRoot();
        string rolesSql = File.ReadAllText(Path.Combine(root, "deploy", "postgres", "roles.sql"));
        string migration = File.ReadAllText(Directory.GetFiles(
            Path.Combine(root, "server", "Infrastructure", "Persistence", "Migrations"), "*_Assistant_Initial.cs").Single());

        Assert.Contains(Norm(AssistantPrivileges.Sql), Norm(rolesSql));
        Assert.Contains(Norm(AssistantPrivileges.Sql), Norm(migration));
        Assert.Contains("REVOKE UPDATE, DELETE, TRUNCATE ON assistant.messages, assistant.tool_calls", AssistantPrivileges.Sql);
    }

    /// <summary>
    /// Preserved thinking (ADR-016 §5): content phải lưu NGUYÊN VĂN. Ai đó "tối ưu" sang jsonb (sắp lại khoá, bỏ khoảng
    /// trắng) là phá tính hợp lệ của khối thinking mà không có lỗi nào báo ra.
    /// </summary>
    [Fact]
    public void Message_content_is_json_not_jsonb()
    {
        IProperty content = Model().FindEntityType(typeof(Message))!.FindProperty(nameof(Message.Content))!;
        Assert.Equal("json", content.GetColumnType());
    }

    /// <summary>Xoá theo hạn chỉ chạm conversations; bảng con phải đi theo CASCADE (app không có quyền DELETE trên chúng).</summary>
    [Fact]
    public void Child_tables_cascade_from_conversations()
    {
        IModel model = Model();
        foreach (Type child in new[] { typeof(Message), typeof(ToolCall), typeof(Feedback) })
        {
            IForeignKey fk = model.FindEntityType(child)!.GetForeignKeys()
                .Single(f => f.PrincipalEntityType.ClrType == typeof(Conversation));
            Assert.Equal(DeleteBehavior.Cascade, fk.DeleteBehavior);
        }
    }

    /// <summary>Bắt buộc đăng nhập (B22): mỗi hội thoại có chủ; không có cột IP.</summary>
    [Fact]
    public void Conversation_requires_user_and_stores_no_ip()
    {
        IEntityType conversation = Model().FindEntityType(typeof(Conversation))!;
        Assert.False(conversation.FindProperty(nameof(Conversation.UserId))!.IsNullable);
        Assert.DoesNotContain(conversation.GetProperties(), p => p.GetColumnName().Contains("ip", StringComparison.Ordinal));
    }

    [Fact]
    public void Message_role_and_kind_pairs_are_checked_in_the_database()
    {
        string check = Model().FindEntityType(typeof(Message))!.GetCheckConstraints()
            .Single(c => c.ModelName == "ck_messages_role_kind").Sql;
        Assert.Contains("role = 'assistant' AND kind = 'model'", check);
        Assert.Contains("kind IN ('text', 'tool_results')", check);
    }
}
