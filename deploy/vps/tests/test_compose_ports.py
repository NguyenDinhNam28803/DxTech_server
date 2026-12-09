#!/usr/bin/env python3
"""Kiểm thử deploy/vps/check-compose-ports.py (review R6) — không cần Docker."""
import json
import os
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
CHECK = os.path.join(HERE, "..", "check-compose-ports.py")


def run(config: dict) -> subprocess.CompletedProcess:
    return subprocess.run([sys.executable, CHECK], input=json.dumps(config), text=True, capture_output=True)


def svc(*ports):
    return {"services": {"api": {"ports": list(ports)}}}


class ComposePortsTests(unittest.TestCase):
    def test_loopback_binding_passes(self):
        self.assertEqual(0, run(svc({"mode": "ingress", "host_ip": "127.0.0.1", "target": 8080, "published": "8080"})).returncode)

    def test_ipv6_loopback_passes(self):
        self.assertEqual(0, run(svc({"host_ip": "::1", "target": 8080, "published": "8080"})).returncode)

    def test_no_ports_passes(self):
        self.assertEqual(0, run({"services": {"db": {}, "api": {"ports": []}}}).returncode)

    def test_all_interfaces_fails_and_names_the_service(self):
        r = run(svc({"target": 8080, "published": "8080"}))
        self.assertEqual(1, r.returncode)
        self.assertIn("api: 0.0.0.0:8080->8080", r.stderr)

    def test_explicit_wildcard_fails(self):
        self.assertEqual(1, run(svc({"host_ip": "0.0.0.0", "target": 8080, "published": "8080"})).returncode)

    def test_public_address_fails(self):
        self.assertEqual(1, run(svc({"host_ip": "10.0.0.5", "target": 8080, "published": "8080"})).returncode)

    def test_string_form(self):
        self.assertEqual(0, run(svc("127.0.0.1:8080:8080")).returncode)
        self.assertEqual(1, run(svc("8080:8080")).returncode)

    def test_other_services_are_checked_too(self):
        cfg = {"services": {"api": {"ports": [{"host_ip": "127.0.0.1", "target": 8080, "published": "8080"}]},
                            "db": {"ports": [{"target": 5432, "published": "5432"}]}}}
        r = run(cfg)
        self.assertEqual(1, r.returncode)
        self.assertIn("db:", r.stderr)

    def test_real_prod_compose_file_if_docker_is_available(self):
        """Đối chiếu với tệp thật: chạy `docker compose config` nếu có Docker; không có thì bỏ qua."""
        compose = os.path.join(HERE, "..", "..", "..", "docker-compose.prod.yml")
        env = dict(os.environ, POSTGRES_USER="u", POSTGRES_PASSWORD="p", POSTGRES_DB="d", DB_OWNER_PASSWORD="o",
                   DB_APP_PASSWORD="a", AUTH_SIGNING_KEY="k", LICENSE_ENC_KEY_V1="e", LICENSE_HMAC_KEY="h")
        try:
            out = subprocess.run(["docker", "compose", "-f", compose, "config", "--format", "json"], env=env,
                                 capture_output=True, text=True, timeout=60)
        except (FileNotFoundError, subprocess.TimeoutExpired):
            self.skipTest("không có Docker")
        if out.returncode != 0:
            self.skipTest("docker compose không chạy được: " + out.stderr.strip()[:120])
        self.assertEqual(0, run(json.loads(out.stdout)).returncode)


if __name__ == "__main__":
    unittest.main(verbosity=2)
