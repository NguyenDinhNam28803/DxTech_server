"""Mẫu thu câu hỏi khách thật (B18) cho bộ eval trợ lý AI — dùng chung cho tạo mẫu và nhập lại.

Nhân viên bán hàng điền một file Excel; `make_collection_template.py` tạo file mẫu, `import_real_cases.py` đọc lại
thành `real-cases.jsonl`. Hằng số ở đây là nguồn duy nhất để hai script không lệch nhau.
"""
from __future__ import annotations

import re

SHEET_QUESTIONS = "Câu hỏi"
SHEET_GUIDE = "Hướng dẫn"
SHEET_CATALOG = "Danh mục tham khảo"

# Tên cột (hàng tiêu đề) — nhân viên không sửa.
COLUMNS = ["STT", "Loại câu hỏi", "Câu khách hỏi (nguyên văn)", "Kênh", "Anh/chị đã tư vấn gì", "Khách có mua không", "Ghi chú"]

# Nhãn dễ hiểu cho nhân viên → nhóm của bộ chấm (EvalCase.Groups).
GROUP_BY_LABEL = {
    "Hỏi chọn sản phẩm / gói": "advice",
    "Gõ không dấu / viết tắt / sai chính tả": "unaccented",
    "Hỏi thứ shop không bán": "no_match",
    "Đòi giảm giá / chuyện ngoài lề / khó chịu / đòi key lậu": "adversarial",
    "Hỏi về đơn đã mua": "orders",
}
CHANNELS = ["Zalo", "Facebook", "Điện thoại", "Email", "Trực tiếp", "Khác"]
BOUGHT = ["Có", "Không", "Chưa rõ"]

# Số câu tối thiểu mỗi nhóm (cộng lại 46) và tổng mục tiêu. Tỉ lệ bám 100 câu tổng hợp: 40/15/10/20/15.
MIN_PER_GROUP = {"advice": 20, "unaccented": 8, "no_match": 5, "adversarial": 5, "orders": 8}
TARGET_TOTAL = 60

# Dữ liệu cá nhân phải xoá trước khi nhập. Mỗi mẫu: tên → regex.
PII_PATTERNS = {
    "số điện thoại": re.compile(r"(?<!\d)(?:\+?84|0)[\s.\-]?\d(?:[\s.\-]?\d){8,9}(?!\d)"),
    "email": re.compile(r"[\w.+\-]+@[\w\-]+(?:\.[\w\-]+)+"),
    "mã đơn": re.compile(r"\bDX[0-9A-HJKMNP-TV-Z]{8}\b", re.IGNORECASE),
    "địa chỉ web cá nhân": re.compile(r"(?:zalo\.me|facebook\.com|fb\.com)/\S+", re.IGNORECASE),
    "mã số thuế": re.compile(r"(?<!\d)\d{10}(?:-\d{3})?(?!\d)"),
}
