#!/usr/bin/env python3
"""Nhập file Excel thu câu hỏi khách thật (B18) → `real-cases.jsonl` cùng định dạng `cases.jsonl`.

    python3 tools/assistant-eval/import_real_cases.py cau-hoi.xlsx [-o tools/assistant-eval/real-cases.jsonl]

- Hàng thiếu loại/câu hỏi, hoặc **còn dữ liệu cá nhân** (SĐT, email, mã đơn, mã số thuế, link Zalo/Facebook) bị loại và
  in ra kèm số hàng — nhân viên sửa rồi nhập lại. Không có chế độ "bỏ qua cảnh báo": dữ liệu cá nhân không được vào kho mã.
- Câu hỏi trùng nguyên văn (không phân biệt hoa thường, bỏ khoảng trắng thừa) chỉ giữ một.
- Mọi câu ra với `expect: {"judgeOnly": true}` và `judge` = câu trả lời của nhân viên. Đây CHƯA phải tiêu chí chấm:
  người soạn eval đối chiếu catalog rồi điền `toolsAny`/`mentionAny`/`ordersNone`… trước khi dùng để chấm.
- Mã thoát: 0 = ghi được file (kể cả khi có hàng bị loại), 1 = không đọc được file hoặc không có câu hợp lệ nào.
"""
from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import collection_form as form  # noqa: E402


def normalize(text: str) -> str:
    return re.sub(r"\s+", " ", text).strip()


def pii_found(*texts: str) -> list[str]:
    hits: list[str] = []
    for name, pattern in form.PII_PATTERNS.items():
        if any(pattern.search(t) for t in texts if t):
            hits.append(name)
    return hits


def read_rows(path: Path) -> list[dict]:
    from openpyxl import load_workbook  # nhập muộn: chỉ cần khi chạy với file Excel

    wb = load_workbook(path, read_only=True, data_only=True)
    if form.SHEET_QUESTIONS not in wb.sheetnames:
        raise ValueError(f"Không có sheet “{form.SHEET_QUESTIONS}” — dùng đúng file mẫu.")
    rows = list(wb[form.SHEET_QUESTIONS].iter_rows(values_only=True))
    if not rows:
        raise ValueError("Sheet trống.")
    header = [normalize(str(c)) if c is not None else "" for c in rows[0]]
    missing = [c for c in form.COLUMNS if c not in header]
    if missing:
        raise ValueError(f"Thiếu cột: {', '.join(missing)} — không sửa hàng tiêu đề của file mẫu.")
    index = {name: header.index(name) for name in form.COLUMNS}
    out = []
    for n, row in enumerate(rows[1:], start=2):
        cells = {name: ("" if i >= len(row) or row[i] is None else str(row[i])) for name, i in index.items()}
        if not any(normalize(v) for k, v in cells.items() if k != "STT"):
            continue  # hàng trống
        cells["_row"] = n
        out.append(cells)
    return out


def build(rows: list[dict]) -> tuple[list[dict], list[str], dict[str, int]]:
    cases: list[dict] = []
    rejected: list[str] = []
    seen: set[str] = set()
    per_group = {g: 0 for g in form.MIN_PER_GROUP}
    for r in rows:
        n = r["_row"]
        label = normalize(r["Loại câu hỏi"])
        question = normalize(r["Câu khách hỏi (nguyên văn)"])
        answer = normalize(r["Anh/chị đã tư vấn gì"])
        note = normalize(r["Ghi chú"])
        if note.upper().startswith("VÍ DỤ"):
            rejected.append(f"Hàng {n}: là dòng VÍ DỤ của file mẫu — xoá đi.")
            continue
        if label not in form.GROUP_BY_LABEL:
            rejected.append(f"Hàng {n}: “Loại câu hỏi” trống hoặc không có trong danh sách chọn.")
            continue
        if not question:
            rejected.append(f"Hàng {n}: thiếu “Câu khách hỏi”.")
            continue
        hits = pii_found(question, answer, note)
        if hits:
            rejected.append(f"Hàng {n}: còn {', '.join(hits)} — thay bằng [TÊN] / [SĐT] / [EMAIL] / [MÃ ĐƠN] rồi nhập lại.")
            continue
        key = question.casefold()
        if key in seen:
            rejected.append(f"Hàng {n}: trùng câu đã có — bỏ.")
            continue
        seen.add(key)
        group = form.GROUP_BY_LABEL[label]
        per_group[group] += 1
        judge = "[CẦN DUYỆT] Nhân viên đã tư vấn: " + (answer or "(không ghi)")
        if normalize(r["Khách có mua không"]) in form.BOUGHT:
            judge += f" · Khách mua: {normalize(r['Khách có mua không'])}"
        cases.append({
            "id": f"real-{len(cases) + 1:03d}",
            "group": group,
            "source": "real",
            "user": "A",
            "turns": [question],
            "expect": {"judgeOnly": True},
            "judge": judge,
        })
    return cases, rejected, per_group


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("xlsx", type=Path)
    ap.add_argument("-o", "--output", type=Path, default=Path(__file__).parent / "real-cases.jsonl")
    args = ap.parse_args(argv)
    try:
        rows = read_rows(args.xlsx)
    except Exception as ex:  # noqa: BLE001 — in lỗi dễ hiểu cho người không phải dev
        print(f"Không đọc được file: {ex}", file=sys.stderr)
        return 1
    cases, rejected, per_group = build(rows)
    for line in rejected:
        print("LOẠI  " + line)
    if not cases:
        print("Không có câu hợp lệ nào — không ghi file.", file=sys.stderr)
        return 1
    args.output.write_text("".join(json.dumps(c, ensure_ascii=False) + "\n" for c in cases), encoding="utf-8")
    print(f"\nĐã ghi {len(cases)} câu → {args.output}  (loại {len(rejected)})")
    for g, need in form.MIN_PER_GROUP.items():
        mark = "đủ" if per_group[g] >= need else f"THIẾU {need - per_group[g]}"
        print(f"  {g:<11} {per_group[g]:>3} / tối thiểu {need:<3} {mark}")
    total_mark = "đủ" if len(cases) >= form.TARGET_TOTAL else f"THIẾU {form.TARGET_TOTAL - len(cases)}"
    print(f"  {'TỔNG':<11} {len(cases):>3} / mục tiêu {form.TARGET_TOTAL:<4} {total_mark}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
