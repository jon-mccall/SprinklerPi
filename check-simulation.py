"""Exercise the manual API on an isolated simulation instance."""
import concurrent.futures
import json
import sys
import time
import urllib.error
import urllib.request

base = sys.argv[1] if len(sys.argv) > 1 else "http://127.0.0.1:8889"


def request(path, method="GET", headers=None):
    req = urllib.request.Request(base + path, method=method, headers=headers or {})
    try:
        with urllib.request.urlopen(req, timeout=10) as response:
            return response.status, response.read()
    except urllib.error.HTTPError as error:
        return error.code, error.read()


def status():
    result = json.loads(request("/query/status")[1])
    if result["Mode"] != "Simulation":
        sys.exit("Refusing to test a live controller")
    return result


def post(path, expected=200):
    code, body = request(path, "POST")
    assert code == expected, (path, code, body)
    return body


assert status()["ZonesOn"] == [False] * 15
assert len(json.loads(request("/query/zonelist")[1])) == 15
assert b"Manual watering" in request("/")[1]
for image in ["YardWithSprinklers"] + list(range(1, 15)):
    assert request(f"/images/Map/{image}.png")[1].startswith(b"\x89PNG")
assert request("/zone/1/ON")[0] == 405
assert request("/zone/1/ON", "POST", {"Origin": "http://example.invalid"})[0] == 403
for path in ["/zone/0/ON", "/zone/16/ON", "/zone/0/OFF",
             "/zone/2/ON?seconds=0", "/zone/2/ON?seconds=3601", "/zone/2/ON?seconds=abc"]:
    post(path, 400)
try:
    for zone in range(1, 16):
        assert post(f"/zone/{zone}/ON") == b"ON"
        assert request(f"/zone/{zone}/running")[1] == b"ON"
        assert status()["ZonesOn"] == [z == zone for z in range(1, 16)]
        assert post(f"/zone/{zone}/OFF") == b"OFF"
    with concurrent.futures.ThreadPoolExecutor(max_workers=5) as pool:
        codes = list(pool.map(lambda n: request(f"/zone/{n}/ON", "POST")[0], range(1, 6)))
    assert sorted(codes) == [200, 409, 409, 409, 409]
    assert sum(status()["ZonesOn"]) == 1
    post("/program/stop")
    post("/zone/15/ON?seconds=2")
    post("/zone/15/ON?seconds=100")
    post("/zone/1/OFF")
    assert status()["DurationSeconds"] == 2
    time.sleep(2.6)
    assert status()["RunningZone"] == 0
    post("/zone/8/ON?seconds=3600")
finally:
    post("/zones/off")
assert not any(status()["ZonesOn"])
print("PASS: map, 15 zones, input validation, concurrency, automatic shutoff and emergency stop")
