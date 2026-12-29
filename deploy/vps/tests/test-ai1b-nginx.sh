#!/usr/bin/env bash
# Kiểm thử ai1b-nginx.py trên cấu hình mẫu giống production (sau D2 + CT-3b). Chạy trong CI; có nginx thì kiểm cú pháp thật.
set -euo pipefail
dir="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp)"
trap 'rm -f "$tmp" "$tmp.bad" "$tmp.run1"' EXIT

python3 "$dir/../d2-nginx.py" <(cat "$dir/nginx-before-d2.conf") >"$tmp"
python3 "$dir/../ct3-nginx.py" "$tmp" --apply >/dev/null

python3 "$dir/../ai1b-nginx.py" "$tmp" >/dev/null
cp "$tmp" "$tmp.run1"

grep -q 'location = /api/assistant/chat {' "$tmp" || { echo "FAIL: thiếu location = /api/assistant/chat"; exit 1; }
grep -q 'proxy_buffering off;' "$tmp"             || { echo "FAIL: thiếu proxy_buffering off"; exit 1; }
grep -q 'gzip off;' "$tmp"                        || { echo "FAIL: thiếu gzip off"; exit 1; }
grep -q 'proxy_read_timeout 120s;' "$tmp"         || { echo "FAIL: thiếu proxy_read_timeout 120s"; exit 1; }

# Idempotent: chạy lần 2 không thay đổi file và không nhân đôi block.
python3 "$dir/../ai1b-nginx.py" "$tmp" >/dev/null
cmp -s "$tmp" "$tmp.run1" || { echo "FAIL: chạy lần 2 bị thay đổi nội dung"; exit 1; }
count="$(grep -c 'location = /api/assistant/chat {' "$tmp")"
[ "$count" -eq 1 ] || { echo "FAIL: block SSE xuất hiện $count lần (kỳ vọng 1)"; exit 1; }

# File thiếu location /api/ phải báo lỗi (exit != 0).
printf 'server { listen 80; server_name example.com; location / { return 200; } }\n' > "$tmp.bad"
if python3 "$dir/../ai1b-nginx.py" "$tmp.bad" >/dev/null 2>&1; then
  echo "FAIL: file thiếu location /api/ phải trả lỗi"
  exit 1
fi

if command -v nginx >/dev/null 2>&1; then
  conf="$(mktemp -d)"
  sed -e '/listen \[::\]/d' -e 's/listen 443[^;]*;/listen 127.0.0.1:18443;/' -e 's/listen 80[^;]*;/listen 127.0.0.1:18080;/' -e '/ssl_/d' "$tmp" > "$conf/site.conf"
  printf 'pid %s/nginx.pid; error_log stderr; events {} http { access_log off; include %s/site.conf; }\n' "$conf" "$conf" > "$conf/nginx.conf"
  nginx -t -q -c "$conf/nginx.conf" -p "$conf" || { echo "FAIL: nginx -t từ chối cấu hình sau AI-1b"; exit 1; }
  echo "  nginx -t: OK"
fi
echo "ai1b-nginx: tất cả kiểm tra đạt"
