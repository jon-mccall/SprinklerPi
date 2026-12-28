# SprinklerPi on Raspberry Pi 2B

SprinklerPi controls 15 sprinkler zones from a browser on your home network.
The .NET 11 service runs on Debian Trixie (`armhf`) and handles both manual
watering and scheduled programs. You can also [run it in simulation](#windows-development-and-publishing)
without a Pi or relay board.

Use the [Pi command line](#pi-command-line) over SSH to check status, run a
program, or stop watering without opening a browser.

## Architecture

```mermaid
flowchart TD
    Browser["Browser · yard map and programs"]
    CLI["Pi command line · sprinkler"]
    Service["systemd user service"]

    subgraph Web["SprinklerWeb · ASP.NET Core"]
        API["Web UI and HTTP API"]
        Sessions["DeviceSessions"]
        Controller["WateringController"]
        Store["ScheduleStore"]
        Outputs["IValveOutputs"]
        Live["PiOutputs"]
        Sim["SimulatedOutputs"]

        API <--> Sessions
        API <--> Controller
        Controller <--> Store
        Controller --> Outputs
        Outputs -->|Live| Live
        Outputs -->|Simulation| Sim
    end

    Browser <-->|HTTPS 8443| API
    CLI <-->|Local HTTP and HTTPS| API
    Service -->|Starts on the Pi| Web
    Sessions <--> Devices[("devices.json")]
    Store <--> Settings[("SprinklerSetup.json and last-slot.json")]
    Live -->|GPIO via libgpiod| Relays["15 active-low relay channels"]
    Relays --> Valves["Sprinkler valves"]
```

The browser sends commands and reads status. [WateringController](Web/WateringController.cs)
runs the timers and checks for scheduled starts on the Pi, so closing the
browser leaves an active run alone. Manual and scheduled runs share the same
one-zone-at-a-time rule. [ScheduleStore](Web/ScheduleStore.cs) saves programs,
zone settings, automatic watering pauses and the last scheduled time slot.

At startup, `SprinklerMode` selects one of two [output implementations](Web/ValveOutputs.cs).
**Live** drives the relay inputs LOW to turn a zone on and HIGH to turn it off.
**Simulation** keeps the output states in memory and uses a separate settings
directory. In either mode, the displayed state reflects the command sent to
the output. There are no sensors to confirm water flow.

## Pi command line

Run `sprinkler` as the Pi account that runs the web service. Use
`sprinkler --help` for all commands. Changes go through the running
controller, so the browser and command line share the same timers and settings.

| Command | Effect |
| --- | --- |
| `sprinkler status` | Show the current run, time remaining, automatic watering and faults. |
| `sprinkler stop` or `sprinkler off` | Cancel the current run, including any paused program. Future schedules stay in place. |
| `sprinkler programs` | List saved program IDs, start times and inclusion in automatic watering. |
| `sprinkler start 1` | Run program ID 1 once, even during a schedule delay or with automatic watering off. |
| `sprinkler zones` | List zone numbers, names and availability. |
| `sprinkler zone 4 10` | Water zone 4 for 10 minutes. Use 1–60 whole minutes. |
| `sprinkler pause 15` | Pause the running program for 15 minutes, then resume it automatically. Use 1–1440 minutes. |
| `sprinkler resume` | Resume a paused program immediately. |
| `sprinkler delay` | Skip scheduled starts until the next local midnight. |
| `sprinkler delay 3` | Skip scheduled starts for three calendar days including today. Use 1–365 days. |
| `sprinkler delay 0` | Clear the schedule delay early. |
| `sprinkler auto off` | Disable scheduled starts and clear any delay. Requires an idle controller. |
| `sprinkler auto on` | Enable scheduling for included programs. Requires an idle controller. |

**To stop now and keep automatic watering off**, run `sprinkler stop` and
then `sprinkler auto off`. A delay only affects future starts. Timed pauses
apply to programs. For a manual zone, use `stop` and start a new timer when
ready. Repeating a start for the active zone keeps its original timer.

### Install or update the command

From the repository root on your PC, copy [sprinkler.py](sprinkler.py) to the Pi.

```powershell
scp sprinkler.py user@hostname:~/
```

In an SSH session on the Pi, install it for your account.

```sh
install -Dm755 ~/sprinkler.py ~/.local/bin/sprinkler
export PATH="$HOME/.local/bin:$PATH"
sprinkler status
```

Debian's default login profile adds `~/.local/bin` when the directory exists.
For a single command from another machine, use
`ssh user@hostname '~/.local/bin/sprinkler status'`.

The command uses Python 3.13's standard library on Trixie. It reads the
control key from `~/.config/sprinkler-web/controller.env` for protected
commands and verifies the Pi hostname against the local `tls/server.pem`.
Status, lists and emergency stop use loopback HTTP and need no key.
The [CLI checks](check-cli.py) run with `python3 -B check-cli.py` beside
`sprinkler.py` on the Pi. They launch a separate authenticated simulator
using temporary settings and a test key.

## Web controller

Open `https://<pi-hostname>:8443/` from the trusted home network. Check the
mode in the header. Select a zone on the original yard map or use the keypad.
Zone 15 has no map artwork. Choose a duration and press **Start zone**.
The initial selection is 10 seconds. **All zones off** stops a run without a
key. The timer runs on the Pi even if you close your browser.

**One-tap watering** is optional. Select a duration and check the box above
the map. Tap an enabled zone on the map or keypad to start immediately.
Tap the running zone on either control to stop it. Stop the current zone
before starting a different one. Leaving Manual, reloading, losing access
or starting a program turns one-tap mode off. Unchecking it does not
stop a run. The automatic shutoff and All zones off still work.

### First-time HTTPS and trusted devices

Use the public **Sprinkler-CA.cer** supplied for your controller. Get it from
the original PC or a trusted copy. Verify its SHA-256 fingerprint before
installing. The generated files are in the untracked `certificates/`
directory. Keep a copy for other devices. Never distribute `server.key`.

* Windows: double-click the certificate, choose **Install Certificate**,
  **Current User**, **Place all certificates in the following store**, then
  **Trusted Root Certification Authorities**. Confirm the certificate name
  and finish. See [Microsoft's certificate store guide](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/certificate-stores).
* Android: transfer **Sprinkler-CA.cer** from the original PC using a trusted
  connection such as USB. In Settings search for **Install a certificate**,
  select **CA certificate** and choose the file. Check the **User** tab under
  **Trusted credentials** for **Sprinkler Controller Local CA**. Close and
  reopen Edge. The exact menu labels vary by phone. See
  [Google's certificate settings guide](https://support.google.com/pixelphone/answer/2844832?hl=en).
* iPhone and iPad: transfer the same .cer file securely, install the profile
  in Settings, then turn on trust for **Sprinkler Controller Local CA** under
  **General → About → Certificate Trust Settings**. See
  [Apple's instructions](https://support.apple.com/en-us/102390).

Use the same HTTPS address in each browser. An IP address and a hostname
have separate cookies. Enter your control key once, give the browser a name
and press **Unlock**. Select **Remember this device** only for personal
devices. A remembered cookie lasts up to 365 days from sign-in. Without
that option, the session lasts up to 12 hours and ends on service restart.
Clearing cookies or using a different browser requires signing in again.
Use **Trusted devices** to check last use or revoke access. **Log out**
ends this browser session. Neither action stops watering.

If the controller says **Viewing only**, use the HTTPS link on port 8443.
If the browser flags HTTPS as insecure, check the certificate issuer and
the device's trusted root before entering the key. The standalone self-signed
test certificate is separate from the local authority used for the live site.
Reload any tabs left open across an update to pick up the current scripts.

The Pi keeps token fingerprints and session metadata in
`~/.config/sprinkler-web/devices.json`, outside the web root and configuration
export. Rotating the control key invalidates existing session tokens.
The HTTP page on port 8889 remains available for viewing and emergency stops.
Never send a key over HTTP. Use the HTTPS bookmark for everyday access.

### Programs and zone settings

**Programs** shows the controller's time and time zone. Choose **Edit** or
**+ New**, enter a start time, a recurrence and whole minutes per zone, then
save. A duration of zero skips that zone. Runs use zone number order, with
five seconds off between zones. Totals include these delays. Odd and even
refer to the calendar date, including at month boundaries.

To schedule a program, select **Include in automatic watering**, save it,
then turn on **Enable automatic watering**. This global switch applies to
all included programs. **Run once** runs a saved program immediately
regardless of either setting. While it runs, use timed pause (1–1440 minutes),
resume, next zone or stop. All zones off cancels the entire run, including
any pending switch or pause. It leaves future schedules unchanged.

Under **Programs → Pause automatic watering**, enter 1–365 days and press
**Pause**. Today counts as day one. A one-day pause ends at the next local
midnight. A three-day pause set on Monday ends at 00:00 on Thursday.
The banner shows the end in the Pi's local time. **Update pause** counts
from today again. **Resume now** clears it early.
Manual watering and Run once remain available. An existing run continues
unless you stop it. The pause survives restarts, and skipped runs are never
replayed. Disabling automatic watering or importing a backup clears the pause.

The controller starts at most one program per local minute. The first
eligible program in list order wins a tie. Busy slots and missed times are
skipped. The service waits for systemd-timesyncd's clock synchronization
marker on the Pi. It never resumes unfinished runs at boot. A persisted
last-slot timestamp prevents replay of scheduled starts after a clock rollback.
The service ignores the partial minute when starting or saving settings.

Use **Zones & backup** to name or disable zones, download the setup JSON, or
restore a backup. Disabled zones cannot start manually or in a program.
Changes require idle outputs. Import accepts the UWP SprinklerSetup format,
preserves zone and program enable flags, assigns unique program IDs when
needed and switches automatic watering off. Review the settings before
enabling. The sample DefaultProgram.json is not a complete setup.

Live settings are stored in `~/.config/sprinkler-web/SprinklerSetup.json`,
with a previous copy at `SprinklerSetup.json.bak` after subsequent saves.
`last-slot.json` is separate. Keep both state files outside the web root.
The simulator uses a separate local application data folder named
`SprinklerSimulator`, overridable with the `SimulationDirectory` variable.

In **Live** mode, read the key in an SSH session on the Pi and paste it into
the control key field. Keep this value private.

```sh
sed -n 's/^SprinklerKey=//p' ~/.config/sprinkler-web/controller.env
```

Use only on a trusted private network. Do not port-forward the service.
The status, map and stop controls are accessible without a key.

### Service operations on the Pi

```sh
systemctl --user status sprinkler-web
journalctl --user -u sprinkler-web -n 50 --no-pager
systemctl --user restart sprinkler-web
systemctl --user disable --now sprinkler-web
```

The last command stops the service and disables boot startup. For a future
start at boot use `systemctl --user enable --now sprinkler-web` with user
lingering enabled. The service runs as the Pi login user. It reads
`~/.config/sprinkler-web/controller.env` at launch. Set
`SprinklerMode=Simulation` and restart to use the simulated controller.
Use `SprinklerMode=Live` only with an active-low board, all 15 pins reserved
for the controller and a private `SprinklerKey` of at least 16 characters.
Live mode binds IPv4 ports 8889 and 8443. The simulator defaults to loopback.
The live service needs `tls/server.key` and `tls/server.pem` under
`~/.config/sprinkler-web/`. Keep these files across application updates.

On live startup the process claims all 15 pins HIGH. A line conflict blocks
startup. The controller accepts just one run, rejects a competing zone,
and ignores duplicate starts for the same zone. On a write error it tries to
turn every output off, retries failed stops, and locks out new starts until
restart. Investigate faults before restarting. No run resumes after restart.

**Keep load power isolated during commissioning.** Test every channel, boot,
shutdown and loss of control power before connecting loads. A software timeout
cannot guarantee shutoff on a hung process, failed relay or OS crash. Use
hardware that defaults off and an independent cutoff where required.
Stop the web service before using the separate relay test on the same pins.

### Reissuing HTTPS certificates

Check expiry with `openssl x509 -in ~/.config/sprinkler-web/tls/server.pem -noout -enddate`.
The one-time signing key was never written to disk. Renewal or a change
of certificate names requires trusting a new CA on each device. Keep the
old key and certificate together for rollback until the new pair is verified.

1. In a new private folder on the Pi run
   `umask 077` and
   `openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -keyout server.key -out server.csr -subj /CN=sprinklers.local`.
2. Copy only the CSR to the PC via SSH. From the SprinklerPi directory run
   `python issue-certificate.py server.csr <short-hostname> <LAN-IP> new-certificates`
   with Python's cryptography package installed. Save the printed fingerprint.
3. Transfer the signed `server.pem` to the new private folder on the Pi.
   Install the new public CA on client devices. With the controller idle,
   stop the service, swap the TLS directory, restart and verify HTTPS
   and the GPIO outputs. Remove the obsolete CA after verification.

### Windows development and publishing

From the repository root (`SprinklerPi`), use the .NET 11 SDK to run the
schedule checks and start an isolated simulator.

```powershell
dotnet run --project .\ScheduleChecks
dotnet run --project .\Web -- --SimulationDirectory "$env:TEMP\SprinklerChecks-$([guid]::NewGuid())"
```

Open `http://127.0.0.1:8889/` to try the UI. To test the manual API, run
the following in a second PowerShell window from the same directory.

```powershell
python .\check-simulation.py
```

Build an ARM32 release for Debian Trixie armhf and copy the files.

```powershell
dotnet publish .\Web -c Release -r linux-arm --self-contained true
tar.exe -czf SprinklerWeb-linux-arm.tar.gz -C .\Web\bin\Release\net11.0\linux-arm\publish .
scp SprinklerWeb-linux-arm.tar.gz sprinkler-web.service check-simulation.py user@hostname:~/sprinkler-web-install/
```

For updates, stop the service with loads isolated. Extract into a fresh
directory, retain the previous release for rollback and set the executable bit
on `SprinklerWeb`. The service expects the deployment at `~/sprinkler-web`.
Install the unit in `~/.config/systemd/user/` and run
`systemctl --user daemon-reload` if the unit changes. The private configuration
stays outside the deployment tree. Start with simulation before switching to live.

### Controller API on HTTPS port 8443

| Method | Path | Behavior |
| --- | --- | --- |
| GET | `/query/status` | PascalCase JSON including Mode, Fault, RunningZone, ZonesOn and ZoneRunSecondsLeft |
| GET | `/query/zonelist` | 15 one-based zone IDs and default names |
| GET | `/query/allzonestatus` | CSV of ON or OFF |
| GET | `/zone/{id}/running`, `/zone/{id}/timeleft` | ON or OFF, remaining seconds |
| POST | `/zone/{id}/ON?seconds=10` | 1–3600 seconds, default 600 when omitted |
| POST | `/zone/{id}/OFF` | Stop this zone |
| POST | `/manual/{id}/off` | Stop only a manual run, leaving programs protected |
| POST | `/set/schedulepause` | JSON integer 1–365 for calendar days including today, 0 for early resume. Status includes AutomaticPausedUntil (UTC) and AutomaticResumeLocal while paused |
| POST | `/zones/off`, `/program/stop` | Turn all outputs off |
| GET | `/query/programdata`, `/query/programlist` | Complete settings or programs only |
| POST | `/set/zonelist`, `/set/programdata` | Zone array or object containing Programs |
| POST | `/set/automatic`, `/set/import` | JSON boolean for global scheduling or complete setup to restore |
| POST | `/program/start/{id}`, `/program/runNextZone` | Start saved program or skip current zone |
| POST | `/program/pause/{minutes}`, `/program/unpause` | Pause or resume program |

Live writes other than stop or OFF require HTTPS and either a bearer key
for scripts or a session cookie and the `X-Sprinkler-Request: 1` header.
The browser sends that header on authentication requests. POST
`/auth/unlock` with the bearer key and JSON Name and Remember fields.
GET `/auth/devices` lists sessions. POST `/auth/logout` or
`/auth/revoke/{id}` ends a session. Send
`X-Setup-Revision` with the current Revision for edit conflict detection.
The endpoints share the web listener. Old clients using port 8888 must
change their base URL. Temperature fields contain placeholders.

## Standalone Raspberry Pi 2B relay test

This is a standalone .NET 11 console app for Debian 13 (Trixie), `armhf`.
It has no scheduler, HTTP server or startup service. The self-contained archive
includes the ARM32 .NET runtime. The Pi only needs the native dependencies below.
The existing Windows IoT app stays separate.

## 1. Prepare the Pi

For bench testing, isolate valve and pump power before booting or changing any
wiring. The GPIO pins can change state during boot and when the program exits.
Only use a relay interface verified for 3.3 V logic. Never connect a valve,
relay coil, 5 V input pull-up or 24 V supply directly to GPIO.

Run these commands on the Pi. Expect `armhf` and a model beginning with
`Raspberry Pi 2 Model B`. Use the Debian userland architecture even if the
kernel reports a different architecture.

```sh
dpkg --print-architecture
cat /proc/device-tree/model && echo
cat /etc/os-release
sudo apt update
sudo apt install gpiod libgpiod3 ca-certificates libc6 libgcc-s1 libgssapi-krb5-2 libicu76 libssl3t64 libstdc++6 tzdata
ls -l /dev/gpiochip*
id
gpiodetect
```

Look for a GPIO controller labelled `pinctrl-bcm2835` with 54 lines. If the
device belongs to the `gpio` group with group read/write access and your
account lacks membership, run `sudo usermod -aG gpio "$USER"`, then log out
and back in. On plain Debian the permissions can differ. If the device is
root-only, a one-time `sudo gpiodetect` helps distinguish a permissions
problem from a missing driver. Check local udev rules before granting GPIO
access. Avoid making the device world-writable.

## 2. Transfer the archive

From PowerShell in the repository root, replace the destination with your
SSH login and hostname or IP address. You can also copy the archive by USB.

```powershell
scp .\RelayTest-linux-arm.tar.gz user@hostname:~/
```

On the Pi, extract into a dedicated directory and run the probe as your user.

```sh
mkdir -p ~/sprinkler-relay-test
tar -xzf ~/RelayTest-linux-arm.tar.gz -C ~/sprinkler-relay-test
cd ~/sprinkler-relay-test
chmod +x RelayTest
./RelayTest probe
./RelayTest map
```

With no arguments, the app also runs the probe. It prints the runtime,
board and GPIO chip information without requesting output lines. A successful
probe verifies library and controller discovery. It cannot verify relay wiring.
`map` only prints the 15 original zone assignments. Use zone numbers with
`pulse`, never header pin numbers.

## 3. Bench-test one relay

**Keep the valve transformer and pump circuit disconnected throughout.**
Confirm that the relay input is active-low and the board has compatible logic
power. Stop any other GPIO controller. Check that BCM 6 is unused with
`gpioinfo -c gpiochip0 6` (substitute the chip name printed by the probe).

```sh
./RelayTest pulse 1 --valve-power-disconnected
```

Zone 1 is BCM 6, physical header pin 31. The app requests HIGH (off), waits
half a second, requests LOW (on) for half a second, then requests HIGH in a
`finally` block. Watch the channel LED or listen for the relay. Only the
selected pin is controlled. The flag acknowledges a physical precaution that
the app cannot check. If any relay stays on or an unexpected channel responds,
leave valve power isolated and check the interface and off-state bias.

The OS releases the GPIO line at exit. No software timing or cleanup guarantee
survives a crash or power loss. A successful write cannot confirm valve position.
This test is for an attended bench with loads disconnected.

## Optional shared runtime for future apps

For framework-dependent ASP.NET Core apps, install Microsoft's ARM32 ASP.NET
Core 11 runtime under your Pi account. This includes the base .NET runtime.
The sample archive runs independently of this install.

```sh
sudo apt install curl
curl -fsSL https://dot.net/v1/dotnet-install.sh -o ~/dotnet-install.sh
bash ~/dotnet-install.sh --channel 11.0 --runtime aspnetcore --architecture arm --install-dir "$HOME/.dotnet"
export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$DOTNET_ROOT:$PATH"
dotnet --list-runtimes
```

Add the two export lines to `~/.profile` once for future login sessions.
Repeat the installer for servicing updates. For self-contained apps, republish
with the patched SDK to update their bundled runtime.

## Rebuild on Windows

Use the .NET 11 SDK from the repository root. A .NET 9 SDK cannot build this
project. No SDK is needed on the Pi.

```powershell
dotnet run --project .\RelayTest -- map
dotnet publish .\RelayTest -c Release -r linux-arm --self-contained true
tar.exe -czf .\RelayTest-linux-arm.tar.gz -C .\RelayTest\bin\Release\net11.0\linux-arm\publish .
```

See [Microsoft's .NET 11 downloads](https://dotnet.microsoft.com/en-us/download/dotnet/11.0),
[Debian native dependencies](https://learn.microsoft.com/en-us/dotnet/core/install/linux-debian#dependencies),
[dotnet-install options](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-install-script),
[Pi GPIO electrical limits](https://www.raspberrypi.com/documentation/computers/raspberry-pi.html)
and [GPIO line lifetime](https://libgpiod.readthedocs.io/en/latest/gpioset.html).
