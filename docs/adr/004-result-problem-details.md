# ADR-004: Result<T> + ProblemDetails cho lỗi nghiệp vụ

- **Trạng thái:** Đã áp dụng — PR-1 (`Shared/Results`, `Infrastructure/Http/ResultHttpExtensions`)
- **Ngày:** 2026-11-18

## Bối cảnh
Client (`src/api` của DXTechs) đọc lỗi theo chuẩn RFC 7807; cần một cách trả lỗi thống nhất cho mọi module.

## Quyết định
Lỗi dự đoán được trả về bằng `Result`/`Result<T>` chứa `Error(Code, Message, Type, FieldErrors)`. `ErrorType` → HTTP: Validation 400, Unauthorized 401, Forbidden 403, NotFound 404, Conflict 409, BusinessRule 422. Một chỗ duy nhất (`ToActionResult`/`ToProblem`) đổi sang ProblemDetails, thêm phần mở rộng `code`. Exception chỉ cho lỗi bất ngờ → 500 qua `UseExceptionHandler`, không lộ chi tiết.

**Bổ sung 02/12/2026 (PR-23, code review Phase 4 N1) — ranh giới 409 / 422:**
- **409 Conflict:** xung đột với trạng thái *hiện tại* của tài nguyên, thường do người/luồng khác vừa đổi: trùng khoá,
  ghi đè đồng thời (`xmin`), và **sai trạng thái** (huỷ đơn đã thanh toán, khoá tài khoản đã bị khoá). Client tải lại rồi để người dùng quyết định.
- **422 Unprocessable:** quy tắc nghiệp vụ *không phụ thuộc thời điểm*, tải lại cũng không đổi kết quả: vượt hạn mức đơn/ngày,
  tài khoản đã ẩn danh hoá, coupon hết hạn, cửa hàng chưa mở thanh toán.
- Đây là ghi lại thực tế từ PR-11 (web đang tải lại đơn khi gặp 409), không đổi mã lỗi nào đang chạy.

## Phương án đã cân nhắc và loại
Ném exception cho mọi lỗi; envelope tự chế `{success, data}`.

## Hệ quả
Phải kiểm tra `IsFailure`. Mã lỗi (`code`) là hợp đồng với client: không đổi tên sau khi đã phát hành.
