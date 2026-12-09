"use strict";
const p = new URLSearchParams(location.search);
const url = p.get("url") || "";
document.getElementById("reason").textContent = p.get("reason") || "This page is blocked.";
document.getElementById("url").textContent = url;
// Blocked by the YouTube or YouTube Music switch while the other one is on: a link to that one.
const GO = { music: ["https://music.youtube.com/", "Go to YouTube Music"], youtube: ["https://www.youtube.com/", "Go to YouTube"] }[p.get("go")];
if (GO) {
  const a = document.getElementById("go-link");
  a.href = GO[0];
  a.textContent = GO[1];
  document.getElementById("go").hidden = false;
}

const ask = (msg) => (typeof browser !== "undefined" ? browser.runtime.sendMessage(msg) : Promise.reject(new Error("no extension")));

// Refreshing this page tries the page again: once a parent allowed it, it opens.
const nav = performance.getEntriesByType("navigation")[0];
if (nav && nav.type === "reload" && /^https?:/i.test(url)) {
  ask({ type: "check", url }).then((d) => {
    if (d && !d.block) location.replace(url);
    else document.getElementById("still").hidden = false;
  }).catch(() => {});
}

// For a blocked website (not a frame inside a page): its categories, as the family's server knows them, so a parent can
// see which category to allow. Asked a moment after the page shows, and again for a few minutes while the server is
// looking it up.
let host = "";
try { host = new URL(url).hostname; } catch (_) { /* not a web address */ }
const cats = document.getElementById("cats");
const RETRIES = [5000, 15000, 30000, 60000, 120000];
function el(tag, cls, text) { const n = document.createElement(tag); if (cls) n.className = cls; if (text !== undefined) n.textContent = text; return n; }
function show(info, retry) {
  if (!info || info.state === "off") { cats.hidden = true; return; }
  cats.replaceChildren();
  if (info.state === "looking") {
    cats.append(el("p", "small", retry < RETRIES.length ? "Looking up what kind of website this is…" : "KidsCtrl doesn't know what kind of website this is yet."));
  } else if (info.state === "none" || !info.categories.length) {
    cats.append(el("p", "", info.host + " has no category."));
    if (info.notAllowed) cats.append(el("p", "small", "Websites without a category are blocked."));
  } else {
    cats.append(el("p", "", "Categories for " + info.host + ":"));
    const list = el("ul", "chips");
    for (const c of info.categories) {
      const chip = el("li", "chip" + (c.blocked || c.alwaysBlocked ? " blocked" : ""));
      chip.append(el("span", "name", c.name));
      if (c.parent && c.parent !== c.name) chip.append(el("span", "parent", c.parent));
      if (c.alwaysBlocked) chip.append(el("span", "mark", "always blocked"));
      else if (c.blocked) chip.append(el("span", "mark", "blocked"));
      list.append(chip);
    }
    cats.append(list);
    if (info.notAllowed) cats.append(el("p", "small", "These categories aren't allowed."));
    cats.append(el("p", "small", "A parent can allow it on this PC's Websites tab in KidsCtrl."));
  }
  cats.hidden = false;
}
function lookUp(retry) {
  ask({ type: "siteInfo", host }).then((info) => {
    show(info, retry);
    if (info && info.state === "looking" && retry < RETRIES.length) setTimeout(() => lookUp(retry + 1), RETRIES[retry]);
  }).catch(() => {});
}
if (host && p.get("site") === "1" && window.top === window) setTimeout(() => lookUp(0), 800);

// A time limit (the site's category has no time left today): "Ask for more time", and "Add time with password" for a
// parent at the PC. Once there is time again (an answer, or the password), the page opens by itself.
const limitId = p.get("limit");
if (limitId) {
  document.title = "Time's up";
  document.querySelector("h1").textContent = "Time's up for today";
  document.getElementById("mistake").hidden = true;
  const box = document.getElementById("limit");
  const state = document.getElementById("limit-state");
  const askBtn = document.getElementById("ask-time");
  const showPw = document.getElementById("show-pw");
  const form = document.getElementById("pw");
  const pwIn = document.getElementById("pw-in");
  box.hidden = false;
  const waiting = (a) => a === "sending" || a === "waiting";
  async function refresh() {
    const info = await ask({ type: "limitInfo", id: limitId }).catch(() => null);
    if (!info) return;
    if (!info.reached && /^https?:/i.test(url)) { location.replace(url); return; }
    askBtn.hidden = waiting(info.ask);
    state.textContent = waiting(info.ask) ? "Waiting for your parents…"
      : info.ask === "denied" ? "Your parents said no." + (info.askMessage ? " " + info.askMessage : "")
      : info.ask === "failed" ? "Error, couldn't send the request: " + (info.askMessage || "try again later.")
      : !info.connected ? "KidsCtrl isn't running right now, so your parents can't be asked from here." : "";
    showPw.hidden = !info.passwordSet || !form.hidden;
  }
  askBtn.addEventListener("click", async () => {
    askBtn.disabled = true;
    const r = await ask({ type: "askTime", id: limitId }).catch(() => ({ ok: false, message: "Error, try again." }));
    askBtn.disabled = false;
    if (r.ok) { askBtn.hidden = true; state.textContent = "Waiting for your parents…"; }
    else state.textContent = r.message;
  });
  showPw.addEventListener("click", (e) => { e.preventDefault(); form.hidden = false; showPw.hidden = true; pwIn.focus(); });
  form.addEventListener("submit", async (e) => {
    e.preventDefault();
    const button = form.querySelector("button");
    button.disabled = true;
    state.textContent = "Checking…";
    const r = await ask({ type: "addTime", id: limitId, minutes: Number(document.getElementById("pw-min").value), password: pwIn.value })
      .catch(() => ({ ok: false, message: "Error, try again." }));
    button.disabled = false;
    pwIn.value = "";
    state.textContent = r.message;
    if (r.ok) form.hidden = true;
  });
  // New settings from KidsCtrl (an answer, or time added): look again.
  if (typeof browser !== "undefined") browser.runtime.onMessage.addListener((m) => { if (m && m.type === "approvalsChanged") refresh(); });
  refresh();
}
