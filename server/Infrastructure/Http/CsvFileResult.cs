using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using server.Shared.Csv;

namespace server.Infrastructure.Http;

/// <summary>Trả <see cref="CsvFile"/>: <c>text/csv; charset=utf-8</c>, tải về (<c>attachment</c>), không cache.</summary>
public sealed class CsvFileResult(CsvFile file) : IActionResult
{
    public async Task ExecuteResultAsync(ActionContext context)
    {
        HttpResponse response = context.HttpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "text/csv; charset=utf-8";
        response.Headers[HeaderNames.ContentDisposition] = $"attachment; filename=\"{file.FileName}\"";
        response.Headers[HeaderNames.CacheControl] = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";

        CancellationToken ct = context.HttpContext.RequestAborted;
        await using var csv = new CsvWriter(response.Body);
        await file.WriteAsync(csv, ct);
    }
}

public static class CsvFileResultExtensions
{
    /// <summary>Thành công ⇒ file CSV; thất bại ⇒ ProblemDetails như mọi endpoint khác.</summary>
    public static IActionResult ToCsvResult(this ControllerBase controller, Shared.Results.Result<CsvFile> result)
        => result.IsSuccess ? new CsvFileResult(result.Value) : controller.ToProblem(result.Error);
}
