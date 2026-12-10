# Bộ eval trợ lý AI (AI-0b)

Thiết kế, luật chấm, quy trình và ước tính chi phí: `docs/design/ai-assistant-eval.md`.

```bash
python3 tools/assistant-eval/build_cases.py     # sinh lại cases.jsonl sau khi sửa câu
python3 tools/assistant-eval/estimate_cost.py   # ước tính chi phí (sửa giả định ở đầu file)
dotnet test tests/server.UnitTests --filter "FullyQualifiedName~EvalGrader"   # kiểm tra dữ liệu + bộ chấm
```

`catalog.json` là dữ liệu THỬ (giá không phải bảng giá bán). Runner chạy câu qua model thật làm ở AI-1a và chỉ chạy khi
Backend Lead đồng ý chi phí.

## Câu hỏi khách thật (B18)

```bash
python3 tools/assistant-eval/make_collection_template.py          # tạo file Excel mẫu gửi nhân viên bán hàng
python3 tools/assistant-eval/import_real_cases.py cau-hoi.xlsx    # nhận file đã điền → real-cases.jsonl
python3 tools/assistant-eval/test_import_real_cases.py            # kiểm tra công cụ (cần openpyxl; không chạy trong CI)
```

Công cụ nhập **từ chối** dòng còn dữ liệu cá nhân (SĐT, email, mã đơn, MST, link Zalo/Facebook) và in số hàng để nhân viên sửa.
Câu ra với `expect: {"judgeOnly": true}` và `judge` bắt đầu bằng `[CẦN DUYỆT]`: người soạn eval phải đối chiếu catalog rồi điền
tiêu chí chấm (`toolsAny`, `mentionAny`, `ordersNone`…) và bỏ tiền tố trước khi câu được tính vào điểm.
