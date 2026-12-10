#!/usr/bin/env python3
"""AI-1b: trong server block 443 của api.dxtechs.com, thêm
  location = /api/assistant/chat { ...proxy như location /api/..., proxy_buffering off; gzip off; proxy_read_timeout 120s; }
để chữ trả lời của trợ lý (SSE) tới khách ngay thay vì bị Nginx gom lại rồi gửi một lần. Exact-match nên thắng `location /api/`.
Nội dung proxy (proxy_pass, header…) được SAO từ chính `location /api/` hiện có, nên không phải đoán cấu hình production.
In bản mới ra stdout để so sánh; chỉ ghi khi chạy với --apply. Không đụng block dxtechs.com (web).
Mã thoát: 0 = có thay đổi · 3 = đã làm rồi · 1 = cấu hình khác dự kiến, KHÔNG sửa gì."""
import datetime, re, sys

path, apply = sys.argv[1], "--apply" in sys.argv
src = open(path, encoding="utf-8").read()


def match_brace(s, i):
    depth, q = 0, None
    while i < len(s):
        c = s[i]
        if q:
            if c == "\\": i += 1
            elif c == q: q = None
        elif c == "#":
            i = s.find("\n", i)
            if i < 0: break
            continue
        elif c in "\"'": q = c
        elif c == "{": depth += 1
        elif c == "}":
            depth -= 1
            if depth == 0: return i + 1
        i += 1
    sys.exit("LỖI: dấu ngoặc không khớp trong " + path)


def strip_comments(t):
    return re.sub(r"#[^\n]*", "", t)


targets = []
for m in re.finditer(r"(?m)^\s*server\s*\{", src):
    start = m.end() - 1
    end = match_brace(src, start)
    body = strip_comments(src[start:end])
    names = set(" ".join(re.findall(r"server_name\s+([^;]+);", body)).split())
    listens = " ".join(re.findall(r"listen\s+([^;]+);", body))
    if "api.dxtechs.com" in names and "443" in listens:
        targets.append((start, end, names))

if len(targets) != 1:
    sys.exit(f"DỪNG: cần đúng 1 block 443 có server_name api.dxtechs.com, tìm thấy {len(targets)}. Không sửa gì.")
start, end, names = targets[0]
if "dxtechs.com" in names or "www.dxtechs.com" in names:
    sys.exit("DỪNG: block api.dxtechs.com cũng chứa tên web — cấu hình khác dự kiến. Không sửa gì.")

block = src[start:end]
code = strip_comments(block)
if re.search(r"location\s+=\s*/api/assistant/chat\s*\{", code):
    print("ĐÃ LÀM: block api.dxtechs.com đã có location = /api/assistant/chat. Không sửa gì.", file=sys.stderr)
    sys.exit(3)
if re.search(r"location\s+[^{;]*assistant", code):
    sys.exit("DỪNG: đã có location khác nhắc tới assistant — cấu hình khác dự kiến, sửa tay. Không sửa gì.")

locs = list(re.finditer(r"(?m)^([ \t]*)location\s+/api/\s*\{", block))
if len(locs) != 1:
    sys.exit(f"DỪNG: cần đúng 1 `location /api/ {{` trong block api.dxtechs.com, tìm thấy {len(locs)}. Không sửa gì.")
loc = locs[0]
ind = loc.group(1)
open_brace = loc.end() - 1
close = match_brace(block, open_brace)
inner = block[open_brace + 1:close - 1]
if "proxy_pass" not in strip_comments(inner):
    sys.exit("DỪNG: location /api/ không có proxy_pass — cấu hình khác dự kiến. Không sửa gì.")

# Giữ nguyên mọi dòng của location /api/ trừ những chỉ thị sẽ được đặt lại bên dưới (tránh khai báo trùng — nginx -t từ chối).
override = re.compile(r"^\s*(proxy_buffering|proxy_cache|gzip|proxy_read_timeout|proxy_http_version|proxy_set_header\s+Connection)\b")
kept = [ln for ln in inner.strip("\n").split("\n") if ln.strip() and not override.match(ln)]
inner_ind = ind + "    "
copied = "\n".join((ln if ln.strip() else "") for ln in kept)
today = f"{datetime.date.today():%d/%m/%Y}"
new = f"""{ind}# AI-1b ({today}): SSE của trợ lý AI — không gom response, không nén, đợi lâu hơn trần 90 giây phía server.
{ind}location = /api/assistant/chat {{
{copied}
{inner_ind}proxy_http_version 1.1;
{inner_ind}proxy_set_header Connection "";
{inner_ind}proxy_buffering off;
{inner_ind}proxy_cache off;
{inner_ind}gzip off;
{inner_ind}proxy_read_timeout 120s;
{ind}}}
"""
out = src[:start] + block[:loc.start()] + new + block[loc.start():] + src[end:]

if apply:
    open(path, "w", encoding="utf-8").write(out)
    print("ĐÃ GHI:", path)
else:
    sys.stdout.write(out)
