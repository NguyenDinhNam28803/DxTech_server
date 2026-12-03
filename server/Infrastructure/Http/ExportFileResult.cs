using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using server.Shared.Export;

namespace server.Infrastructure.Http;

/// <summary>Trả <see cref="ExportFile"/> dạng tải về (<c>attachment</c>), không cache — CSV hoặc XLSX tuỳ <see cref="ExportFile.Format"/>.</summary>
public sealed class ExportFileResult(ExportFile file) : IActionResult
{
    public async Task ExecuteResultAsync(ActionContext context)
    {
        HttpResponse response = context.HttpContext.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = file.Format.ContentType();
        response.Headers[HeaderNames.ContentDisposition] = $"attachment; filename=\"{file.FileName}\"";
        response.Headers[HeaderNames.CacheControl] = "no-store";
        response.Headers["X-Content-Type-Options"] = "nosniff";

        CancellationToken ct = context.HttpContext.RequestAborted;
        await using ITableWriter writer = file.Format == ExportFormat.Xlsx
            ? new XlsxWriter(response.Body, file.SheetName)
            : new CsvWriter(response.Body);
        await file.WriteAsync(writer, ct);
        await writer.CompleteAsync(); // chỉ khi ghi đủ — lỗi giữa chừng thì XLSX không gửi gì
    }
}

public static class ExportFileResultExtensions
{
    /// <summary>Thành công ⇒ file; thất bại ⇒ ProblemDetails như mọi endpoint khác.</summary>
    public static IActionResult ToExportResult(this ControllerBase controller, Shared.Results.Result<ExportFile> result)
        => result.IsSuccess ? new ExportFileResult(result.Value) : controller.ToProblem(result.Error);
}
