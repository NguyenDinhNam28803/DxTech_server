using System.Runtime.CompilerServices;

namespace server.Modules.Assistant.Llm;

/// <summary>
/// Client mặc định khi chưa có bản thật: ném lỗi rõ ràng thay vì để DI báo thiếu dịch vụ lúc khởi động (kiểm tra DI ở môi trường
/// phát triển sẽ làm cả ứng dụng không chạy). Bản thật (<c>AnthropicLlmClient</c> hoặc bản <c>HttpClient</c> nếu B10 không duyệt
/// ngoại lệ SDK) đăng ký thay thế ở bước chạy eval thật.
/// </summary>
internal sealed class UnconfiguredLlmClient : ILlmClient
{
    public async IAsyncEnumerable<LlmEvent> StreamAsync(LlmRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        throw new LlmException(LlmErrorKind.Invalid, "Chưa cấu hình ILlmClient: trợ lý chưa được nối với nhà cung cấp model.");
#pragma warning disable CS0162 // iterator cần ít nhất một yield để biên dịch
        yield break;
#pragma warning restore CS0162
    }
}
