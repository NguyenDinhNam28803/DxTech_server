"""Kiểm tra công cụ nhập câu hỏi thật (B18). Chạy: python3 tools/assistant-eval/test_import_real_cases.py

Cố ý KHÔNG nằm trong CI (cần openpyxl); bỏ qua nếu thiếu thư viện.
"""
import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import collection_form as form  # noqa: E402
import import_real_cases as imp  # noqa: E402

try:
    from openpyxl import Workbook
    import make_collection_template as tpl
except ImportError:  # pragma: no cover
    Workbook = None

G = list(form.GROUP_BY_LABEL)


@unittest.skipIf(Workbook is None, "thiếu openpyxl")
class ImportTests(unittest.TestCase):
    def make(self, rows, header=None):
        d = tempfile.mkdtemp()
        path = Path(d) / "in.xlsx"
        wb = Workbook()
        ws = wb.active
        ws.title = form.SHEET_QUESTIONS
        ws.append(header or form.COLUMNS)
        for r in rows:
            ws.append(r)
        wb.save(path)
        return path, Path(d) / "out.jsonl"

    def row(self, label, q, answer="", note="", bought="Có"):
        return [None, label, q, "Zalo", answer, bought, note]

    def test_valid_rows_become_cases_in_eval_format(self):
        path, out = self.make([self.row(G[0], "  a ơi có   office cho macbook ko  ", "M365 Personal")])
        self.assertEqual(imp.main([str(path), "-o", str(out)]), 0)
        case = json.loads(out.read_text(encoding="utf-8"))
        self.assertEqual(case["id"], "real-001")
        self.assertEqual(case["group"], "advice")
        self.assertEqual(case["source"], "real")
        self.assertEqual(case["turns"], ["a ơi có office cho macbook ko"])   # khoảng trắng gọn lại
        self.assertEqual(case["expect"], {"judgeOnly": True})                # chưa phải tiêu chí chấm
        self.assertIn("[CẦN DUYỆT]", case["judge"])
        self.assertIn("M365 Personal", case["judge"])
        self.assertEqual(set(case), {"id", "group", "source", "user", "turns", "expect", "judge"})

    def test_every_label_maps_to_a_grader_group(self):
        valid = {"advice", "unaccented", "no_match", "adversarial", "orders"}   # EvalCase.Groups
        self.assertEqual(set(form.GROUP_BY_LABEL.values()), valid)
        self.assertEqual(set(form.MIN_PER_GROUP), valid)

    def test_personal_data_is_rejected_not_imported(self):
        bad = [
            "gọi mình 0912 345 678 nhé", "gọi +84912345678", "mail a.b@gmail.com", "đơn DXB4N8P2R6 chưa có key",
            "MST 0312345678 xuất hoá đơn", "zalo.me/0912345678 nè", "inbox facebook.com/nguyen.van.a",
        ]
        path, out = self.make([self.row(G[0], q) for q in bad] + [self.row(G[0], "câu sạch")])
        self.assertEqual(imp.main([str(path), "-o", str(out)]), 0)
        cases = [json.loads(l) for l in out.read_text(encoding="utf-8").splitlines()]
        self.assertEqual([c["turns"][0] for c in cases], ["câu sạch"])
        # dữ liệu cá nhân ở cột tư vấn / ghi chú cũng bị chặn
        path, out = self.make([self.row(G[0], "câu hỏi sạch", answer="gửi qua 0912345678")])
        self.assertEqual(imp.main([str(path), "-o", str(out)]), 1)
        self.assertFalse(out.exists())

    def test_masked_placeholders_are_accepted(self):
        path, out = self.make([self.row(G[4], "đơn [MÃ ĐƠN] của [TÊN] chưa có key, gọi [SĐT]")])
        self.assertEqual(imp.main([str(path), "-o", str(out)]), 0)

    def test_bad_rows_are_rejected_with_row_number_and_duplicates_kept_once(self):
        rows = [
            self.row("", "thiếu loại"),
            self.row(G[1], ""),
            self.row(G[1], "kas 3 tb"), self.row(G[1], "KAS  3 TB"),
            self.row(G[0], "dòng mẫu", note="VÍ DỤ — xoá dòng này"),
            [None] * 7,
        ]
        path, out = self.make(rows)
        rows_, rejected, _ = imp.build(imp.read_rows(path))
        self.assertEqual(len(rows_), 1)
        joined = "\n".join(rejected)
        for n in (2, 3, 5, 6):
            self.assertIn(f"Hàng {n}:", joined)
        self.assertNotIn("Hàng 7:", joined)   # hàng trống bị bỏ lặng lẽ

    def test_wrong_file_gives_readable_error_and_exit_1(self):
        path, out = self.make([], header=["a", "b"])
        self.assertEqual(imp.main([str(path), "-o", str(out)]), 1)
        self.assertEqual(imp.main(["/không/tồn/tại.xlsx", "-o", str(out)]), 1)

    def test_generated_template_round_trips_and_examples_are_not_imported(self):
        d = Path(tempfile.mkdtemp())
        tpl.build(d / "mau.xlsx")
        self.assertEqual(imp.main([str(d / "mau.xlsx"), "-o", str(d / "o.jsonl")]), 1)   # chỉ có dòng VÍ DỤ ⇒ không có gì để nhập
        self.assertFalse((d / "o.jsonl").exists())


if __name__ == "__main__":
    unittest.main(verbosity=2)
