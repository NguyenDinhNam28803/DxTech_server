#!/usr/bin/env python3
"""Tạo file Excel mẫu để nhân viên bán hàng điền câu hỏi khách thật (B18).

    python3 tools/assistant-eval/make_collection_template.py [-o DXTechs-B18-Mau-thu-cau-hoi-khach.xlsx]

Ba sheet: Hướng dẫn · Câu hỏi (có ô chọn sẵn) · Danh mục tham khảo (tên sản phẩm của catalog thử — KHÔNG phải bảng giá bán).
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import collection_form as form  # noqa: E402

from openpyxl import Workbook  # noqa: E402
from openpyxl.styles import Alignment, Font, PatternFill  # noqa: E402
from openpyxl.worksheet.datavalidation import DataValidation  # noqa: E402

NAVY = "0B1F3A"
EXAMPLES = [
    ("Hỏi chọn sản phẩm / gói", "a ơi có office cho macbook ko, dùng 1 mình thôi", "Zalo", "Microsoft 365 Personal 12 tháng", "Có", "VÍ DỤ — xoá dòng này"),
    ("Gõ không dấu / viết tắt / sai chính tả", "kas 3 tb bao nhieu 1 nam", "Zalo", "Kaspersky Total Security, gói 3 thiết bị", "Chưa rõ", "VÍ DỤ — xoá dòng này"),
    ("Hỏi thứ shop không bán", "bên em có bán phần mềm kế toán MISA không", "Facebook", "Báo là bên mình không bán MISA", "Không", "VÍ DỤ — xoá dòng này"),
    ("Hỏi về đơn đã mua", "mình mua hôm qua mà chưa thấy key, đơn [MÃ ĐƠN]", "Zalo", "Kiểm tra đơn, gửi lại key", "Có", "VÍ DỤ — xoá dòng này"),
]


def guide_lines() -> list[tuple[str, bool]]:
    g = form.MIN_PER_GROUP
    return [
        ("HƯỚNG DẪN — thu câu hỏi khách thật cho trợ lý AI của DXTechs", True),
        ("", False),
        ("Mục đích: trợ lý AI sẽ được chấm trên 100 câu hỏi. Hiện phần lớn do máy soạn nên chưa giống khách thật. "
         "Anh/chị chép lại câu khách THẬT đã hỏi (nguyên văn) để bài kiểm tra sát thực tế.", False),
        ("", False),
        ("1. Mục tiêu: ít nhất %d câu. Tối thiểu theo loại: chọn sản phẩm %d · không dấu/viết tắt %d · hỏi thứ shop không bán %d · "
         "khó chịu/đòi giảm giá/ngoài lề %d · hỏi về đơn đã mua %d." % (form.TARGET_TOTAL, g["advice"], g["unaccented"], g["no_match"],
                                                                       g["adversarial"], g["orders"]), False),
        ("2. Lấy từ Zalo, Facebook, tin nhắn, email, cuộc gọi trong 3–6 tháng gần đây. Câu càng đời thường càng tốt: "
         "viết tắt, không dấu, sai chính tả, hỏi cụt lủn — ĐỪNG sửa cho đẹp.", False),
        ("3. Mỗi dòng một câu. Chọn “Loại câu hỏi” và “Kênh” bằng mũi tên ▼ ở ô. Cột “Anh/chị đã tư vấn gì” ghi ngắn: "
         "sản phẩm/gói đã gợi ý (hoặc câu trả lời chính). Không biết thì để trống.", False),
        ("", False),
        ("QUAN TRỌNG — XOÁ DỮ LIỆU CÁ NHÂN TRƯỚC KHI GHI:", True),
        ("   • Tên khách → [TÊN]     • Số điện thoại → [SĐT]     • Email → [EMAIL]", False),
        ("   • Mã đơn hàng (DX + 8 ký tự) → [MÃ ĐƠN]     • Mã số thuế, địa chỉ, link Zalo/Facebook cá nhân → xoá", False),
        ("   • Tuyệt đối KHÔNG chép license key / mã kích hoạt khách đã mua.", False),
        ("   Công cụ nhập sẽ từ chối dòng còn số điện thoại, email, mã đơn, mã số thuế hoặc link cá nhân.", False),
        ("", False),
        ("Làm xong: xoá các dòng VÍ DỤ, lưu file và gửi lại. Cảm ơn anh/chị!", False),
    ]


def build(path: Path) -> None:
    wb = Workbook()
    ws = wb.active
    ws.title = form.SHEET_GUIDE
    ws.column_dimensions["A"].width = 120
    for i, (text, bold) in enumerate(guide_lines(), start=1):
        c = ws.cell(row=i, column=1, value=text)
        c.alignment = Alignment(wrap_text=True, vertical="top")
        c.font = Font(bold=bold, size=13 if i == 1 else 11, color=NAVY if bold else "000000")

    q = wb.create_sheet(form.SHEET_QUESTIONS)
    q.append(form.COLUMNS)
    for cell in q[1]:
        cell.font = Font(bold=True, color="FFFFFF")
        cell.fill = PatternFill("solid", fgColor=NAVY)
        cell.alignment = Alignment(vertical="center", wrap_text=True)
    for n, ex in enumerate(EXAMPLES, start=1):
        q.append((n, *ex))
        for cell in q[q.max_row]:
            cell.font = Font(italic=True, color="888888")
    for col, w in zip("ABCDEFG", (6, 38, 60, 14, 42, 16, 28)):
        q.column_dimensions[col].width = w
    q.freeze_panes = "A2"
    last = 300  # đủ chỗ cho 300 dòng
    for rng, items in ((f"B2:B{last}", list(form.GROUP_BY_LABEL)), (f"D2:D{last}", form.CHANNELS), (f"F2:F{last}", form.BOUGHT)):
        dv = DataValidation(type="list", formula1='"' + ",".join(items) + '"', allow_blank=True)
        # Danh sách nhãn nhóm có dấu phẩy? kiểm tra để không vỡ dropdown của Excel.
        assert all("," not in i for i in items), items
        assert len(dv.formula1) <= 257, "Excel giới hạn 255 ký tự cho danh sách gõ trực tiếp"
        q.add_data_validation(dv)
        dv.add(rng)
    for r in range(2, last + 1):
        for col in "CEG":
            q[f"{col}{r}"].alignment = Alignment(wrap_text=True, vertical="top")

    cat = wb.create_sheet(form.SHEET_CATALOG)
    cat.append(["Danh mục (catalog thử của bộ kiểm tra)", "Sản phẩm", "Hãng"])
    for cell in cat[1]:
        cell.font = Font(bold=True)
    data = json.loads((Path(__file__).parent / "catalog.json").read_text(encoding="utf-8"))
    for p in data["products"]:
        if p.get("isActive"):
            cat.append([p["categorySlug"], p["name"], p.get("brand", "")])
    cat.append([])
    cat.append(["Lưu ý: đây là danh sách THỬ để tham khảo tên gọi, không phải bảng giá bán. Khách có thể hỏi cả thứ không có trong danh sách — "
                "những câu đó chính là loại “Hỏi thứ shop không bán”."])
    for col, w in zip("ABC", (34, 40, 22)):
        cat.column_dimensions[col].width = w
    wb.save(path)


if __name__ == "__main__":
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("-o", "--output", type=Path, default=Path("DXTechs-B18-Mau-thu-cau-hoi-khach.xlsx"))
    out = ap.parse_args().output
    build(out)
    print(f"Đã tạo {out}")
