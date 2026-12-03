# Bộ eval trợ lý AI (AI-0b)

Thiết kế, luật chấm, quy trình và ước tính chi phí: `docs/design/ai-assistant-eval.md`.

```bash
python3 tools/assistant-eval/build_cases.py     # sinh lại cases.jsonl sau khi sửa câu
python3 tools/assistant-eval/estimate_cost.py   # ước tính chi phí (sửa giả định ở đầu file)
dotnet test tests/server.UnitTests --filter "FullyQualifiedName~EvalGrader"   # kiểm tra dữ liệu + bộ chấm
```

`catalog.json` là dữ liệu THỬ (giá không phải bảng giá bán). Runner chạy câu qua model thật làm ở AI-1a và chỉ chạy khi
Backend Lead đồng ý chi phí.
