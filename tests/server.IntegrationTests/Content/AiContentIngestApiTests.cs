using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using server.Infrastructure.Persistence;
using server.IntegrationTests.Infrastructure;

namespace server.IntegrationTests.Content;

/// <summary>
/// Kiểm thử tích hợp cho API tích hợp bài viết AI ngoài (<c>AiContentIngestController</c>):
/// xác thực <c>X-Content-Api-Key</c>, đẩy bài Markdown vào hàng chờ kiểm duyệt (<c>pending_review</c>)
/// và đảm bảo bài chưa duyệt không lộ ra API công khai.
/// </summary>
public class AiContentIngestApiTests : IAsyncLifetime
{
    private const string IngestSecret = "integration-test-content-ingest-secret-key-2026";
    private const string Password = "Ngựa vằn chạy 42 vòng";

    private readonly IngestApiFactory _factory = new();

    public Task InitializeAsync() => TestDatabase.EnsureMigratedAsync();

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Ingest_rejects_missing_or_wrong_api_key_with_401()
    {
        HttpClient c = _factory.CreateClient();

        HttpResponseMessage noKey = await c.PostAsJsonAsync("/api/integrations/content/ai-drafts", new
        {
            title = "Bài thử không có key",
            markdown = "## Mục 1\n\nNội dung thử nghiệm.",
        });
        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

        using var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/integrations/content/ai-drafts");
        badReq.Headers.Add("X-Content-Api-Key", "wrong-key");
        badReq.Content = JsonContent.Create(new
        {
            title = "Bài thử sai key",
            markdown = "## Mục 1\n\nNội dung thử nghiệm.",
        });
        HttpResponseMessage badKey = await c.SendAsync(badReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badKey.StatusCode);
    }

    [Fact]
    public async Task Ingest_creates_pending_review_draft_hidden_from_public_until_admin_publishes()
    {
        // Đảm bảo có ít nhất 1 admin active để làm tác giả mặc định cho bài AI ingest.
        string adminToken = await CreateAdminAndLoginAsync();

        HttpClient ingestClient = _factory.CreateClient();
        ingestClient.DefaultRequestHeaders.Add("X-Content-Api-Key", IngestSecret);

        string slug = TestDatabase.Unique("ai-news");
        HttpResponseMessage created = await ingestClient.PostAsJsonAsync("/api/integrations/content/ai-drafts", new
        {
            type = "news",
            slug,
            title = "Hướng dẫn tối ưu bản quyền doanh nghiệp 2026",
            excerpt = "Tóm tắt ngắn gọn cho bài viết AI đẩy vào hàng chờ kiểm duyệt.",
            markdown = "## Tổng quan\n\nDoanh nghiệp cần kiểm soát tài sản phần mềm tập trung.\n\n- Giảm rủi ro pháp lý\n- Tối ưu chi phí định kỳ",
            keyPoints = new[] { "Kiểm soát tập trung", "Tối ưu chi phí" },
            sourceName = "n8n-test",
        });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        Guid postId = doc.RootElement.GetProperty("id").GetGuid();
        Assert.Equal("pending_review", doc.RootElement.GetProperty("status").GetString());

        // Chưa duyệt ⇒ API công khai phải trả 404.
        HttpResponseMessage pubBefore = await _factory.CreateClient().GetAsync($"/api/content/posts/news/{slug}");
        Assert.Equal(HttpStatusCode.NotFound, pubBefore.StatusCode);

        // Admin đọc được bài trong CMS với ETag và xuất bản được.
        HttpClient adminClient = _factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        HttpResponseMessage adminGet = await adminClient.GetAsync($"/api/admin/content/posts/{postId}");
        Assert.Equal(HttpStatusCode.OK, adminGet.StatusCode);
        string etag = adminGet.Headers.ETag!.Tag;

        using var pubReq = new HttpRequestMessage(HttpMethod.Post, $"/api/admin/content/posts/{postId}/publish");
        pubReq.Headers.TryAddWithoutValidation("If-Match", etag);
        pubReq.Content = JsonContent.Create(new { });
        HttpResponseMessage published = await adminClient.SendAsync(pubReq);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        // Sau khi duyệt xuất bản ⇒ API công khai trả 200.
        HttpResponseMessage pubAfter = await _factory.CreateClient().GetAsync($"/api/content/posts/news/{slug}");
        Assert.Equal(HttpStatusCode.OK, pubAfter.StatusCode);
    }

    private async Task<string> CreateAdminAndLoginAsync()
    {
        string email = $"admin-{TestDatabase.Unique("ingest")}@dxtechs.test";
        HttpClient c = _factory.CreateClient();
        HttpResponseMessage reg = await c.PostAsJsonAsync("/api/auth/register", new { email, password = Password, fullName = "Admin Ingest" });
        reg.EnsureSuccessStatusCode();
        using JsonDocument regDoc = JsonDocument.Parse(await reg.Content.ReadAsStringAsync());
        Guid userId = regDoc.RootElement.GetProperty("user").GetProperty("id").GetGuid();

        await using (AppDbContext db = TestDatabase.CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE identity.users SET role = 'admin' WHERE id = {userId}");
        }

        HttpResponseMessage login = await c.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        login.EnsureSuccessStatusCode();
        using JsonDocument loginDoc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return loginDoc.RootElement.GetProperty("accessToken").GetString()!;
    }

    private sealed class IngestApiFactory : ApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Content:Ai:IngestApiKey", IngestSecret);
        }
    }
}
