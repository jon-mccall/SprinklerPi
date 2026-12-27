"use strict";

const byId = id => document.getElementById(id);
const presets = document.querySelectorAll("[data-seconds]");
let setup = null;
// Hit areas follow the 14 existing map overlays in the original 568 x 417 image.
const paths = [
    [26, 97, "29,25 17,70 23,129 56,163 36,197"],
    [106, 60, "67,36 101,81 136,97 170,97 120,58 168,147"],
    [233, 169, "202,125 200,161 235,150 276,185 244,193"],
    [139, 231, "17,229 39,229 52,261 94,241 131,226 158,209 207,230"],
    [116, 287, "17,287 213,287"],
    [82, 184, "74,137 70,166 50,201 54,240 98,225"],
    [116, 325, "19,325 184,325"],
    [299, 254, "237,239 336,237 381,276 260,276"],
    [345, 317, "253,317 416,317"],
    [116, 363, "15,366 226,366"],
    [388, 359, "292,361 487,361"],
    [116, 399, "38,397 216,397"],
    [388, 398, "286,397 497,397"],
    [151, 171, "143,171 160,171"]
];

let selected = 1;
let seconds = 10;
let status = null;
let busy = false;
let revision = 0;
let poll;

function notice(message, saved = false) {
    byId("notice").classList.toggle("saved", saved);
    byId("notice").textContent = message;
    byId("notice").hidden = !message;
    if (message) byId("notice").scrollIntoView({ block: "center" });
}

function select(zone) {
    if (!setup?.ZoneList[zone - 1].IsEnabled || busy) return;
    if (byId("oneTap").checked) {
        if (!status?.Unlocked || status.Fault || status.ProgramId) return;
        if (status.RunningZone) {
            if (status.RunningZone !== zone) {
                notice("Tap zone " + status.RunningZone + " to stop it before starting another.");
                return;
            }
            command(`/manual/${zone}/off`, true);
            return;
        }
        if (!seconds && !byId("minutes").reportValidity()) return;
        selected = zone;
        command(`/zone/${zone}/ON?seconds=${duration()}`, true);
        return;
    }
    selected = zone;
    render();
}

for (let zone = 1; zone <= 15; zone++) {
    const button = document.createElement("button");
    button.textContent = zone;
    button.setAttribute("aria-label", "Zone " + zone);
    button.onclick = () => select(zone);
    byId("zones").append(button);
    if (zone <= paths.length) {
        const [x, y, points] = paths[zone - 1];
        const group = document.createElementNS("http://www.w3.org/2000/svg", "g");
        group.innerHTML = `<polyline points="${points}"/><circle cx="${x}" cy="${y}" r="14"/>
            <text x="${x}" y="${y + 6}">${zone}</text>`;
        group.onclick = () => select(zone);
        byId("markers").append(group);
    }
}

function duration() {
    return seconds || byId("minutes").valueAsNumber * 60;
}

function renderOneTap(valid) {
    const toggle = byId("oneTap");
    toggle.disabled = !status?.Unlocked || !!status?.ProgramId || status.Fault;
    if (toggle.disabled) toggle.checked = false;
    const time = duration() < 60 ? duration() + " sec" : duration() / 60 + " min";
    byId("tapHelp").textContent = status?.ProgramId ? "Available when the program ends."
        : !status?.Unlocked ? "Unlock to use one-tap watering."
        : !toggle.checked ? "Select a zone, then press Start."
        : status.RunningZone ? "Tap zone " + status.RunningZone + " on the map or keypad to stop it."
        : !valid ? "Choose a valid run time first."
        : "Tap a zone to start for " + time + ". Tap it again to stop.";
    byId("tapPanel").classList.toggle("armed", toggle.checked);
}

