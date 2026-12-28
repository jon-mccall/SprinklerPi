#!/usr/bin/python3
"""Control the local SprinklerWeb service from the Pi login account."""
import argparse
import http.client
import json
from pathlib import Path
import socket
import ssl
import sys


CONFIG = Path.home() / ".config/sprinkler-web"
HTTP_PORT = 8889
HTTPS_PORT = 8443


def number(low, high):
    def parse(value):
        if not value.isdecimal() or len(value) > 10 or not low <= int(value) <= high:
            raise argparse.ArgumentTypeError(f"choose a whole number from {low} to {high}")
        return int(value)
    return parse


def arguments():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("status", help="show the current run, schedule and faults")
    commands.add_parser("programs", help="list saved program IDs and start times")
    commands.add_parser("zones", help="list zone numbers and names")
    commands.add_parser("stop", aliases=["off"], help="cancel watering now, keep future schedules")
    start = commands.add_parser("start", help="run a saved program once, even if automatic watering is off")
    start.add_argument("program", type=number(1, 2147483647), help="ID from sprinkler programs")
    zone = commands.add_parser("zone", help="water one zone for 1-60 minutes")
    zone.add_argument("zone", type=number(1, 15))
    zone.add_argument("minutes", type=number(1, 60))
    pause = commands.add_parser("pause", help="pause a running program for 1-1440 minutes")
    pause.add_argument("minutes", type=number(1, 1440))
    commands.add_parser("resume", help="continue a paused program now")
    delay = commands.add_parser("delay", help="hold automatic starts until midnight (default 1 day)")
    delay.add_argument("days", nargs="?", type=number(0, 365), default=1,
                       help="1-365 calendar days including today, or 0 to clear")
    auto = commands.add_parser("auto", help="enable or disable scheduled starts while idle")
    auto.add_argument("mode", choices=["on", "off"])
    return parser.parse_args()


def control_key():
    for line in (CONFIG / "controller.env").read_text().splitlines():
        if line.startswith("SprinklerKey="):
            key = line.split("=", 1)[1].strip().strip("\"'")
            if len(key) >= 16 and key.isascii() and key.isprintable():
                return key
    raise RuntimeError("Check SprinklerKey in ~/.config/sprinkler-web/controller.env.")


def request(path, *, post=False, value=None, revision=None):
    headers = {}
    body = None
    if value is not None:
        body = json.dumps(value)
        headers["Content-Type"] = "application/json"
    if revision is not None:
        headers["X-Setup-Revision"] = revision
    if post and path != "/zones/off":
        # Trust only the controller's own certificate and verify the Pi hostname.
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        context.load_verify_locations(cafile=str(CONFIG / "tls/server.pem"))
        context.verify_flags |= ssl.VERIFY_X509_PARTIAL_CHAIN
        conn = http.client.HTTPSConnection(socket.gethostname(), HTTPS_PORT,
                                           timeout=10, context=context)
        headers["Authorization"] = "Bearer " + control_key()
    else:
        # Public reads and emergency stop still work without a key or a valid certificate.
        conn = http.client.HTTPConnection("127.0.0.1", HTTP_PORT, timeout=10)
    try:
        conn.request("POST" if post else "GET", path, body, headers)
        response = conn.getresponse()
        data = response.read().decode()
        if not 200 <= response.status < 300:
            if response.status == 404 and path.startswith("/program/start/"):
                raise RuntimeError("Unknown program ID. Run 'sprinkler programs'.")
            if response.status == 401:
                raise RuntimeError("Control key rejected. Check controller.env.")
            raise RuntimeError(data.strip('"') or f"HTTP {response.status} {response.reason}")
        if data and response.getheader("Content-Type", "").startswith("application/json"):
            return json.loads(data)
    finally:
        conn.close()


def show_status(state):
    print(f"{state['Mode']} | {state['LocalTime']} {state['TimeZone']}")
    if state["ProgramId"] is not None:
        print(f"Program {state['ProgramId']} | {state['ProgramName']}")
    if state["IsPaused"]:
        print(f"Paused for {state['ZonePauseSecondsLeft']}s more | zone {state['ProgramZone']}")
    elif state["RunningZone"]:
        print(f"Zone {state['RunningZone']} | {state['ZoneRunSecondsLeft']}s left")
    elif state["ProgramId"] is not None:
        print(f"Switching to zone {state['ProgramZone']} in {state['SwitchLeft']}s")
    else:
        print("No active run")
    automatic = "on" if state["AutomaticEnabled"] else "off"
    if state["AutomaticResumeLocal"]:
        automatic = "delayed until " + state["AutomaticResumeLocal"]
    print("Automatic watering " + automatic)
    if not state["ClockReady"]:
        print("Waiting for clock synchronization")
    if state["ScheduleFault"]:
        print("WARNING: Scheduling fault. Check the service log.")
    if state["Fault"]:
        print("WARNING: Output fault. Check the relays and service log.")


def main():
    args = arguments()
    command = args.command
    if command == "programs":
        programs = request("/query/programlist")
        if not programs:
            print("No saved programs")
        for p in programs:
            included = "included" if p["IsEnabled"] else "excluded"
            print(f"{p['Id']:>3}  {p['StartHour']:02}:{p['StartMinute']:02}  {included}  {p['Name']}")
        return
    if command == "zones":
        for zone in request("/query/zonelist"):
            enabled = "enabled" if zone["IsEnabled"] else "disabled"
            print(f"{zone['Id']:>2}  {enabled}  {zone['Name']}")
        return
    if command in ("stop", "off"):
        request("/zones/off", post=True)
    elif command == "zone":
        request(f"/zone/{args.zone}/ON?seconds={args.minutes * 60}", post=True)
    elif command == "start":
        request(f"/program/start/{args.program}", post=True)
    elif command == "pause":
        request(f"/program/pause/{args.minutes}", post=True)
    elif command == "resume":
        request("/program/unpause", post=True)
    elif command in ("auto", "delay"):
        revision = request("/query/status")["Revision"]
        if command == "delay":
            request("/set/schedulepause", post=True, value=args.days, revision=revision)
        else:
            saved = request("/set/automatic", post=True, value=args.mode == "on", revision=revision)
            if args.mode == "on" and not saved["AutomaticEnabled"]:
                raise RuntimeError("Include at least one program in automatic watering first.")
    if command != "status":
        print("Command accepted.")
    show_status(request("/query/status"))


if __name__ == "__main__":
    try:
        main()
    except (OSError, http.client.HTTPException, RuntimeError, ValueError) as exc:
        sys.exit(f"sprinkler: {exc}")
