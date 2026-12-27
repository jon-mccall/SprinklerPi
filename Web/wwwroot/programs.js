"use strict";

let dirty = false;
let editing = null;
const weekdays = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
const intervals = ["Odd dates", "Even dates", "Every day"];
const pad = n => String(n).padStart(2, "0");
const startTime = p => pad(p.StartHour) + ":" + pad(p.StartMinute);
const field = (type, value) => Object.assign(document.createElement("input"), { type, value });
const text = (tag, textContent) => Object.assign(document.createElement(tag), { textContent });

function discard() {
    return !dirty || confirm("Discard unsaved changes?");
}

function changePage(page) {
    notice("");
    if (page !== "manual") byId("oneTap").checked = false;
    if (page === "devices") listDevices();
    for (const button of document.querySelectorAll("[data-page]")) {
        const current = page === button.dataset.page;
        byId(button.dataset.page).hidden = !current;
        button.setAttribute("aria-pressed", current);
        if (current) byId("title").textContent = page === "manual" ? "Manual watering" : button.textContent;
    }
    render();
}

for (const button of document.querySelectorAll("[data-page]")) {
    button.onclick = () => {
        if (!byId(button.dataset.page).hidden || !discard()) return;
        if (dirty) loadSetup(setup);
        changePage(button.dataset.page);
    };
}
window.addEventListener("beforeunload", event => {
    if (dirty) {
        event.preventDefault();
        event.returnValue = true;
    }
});

function sum(times) {
    const active = times.filter((t, i) => t > 0 && setup.ZoneList[i].IsEnabled);
    const seconds = active.reduce((a, t) => a + t * 60, 0) + Math.max(0, active.length - 1) * 5;
    const hours = Math.floor(seconds / 3600);
    return (hours ? hours + "h " : "") + Math.floor(seconds / 60) % 60 + "m" +
        (seconds % 60 ? " " + seconds % 60 + "s" : "");
}

function values() {
    return [...byId("times").querySelectorAll("input")].map(input => input.valueAsNumber);
}

function updateTotal() {
    byId("days").hidden = byId("repeat").value !== "3";
    byId("total").textContent = sum(values());
}

function edit(program) {
    editing = program?.Id ?? null;
    dirty = false;
    byId("editorTitle").textContent = program ? "Edit program" : "New program";
    byId("delete").hidden = !program;
    byId("name").value = program?.Name || "";
    byId("time").value = program ? startTime(program) : "06:00";
    byId("enabled").checked = program?.IsEnabled ?? false;
    byId("repeat").value = program?.ProgramRunSpec ?? 2;
    byId("days").replaceChildren();
    weekdays.forEach((name, day) => {
        const label = text("label", name);
        const choice = field("checkbox", day);
        choice.checked = program?.ProgramRunDays.includes(day) ?? false;
        label.prepend(choice);
        byId("days").append(label);
    });
    byId("times").replaceChildren();
    setup.ZoneList.forEach((zone, i) => {
        const row = text("label", zone.Id + " · " + zone.Name + (zone.IsEnabled ? "" : " (disabled)"));
        const minutes = field("number", program?.ZoneTimes[i] ?? 0);
        Object.assign(minutes, { min: 0, max: 60, required: true, inputMode: "numeric", disabled: !zone.IsEnabled });
        row.append(minutes);
        byId("times").append(row);
    });
    updateTotal();
}

function loadSetup(data) {
    setup = data;
    if (!data.ZoneList[selected - 1].IsEnabled) selected = data.ZoneList.find(z => z.IsEnabled)?.Id ?? 1;
    byId("list").replaceChildren();
    if (!data.Programs.length) byId("list").append(text("p", "No saved programs yet."));
    for (const p of data.Programs) {
        const row = document.createElement("article");
        const repeat = intervals[p.ProgramRunSpec] ?? p.ProgramRunDays.map(i => weekdays[i]).join(", ");
        const enabled = p.IsEnabled ? "Included" : "Excluded";
        const editButton = text("button", "Edit");
        editButton.onclick = () => {
            if (!discard()) return;
            edit(p);
            byId("name").focus();
        };
        const run = text("button", "Run once");
        run.className = "once";
        run.onclick = () => {
            if (dirty) return notice("Save your changes before starting a program.");
            if (confirm("Start " + p.Name + " now? Total time " + sum(p.ZoneTimes) + ".")) {
                command("/program/start/" + p.Id, true);
            }
        };
        row.append(text("strong", p.Name), text("p", startTime(p) + " · " + repeat),
            text("p", sum(p.ZoneTimes) + " · " + enabled), editButton, run);
        byId("list").append(row);
    }
    byId("names").replaceChildren();
    for (const z of data.ZoneList) {
        const row = document.createElement("div");
        const name = field("text", z.Name);
        Object.assign(name, { required: true, maxLength: 60 });
        name.setAttribute("aria-label", "Zone " + z.Id + " name");
        const check = field("checkbox", z.Id);
        check.checked = z.IsEnabled;
        check.setAttribute("aria-label", "Enable zone " + z.Id);
        row.append(text("span", z.Id), name, check);
        byId("names").append(row);
    }
    edit(data.Programs.find(p => p.Id === editing) ?? data.Programs[0]);
}

