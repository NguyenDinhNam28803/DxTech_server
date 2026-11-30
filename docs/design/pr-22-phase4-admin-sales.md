# PR-22 — Phase 4: API quản trị bán hàng

Trang `/admin` của web trước đây dùng dữ liệu mẫu. PR này thêm các API đọc/ghi dữ liệu thật để trang đó chạy được.
Mọi endpoint dưới đây dùng policy `admin`: tài khoản phải đang hoạt động, role được kiểm tra lại trong DB, và security stamp được kiểm tra.
Editor nhận 403.

**Không thêm migration.** Các bảng, cột, CHECK constraint và quyền DB đều đã có từ Phase 3.
Riêng quyền sửa `payments.payments` vẫn chỉ cho 3 cột `resolved_*`.

## Endpoint

| Phương thức | Đường dẫn | Việc |
|---|---|---|
| GET | `/api/admin/sales/overview?days=30` | KPI của kỳ hiện tại và kỳ liền trước, doanh thu theo ngày (giờ VN, ngày không có đơn vẫn có điểm 0), số đơn theo trạng thái, top 5 sản phẩm, các việc cần làm ngay |
| GET | `/api/admin/orders?status=&q=&page=&pageSize=` | Danh sách đơn, mới nhất trước. `q` nhận mã đơn chính xác hoặc một phần email/tên khách |
| GET | `/api/admin/orders/{code}` | Chi tiết đơn: dòng hàng (key chỉ có 4 ký tự cuối), lịch sử, khoản tiền, và các thao tác đang được phép |
| POST | `/api/admin/orders/{code}/cancel` | Huỷ đơn `pending_payment`; key đang giữ về lại kho |
| POST | `/api/admin/orders/{code}/refund` | Ghi nhận hoàn tiền cho đơn `paid`/`fulfilled`. Lý do bắt buộc. Tuỳ chọn `revokeKeys` |
| POST | `/api/admin/orders/{code}/fulfill` | Xác nhận đã giao tay (gói account/manual): `paid` → `fulfilled` |
| POST | `/api/admin/payments/{id}/resolve` | Đánh dấu đã xử lý khoản tiền lệch. Ghi chú bắt buộc; ai làm trước thì được, người sau nhận 409 |
| GET | `/api/admin/inventory` | Tồn kho key theo gói: còn / đang giữ / đã giao / thu hồi, gói ít hàng xếp trước |
| GET | `/api/admin/inventory/batches?take=20` | Các lô nhập key gần nhất (từ CLI và từ web) |
| POST | `/api/admin/inventory/import` | Nhập key dán trên web. Dùng chung lõi với `--import-keys`. Lô ghi `source='admin'` kèm `imported_by`. Có `dryRun` để kiểm tra trước |
| GET | `/api/admin/customers?q=&role=&page=` | Danh sách tài khoản kèm số đơn đã trả và tổng chi tiêu |

## Quyết định và đánh đổi

1. **Doanh thu.** Doanh thu là tổng tiền các đơn có `paid_at` nằm trong kỳ và hiện vẫn ở trạng thái `paid` hoặc `fulfilled`.
   Đơn đã hoàn tiền bị loại vì tiền đã trả lại khách. Số tiền hoàn được báo riêng, tính theo `refunded_at`.
   Đánh đổi: hoàn tiền sẽ sửa lại doanh thu của kỳ cũ. Cách này đúng với quản trị dòng tiền, nhưng không giống kế toán dồn tích.
2. **Ngày cắt theo giờ Việt Nam** dùng offset cố định +7.
   Lý do: Việt Nam không có giờ mùa hè, nên dùng offset cố định thay cho tên múi giờ thì không phụ thuộc tzdata trong container hay PostgreSQL.
3. **Không có bảng tổng hợp và không thêm index `paid_at`.** Quy mô dự kiến chỉ vài nghìn đơn mỗi năm, nên mỗi lần gọi quét vài nghìn dòng.
   Khi vượt khoảng 1 triệu đơn thì thêm index hoặc bảng tổng hợp theo ngày.
4. **Phân trang offset** thay vì keyset. Admin cần tổng số và số trang, và dữ liệu nhỏ.
   Lọc theo trạng thái dùng index `ix_orders_status_created`. Tìm theo email/tên dùng `ILIKE '%q%'` (quét bảng).
   Ký tự `% _ \` do người dùng gõ được thoát qua `Shared/Text/Like`.
5. **Ranh giới module (ADR-001).**
   - Danh sách khách: Sales gọi `Identity.Contracts.IUserDirectory`, rồi tự tính số đơn và chi tiêu trên bảng của mình.
   - Chi tiết đơn: Sales gọi `Payments.Contracts.IPaymentLedger` và `Inventory.Contracts.IKeyReservation.GetKeyHintsAsync`.
   - Trang kho: Inventory gọi `Catalog.Contracts.IVariantDirectory.ListAsync`.
   - Không module nào đọc bảng của module khác.
6. **Key không bao giờ rời server ở dạng rõ qua API admin.** Admin chỉ thấy 4 ký tự cuối và trạng thái.
   API nhập key chỉ trả số lượng và số thứ tự dòng lỗi, không trả nội dung dòng (ADR-014). Chỉ chủ đơn mới xem được key rõ.
7. **Hoàn tiền là ghi nhận.** Tiền được chuyển trả ở ngân hàng; API chỉ đổi trạng thái đơn và ghi lịch sử.
   - Key còn `reserved` (trường hợp giao lỗi) luôn về lại kho.
   - Nếu `revokeKeys`, key đã giao chuyển sang `revoked` với lý do `refund <mã>: <lý do>`, và khách không còn thấy key trên trang đơn.
   - Nếu không chọn `revokeKeys`, key vẫn `delivered` (ví dụ hoàn một phần hoặc bồi thường).
8. **Audit.** Mọi thao tác đổi trạng thái của admin ghi vào `sales.order_status_history` với `actor_type='admin'`, `actor_user_id` và lý do.
   Bảng này chỉ cho thêm dòng (quyền DB).
   Xử lý khoản tiền lệch ghi `resolved_by` và `resolution_note`.
9. **Ghi đồng thời.** Webhook, job hết hạn, khách và admin có thể cùng đổi một đơn.
   `xmin` của đơn khiến người ghi sau thất bại và nhận 409 `sales.order_changed`, để admin tải lại trang.
   Xử lý khoản tiền lệch là một câu `UPDATE … WHERE resolved_at IS NULL` có điều kiện.

## Kiểm thử

- `tests/server.IntegrationTests/Phase4/AdminSalesApiTests.cs`: 14 test chạy trên PostgreSQL thật.
  Test tổng quan dời dữ liệu về một tuần ngẫu nhiên trong quá khứ và dùng đồng hồ cố định, để không lẫn với lớp test khác chạy song song.
- `tests/server.UnitTests/Phase4/SalesOverviewRangeTests.cs` kiểm tra:
  - ranh giới ngày theo giờ VN,
  - việc thoát ký tự LIKE,
  - việc đọc tham số trạng thái.
- Cố ý làm hỏng 5 chỗ, mỗi lần đều có test đỏ:
  1. doanh thu tính cả đơn hoàn;
  2. xử lý khoản lệch ghi đè lần hai;
  3. bỏ thu hồi key khi hoàn tiền;
  4. nhập key từ web ghi nguồn `cli`;
  5. admin huỷ đơn mà không trả key về kho.
