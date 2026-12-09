"use strict";
const ta = document.getElementById("cfg");
const status = document.getElementById("status");

async function init() {
  const { config, source } = await browser.runtime.sendMessage({ type: "getConfig" });
  ta.value = JSON.stringify(config, null, 2);
  const managed = source === "policy" || source === "agent";
  document.getElementById("source").textContent = managed
    ? "Settings are managed by policy (set by the KidsCtrl Windows client)."
    : source === "agent" ? "Settings come live from KidsCtrl on this PC (the parent page)."
    : `Settings source: ${source}.`;
  ta.readOnly = managed;
  document.getElementById("save").disabled = managed;
}

document.getElementById("save").addEventListener("click", async () => {
  let parsed;
  try { parsed = JSON.parse(ta.value); } catch (e) { status.textContent = "Invalid JSON: " + e.message; return; }
  await browser.storage.local.set({ config: KC.normalizeConfig(parsed) });
  const r = await browser.runtime.sendMessage({ type: "reload" });
  status.textContent = "Saved (source: " + r.source + "). Reload YouTube tabs.";
});

init();