function renderPrograms() {
    const running = !!status?.ProgramId;
    const occupied = running || !!status?.RunningZone;
    byId("run").hidden = !running;
    byId("runName").textContent = status?.ProgramName || "";
    byId("pauseLabel").hidden = byId("pause").hidden = byId("next").hidden = !status?.RunningZone;
    byId("resume").hidden = !status?.IsPaused;
    const held = !!status?.AutomaticPausedUntil;
    byId("pauseBanner").hidden = !held;
    byId("pauseBanner").textContent = held
        ? "Automatic watering paused until " + status.AutomaticResumeLocal + " (" + status.TimeZone + ")." : "";
    byId("autoState").textContent = status?.ScheduleFault ? "Scheduling suspended · check service log"
        : !status ? "Schedule status unknown" : held ? "Automatic watering paused"
        : status.AutomaticEnabled ? "Automatic watering on" : "Automatic watering off";
    byId("clock").textContent = status ? status.LocalTime + " · " + status.TimeZone +
        (status.ClockReady ? "" : " · Waiting for clock sync") : "";
    byId("automatic").textContent = status?.AutomaticEnabled ? "Disable automatic watering" : "Enable automatic watering";
    const blocked = !status?.Unlocked || !setup || busy || occupied || status.Fault;
    const holdBlocked = !status?.Unlocked || !setup || busy || !status.AutomaticEnabled || status.Fault;
    byId("hold").disabled = byId("holdDays").disabled = holdBlocked || !status?.ClockReady;
    byId("endHold").hidden = !held;
    byId("endHold").disabled = holdBlocked;
    byId("hold").textContent = held ? "Update pause" : "Pause";
    byId("pauseHelp").textContent = !status?.AutomaticEnabled ? "Enable automatic watering to use a timed pause."
        : "Count from today. One day resumes at midnight tonight. " +
          (occupied ? "The current run will continue." : "Manual watering and Run once stay available.");
    for (const id of ["next", "resume", "pause"]) byId(id).disabled = !status?.Unlocked || busy;
    byId("automatic").disabled = blocked || (!status.AutomaticEnabled && !setup.Programs.some(p => p.IsEnabled));
    // Scope the editing lock to these forms. Unlock has its own submit state.
    for (const button of document.querySelectorAll("#editor button, #zoneForm button, .once, #restore, #add")) {
        button.disabled = blocked;
    }
}

byId("editor").oninput = () => { dirty = true; updateTotal(); };
byId("zoneForm").oninput = () => { dirty = true; };
byId("zoneForm").onsubmit = event => {
    event.preventDefault();
    const zones = [...byId("names").children].map((row, i) => ({
        Id: i + 1, Name: row.children[1].value.trim(), IsEnabled: row.children[2].checked
    }));
    command("/set/zonelist", true, zones);
};
byId("add").onclick = () => {
    if (!discard()) return;
    edit();
    byId("name").focus();
};
byId("editor").onsubmit = event => {
    event.preventDefault();
    const [hour, minute] = byId("time").value.split(":").map(Number);
    const id = editing ?? Math.max(0, ...setup.Programs.map(p => p.Id)) + 1;
    const p = {
        Id: id, Name: byId("name").value.trim(), IsEnabled: byId("enabled").checked,
        ProgramRunSpec: Number(byId("repeat").value), StartHour: hour, StartMinute: minute,
        ProgramRunDays: [...byId("days").querySelectorAll(":checked")].map(c => Number(c.value)),
        ZoneTimes: values()
    };
    if (p.ProgramRunSpec === 3 && !p.ProgramRunDays.length) return notice("Choose at least one weekday.");
    if (p.IsEnabled && !p.ZoneTimes.some((t,i) => t && setup.ZoneList[i].IsEnabled)) {
        return notice("Set minutes for at least one enabled zone.");
    }
    if (setup.AutomaticEnabled && p.IsEnabled && !confirm("Save this program for automatic watering?")) return;
    const programs = editing ? setup.Programs.map(old => old.Id === id ? p : old) : [...setup.Programs, p];
    command("/set/programdata", true, { Programs: programs });
};
byId("delete").onclick = () => {
    if (confirm("Delete this saved program?")) {
        command("/set/programdata", true, { Programs: setup.Programs.filter(p => p.Id !== editing) });
    }
};
byId("automatic").onclick = () => {
    if (dirty) return notice("Save or discard your edits first.");
    if (!setup.AutomaticEnabled && !confirm("Enable automatic watering for all included programs using the controller clock?")) return;
    command("/set/automatic", true, !setup.AutomaticEnabled);
};
byId("schedulePause").onsubmit = event => {
    event.preventDefault();
    if (dirty) return notice("Save or discard your edits first.");
    command("/set/schedulepause", true, byId("holdDays").valueAsNumber);
};
byId("endHold").onclick = () => {
    if (dirty) return notice("Save or discard your edits first.");
    command("/set/schedulepause", true, 0);
};
byId("restore").onclick = async () => {
    const file = byId("file").files[0];
    if (!file) return notice("Choose a backup file first.");
    try {
        const data = JSON.parse(await file.text());
        if (confirm("Replace all saved settings with this backup and disable automatic watering?")) {
            command("/set/import", true, data);
        }
    } catch { notice("Cannot read the backup. Select a valid JSON file."); }
};
byId("pause").onclick = () => {
    if (byId("pauseFor").reportValidity()) command("/program/pause/" + byId("pauseFor").valueAsNumber, true);
};
byId("resume").onclick = () => command("/program/unpause", true);
byId("next").onclick = () => command("/program/runNextZone", true);
byId("end").onclick = () => command("/program/stop", false);
refresh();