function render() {
    const active = status?.RunningZone;
    const live = status?.Mode === "Live";
    const fault = status?.Fault;
    const valid = seconds > 0 || byId("minutes").validity.valid;
    byId("mode").textContent = status?.Mode || "Offline";
    byId("mode").classList.toggle("live", live);
    byId("state").classList.toggle("running", !!active && !fault);
    const left = status?.ZoneRunSecondsLeft || 0;
    const time = Math.floor(left / 60) + ":" + String(left % 60).padStart(2, "0");
    const running = !!active || !!status?.ProgramId;
    const zone = setup?.ZoneList[selected - 1];
    byId("state").textContent = !status ? "Connection lost · status unknown"
        : fault ? "Output fault · check relays"
        : active ? `${setup?.ZoneList[active - 1]?.Name || "Zone " + active} running · ${time} left`
        : status.IsPaused ? `Paused · ${status.ZonePauseSecondsLeft}s left`
        : status.ProgramId ? `Zone ${status.ProgramZone} starts in ${status.SwitchLeft}s` : "All zones idle";
    byId("selection").textContent = zone?.Name || "Zone " + selected;
    for (let i = 0; i < 15; i++) {
        const button = byId("zones").children[i];
        button.disabled = !setup?.ZoneList[i].IsEnabled;
        button.title = setup?.ZoneList[i].Name || "";
        button.setAttribute("aria-label", (i + 1) + " " + button.title);
        button.setAttribute("aria-pressed", i + 1 === selected);
        button.classList.toggle("running", !fault && i + 1 === active);
        const marker = byId("markers").children[i];
        marker?.classList.toggle("disabled", button.disabled);
        marker?.classList.toggle("selected", i + 1 === selected);
        marker?.classList.toggle("running", !fault && i + 1 === active);
    }
    const overlay = byId("overlay");
    overlay.hidden = fault || !active || active > paths.length;
    if (!overlay.hidden && overlay.dataset.zone !== String(active)) {
        overlay.dataset.zone = active;
        overlay.src = "images/Map/" + active + ".png";
    }
    for (const button of presets) {
        button.setAttribute("aria-pressed", Number(button.dataset.seconds) === seconds);
    }
    byId("custom").hidden = seconds !== 0;
    renderAccess();
    renderOneTap(valid);
    byId("start").disabled = !status?.Unlocked || fault || busy || running || !zone?.IsEnabled || !valid;
    byId("start").textContent = fault ? "Controller unavailable"
        : running ? "Watering in progress" : "Start zone " + selected;
    byId("hint").textContent = !status ? "Reconnecting to controller…"
        : fault ? "Keep valve power disconnected and check the service log."
        : running ? "Use All zones off to stop early."
        : !status.Unlocked ? "Unlock this browser to start watering."
        : !zone?.IsEnabled ? "This zone is disabled."
        : !valid ? "Enter a whole number from 1 to 60."
        : live ? "Live control · The valve will turn off automatically." : "Simulation only · Relays stay disconnected.";
    renderPrograms();
}

async function refresh() {
    clearTimeout(poll);
    const version = ++revision;
    try {
        const response = await fetch("/query/status", { signal: AbortSignal.timeout(4000) });
        if (!response.ok) throw new Error();
        const data = await response.json();
        if (!setup || (setup.Revision !== data.Revision && !dirty)) {
            const response = await fetch("/query/programdata", { signal: AbortSignal.timeout(4000) });
            if (!response.ok) throw new Error();
            const latest = await response.json();
            if (version !== revision) return;
            loadSetup(latest);
        }
        if (version !== revision) return;
        status = data;
    } catch {
        if (version !== revision) return;
        status = null;
    }
    render();
    poll = setTimeout(refresh, 1000);
}

async function command(path, start, payload) {
    if (start && !status?.Unlocked) {
        notice("Unlock this browser to continue.");
        return;
    }
    clearTimeout(poll);
    const version = ++revision;
    busy = true;
    notice("");
    render();
    try {
        const headers = { "X-Sprinkler-Request": "1" };
        if (payload !== undefined) {
            headers["Content-Type"] = "application/json";
            headers["X-Setup-Revision"] = setup.Revision;
        }
        const response = await fetch(path, { method: "POST", headers, body: JSON.stringify(payload), signal: AbortSignal.timeout(5000) });
        if (version !== revision) return;
        if (!response.ok) {
            notice(response.status === 401 ? "Session ended. Please unlock this browser again."
                : [400,409].includes(response.status) ? await response.json()
                : "Command failed. Check the controller and relay state.");
        } else if (payload !== undefined) {
            const saved = await response.json();
            if (version !== revision) return;
            loadSetup(saved);
            window.scrollTo(0, 0);
            if (path !== "/set/schedulepause") notice("Settings saved.", true);
        }
    } catch {
        if (version === revision) notice("No confirmation received. Check the controller before continuing.");
    } finally {
        if (version === revision) {
            // Wait for the resulting state before interpreting another tap.
            await refresh();
            busy = false;
            render();
        }
    }
}

for (const button of presets) {
    button.onclick = () => {
        seconds = Number(button.dataset.seconds);
        render();
        if (!seconds) byId("minutes").focus();
    };
}
byId("minutes").oninput = render;
byId("oneTap").onchange = () => { notice(""); render(); };
window.addEventListener("pageshow", () => { byId("oneTap").checked = false; render(); });
byId("start").onclick = () => command(`/zone/${selected}/ON?seconds=${duration()}`, true);
byId("stop").onclick = () => command("/zones/off", false);
