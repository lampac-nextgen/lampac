"""Run against a locally built candidate image: python3 SISI/tests/routes.py IMAGE.

Starts a disposable Lampac with no network, published ports or production volumes.
"""
import argparse
import json
import secrets
import subprocess
import tempfile
import time
from pathlib import Path


def docker(*args, payload=None):
    return subprocess.check_output(["docker", *args], input=payload)


def check(image):
    with tempfile.TemporaryDirectory() as tmp:
        files = Path(tmp)
        password = secrets.token_hex(24)
        config = {
            "listen": {"ip": "127.0.0.1", "port": 9118},
            "BaseModule": {"LoadModules": ["SISI", "Xvideos", "Xhamster"]},
            "sisi": {"localProxyEndpoints": ["socks5://127.0.0.1:1080"]},
            "Xvideos": {"qualitys_proxy": False, "streamproxy": False},
            "WAF": {"enable": False},
            "chromium": {"enable": False},
            "firefox": {"enable": False},
        }
        (files / "init.conf").write_text(json.dumps(config))
        (files / "passwd").write_text(password)
        # Only these generated files are mounted; the throwaway service runs as a non-root user.
        (files / "passwd").chmod(0o444)
        cid = docker("run", "--detach", "--network", "none", "--pull", "never",
                     "--mount", f"type=bind,src={files / 'init.conf'},dst=/lampac/init.conf,readonly",
                     "--mount", f"type=bind,src={files / 'passwd'},dst=/lampac/passwd,readonly",
                     image).decode().strip()

        def request(path, *, admin=False, body=None, origin="http://127.0.0.1:9118"):
            args = ["exec", "-i", cid, "curl", "-s", "--max-time", "10", "--noproxy", "*",
                    "-w", "\n%{http_code}", "-H", "Origin: " + origin]
            if admin:
                args += ["-H", "Cookie: accspasswd=" + password]
            if body is not None:
                args += ["-H", "Content-Type: application/json", "--data-binary", "@-"]
            args += ["http://127.0.0.1:9118" + path]
            payload = json.dumps({"settings_api": 2, **body}).encode() if body is not None else None
            raw, status = docker(*args, payload=payload).rsplit(b"\n", 1)
            return int(status), raw

        try:
            for _ in range(120):
                try:
                    if request("/sisi/preferences")[0] == 200:
                        break
                except subprocess.CalledProcessError:
                    pass
                time.sleep(1)
            else:
                raise RuntimeError("SISI did not start")

            status, raw = request("/sisi/preferences")
            result = json.loads(raw)
            assert status == 200 and result["routes"] == [] and not result["can_write"]
            sites = {s["id"]: s for s in result["sites"]}
            assert sites["xds"]["inherited"] and sites["xds"]["video_mode"] == "direct"
            assert not sites["xmr"]["inherited"] and sites["xmr"]["video_mode"] == "server"
            assert json.loads(request("/sisi/preferences/admin", admin=True)[1])["can_write"]

            update = {"site": "xds", "video_mode": "proxy"}
            assert request("/sisi/preferences", body=update)[0] in (401, 403, 404)
            assert request("/sisi/preferences", admin=True, origin="https://example.invalid", body=update)[0] == 403
            secret = secrets.token_hex(16)
            address = f"socks5://fixture:{secret}@127.0.0.1:1080"
            status, raw = request("/sisi/preferences", admin=True, body={
                "operation": "add_proxy", "title": "Fixture", "address": address,
            })
            assert status == 200
            profile = json.loads(raw)["routes"][0]
            assert profile["protocol"] == "socks5"
            status, raw = request("/sisi/preferences", admin=True, body={**update, "route": profile["id"]})
            selected = next(s for s in json.loads(raw)["sites"] if s["id"] == "xds")
            assert status == 200 and selected["video_mode"] == "proxy" and not selected["catalog_proxy"]
            _, public = request("/sisi/preferences")
            assert all(value not in public for value in [secret.encode(), b"127.0.0.1", password.encode()])
            assert request("/sisi/preferences", admin=True, body={
                "operation": "delete_proxy", "route": profile["id"],
            })[0] == 400
        finally:
            docker("rm", "--force", "--volumes", cid)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("image")
    check(parser.parse_args().image)
    print("SISI route settings passed")
