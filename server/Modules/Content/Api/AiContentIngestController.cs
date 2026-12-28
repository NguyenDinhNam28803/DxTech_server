using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using server.Infrastructure.Http;
using server.Modules.Content.Features.Admin;
using server.Modules.Content.Features.Ai;
using server.Shared.Results;

namespace server.Modules.Content.Api;

/// <summary>
/// API tích hợp tự động cho hệ thống AI bên ngoài (n8n, Make.com, script tự động…).
/// Không dùng cookie/JWT người dùng — xác thực bằng khoá bí mật <c>X-Content-Api-Key</c> (so sánh hằng thời gian SHA-256).
/// Mọi bài viết đẩy vào đều mang trạng thái <c>pending_review</c> để Admin kiểm duyệt trên <c>/dx-console/content</c>;
/// mọi ảnh tải lên &gt; 2 MB đều được máy chủ tự giải mã, xoay chiều EXIF và nén sang WebP ≤ 2 MB.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/integrations/content")]
public sealed class AiContentIngestController(AiContentIngestHandler ingest) : ControllerBase
{
    private string? ExtractApiKey()
    {
        string? header = Request.Headers[AiContentIngestHandler.ApiKeyHeader].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(header))
        {
            return header;
        }

        string? auth = Request.Headers.Authorization.FirstOrDefault();
        if (auth is not null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return auth["Bearer ".Length..].Trim();
        }

        return null;
    }

    /// <summary>
    /// Đẩy một bài viết AI (dạng <c>markdown</c> hoặc mảng <c>blocks</c>, kèm tuỳ chọn <c>coverImageBase64</c> tự nén ≤ 2 MB)
    /// vào hàng đợi kiểm duyệt (<c>pending_review</c>).
    /// </summary>
    [HttpPost("ai-drafts")]
    [RequestSizeLimit(30 * 1024 * 1024)]
    [ProducesResponseType(typeof(ExternalAiDraftResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> CreateDraft([FromBody] ExternalAiDraftRequest request, CancellationToken ct)
    {
        Result auth = ingest.ValidateApiKey(ExtractApiKey());
        if (auth.IsFailure)
        {
            return this.ToProblem(auth.Error);
        }

        Result<ExternalAiDraftResponse> res = await ingest.IngestDraftAsync(request, ct);
        if (res.IsFailure)
        {
            return this.ToProblem(res.Error);
        }

        return Created($"/api/admin/content/posts/{res.Value.Id}", res.Value);
    }

    /// <summary>
    /// Tải ảnh multipart trực tiếp từ pipeline AI ngoài (nhận ảnh tới 20 MB, server tự giải mã &amp; nén xuống WebP ≤ 2 MB).
    /// </summary>
    [HttpPost("media")]
    [RequestSizeLimit(22 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 22 * 1024 * 1024)]
    [ProducesResponseType(typeof(MediaView), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(MediaView), StatusCodes.Status200OK)]
    public async Task<IActionResult> UploadMedia(IFormFile? file, [FromForm] string? alt, CancellationToken ct)
    {
        Result auth = ingest.ValidateApiKey(ExtractApiKey());
        if (auth.IsFailure)
        {
            return this.ToProblem(auth.Error);
        }

        if (file is null)
        {
            return this.ToProblem(Error.Validation("content.invalid_media", "Thiếu file ảnh (trường file)."));
        }

        await using Stream stream = file.OpenReadStream();
        Result<MediaView> res = await ingest.UploadExternalMediaAsync(stream, file.Length, alt, ct);
        if (res.IsFailure)
        {
            return this.ToProblem(res.Error);
        }

        return res.Value.Duplicate ? Ok(res.Value) : Created(res.Value.Url, res.Value);
    }

    /// <summary>
    /// Tải ảnh dạng JSON Base64 từ pipeline AI ngoài (nhận ảnh tới 20 MB, server tự giải mã &amp; nén xuống WebP ≤ 2 MB).
    /// </summary>
    [HttpPost("media/base64")]
    [RequestSizeLimit(30 * 1024 * 1024)]
    [ProducesResponseType(typeof(MediaView), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(MediaView), StatusCodes.Status200OK)]
    public async Task<IActionResult> UploadMediaBase64([FromBody] ExternalBase64ImageRequest request, CancellationToken ct)
    {
        Result auth = ingest.ValidateApiKey(ExtractApiKey());
        if (auth.IsFailure)
        {
            return this.ToProblem(auth.Error);
        }

        Result<MediaView> res = await ingest.UploadBase64MediaAsync(request.Base64, request.Alt, ct);
        if (res.IsFailure)
        {
            return this.ToProblem(res.Error);
        }

        return res.Value.Duplicate ? Ok(res.Value) : Created(res.Value.Url, res.Value);
    }
}
