#!/usr/bin/env bash
# AI-1b (ADR-016 §9): location riêng cho SSE của trợ lý AI trong block api.dxtechs.com — không gom response, không nén.
# Sao lưu → xem trước thay đổi → ghi → nginx -t → reload. Lỗi ở bất kỳ bước nào ⇒ khôi phục bản sao lưu.
# Chạy lại an toàn (đã làm ⇒ không sửa gì). Làm TRƯỚC khi bật Assistant:Enabled trên production.
source "$(dirname "$0")/lib.sh"
require_root
here="$(cd "$(dirname "$0")" && pwd)"
f=/etc/nginx/sites-available/dxtechs

say "Kiểm tra trước"
[ "$(readlink -f /etc/nginx/sites-enabled/dxtechs)" = "$f" ] || die "sites-enabled/dxtechs không trỏ tới $f"
nginx -t >/dev/null 2>&1 || die "nginx -t đang lỗi TỪ TRƯỚC — không sửa thêm."

say "Thay đổi sẽ áp dụng"
set +e
preview="$(python3 "$here/ai1b-nginx.py" "$f")"; rc=$?
set -e
if [ "$rc" -eq 3 ]; then
  ok "Nginx đã có location = /api/assistant/chat từ trước — không sửa gì"
  exit 0
fi
[ "$rc" -eq 0 ] || die "Cấu hình Nginx khác dự kiến (xem thông báo ở trên) — không sửa gì."
diff -u "$f" - <<< "$preview" | sed 's/^/  /' || true

bak="/root/nginx-dxtechs.$(date +%F-%H%M%S).bak"
cp -a "$f" "$bak" && ok "Sao lưu: $bak"
python3 "$here/ai1b-nginx.py" "$f" --apply >/dev/null
if nginx -t 2>/dev/null && systemctl reload nginx; then
  ok "Đã reload Nginx"
else
  cp -a "$bak" "$f"; nginx -t && systemctl reload nginx
  die "nginx -t lỗi — đã khôi phục $bak"
fi

say "Kiểm tra sau"
sleep 2
code() { curl -s -o /dev/null -w '%{http_code}' --resolve "$1:443:127.0.0.1" "https://$1$2"; }
# Không có token ⇒ API trả 401 (tới được API); 502/404 nghĩa là Nginx chưa chuyển tiếp đúng.
printf '  %-46s %s (mong đợi 401)\n' "POST https://api.dxtechs.com/api/assistant/chat" \
  "$(curl -s -o /dev/null -w '%{http_code}' -X POST --resolve api.dxtechs.com:443:127.0.0.1 https://api.dxtechs.com/api/assistant/chat)"
printf '  %-46s %s (mong đợi 200)\n' "https://api.dxtechs.com/api/health/ready" "$(code api.dxtechs.com /api/health/ready)"
echo "  Quay lại: cp -a $bak $f && nginx -t && systemctl reload nginx"
