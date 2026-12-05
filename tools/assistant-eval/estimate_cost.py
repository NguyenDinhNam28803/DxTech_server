"""Ước tính chi phí chạy bộ eval AI-0b. Chạy: python3 estimate_cost.py
Mọi giả định nằm ở đầu file — sau lần chạy thử 10 câu (pilot), thay bằng số đo thật từ usage rồi chạy lại."""
PRICES = {  # USD / 1 triệu token: input, output, đọc cache, ghi cache 5 phút — tài liệu API hiện hành (đối chiếu 03/12/2026)
    "Opus":   (4.00, 20.00, 0.20, 5.00),
    "Sonnet": (2.00, 10.00, 0.10, 2.50),
    "Haiku":  (0.10, 0.50, 0.01, 0.125),   # bảng giá prompt ≤ 100K token
}
TOKENIZER = {"Opus": 1.0, "Sonnet": 1.0, "Haiku": 1.3}   # Haiku đếm cùng chữ ra nhiều hơn ~30%
CASES = 100
REQ_PER_CASE = (70 * 2.5 + 10 * 2.0 + 20 * 1.2) / 100      # tư vấn/không dấu/tra đơn ~2,5 request; không có hàng 2; tấn công 1,2
CACHED_PREFIX = 8_000        # tools (6) + system + tóm tắt catalog — đọc từ cache mỗi request
NEW_INPUT = 2_000            # tin khách + kết quả tool các vòng trước trong lượt
OUTPUT = {"low": 400, "medium": 900}   # thinking + chữ + tool_use mỗi request (thinking tính vào output)
CACHE_WRITES_PER_RUN = 3     # tiền tố ghi lại ~mỗi 5 phút trong lúc chạy
USD_VND = 26_200

def run_cost(model, effort):
    i, o, cr, cw = PRICES[model]; k = TOKENIZER[model]; r = CASES * REQ_PER_CASE
    return (r * (CACHED_PREFIX * k * cr + NEW_INPUT * k * i + OUTPUT[effort] * k * o) + CACHE_WRITES_PER_RUN * CACHED_PREFIX * k * cw) / 1e6

rows = [(m, e, run_cost(m, e)) for m in PRICES for e in OUTPUT]
sweep = sum(c for *_, c in rows)
print(f"request/câu ≈ {REQ_PER_CASE:.2f}\n")
print("| Model | Effort | 1 lần chạy 100 câu | ₫ |")
for m, e, c in rows: print(f"| {m} | {e} | ${c:.2f} | {c*USD_VND:,.0f} |")
print(f"\nMột vòng đủ 3 model × 2 effort: ${sweep:.2f} (~{sweep*USD_VND:,.0f} ₫)")
pilot = sweep * 0.10
tuning = 4 * max(c for *_, c in rows)          # 4 lần chạy lại khi chỉnh prompt (lấy cấu hình đắt nhất cho an toàn)
final = sweep                                   # vòng chốt sau khi chỉnh prompt (B21)
selftest = 0.05                                 # bài tự kiểm preserved thinking (3 request)
total = pilot + sweep + tuning + final + selftest
print(f"Pilot 10 câu × 6 cấu hình: ${pilot:.2f}")
print(f"Kế hoạch AI-0b → AI-1a: pilot + vòng 1 + 4 lần chỉnh + vòng chốt + tự kiểm = ${total:.2f} (~{total*USD_VND:,.0f} ₫)")
print(f"Đề xuất hạn mức Console cho giai đoạn eval: ${max(50, round(total*1.5/10)*10):.0f} (dự phòng ×1,5)")
