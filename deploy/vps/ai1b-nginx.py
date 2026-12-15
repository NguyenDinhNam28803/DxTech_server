#!/usr/bin/env python3
"""
AI-1b (ADR-016 §9): thêm location = /api/assistant/chat vào vhost api.dxtechs.com
với proxy_buffering off, proxy_cache off, gzip off và proxy_read_timeout 120s
để SSE stream trả chữ ngay lập tức cho trình duyệt.

Idempotent: chạy lại nhiều lần không nhân đôi block.
Sử dụng:
  python3 deploy/vps/ai1b-nginx.py /etc/nginx/sites-available/api.dxtechs.com
"""
import re
import sys
from pathlib import Path

MARKER_START = "# BEGIN DXTECHS AI-1B SSE"
MARKER_END = "# END DXTECHS AI-1B SSE"

SSE_BLOCK = f"""    {MARKER_START}
    location = /api/assistant/chat {{
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Connection "";
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_buffering off;
        proxy_cache off;
        gzip off;
        proxy_read_timeout 120s;
    }}
    {MARKER_END}"""


def patch_config(text: str) -> str:
    if MARKER_START in text:
        pattern = re.compile(
            rf"[ \t]*{re.escape(MARKER_START)}.*?{re.escape(MARKER_END)}",
            re.DOTALL,
        )
        return pattern.sub(SSE_BLOCK, text, count=1)

    anchor = re.search(r"([ \t]*location\s+/api/\s*\{)", text)
    if not anchor:
        raise ValueError("Không tìm thấy 'location /api/ {' trong file cấu hình Nginx.")

    idx = anchor.start()
    return text[:idx] + SSE_BLOCK + "\n\n" + text[idx:]


def main() -> int:
    if len(sys.argv) != 2:
        print("Usage: ai1b-nginx.py <nginx-vhost-file>", file=sys.stderr)
        return 2

    path = Path(sys.argv[1])
    original = path.read_text(encoding="utf-8")
    updated = patch_config(original)
    if updated != original:
        path.write_text(updated, encoding="utf-8")
        print(f"Updated {path} with AI-1b SSE location.")
    else:
        print(f"No changes needed in {path}.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
