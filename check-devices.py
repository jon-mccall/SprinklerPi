"""Run against a private simulation process on the Pi. No live key or GPIO."""
import http.cookiejar
import json
import os
from pathlib import Path
import secrets
import ssl
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request

stage = Path(__file__).resolve().parent
tls = Path.home() / ".config/sprinkler-web/tls"
certs = ssl.create_default_context(cafile=str(stage / "Sprinkler-CA.pem"))
key = secrets.token_hex(16)
https = "https://" + sys.argv[1] + ":18443"
plain = "http://127.0.0.1:18889"


class Browser:
    def __init__(self):
        self.cookies = http.cookiejar.CookieJar()
        self.client = urllib.request.build_opener(urllib.request.HTTPSHandler(context=certs),
                                                   urllib.request.HTTPCookieProcessor(self.cookies))

    def call(self, path, status=200, body=None, extra=None, base=https, marker=True):
        headers = {"X-Sprinkler-Request": "1"} if marker else {}
        if body is not None:
            headers["Content-Type"] = "application/json"
            body = json.dumps(body).encode()
        headers.update(extra or {})
        try:
            with self.client.open(urllib.request.Request(base + path, body, headers), timeout=10) as res:
                code, data = res.status, res.read()
        except urllib.error.HTTPError as err:
            code, data = err.code, err.read()
        assert code == status, (path, status, code)
        return data

    def unlock(self, name, remember=True):
        self.call("/auth/unlock", 204, {"Name": name, "Remember": remember},
                  {"Authorization": "Bearer " + key})
        cookie, = self.cookies
        assert cookie.secure and cookie.has_nonstandard_attr("httponly")
        assert cookie.get_nonstandard_attr("samesite").lower() == "strict"
        assert cookie.discard != remember
        if remember:
            assert abs(cookie.expires - time.time() - 365 * 86400) < 30
        assert key != cookie.value
        return cookie.value


a, b, guest = Browser(), Browser(), Browser()


def launch():
    proc = subprocess.Popen(["./SprinklerWeb"], cwd=stage / "web", env=env)
    for attempt in range(20):
        if proc.poll() is not None:
            raise RuntimeError("Test process did not start")
        time.sleep(1)
        try:
            state = json.loads(a.call("/query/status"))
            assert state["Mode"] == "Simulation" and state["LoginRequired"]
            return proc
        except urllib.error.URLError:
            continue
    proc.terminate()
    raise RuntimeError("Cannot reach test service")


with tempfile.TemporaryDirectory() as directory:
    env = dict(os.environ, SprinklerMode="Simulation", SimulationDirectory=directory,
               RequireLogin="true", SprinklerKey=key, ASPNETCORE_URLS=plain + ";" + https,
               Kestrel__Certificates__Default__Path=str(tls / "server.pem"),
               Kestrel__Certificates__Default__KeyPath=str(tls / "server.key"))
    server = launch()
    try:
        a.call("/auth/devices", 401)
        a.call("/zone/1/ON", 401, {})
        a.call("/zones/off", 200, {}, base=plain)
        a.call("/auth/unlock", 403, {}, base=plain)
        a.call("/auth/unlock", 401, {"Name": "Bad", "Remember": True})
        a.call("/auth/unlock", 403, {}, {"Origin": "https://example.invalid"})
        token = a.unlock("Phone")
        b.unlock("Desktop")
        guest.unlock("Temporary", False)
        a.call("/zone/1/ON", 401, {}, marker=False)
        a.call("/zone/1/ON", 403, {}, {"Origin": "https://example.invalid"})
        a.call("/zone/1/ON?seconds=1", 200, {})
        b.call("/zones/off", 200, {})
        saved = Path(directory, "devices.json").read_text()
        assert token not in saved and key not in saved and "Temporary" not in saved
        server.terminate()
        server.wait(timeout=20)
        server = launch()
        guest.call("/auth/devices", 401)
        devices = json.loads(b.call("/auth/devices"))
        assert len(devices) == 2 and all("Digest" not in d for d in devices)
        target = next(d for d in devices if d["Name"] == "Phone" and not d["Current"])
        b.call("/auth/revoke/" + target["Id"], 204, {})
        a.call("/auth/devices", 401)
        a.call("/set/automatic", 401, True)
        b.call("/auth/logout", 204, {})
        assert not list(b.cookies)
        b.call("/auth/devices", 401)
        print("PASS: HTTPS, session lifetime, restart, isolation, revocation, logout, cross-site protection and public stop")
    finally:
        server.terminate()
        server.wait(timeout=20)
