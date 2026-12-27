"use strict";

const secure = location.protocol === "https:";
const nameHints = ["iPhone", "iPad", "Android", "Windows", "Macintosh", "Linux"];
byId("deviceName").value = (nameHints.find(name => navigator.userAgent.includes(name)) || "My") + " browser";
byId("httpsLink").href = "https://" + location.hostname + ":8443/";

function renderAccess() {
    const locked = status?.LoginRequired && !status.Unlocked;
    const signedIn = status?.LoginRequired && status.Unlocked;
    byId("secureLink").hidden = !locked || secure;
    byId("access").hidden = !locked || !secure;
    byId("deviceTab").hidden = byId("logout").hidden = !signedIn;
    if (!signedIn) {
        byId("deviceList").replaceChildren();
        if (!byId("devices").hidden) changePage("manual");
    }
}

async function auth(path, data, key) {
    const headers = { "X-Sprinkler-Request": "1" };
    if (key) headers.Authorization = "Bearer " + key;
    if (data) headers["Content-Type"] = "application/json";
    const response = await fetch("/auth/" + path, {
        method: path === "devices" ? "GET" : "POST", headers,
        body: JSON.stringify(data), signal: AbortSignal.timeout(8000), redirect: "error"
    });
    if (response.status === 429) throw new Error("Too many attempts. Try again in one minute.");
    if (response.status === 401) throw new Error(key
        ? "The controller rejected the key. It is case-sensitive. Copy the current SprinklerKey from the Pi."
        : "Session ended. Unlock again.");
    if (!response.ok) throw new Error("Unable to update access. Check the controller.");
    return response;
}

function controlKey() {
    // Accept the value alone or a complete line copied from controller.env.
    return byId("key").value.trim().replace(/^SprinklerKey\s*=\s*/, "").trim();
}

function showKey(visible) {
    byId("key").type = visible ? "text" : "password";
    byId("showKey").textContent = visible ? "Hide" : "Show";
}

byId("showKey").onclick = () => showKey(byId("key").type === "password");
byId("key").oninput = () => {
    byId("keyError").hidden = true;
    const length = controlKey().length;
    byId("keyLength").textContent = length ? length + " characters" : "";
};

byId("unlock").onsubmit = async event => {
    event.preventDefault();
    const name = byId("deviceName").value.trim();
    if (!name) return notice("Choose a device name.");
    const key = controlKey();
    if (!secure) return;
    showKey(false);
    byId("keyError").hidden = true;
    byId("unlockButton").disabled = true;
    try {
        if (key.length < 16) throw new Error("The key is too short. Copy the entire value from the Pi.");
        await auth("unlock", { Name: name, Remember: byId("remember").checked }, key);
        byId("key").value = "";
        byId("keyLength").textContent = "";
        notice("");
        if (!busy) await refresh();
        if (status && !status.Unlocked) notice("Allow cookies for the controller and try again.");
    } catch (error) {
        byId("keyError").textContent = error.message;
        byId("keyError").hidden = false;
        byId("key").select();
    } finally {
        byId("unlockButton").disabled = false;
    }
};

async function removeDevice(device) {
    if (device && !confirm("Revoke access for " + device.Name + "?")) return;
    try {
        await auth(device ? "revoke/" + device.Id : "logout");
        if (!busy) await refresh();
        if (device && !device.Current) await listDevices();
        notice(device ? "Access revoked." : "Logged out.", true);
    } catch (error) {
        notice(error.message);
    }
}

async function listDevices() {
    const list = byId("deviceList");
    list.replaceChildren();
    try {
        const devices = await (await auth("devices")).json();
        if (!status?.Unlocked) return;
        for (const device of devices) {
            const row = document.createElement("article");
            const details = document.createElement("div");
            const label = device.Name + (device.Current ? " (this browser)" : "");
            const expiry = device.Remember ? "Remembered until " : "Temporary session until ";
            details.append(text("strong", label), text("p", "Last used " + new Date(device.LastUsed).toLocaleString()),
                text("p", expiry + new Date(device.Expires).toLocaleString()));
            const button = text("button", device.Current ? "Log out" : "Revoke");
            button.onclick = () => removeDevice(device.Current ? null : device);
            row.append(details, button);
            list.append(row);
        }
    } catch (error) {
        notice(error.message);
    }
}

byId("reloadDevices").onclick = listDevices;
byId("logout").onclick = () => removeDevice(null);
