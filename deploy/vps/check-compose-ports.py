#!/usr/bin/env python3
"""Review R6: mọi cổng service MỞ RA MÁY CHỦ (`ports`) trong docker-compose.prod.yml phải gắn vào loopback.

Vì sao: Program.cs tin header X-Forwarded-For vì chỉ Nginx trên VPS tới được API (cổng 8080 chỉ nghe 127.0.0.1).
Nếu ai đó đổi thành "8080:8080" (mọi interface), kẻ xấu gọi thẳng API với X-Forwarded-For tuỳ ý ⇒ né giới hạn đăng nhập
và ghi IP giả vào audit/lead.

Đọc JSON của `docker compose config --format json` từ stdin. Thoát 0 nếu đạt, 1 nếu có cổng mở ra ngoài.
"""
import json
import sys

LOOPBACK = {"127.0.0.1", "::1", "localhost"}


def exposed_ports(config: dict) -> list[str]:
    bad = []
    for name, service in (config.get("services") or {}).items():
        for port in service.get("ports") or []:
            if isinstance(port, dict):
                host_ip = port.get("host_ip") or ""
                shown = f'{host_ip or "0.0.0.0"}:{port.get("published")}->{port.get("target")}'
            else:  # dạng chuỗi (một số phiên bản compose): "127.0.0.1:8080:8080" hoặc "8080:8080"
                parts = str(port).split(":")
                host_ip = parts[0] if len(parts) == 3 else ""
                shown = str(port)
            if host_ip not in LOOPBACK:
                bad.append(f"{name}: {shown}")
    return bad


def main() -> int:
    bad = exposed_ports(json.load(sys.stdin))
    if bad:
        print("Cổng mở ra mọi interface (phải bắt đầu bằng 127.0.0.1:): " + "; ".join(bad), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
