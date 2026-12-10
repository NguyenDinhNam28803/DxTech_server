#!/usr/bin/env bash
# Kiểm thử ai1b-nginx.py trên cấu hình mẫu giống production (sau D2 và CT-3b). Chạy trong CI; có nginx thì kiểm cú pháp thật.
set -euo pipefail
dir="$(cd "$(dirname "$0")" && pwd)"
tmp="$(mktemp)"
python3 "$dir/../d2-nginx.py" <(cat "$dir/nginx-before-d2.conf") >"$tmp"
python3 "$dir/../ct3-nginx.py" "$tmp" --apply >/dev/null

block() { awk -v n="$2" '/^server \{/{b=""} {b=b $0 "\n"} /^\}/{ if (b ~ "server_name " n ";") printf "%s", b }' "$1"; }
web_before="$(block "$tmp" 'dxtechs\.com')"
python3 "$dir/../ai1b-nginx.py" "$tmp" --apply >/dev/null
api="$(block "$tmp" 'api\.dxtechs\.com')"

grep -q 'location = /api/assistant/chat' <<< "$api"      || { echo "FAIL: thiếu location = /api/assistant/chat"; exit 1; }
sse="$(sed -n '/location = \/api\/assistant\/chat/,/^    }/p' <<< "$api")"
for want in 'proxy_buffering off;' 'proxy_cache off;' 'gzip off;' 'proxy_read_timeout 120s;' 'proxy_http_version 1.1;' 'proxy_pass http://127.0.0.1:8080;'; do
  grep -qF "$want" <<< "$sse" || { echo "FAIL: location SSE thiếu '$want'"; exit 1; }
done
# Không khai báo trùng một chỉ thị trong cùng location (nginx -t sẽ từ chối).
[ "$(grep -c 'proxy_buffering' <<< "$sse")" -eq 1 ]      || { echo "FAIL: proxy_buffering khai báo nhiều lần"; exit 1; }
# location /api/ gốc còn nguyên và đứng SAU location SSE (dễ đọc; exact-match thắng bất kể thứ tự).
grep -q 'location /api/ {' <<< "$api"                     || { echo "FAIL: mất location /api/"; exit 1; }
[ "$(grep -n 'location = /api/assistant/chat' <<< "$api" | cut -d: -f1)" -lt "$(grep -n 'location /api/ {' <<< "$api" | cut -d: -f1)" ] \
  || { echo "FAIL: location SSE nằm sau location /api/"; exit 1; }
grep -q 'location / { return 404; }' <<< "$api"           || { echo "FAIL: mất location / của api"; exit 1; }
[ "$web_before" = "$(block "$tmp" 'dxtechs\.com')" ]      || { echo "FAIL: block dxtechs.com (web) bị thay đổi"; exit 1; }

rc=0; python3 "$dir/../ai1b-nginx.py" "$tmp" >/dev/null 2>&1 || rc=$?
[ "$rc" -eq 3 ] || { echo "FAIL: chạy lần 2 phải trả mã 3 (đã làm), nhận $rc"; exit 1; }
odd="$(mktemp)"; cat "$tmp" "$tmp" > "$odd"; cp "$odd" "$odd.orig"
rc=0; python3 "$dir/../ai1b-nginx.py" "$odd" --apply >/dev/null 2>&1 || rc=$?
[ "$rc" -eq 1 ] && cmp -s "$odd" "$odd.orig" || { echo "FAIL: cấu hình lạ phải bị từ chối và giữ nguyên"; exit 1; }

if command -v nginx >/dev/null 2>&1; then
  conf="$(mktemp -d)"
  sed -e '/listen \[::\]/d' -e 's/listen 443[^;]*;/listen 127.0.0.1:18443;/' -e 's/listen 80[^;]*;/listen 127.0.0.1:18080;/' -e '/ssl_/d' "$tmp" > "$conf/site.conf"
  printf 'pid %s/nginx.pid; error_log stderr; events {} http { access_log off; include %s/site.conf; }\n' "$conf" "$conf" > "$conf/nginx.conf"
  nginx -t -q -c "$conf/nginx.conf" -p "$conf" || { echo "FAIL: nginx -t từ chối cấu hình sau AI-1b"; exit 1; }
  echo "  nginx -t: OK"
fi
echo "ai1b-nginx: tất cả kiểm tra đạt"
