"""Exercise sprinkler.py on the Pi against an isolated authenticated simulator."""
import contextlib
import io
import json
import os
from pathlib import Path
import secrets
import subprocess
import sys
import tempfile
import time
from unittest.mock import patch

import sprinkler


def run(command, error=None):
    output = io.StringIO()
    with patch.object(sys, "argv", ["sprinkler", *command.split()]), contextlib.redirect_stdout(output):
        try:
            sprinkler.main()
        except RuntimeError as exc:
            if error is None or error not in str(exc):
                raise
        else:
            assert error is None, command
    return output.getvalue()


def status():
    return sprinkler.request("/query/status")


def checks():
    assert "Simulation" in run("status")
    assert "Zone 15" in run("zones")
    run("auto on", "Include at least one")
    program = dict(Id=7, Name="Test", IsEnabled=True, ProgramRunSpec="EveryDay",
                   StartHour=(time.localtime().tm_hour + 2) % 24, StartMinute=0,
                   ProgramRunDays=[], ZoneTimes=[2, 1] + [0] * 13)
    sprinkler.request("/set/programdata", post=True, value={"Programs": [program]})
    assert "Test" in run("programs")
    run("auto on")
    assert status()["AutomaticEnabled"]
    run("delay")
    assert status()["AutomaticResumeLocal"].endswith("00:00:00")
    run("delay 0")
    assert status()["AutomaticPausedUntil"] is None
    run("start 9", "Unknown program")
    run("start 7")
    assert status()["RunningZone"] == 1
    run("pause 10")
    assert status()["IsPaused"] and not status()["RunningZone"]
    run("resume")
    assert status()["RunningZone"] == 1
    run("delay 3")
    assert status()["AutomaticPausedUntil"] and status()["RunningZone"] == 1
    run("auto off", "Stop watering")
    run("stop")
    assert status()["ProgramId"] is None
    run("auto off")
    assert not status()["AutomaticEnabled"] and not status()["AutomaticPausedUntil"]
    run("zone 15 3")
    assert status()["RunningZone"] == 15 and status()["DurationSeconds"] == 180
    run("zone 2 1", "Stop the active zone")
    (sprinkler.CONFIG / "controller.env").unlink()
    run("off")
    assert not any(status()["ZonesOn"])


web = Path.home() / "sprinkler-web"
tls = Path.home() / ".config/sprinkler-web/tls"
sprinkler.HTTP_PORT, sprinkler.HTTPS_PORT = 28889, 28443
with tempfile.TemporaryDirectory() as directory:
    config = sprinkler.CONFIG = Path(directory)
    (config / "tls").mkdir()
    (config / "tls/server.pem").write_bytes((tls / "server.pem").read_bytes())
    key = secrets.token_hex(24)
    (config / "controller.env").write_text("SprinklerKey=" + key + "\n")
    env = dict(os.environ, SprinklerMode="Simulation", SimulationDirectory=directory,
               RequireLogin="true", SprinklerKey=key,
               ASPNETCORE_URLS="http://127.0.0.1:28889;https://127.0.1.1:28443",
               Kestrel__Certificates__Default__Path=str(tls / "server.pem"),
               Kestrel__Certificates__Default__KeyPath=str(tls / "server.key"))
    server = subprocess.Popen(["./SprinklerWeb"], cwd=web, env=env)
    try:
        for _ in range(30):
            if server.poll() is not None:
                raise RuntimeError("Test server exited early")
            try:
                state = status()
                if state["Mode"] != "Simulation" or not state["LoginRequired"]:
                    raise RuntimeError("Expected an authenticated simulator")
                break
            except ConnectionError:
                time.sleep(1)
        else:
            raise RuntimeError("Simulator startup timed out")
        checks()
        print("PASS: sprinkler commands against the authenticated simulator")
    finally:
        server.terminate()
        server.wait(timeout=20)
