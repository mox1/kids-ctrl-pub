"use strict";
// KidsCtrl parent page. Plain JS, no framework.
// - Server data only reaches the DOM through textContent (never innerHTML), so a program name or a child's note
//   can't inject markup.
// - No inline styles: the page's Content-Security-Policy (style-src 'self') blocks style attributes, so every look
//   lives in style.css. el() refuses "style" and "html" props to keep it that way.
// - Non-GET requests carry the X-KidsCtrl header (see CsrfFilter on the server).
// - One view at a time. beginView() switches views and owns the view's refresh timer, so timers never pile up and a
//   late answer for an old view can't draw over the current one. Refreshes pause while a dialog is open.
// - Every view has an address (#/pc/<id>/rules, #/house/websites, ...): opening one adds it to the browser's history,
//   so Back and Forward work, and a link or a reload opens the same view. See route().

const API = "/api/v1/admin/";

async function api(method, path, body) {
  const opts = { method, headers: { "X-KidsCtrl": "1" } };
  if (body !== undefined) { opts.headers["Content-Type"] = "application/json"; opts.body = JSON.stringify(body); }
  const resp = await fetch(API + path, opts);
  if (resp.status === 401 && path !== "session" && path !== "login") {
    if (state.view !== "login") renderLogin();
    throw new Error("Signed out");
  }
  const text = await resp.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { data = null; }
  // HTTP/2 has no status text, and a body the server couldn't read gets an empty 400: never show an empty message.
  if (!resp.ok) throw Object.assign(new Error((data && (data.detail || data.title)) || resp.statusText || `Error ${resp.status}, try again.`), { status: resp.status, data });
  return data;
}
const GET = (p) => api("GET", p);

// ---- tiny DOM helpers -------------------------------------------------------
function el(tag, props, ...children) {
  const n = document.createElement(tag);
  if (props) for (const [k, v] of Object.entries(props)) {
    if (k === "style" || k === "html") throw new Error(`el(): "${k}" is not allowed; use a CSS class`);
    if (k === "class") n.className = v;
    else if (k === "text") n.textContent = v;
    else if (k.startsWith("on") && typeof v === "function") n.addEventListener(k.slice(2), v);
    else if (v !== null && v !== undefined && v !== false) n.setAttribute(k, v === true ? "" : v);
  }
  for (const c of children.flat()) if (c !== null && c !== undefined && c !== false) n.append(c.nodeType ? c : document.createTextNode(String(c)));
  return n;
}
const $ = (id) => document.getElementById(id);
function clear(node) { while (node.firstChild) node.removeChild(node.firstChild); }
function show(node) { const app = $("app"); clear(app); app.append(node); }

let toastTimer;
function toast(msg) {
  const t = $("toast"); t.textContent = msg; t.classList.add("show");
  clearTimeout(toastTimer); toastTimer = setTimeout(() => t.classList.remove("show"), 2600);
}

function when(ts) {
  if (!ts) return "never";
  const d = new Date(ts), diff = (Date.now() - d) / 1000;
  if (diff < 60) return "just now";
  if (diff < 3600) return Math.floor(diff / 60) + " min ago";
  if (diff < 86400) return Math.floor(diff / 3600) + " h ago";
  return d.toLocaleDateString();
}

// "default: block" is the matcher's name for "no rule decided": say what that means.
const ruleLabel = (text) => text === "default: block" ? "no rule allows it (new programs are blocked)"
  : text === "default: allow" ? "no rule for it (new programs are allowed)"
  : text.startsWith("built-in utility: ") ? text.slice(18) + " is blocked under PC settings › Built-in utilities"
  : text.startsWith("built-in: ") ? "part of " + text.slice(10) + " (always allowed by KidsCtrl)"
  : text === "installed by Windows" ? "a Store app that comes with Windows, allowed until you block it" : text;
const plural = (n, word) => n + " " + word + (n === 1 ? "" : "s");

// A full scan on a PC, from the status its agent last sent (only current while it is connected). A scan can take
// minutes: it runs at background priority so the child's PC stays responsive, and waits while the PC is busy.
function scanState(s) {
  const st = s.status || {};
  if (s.online && st.scanning) { delete state.rescanAsked[s.id]; return { scanning: true, started: st.scanStarted, found: st.scanChecked }; }
  const asked = state.rescanAsked[s.id];
  // A quick scan can start and finish between two refreshes: a newer "last scan" answers the request too.
  if (asked && (s.lastScan || "") !== (asked.lastScan || "")) delete state.rescanAsked[s.id];
  else if (s.online && asked && Date.now() - asked.at < 30000) return { requested: true };
  return null;
}
function scanText(scan) {
  if (scan.requested) return "Waiting for the PC to start the scan…";
  return "Scanning programs" + (scan.found ? ": " + plural(scan.found, "program") + " found so far" : "…")
    + (scan.started ? " · started " + when(scan.started) : "");
}
const spinner = () => el("span", { class: "spinner", "aria-hidden": "true" });
// Shown at once by a view that isn't on screen yet, so a slow tab (Programs) never looks stuck. A refresh of the view on
// screen keeps the old one until the new one is ready instead (no flash, same scroll position).
const loadingCard = () => el("div", { class: "card muted loading", role: "status" }, spinner(), " Loading, please wait…");
const lines = (textarea) => textarea.value.split("\n").map((x) => x.trim()).filter(Boolean);

// ---- app state and views ------------------------------------------------------
const state = {
  view: null,           // the current view's name
  gen: 0,               // bumped on every view change; stale async work checks it before drawing
  viewTimer: null,      // the current view's refresh timer
  notifTimer: null,     // the bell's poll (notifications/summary), on every view once signed in
  notif: null,          // { unread, open, seen: Map id -> updated } from the last poll; null before the first one
  sw: null,             // the service worker registration, when this browser allows one (needs a trusted certificate)
  swError: null,        // why there is none
  pushOn: true,         // this parent wants browser notifications (Settings › Notifications)
  pushHere: false,      // this browser has a push subscription (then the service worker shows notifications, not the page)
  programFilter: null,  // the Programs tab's filter text ({ id, q }), kept while that PC's tab redraws
  programOpen: null,    // the Programs tab's open apps ({ id, keys }), kept while that PC's tab redraws
  programSort: { key: "name", desc: false }, // the Programs list's order (Name, Last run, Used, Allowed or blocked)
  rescanAsked: {},      // PC id -> { at, lastScan } when the parent clicked Rescan now, until the scan shows up
  statusTimer: null,    // the status bar's poll, on every view once signed in
  clockTimer: null,     // the status bar's clock, ticking every second
  serverStatus: null,   // the last answer of GET status: the family's time zone, PCs online, problems
  clockOffset: 0,       // server time minus this browser's time, in ms
  tzFixAsked: {},       // PC id -> when the parent pressed "Fix time zone!", until the PC reports the new zone
  sync: false,          // this family keeps one set of rules, websites and downtime for all its PCs (under House rules)
  email: "",            // the parent who is signed in
  viewMode: "advanced", // the signed-in parent's view of the page: "simple" or "advanced" (saved with the account)
  address: null,        // the current view's address ("" = All PCs), null before the first view
  report: { deviceId: null, userSid: null, period: "day", end: null }, // the screen-time report being looked at
  simpleKid: null,      // the Simple view's Activity: the child looked at (device id + account SID)
  simplePeriod: "day",  // ... and today ("day") or this week ("week")
  // The web activity being looked at ("" = every child), its sort (a SITE_SORTS key; desc undefined = that column's usual
  // order) and the kind of website picked.
  web: { key: null, sort: "usage", desc: undefined, kind: null }, // the Screen time tab's websites: sort, and the kind picked (key: whose)
};

// Where the Programs, Rules, Websites and Downtime settings are kept: on one PC, or (synced settings) once for all PCs,
// under House rules. `base` is the API path, `key` names it in the page's own state, `back(tab)` redraws its page.
const pcScope = (id) => ({ id, shared: false, base: "devices/" + id, key: id, back: (tab) => renderDevice(id, tab) });
const sharedScope = () => ({ id: null, shared: true, base: "shared", key: "shared", back: (tab) => renderHouse(tab) });
// "on this PC" where a rule or setting covers one PC, "on your PCs" where it covers them all.
const onPcs = () => state.sync ? "on your PCs" : "on this PC";

// Starts a new view: stops the old view's timer and closes its dialogs. `address` is the view's own (see route()); the
// sign-in pages and the welcome wizard have none and leave the address bar alone.
function beginView(name, address) {
  if (state.viewTimer) { clearInterval(state.viewTimer); state.viewTimer = null; }
  closeAllModals();
  closeBellPanel();
  state.view = name;
  if (address !== undefined) setAddress(address);
  drawNav();
  queueOnb();
  const gen = ++state.gen;
  return {
    alive: () => gen === state.gen,
    // Refreshes every `ms` while this view is current, no dialog is open and the tab is visible.
    every(ms, fn) {
      state.viewTimer = setInterval(async () => {
        if (gen !== state.gen || modalStack.length > 0 || document.hidden) return;
        try { await fn(); } catch { /* the next refresh tries again */ }
      }, ms);
    },
  };
}

// ---- dialogs ----------------------------------------------------------------
const modalStack = [];
document.addEventListener("keydown", (e) => { if (e.key === "Escape" && modalStack.length) modalStack[modalStack.length - 1](); });

// Shows a dialog over the page and returns the function that closes it.
function modal(title, ...content) {
  const box = el("div", { class: "modal", role: "dialog", "aria-modal": "true" }, el("h3", { text: title }), ...content);
  const back = el("div", { class: "modal-back" }, box);
  const close = () => {
    const i = modalStack.indexOf(close);
    if (i < 0) return;
    modalStack.splice(i, 1);
    back.remove();
  };
  back.addEventListener("click", (e) => { if (e.target === back) close(); });
  modalStack.push(close);
  document.body.append(back);
  const focus = box.querySelector("input, textarea, select");
  if (focus) focus.focus();
  close.box = box;
  return close;
}

function closeAllModals() { while (modalStack.length) modalStack[modalStack.length - 1](); }

function confirmDialog(title, text, okLabel, onOk, { danger = false } = {}) {
  const close = modal(title,
    el("p", { text }),
    el("div", { class: "row mt" },
      el("button", { class: danger ? "danger" : "primary", onclick: async () => { close(); await onOk(); } }, okLabel),
      el("button", { onclick: () => close() }, "Cancel")));
}

// ---- help -----------------------------------------------------------------------
// The "?" button next to a setting opens a short help text in a dialog. The texts are in help.js (HELP), one topic each.

// The help site (support/ in this repo). Its links open in a new tab.
const SUPPORT = "https://support.kidsctrl.com";
const helpLink = (path, text) => el("a", { href: SUPPORT + path, target: "_blank", rel: "noopener" }, text);

// Text with [words](https://address) links, as text nodes and links (never as HTML).
function linkedText(text) {
  const parts = text.split(/\[([^\]]+)\]\((https:\/\/[^)\s]+)\)/);
  return parts.map((part, i) => i % 3 === 1 ? el("a", { href: parts[i + 1], target: "_blank", rel: "noopener" }, part) : i % 3 === 2 ? null : part)
    .filter((x) => x !== null && x !== "");
}

function helpButton(topic) {
  const help = HELP[topic];
  return el("button", { type: "button", class: "help-btn", "aria-label": "Help: " + help.title, title: help.title, onclick: (e) => {
    e.preventDefault();   // inside a label: the button, not the field
    const close = modal(help.title,
      ...(help.intro || []).map((t) => el("p", {}, ...linkedText(t))),
      help.points ? el("ul", { class: "help-points" }, ...help.points.map((t) => el("li", {}, ...linkedText(t)))) : null,
      help.steps ? el("ol", { class: "steps-list" }, ...help.steps.map((t) => el("li", {}, ...linkedText(t)))) : null,
      ...(help.notes || []).map((t) => el("p", { class: "small muted" }, ...linkedText(t))),
      help.more ? el("p", {}, helpLink(help.more, "Read more on the help site")) : null,
      el("div", { class: "row mt" }, el("button", { class: "primary", onclick: () => close() }, "Close")));
    close.box.classList.add("help");
  } }, "?");
}

// A card's title with its "?" at the right, after any buttons given.
function cardTitle(title, topic, ...buttons) {
  return el("div", { class: "spread card-title" }, el("h3", { text: title }), el("div", { class: "row" }, ...buttons, helpButton(topic)));
}

// The line that says whether a feature that needs an API key works: chip, then text (a status from the server:
// on, off, noKey or refused, with why and when for refused).
function keyLine(status, texts) {
  const chips = { on: ["ok", "on"], off: ["", "turned off"], noKey: ["warn", "no key"], refused: ["block", "key refused"] };
  const [chip, label] = chips[status.state] || ["", status.state];
  const text = status.state === "refused" ? texts.refused.replace("{when}", when(status.at)).replace("{why}", (status.why || "").replace(/\.?$/, ".")) : texts[status.state];
  return el("p", { class: "small key-line" + (status.state === "refused" ? " warn-text" : "") }, el("span", { class: "chip " + chip, text: label }), " ", text);
}

// ---- login --------------------------------------------------------------------
async function renderLogin() {
  const v = beginView("login");
  stopNotificationPoll();
  stopStatusPoll();
  state.notif = null;
  $("topbar").classList.add("hidden");
  $("viewbar").classList.add("hidden");
  let session = {};
  try { session = await GET("session"); } catch { /* the form still works */ }
  if (!v.alive()) return;
  if (session.firstRun) return renderFirstRun(session);
  if (session.firstParentOnCli) {   // no parent but paired PCs: the server refuses the first-run form
    show(el("div", { class: "center" }, el("div", { class: "card login" },
      el("h2", {}, el("img", { class: "title-art", src: "kidsctrl-title.webp", alt: "KidsCtrl" })),
      el("div", { class: "msg-error", text: "Please set the first user on the command line." }))));
    return;
  }
  const user = el("input", { type: "email", placeholder: "you@example.com", autocomplete: "username", autocapitalize: "none", spellcheck: "false" });
  const pw = el("input", { type: "password", placeholder: "Password", autocomplete: "current-password" });
  const code = codeField();
  const msg = el("div", { class: "small msg-error" });
  const btn = el("button", { class: "primary", text: "Sign in" });
  const form = el("form", { class: "card login" },
    el("h2", {}, el("img", { class: "title-art", src: "kidsctrl-title.webp", alt: "KidsCtrl" })),
    el("label", { class: "field" }, el("span", { text: "Email" }), user),
    el("label", { class: "field" }, el("span", { text: "Password" }), pw),
    code.field, msg, btn,
    session.resetByEmail
      ? el("div", { class: "small mt" }, el("a", { href: "#", onclick: (e) => { e.preventDefault(); renderResetRequest(user.value.trim()); } }, "Reset password"))
      : el("div", { class: "small muted mt" }, "Forgot the password? On the server run: kidsctrl-server set-password --email <your email>. ", helpLink("/account/forgot-password", "Help")),
    el("div", { class: "small muted", text: "Server " + (session.serverVersion || "") + (session.selfSigned ? " · its own certificate" : "") }),
  );
  form.addEventListener("submit", async (e) => {
    e.preventDefault(); btn.disabled = true; msg.textContent = "";
    try { await api("POST", "login", { email: user.value.trim(), password: pw.value, code: code.value() }); sessionStorage.removeItem(ONB_MIN); start(); }
    catch (err) { code.failed(err, msg); btn.disabled = false; }
  });
  show(el("div", { class: "center" }, form));
  user.focus();
}

// Two-step sign-in: the server asks for the code (needCode) only after the password or the emailed link was right, so
// the field stays hidden until then. The first ask is not an error: the field's label says what to do.
function codeField() {
  const input = el("input", { type: "text", inputmode: "numeric", autocomplete: "one-time-code", maxlength: "7", spellcheck: "false", placeholder: "123456" });
  const field = el("label", { class: "field hidden" }, el("span", { text: "Code from your authenticator app" }), input);
  return {
    field,
    value: () => input.value.trim() || null,
    failed(err, msg) {
      const first = field.classList.contains("hidden");
      msg.textContent = err.data?.needCode && first && !input.value ? "" : err.message;
      if (err.data?.needCode) { field.classList.remove("hidden"); input.select(); input.focus(); }
    },
  };
}

// A server without any account: whoever opens the page first creates its administrator (the family's choice: no setup
// code). The server refuses as soon as an account exists, so a second visitor just gets the sign-in form.
function renderFirstRun(session) {
  beginView("first-run");
  const email = el("input", { type: "email", autocomplete: "username", autocapitalize: "none", spellcheck: "false", placeholder: "you@example.com" });
  const pw = el("input", { type: "password", autocomplete: "new-password" });
  const pw2 = el("input", { type: "password", autocomplete: "new-password" });
  const msg = el("div", { class: "small msg-error" });
  const btn = el("button", { class: "primary", text: "Create the administrator" });
  const form = el("form", { class: "card onboard" },
    el("img", { class: "title-art", src: "kidsctrl-title.webp", alt: "" }),
    el("h2", { text: "Welcome to KidsCtrl" }),
    el("p", { text: "Create the parent account you'll use to sign in here." }),
    el("label", { class: "field" }, el("span", { text: "Your email (you sign in with it)" }), email),
    el("label", { class: "field" }, el("span", { text: "Password (at least 8 characters)" }), pw),
    el("label", { class: "field" }, el("span", { text: "Password again" }), pw2),
    msg, btn,
    el("div", { class: "small muted mt", text: "Server " + (session.serverVersion || "") + (session.selfSigned ? " · its own certificate" : "") }));
  form.addEventListener("submit", async (e) => {
    e.preventDefault(); msg.textContent = "";
    if (pw.value !== pw2.value) { msg.textContent = "The two passwords don't match."; return; }
    btn.disabled = true;
    try { await api("POST", "setup", { email: email.value.trim(), password: pw.value }); start(); }
    catch (err) {
      msg.textContent = err.message; btn.disabled = false;
      if (err.status === 409) setTimeout(renderLogin, 1500);   // someone was faster: sign in instead
    }
  });
  show(el("div", { class: "center" }, form));
  email.focus();
}

// The sign-in page's Reset password: the server emails a link, if a parent has that email. The answer is the same either way.
function renderResetRequest(typed) {
  beginView("reset");
  const email = el("input", { type: "email", autocomplete: "username", autocapitalize: "none", spellcheck: "false", placeholder: "you@example.com", value: typed || "" });
  const msg = el("div", { class: "small msg-error" });
  const btn = el("button", { class: "primary", text: "Email me a link" });
  const back = el("div", { class: "small mt" }, el("a", { href: "#", onclick: (e) => { e.preventDefault(); renderLogin(); } }, "Back to sign in"));
  const form = el("form", { class: "card login" },
    el("h2", { text: "Reset your password" }),
    el("p", { class: "small muted", text: "Type the email you sign in with. We email you a link to choose a new password." }),
    el("label", { class: "field" }, el("span", { text: "Email" }), email),
    msg, btn, back);
  form.addEventListener("submit", async (e) => {
    e.preventDefault(); msg.textContent = ""; btn.disabled = true;
    try {
      await api("POST", "password-reset", { email: email.value.trim() });
      form.replaceChildren(el("h2", { text: "Check your email" }),
        el("p", { text: "If a parent signs in here with " + email.value.trim() + ", we sent a link to it. The link works for one hour." }),
        el("p", { class: "small muted", text: "No email? Look in your spam folder. You can ask for a new link in 10 minutes." }), back);
    } catch (err) { msg.textContent = err.message; btn.disabled = false; }
  });
  show(el("div", { class: "center" }, form));
  email.focus();
}

// The form that a link in a password reset or invitation email opens (#reset=<token> or #invite=<token>).
function renderNewPassword(kind, token) {
  beginView("reset");
  const pw = el("input", { type: "password", autocomplete: "new-password" });
  const pw2 = el("input", { type: "password", autocomplete: "new-password" });
  const code = codeField();
  const msg = el("div", { class: "small msg-error" });
  const btn = el("button", { class: "primary", text: kind === "invite" ? "Choose password" : "Set new password" });
  const form = el("form", { class: "card login" },
    el("img", { class: "title-art", src: "kidsctrl-title.webp", alt: "KidsCtrl" }),
    el("h2", { text: kind === "invite" ? "Welcome to KidsCtrl" : "Choose a new password" }),
    kind === "invite" ? el("p", { class: "small muted", text: "Choose the password you will sign in with. Your email is your sign-in name." }) : null,
    el("label", { class: "field" }, el("span", { text: "Password (at least 8 characters)" }), pw),
    el("label", { class: "field" }, el("span", { text: "Password again" }), pw2),
    code.field, msg, btn,
    el("div", { class: "small mt" }, el("a", { href: "#", onclick: (e) => { e.preventDefault(); renderLogin(); } }, "Back to sign in")));
  form.addEventListener("submit", async (e) => {
    e.preventDefault(); msg.textContent = "";
    if (pw.value !== pw2.value) { msg.textContent = "The two passwords don't match."; return; }
    btn.disabled = true;
    try { await api("POST", "password-reset/confirm", { token, password: pw.value, code: code.value() }); start(); }
    catch (err) { code.failed(err, msg); btn.disabled = false; }
  });
  show(el("div", { class: "center" }, form));
  pw.focus();
}

// ---- shell ----------------------------------------------------------------------
async function start() {
  $("topbar").classList.remove("hidden");
  startNotificationPoll();
  registerServiceWorker();
  let session = {};
  try { session = await GET("session"); } catch { /* go to the PC list */ }
  state.sync = !!session.synced;
  state.email = session.email || "";
  startStatusPoll();   // after the session: the status bar shows who is signed in
  state.viewMode = session.viewMode === "simple" ? "simple" : "advanced";
  applyView();
  // The view the address names: a link, a reload, or the page the parent was on when the sign-in ran out.
  if (session.onboardingNeeded) renderOnboarding();
  else route();
}

// ---- addresses: Back, Forward and links ---------------------------------------------
// Each view's address:  "" Today (Simple: Home) · #/pcs All PCs · #/pc/<id>[/<tab>] a PC · #/pc/<id>/logs its debugging
// log · #/house[/<tab>] House rules · #/settings · #/activity · #/chats AI chats · #/help · #/notifications[/open|/unread] ·
// #n=<id> one notification (a browser notification's link). Before 0.31.11: #/server[/<tab>] and #/screen-time, still
// opened.
// A view sets its address as it opens (beginView): a new one goes on the browser's history, the same one (a redraw) doesn't.
// Back and Forward, a typed address and a link to one draw the view it names (route()).
let routing = false;   // drawing the view of an address that is already in the address bar (replace it, don't add one)
const sameAddress = (hash) => hash === "#" || hash === "#/" ? "" : hash;

function setAddress(address) {
  state.address = address;
  if (sameAddress(location.hash) === address) return;
  const url = address || location.pathname + location.search;
  if (routing) history.replaceState(null, "", url); else history.pushState(null, "", url);
}

// Draws the view an address names. With push, it becomes a new entry in the history (a click on a link).
function route(hash = location.hash, { push = false } = {}) {
  const linked = /^#n=([\w-]+)$/.exec(hash);
  const [page, a, b] = sameAddress(hash).replace(/^#\//, "").split("/").map((p) => { try { return decodeURIComponent(p); } catch { return p; } });
  routing = !push;
  try {
    if (state.viewMode === "simple") routeSimple(page, a, linked && linked[1]);
    else if (linked) renderNotifications({ highlight: linked[1] });
    // A PC's Web activity tab is part of its Screen time tab now (0.16).
    else if (page === "pc" && a) b === "logs" ? renderDeviceLogs(a) : renderDevice(a, TABS[b] ? b : b === "web" ? "screentime" : "overview");
    else if (page === "house" || (page === "server" && HOUSE_TABS.includes(a))) renderHouse(a);
    else if (page === "settings" || page === "server") renderSettings(a);
    else if (page === "activity" || page === "screen-time") renderScreenTime();
    else if (page === "chats") renderChats();
    else if (page === "help") renderHelp();
    else if (page === "notifications") renderNotifications({ filter: NOTIF_FILTERS.includes(a) ? a : "all" });
    else if (page === "pcs") renderDevices();
    else renderHome();
  } finally { routing = false; }   // each view sets its address before its first await
}

// The Simple view's pages: Home, Activity, House rules, Settings and the notifications. An Advanced address goes to the
// Simple page that covers it (a PC's page to Settings, a shared rules tab to House rules).
const HOUSE_TABS = ["downtime", "limits", "programs", "websites", "rules"];
function routeSimple(page, tab, linked) {
  if (linked) renderNotifications({ highlight: linked });
  else if (page === "notifications") renderNotifications({ filter: NOTIF_FILTERS.includes(tab) ? tab : "all" });
  else if (page === "activity" || page === "screen-time") renderSimpleActivity();
  else if (page === "house") renderSimpleHouse(HOUSE_TABS.includes(tab) ? undefined : tab);
  else if (page === "chats") renderChats();
  else if (page === "help") renderHelp();
  else if (page === "server" && HOUSE_TABS.includes(tab)) renderSimpleHouse();
  else if (page === "settings" || page === "server" || page === "pc") renderSimpleSettings();
  else renderHome();
}

// ---- the Simple view's Home: how things stand, the children's questions, and each child's day -------------------------
// Home (Simple) and Today (Advanced): how things stand, each child's day, and what waits for the parent. Today also lists
// the day's events from every PC, and everything that waits for an answer with all its buttons; Home only the children's
// questions with their one-click answers.
async function renderHome() {
  const advanced = state.viewMode !== "simple";
  const v = beginView(advanced ? "today" : "simple-home", "");
  show(el("p", { class: "muted loading" }, spinner(), " Loading…"));
  const load = async () => {
    const day = today();
    const [devices, notes, people, onb] = await Promise.all([GET("devices"), GET("notifications?limit=40"), GET("usage?today=" + day),
      state.onb && !state.onb.show ? state.onb : GET("onboarding").catch(() => null)]);   // the status lines follow Getting started
    if (onb) setOnb(onb);
    const details = {};
    for (const d of await Promise.all(devices.map((x) => GET("devices/" + x.id).catch(() => null)))) if (d) details[d.summary.id] = d;
    const kids = people.filter((p) => p.isChild && details[p.deviceId]);
    const hours = await Promise.all(kids.map((p) => GET("devices/" + p.deviceId + "/usage?user=" + encodeURIComponent(p.userSid) + "&from=" + day + "&to=" + day)
      .then((r) => r.hours).catch(() => null)));
    const events = advanced ? (await Promise.all(devices.map((d) => GET("devices/" + d.id + "/events?limit=60")
      .then((rows) => rows.map((r) => ({ ...r.event, deviceId: d.id, deviceName: d.name }))).catch(() => [])))).flat() : [];
    return { devices, notes, details, kids, hours, events };
  };
  const draw = ({ devices, notes, details, kids, hours, events }) => {
    if (!devices.length) return show(simpleEmptyHome());
    const asks = notes.filter((n) => n.open && (advanced || n.kind === "request"));
    const status = state.serverStatus;
    const date = status ? familyTime(new Date(Date.now() + state.clockOffset), status.timeZone).date : new Date().toLocaleDateString([], { weekday: "long", month: "long", day: "numeric" });
    const lede = !asks.length ? "Nothing waits for you."
      : advanced ? plural(asks.length, "thing") + (asks.length > 1 ? " wait" : " waits") + " for your answer."
      : plural(asks.length, "question") + (asks.length > 1 ? " wait" : " waits") + " for you.";
    show(el("div", { class: "home " + (advanced ? "today-page" : "simple-home") },
      el("div", { class: "pagehead" }, el("div", {}, el("h2", { text: date }), el("p", { class: "lede", text: lede }))),
      ...simpleStatusLines(devices, details, kids),
      el("div", { class: "today" },
        el("div", { class: "stack" }, ...kids.map((p, i) => simpleKidCard(p, details[p.deviceId], hours[i], { advanced })), advanced ? todayEvents(events) : null),
        el("div", { class: "stack asks-col" },
          el("div", { class: "spread" }, el("h3", { text: advanced ? "Needs your answer" : "Questions" }), asks.length ? el("span", { class: "badge", text: String(asks.length) }) : null),
          ...(asks.length ? asks.map((n) => advanced ? notifCard(n, { onDone: redrawHere }) : simpleQuestion(n))
            : [el("p", { class: "muted", text: advanced ? "Nothing waits for your answer. Your children's questions, new programs and alerts show up here."
              : "No questions right now. When your child asks for more time, a video or a new app, it shows up here." })]),
          el("a", { href: advanced ? "#/notifications" : "#/notifications/questions", class: "small" }, advanced ? "All notifications" : "Earlier questions")))));
  };
  try { const d = await load(); if (v.alive()) draw(d); }
  catch (e) { if (v.alive()) show(el("div", { class: "card muted", text: e.message })); return; }
  v.every(30000, async () => { const d = await load(); if (v.alive()) draw(d); });
}
// Draws the page the parent is on again, after a change made from it.
const redrawHere = () => route(location.hash);

// Today's events from every PC, newest first: what was closed, downtime, time limits, alerts. Each PC's Event log has all.
const TODAY_EVENTS = ["block", "wouldBlock", "tamper", "killFailed", "downtime", "limit", "installerDetected", "uninstalled", "trayClosed", "error", "agentStarted", "agentStopped"];
const TODAY_EVENTS_SHOWN = 12;
function todayEvents(events) {
  const midnight = new Date(); midnight.setHours(0, 0, 0, 0);
  const list = events.filter((e) => TODAY_EVENTS.includes(e.type) && new Date(e.time) >= midnight).sort((a, b) => new Date(b.time) - new Date(a.time));
  const kind = (e) => ALERT_TYPES.includes(e.type) || (e.type === "downtime" && e.reason === "screenFailed") ? "bad" : e.type === "block" || e.type === "limit" ? "warn" : e.type === "downtime" ? "night" : "";
  return el("section", { class: "card today-events" },
    el("h3", { text: "Today on the PCs" }),
    list.length ? el("ul", { class: "feed" }, ...list.slice(0, TODAY_EVENTS_SHOWN).map((e) => el("li", {},
      el("span", { class: "when", text: new Date(e.time).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" }) }),
      el("span", { class: "dot " + kind(e), "aria-hidden": "true" }),
      el("span", {}, el("a", { href: pcAddress(e.deviceId, "activity") }, e.deviceName), ": " +
        // Downtime, time limits and KidsCtrl starting or stopping say it in their own message.
        (["downtime", "limit", "agentStarted", "agentStopped"].includes(e.type) && e.message ? e.message : (EVENT_LABELS[e.type] || e.type) + " " + eventWhat(e)) +
        (e.userName ? " · " + e.userName.split("\\").pop() : "")))))
      : el("p", { class: "small muted", text: "Nothing happened on the PCs today yet." }),
    list.length > TODAY_EVENTS_SHOWN ? el("p", { class: "small muted", text: "And " + (list.length - TODAY_EVENTS_SHOWN) + " more in each PC's Event log." }) : null);
}

// "Family room PC and Leo's laptop", "A, B and C".
const andList = (names) => names.length < 2 ? names.join("") : names.slice(0, -1).join(", ") + " and " + names[names.length - 1];

// How things stand, in plain words: a PC that only watches, a PC without a child account, KidsCtrl turned off; or all fine.
function simpleStatusLines(devices, details, kids) {
  const line = (warn, title, text, ...buttons) => el("div", { class: "okline" + (warn ? " warn" : "") },
    el("span", { class: "big", "aria-hidden": "true" }),
    el("div", {}, el("b", { text: title }), text ? el("div", { class: "small", text }) : null, buttons.length ? el("div", { class: "row mt" }, ...buttons) : null));
  const lines = [];
  const watching = devices.filter((d) => d.mode === "audit");
  // While Getting started is before its last House rules step, it turns the rules on with the parent after them.
  const later = onbBeforeRules();
  if (watching.length)
    lines.push(line(true, "KidsCtrl only watches on " + andList(watching.map((d) => d.name)) + ". Nothing is blocked yet.",
      "A new PC starts by only watching, so you can set the House rules first. " + (later ? "Getting started turns the rules on with you after the House rules." : "Turn the rules on when they look right."),
      ...(later ? [] : watching.map((d) => el("button", { class: "small primary", onclick: () => turnRulesOn(d) }, "Turn rules on for " + d.name)))));
  for (const d of devices.filter((x) => details[x.id] && !details[x.id].users.some((u) => u.isChild)))
    lines.push(line(true, "No child account on " + d.name + " yet.", "The rules only apply to child accounts. Choose which account your child uses.",
      el("button", { class: "small primary", onclick: () => childrenDialog(d.id, redrawHere) }, "Choose the child on " + d.name)));
  for (const d of devices.filter((x) => x.off))
    lines.push(line(true, "KidsCtrl is turned off on " + d.name + ".", d.off.until ? "It turns back on " + when(d.off.until) + "." : "It stays off until you turn it on.",
      el("button", { class: "small primary", onclick: () => turnOn(d.id, d.name, redrawHere) }, "Turn it on")));
  if (!lines.length) {
    const off = devices.filter((d) => !d.online);
    lines.push(line(false, kids.length ? "KidsCtrl is working. Rules are on for " + andList([...new Set(kids.map((k) => k.userName))]) + "." : "KidsCtrl is working.",
      off.map((d) => d.name + " is off" + (d.lastSeen ? " since " + when(d.lastSeen) : "") + ".").join(" ")));
  }
  return lines;
}

async function turnRulesOn(d) {
  try { await api("PATCH", "devices/" + d.id, { mode: "enforce" }); toast("Rules are on for " + d.name); }
  catch (e) { toast(e.message); }
  route(location.hash);
}

// A child's question with its one-click answers (the same ones as on a browser notification).
function simpleQuestion(n) {
  return el("article", { class: "slip" },
    el("div", { class: "slip-meta", text: [n.deviceName, when(n.updated)].filter(Boolean).join(" · ") }),
    el("h3", { text: n.title }),
    n.body ? el("p", { class: "small muted", text: n.body }) : null,
    el("div", { class: "row" }, ...n.actions.filter((a) => a.quick).map((a) => el("button", {
      class: "small" + (a.primary ? " primary" : ""),
      onclick: async () => {
        try { const res = await api("POST", "notifications/" + n.id + "/act", { action: a.id, via: "page" }); toast((res && res.message) || "Done"); }
        catch (e) { toast(e.message); }
        pollNotifications(); route(location.hash);
      },
    }, a.label))));
}

// A child's day on Home: time today, the day ribbon (use per hour), when downtime starts, time left per limit. On Today
// (advanced) the PC's name is a link to its page, and See activity opens Activity.
function simpleKidCard(p, dev, hours, { advanced = false, lock = true } = {}) {
  const dt = dev.downtime, st = dt.state || {}, offset = dt.clockOffsetMinutes;
  const day = Math.floor(dt.nowMinuteOfWeek / 1440) % 7, min = dt.nowMinuteOfWeek % 1440;
  const row = dt.schedule.enabled ? weekToSlots(dt.schedule.week)[day] : new Array(DT_SLOTS).fill(true);
  const until = !st.enabled ? "No downtime is set." : st.active ? "Downtime now." + (st.next ? " The PC can be used again " + pcClock(st.next, offset, true) + "." : "")
    : st.next ? "Can use the PC until " + pcClock(st.next, offset) + "." : "No downtime this week.";
  const states = (dev.limits.states || []).filter((s) => (s.userSid || "").toLowerCase() === p.userSid.toLowerCase());
  const limits = states.map((s) => {
    const max = (s.limitMinutes + s.extraMinutes) * 60, noLimit = s.extraMinutes >= 1440, usedUp = !noLimit && (s.reached || s.leftSeconds <= 0);
    const bar = el("span"); bar.style.width = (noLimit || !max ? 0 : Math.min(100, s.usedSeconds / max * 100)) + "%";
    return el("div", { class: "lim" },
      el("span", {}, el("b", { text: s.name }), " ", el("span", { class: "muted", text: noLimit ? "no limit today" : usedUp ? "used up" : dur(s.leftSeconds) + " left" })),
      el("div", { class: "bar-meter" + (usedUp ? " full" : "") }, bar));
  });
  const chip = !dev.summary.online ? el("span", { class: "chip" }, el("span", { class: "dot off", "aria-hidden": "true" }), " PC is off")
    : st.active ? el("span", { class: "chip dt-chip", text: "Downtime now" }) : el("span", { class: "chip ok" }, el("span", { class: "dot on", "aria-hidden": "true" }), " PC is on");
  return el("article", { class: "card kid" },
    el("div", { class: "who" }, el("h3", { text: p.userName }),
      advanced ? el("a", { class: "small", href: pcAddress(dev.summary.id) }, p.deviceName) : el("span", { class: "small muted", text: p.deviceName }), chip,
      el("span", { class: "total" }, dur(p.today), el("small", { text: " today" }))),
    el("div", {}, ribbon(row, hours ? hours.map((x) => Math.round(x / 60)) : null, min, p.userName + " today: " + dur(p.today) + ". " + until),
      el("p", { class: "small muted", text: until })),
    limits.length ? el("div", { class: "limits" }, ...limits) : null,
    el("div", { class: "row" },
      states.length ? el("button", { class: "primary", onclick: () => simpleAddTime(dev, p, states) }, "Add time") : null,
      lock && dt.lockSupported ? el("button", { onclick: () => lockDialog(dev.summary.id, dev.summary.name, dt, redrawHere) }, "Lock…") : null,
      advanced ? el("a", { class: "small", href: "#/activity" }, "See activity") : null));
}

// Add time on Home: which category (the used-up one first), then how much, for today only.
function simpleAddTime(dev, p, states) {
  const pick = el("select", { "aria-label": "Category" }, ...states.map((s) => el("option", { value: s.categoryId, text: s.name })));
  pick.value = (states.find((s) => s.reached) || states[0]).categoryId;
  const msg = el("div", { class: "small msg-error" });
  const close = modal("Add time for " + p.userName,
    el("label", { class: "field" }, el("span", { text: "Category" }), pick),
    el("p", { class: "small muted", text: "For today only. Downtime still starts on time." }),
    extraButtons(async (minutes) => {
      try {
        await api("POST", "devices/" + dev.summary.id + "/limits/extra", { userSid: p.userSid, categoryId: pick.value, minutes });
        close(); toast("Time added"); redrawHere();
      } catch (e) { msg.textContent = e.message; }
    }), msg,
    el("div", { class: "row mt" }, el("button", { onclick: () => close() }, "Cancel")));
}

// Which accounts on a PC are children: the rules apply only to those.
async function childrenDialog(id, onDone = () => {}) {
  let dev;
  try { dev = await GET("devices/" + id); } catch (e) { toast(e.message); return; }
  const rows = dev.users.filter((u) => !u.disabled).map((u) => {
    const box = el("input", { type: "checkbox", class: "sw", "aria-label": u.name + " is a child" });
    box.checked = u.isChild;
    box.addEventListener("change", async () => {
      try { await api("PUT", "devices/" + id + "/users/" + encodeURIComponent(u.sid), { isChild: box.checked }); toast(box.checked ? u.name + " is a child now" : u.name + " is not a child now"); }
      catch (e) { box.checked = !box.checked; toast(e.message); }
    });
    return el("label", { class: "acct" }, el("span", {}, el("b", { text: u.name }), el("br"), el("span", { class: "small muted", text: u.isAdmin ? "administrator" : "standard account" })), box);
  });
  const close = modal("Children on " + dev.summary.name,
    el("p", { class: "small muted", text: "The rules apply to the accounts you switch on. A child who uses an administrator account could stop KidsCtrl, so a standard account protects best." }),
    ...rows,
    el("div", { class: "row mt" }, el("button", { class: "primary", onclick: () => { close(); onDone(); } }, "Done")));
}

// ---- the Simple view's Activity: today or this week, per child: the total, the top apps and websites, YouTube, searches -
async function renderSimpleActivity() {
  const v = beginView("simple-activity", "#/activity");
  show(el("p", { class: "muted loading" }, spinner(), " Loading…"));
  let kids;
  try { kids = (await GET("usage?today=" + today())).filter((p) => p.isChild); }
  catch (e) { if (v.alive()) show(el("div", { class: "card muted", text: e.message })); return; }
  if (!v.alive()) return;
  const head = (...rest) => el("div", { class: "pagehead" }, el("div", {}, el("h2", { text: "Activity" }), ...rest));
  if (!kids.length) return show(el("div", { class: "simple-activity" }, head(el("p", { class: "lede", text: "Activity shows up here after you add your child's PC and choose your child's account." }))));
  const pick = kids.find((k) => k.deviceId + k.userSid === state.simpleKid) || kids[0];
  state.simpleKid = pick.deviceId + pick.userSid;
  const week = state.simplePeriod === "week", to = today(), from = week ? isoDay(new Date(Date.now() - 6 * 86400000)) : to;
  const q = "?user=" + encodeURIComponent(pick.userSid) + "&from=" + from + "&to=" + to;
  let rep, web;
  try { [rep, web] = await Promise.all([GET("devices/" + pick.deviceId + "/usage" + q), GET("devices/" + pick.deviceId + "/web" + q).catch(() => null)]); }
  catch (e) { if (v.alive()) show(el("div", { class: "card muted", text: e.message })); return; }
  if (!v.alive()) return;
  const bars = (title, rows, empty) => {
    const max = Math.max(1, ...rows.map((r) => r.seconds));
    return el("section", { class: "plain" }, el("h3", { text: title }),
      ...(rows.length ? rows.map((r) => { const b = el("span"); b.style.width = (r.seconds / max * 100) + "%";
        return el("div", { class: "sbar" }, el("span", { text: r.name }), el("span", { class: "num", text: dur(r.seconds) }), el("div", { class: "bar-meter" }, b)); })
        : [el("p", { class: "muted small", text: empty })]));
  };
  const apps = rep.programs.filter((x) => x.used > 0).sort((a, b) => b.used - a.used).slice(0, 3).map((x) => ({ name: x.title, seconds: x.used }));
  const sites = ((web && web.sites) || []).filter((x) => x.seconds > 0).sort((a, b) => b.seconds - a.seconds).slice(0, 3).map((x) => ({ name: x.host, seconds: x.seconds }));
  const videos = ((web && web.videos) || []).slice(0, 5), searches = ((web && web.searches) || []).slice(0, 5);
  show(el("div", { class: "simple-activity" },
    head(),
    el("div", { class: "spread" },
      kids.length > 1 ? el("div", { class: "seg", role: "group", "aria-label": "Child" }, ...kids.map((k) => el("button", {
        class: k === pick ? "active" : "", "aria-pressed": String(k === pick), onclick: () => { state.simpleKid = k.deviceId + k.userSid; renderSimpleActivity(); },
      }, k.userName + (kids.filter((x) => x.userName === k.userName).length > 1 ? " on " + k.deviceName : "")))) : el("span"),
      el("div", { class: "seg", role: "group", "aria-label": "Period" }, ...[["day", "Today"], ["week", "This week"]].map(([key, label]) => el("button", {
        class: (week ? "week" : "day") === key ? "active" : "", "aria-pressed": String((week ? "week" : "day") === key), onclick: () => { state.simplePeriod = key; renderSimpleActivity(); },
      }, label)))),
    el("h3", { class: "activity-sum", text: pick.userName + " used the PC for " + dur(rep.screen) + (week ? " this week, about " + dur(rep.screen / 7) + " a day." : " today.") }),
    el("div", { class: "two" }, bars("Most used apps", apps, "No apps used."), bars("Most visited websites", sites, web && web.supported === false ? "This PC's KidsCtrl does not report websites." : "No websites visited.")),
    el("div", { class: "two" },
      el("section", { class: "plain" }, el("h3", { text: "What " + pick.userName + " watched on YouTube" }),
        ...(videos.length ? videos.map((x) => el("div", { class: "sbar" }, el("span", {}, el("a", { href: x.url, target: "_blank", rel: "noopener noreferrer", text: x.title || x.videoId }),
          x.channel ? el("span", { class: "small muted", text: " · " + x.channel }) : null), el("span", { class: "num", text: dur(x.seconds) }))) : [el("p", { class: "muted small", text: "No videos watched." })])),
      el("section", { class: "plain" }, el("h3", { text: "What " + pick.userName + " searched for" }),
        ...(searches.length ? searches.map((x) => el("div", { class: "sbar" }, el("span", {}, el("b", { text: x.query }), el("span", { class: "small muted", text: " · " + x.engine })), el("span", { class: "num small muted", text: when(x.time) }))) : [el("p", { class: "muted small", text: "No searches." })])))));
}

// ---- the Simple view's Settings: every setting the server has, the everyday ones first, the rest under More settings ----
async function renderSimpleSettings() {
  const v = beginView("simple-settings", "#/settings");
  show(el("p", { class: "muted loading" }, spinner(), " Loading…"));
  const server = el("div"), ai = el("div"), log = el("div");
  let devices, fam;
  try { [devices, fam] = await Promise.all([GET("devices"), GET("settings"), serverTab(server, { simple: true }), aiTab(ai, null, v, { simple: true }), logTab(log)]); }
  catch (e) { if (v.alive()) show(el("div", { class: "card muted", text: e.message })); return; }
  if (!v.alive()) return;
  const card = (title) => [...server.children].find((c) => (c.querySelector("h3")?.textContent || "").startsWith(title)) || null;
  show(el("div", { class: "simple-settings" },
    el("div", { class: "pagehead" }, el("h2", { text: "Settings" }),
      el("div", { class: "row" }, el("a", { href: "#/help", class: "small" }, "Help"),
        el("span", { class: "small muted", text: "Signed in as " + state.email }), el("button", { id: "logoutBtn", class: "small", onclick: signOut }, "Sign out"))),
    firefoxCard(devices),
    simplePcsCard(devices),
    card("Notifications"),
    unlockPasswordCard(fam.unlockPasswordSet),
    ai.querySelector("#aiSettings"),
    server.querySelector("#cloudflare"),
    card("Your account"),
    card("Parents"),
    el("details", { class: "card more-settings" }, el("summary", {}, el("strong", { text: "More settings" }),
      el("span", { class: "small muted", text: " · server name, time zone, downloads, server log" })),
      card("This server's name"), card("Family time zone"), card("Your PCs' settings"),
      card("Downloads"), ...log.children, card("About this server"))));
}

// Your PCs on Simple's Settings: each with its children, Turn off KidsCtrl… and Remove…; Add a PC.
function simplePcsCard(devices) {
  return el("div", { class: "card" }, cardTitle("Your PCs", "yourPcs", el("button", { class: "primary small", onclick: () => addPcDialog() }, "Add a PC")),
    devices.length ? null : el("p", { class: "muted", text: "No PCs yet. Add the PC each child uses." }),
    ...devices.map((d) => el("div", { class: "approw" },
      el("span", { class: "dot " + (d.online ? "on" : "off"), "aria-hidden": "true" }),
      el("span", { class: "grow" }, el("b", { text: d.name }), el("br"),
        el("span", { class: "small muted", text: (d.online ? "Online" : "Off" + (d.lastSeen ? " since " + when(d.lastSeen) : "")) + (d.children.length ? " · for " + andList(d.children) : " · no child account yet") })),
      el("button", { class: "small", onclick: () => childrenDialog(d.id, renderSimpleSettings) }, "Children…"),
      d.off ? el("button", { class: "small", onclick: () => turnOn(d.id, d.name, renderSimpleSettings) }, "Turn on")
        : el("button", { class: "small", onclick: () => turnOffDialog(d.id, d.name, renderSimpleSettings) }, "Turn off KidsCtrl…"),
      el("button", { class: "small danger", onclick: () => confirmDialog("Remove " + d.name + "?", "The PC keeps its last rules until it is added again.", "Remove PC",
        async () => { try { await api("DELETE", "devices/" + d.id); toast(d.name + " removed"); } catch (e) { toast(e.message); } renderSimpleSettings(); }, { danger: true }) }, "Remove…"))));
}

// The family's unlock password (typed on a child's PC to end downtime for a while): on Simple's Settings and House rules.
const UNLOCK_PW_TEXT = "You type it on a child's PC to unlock it for a while. The same on all your PCs.";
function unlockPasswordCard(isSet) {
  return el("div", { class: "card" }, cardTitle("Unlock password", "unlockPassword"),
    el("p", { class: "small muted", text: UNLOCK_PW_TEXT }), unlockPasswordButtons(isSet, renderSimpleSettings));
}

function unlockPasswordButtons(isSet, onDone) {
  return el("div", { class: "row" }, el("span", { class: "chip " + (isSet ? "ok" : ""), text: isSet ? "Set" : "Not set" }),
    el("button", { class: "small", onclick: () => unlockPasswordDialog(isSet, onDone) }, isSet ? "Change…" : "Set a password…"),
    isSet ? el("button", { class: "small danger", onclick: () => confirmDialog("Remove the unlock password?", "Nobody can then unlock a PC on the PC itself.", "Remove",
      async () => { try { await api("DELETE", "settings/unlock-password"); toast("Unlock password removed"); } catch (e) { toast(e.message); } onDone(); }, { danger: true }) }, "Remove") : null);
}

// ---- the Simple view's House rules: bedtime, time each day, blocked apps, websites and YouTube, on one page -----------
// With synced settings they are the family's (shared); otherwise the page picks a PC. Each change saves at once.
const DT_GROUPS = [["School days", "Monday to Friday", [0, 1, 2, 3, 4]], ["Weekends", "Saturday and Sunday", [5, 6]]];
const SIMPLE_LIMIT_STEPS = [15, 30, 45, 60, 90, 120, 180, 240, 0];   // 0: no limit
const DEFAULT_WEEK = { mon: ["07:00-20:00"], tue: ["07:00-20:00"], wed: ["07:00-20:00"], thu: ["07:00-20:00"], fri: ["07:00-20:00"], sat: ["08:00-21:00"], sun: ["08:00-21:00"] };

async function simpleHouseSource(pcId) {
  if (state.sync) {
    const [sh, programs] = await Promise.all([GET("shared"), GET("shared/programs")]);
    return { shared: true, name: "all PCs", web: sh.web, youTube: sh.youTube, schedule: sh.downtime.schedule, passwordSet: sh.downtime.passwordSet, limits: sh.limits, programs };
  }
  const devices = await GET("devices");
  if (!devices.length) return { devices };
  const id = devices.some((d) => d.id === pcId) ? pcId : devices[0].id;
  const [dev, programs] = await Promise.all([GET("devices/" + id), GET("devices/" + id + "/programs")]);
  return { shared: false, id, name: dev.summary.name, devices, web: dev.settings.web, youTube: dev.settings.youTube, schedule: dev.downtime.schedule, passwordSet: dev.downtime.passwordSet, limits: dev.limits.settings, programs };
}

async function renderSimpleHouse(pcId) {
  const v = beginView("simple-house", "#/house");
  show(el("p", { class: "muted loading" }, spinner(), " Loading…"));
  let src;
  try { src = await simpleHouseSource(pcId); }
  catch (e) { if (v.alive()) show(el("div", { class: "card muted", text: e.message })); return; }
  if (!v.alive()) return;
  if (src.devices && !src.devices.length) return show(simpleEmptyHome());
  const save = async (patch) => {
    try { await api("PATCH", src.shared ? "shared" : "devices/" + src.id, patch); toast(src.shared ? "Saved for all PCs" : "Saved for " + src.name); }
    catch (e) { toast(e.message); }
    renderSimpleHouse(src.id);
  };
  const section = (id, title, text, ...body) => el("section", { class: "house-part", id }, el("h3", { text: title }), text ? el("p", { class: "small muted", text }) : null, ...body);
  show(el("div", { class: "simple-house" },
    el("div", { class: "pagehead" }, el("div", {}, el("h2", { text: "House rules" }),
      el("p", { class: "lede", text: src.shared ? "The same on every PC." : "For " + src.name + ". Each PC has its own house rules." }))),
    src.shared ? null : el("div", { class: "seg", role: "group", "aria-label": "Which PC" },
      ...src.devices.map((d) => el("button", { class: d.id === src.id ? "active" : "", "aria-pressed": String(d.id === src.id), onclick: () => renderSimpleHouse(d.id) }, d.name))),
    section("h-bed", "When the PCs can be used", "Outside these times the PC locks your child's account. Parents' accounts never lock.", ...simpleBedtime(src.schedule, save, src.shared),
      el("div", { class: "hrow" }, el("div", { class: "row" }, el("b", { text: "Unlock password" }), helpButton("unlockPassword")), unlockPasswordButtons(src.passwordSet, () => renderSimpleHouse(src.id)),
        el("p", { class: "small muted", text: UNLOCK_PW_TEXT }))),
    section("h-time", "Time each day", "When the time is up, the apps close and the websites stop. Your child can ask you for more.", ...simpleLimits(src.limits, save)),
    section("h-apps", "Blocked apps", "New apps stay blocked until you say yes. Your child can ask.", ...simpleBlockedApps(src)),
    section("h-web", "Websites", null, ...simpleWebsites(src.web, save)),
    section("h-yt", "YouTube", null, ...simpleYouTube(src.youTube, save)),
    el("p", { class: "small muted", text: "The detailed settings, like a different time for each day or rules for one program, are in the Advanced view." })));
}

// 30-minute steps of the day, "midnight" at the end; a time off the steps (from the Advanced view) is kept as a choice.
function timeSelect(minute, label) {
  const steps = [...new Set([...Array.from({ length: 49 }, (_, i) => i * 30), minute])].sort((a, b) => a - b);
  const sel = el("select", { "aria-label": label }, ...steps.map((m) => el("option", { value: String(m), text: clockLabel(m) })));
  sel.value = String(minute);
  return sel;
}

function simpleBedtime(sched, save, shared) {
  const slots = weekToSlots(sched.week), enabled = !!sched.enabled;
  const keep = shared ? {} : { timeZone: sched.timeZone, timeZoneIana: sched.timeZoneIana, timeZoneName: sched.timeZoneName };
  const toggle = el("input", { type: "checkbox", class: "sw", "aria-label": "Use downtime" });
  toggle.checked = enabled;
  toggle.addEventListener("change", () => save({ downtime: { ...keep, enabled: toggle.checked, week: Object.keys(sched.week || {}).length ? sched.week : DEFAULT_WEEK } }));
  const rows = DT_GROUPS.map(([name, sub, days]) => {
    const row = slots[days[0]], windows = dayWindows(row);
    const same = days.every((d) => JSON.stringify(slots[d]) === JSON.stringify(row));
    let control;
    if (enabled && same && windows.length === 1) {
      const [a, b] = windows[0], from = timeSelect(a, name + ": from"), to = timeSelect(b, name + ": to");
      const apply = () => {
        const f = Number(from.value), t = Number(to.value);
        if (t <= f) { toast("The end must be after the start."); from.value = String(a); to.value = String(b); return; }
        save({ downtime: { ...keep, enabled: true, week: slotsToWeek(slots.map((r, d) => days.includes(d) ? r.map((_, i) => i * 15 >= f && i * 15 < t) : r)) } });
      };
      from.addEventListener("change", apply); to.addEventListener("change", apply);
      control = el("div", { class: "row nowrap-ok" }, from, el("span", { text: "to" }), to);
    } else control = el("p", { class: "small muted", text: !enabled ? "Can use the PC at any time." : (same ? windowsText(row) : "Different times on each day") + ". Change them in the Advanced view." });
    return el("div", { class: "hrow" }, el("div", {}, el("b", { text: name }), el("div", { class: "small muted", text: sub })), control,
      ribbon(enabled ? row : new Array(DT_SLOTS).fill(true), null, null, name + ": " + (enabled ? windowsText(row) : "can use at any time")));
  });
  return [el("label", { class: "row" }, toggle, el("span", { text: "Use downtime" })), ...rows];
}

function simpleLimits(limits, save) {
  const cats = (limits && limits.categories) || [];
  if (!cats.length) return [el("p", { class: "muted", text: "No daily limits yet. You can add them in the Advanced view." })];
  const minutes = (c, d) => { const m = c.week[DT_DAYS[d]]; return !m || m >= 1440 ? 0 : m; };
  return cats.map((c, i) => {
    const stepper = ([label, , days]) => {
      const cur = days.every((d) => minutes(c, d) === minutes(c, days[0])) ? minutes(c, days[0]) : null;
      if (cur === null) return el("div", {}, el("span", { class: "lbl", text: label }), el("div", { class: "small muted", text: "Different each day" }));
      const set = (step) => {
        const at = SIMPLE_LIMIT_STEPS.indexOf(cur), next = SIMPLE_LIMIT_STEPS[Math.min(SIMPLE_LIMIT_STEPS.length - 1, Math.max(0, (at < 0 ? 3 : at) + step))];
        const week = { ...c.week };
        for (const d of days) { if (next) week[DT_DAYS[d]] = next; else delete week[DT_DAYS[d]]; }
        save({ limits: { categories: cats.map((x, j) => j === i ? { ...x, week } : x) } });
      };
      return el("div", {}, el("span", { class: "lbl", text: label }),
        el("div", { class: "stepper" },
          el("button", { type: "button", "aria-label": c.name + ", " + label + ": less", onclick: () => set(-1) }, "−"),
          el("span", { text: cur ? dur(cur * 60) : "No limit" }),
          el("button", { type: "button", "aria-label": c.name + ", " + label + ": more", onclick: () => set(1) }, "+")));
    };
    const what = [...c.apps.map((a) => a.name || a.key), ...c.sites].join(", ");
    return el("div", { class: "limrow" }, el("div", {}, el("b", { text: c.name }), what ? el("div", { class: "small muted", text: what }) : null),
      stepper(DT_GROUPS[0]), stepper(DT_GROUPS[1]));
  });
}

function simpleBlockedApps(src) {
  const blocked = src.programs.groups.flatMap((g) => g.programs).filter((p) => p.decision.block && !p.removed && p.decision.level !== "utility");
  const fresh = blocked.filter((p) => !p.decision.ruleId), byRule = blocked.filter((p) => p.decision.ruleId);
  const allow = async (p) => {
    const on = src.shared && p.on && p.on[0];
    try {
      await api("POST", "devices/" + (on ? on.deviceId : src.id) + "/programs/allow", { path: on ? on.path : p.path });
      toast("Allowed: " + p.title);
    } catch (e) { toast(e.message); }
    renderSimpleHouse(src.id);
  };
  const row = (p, button) => el("div", { class: "approw" }, el("span", { class: "grow" }, el("b", { text: p.title }), el("br"), el("span", { class: "small muted", text: p.publisher || p.fileName })), button);
  return [
    ...(fresh.length ? fresh.map((p) => row(p, el("button", { class: "small", onclick: () => allow(p) }, "Allow"))) : [el("p", { class: "muted", text: "No new apps wait for you." })]),
    byRule.length ? el("details", { class: "house-more" }, el("summary", { text: "Blocked by a rule (" + byRule.length + ")" }),
      ...byRule.map((p) => row(p, null)), el("p", { class: "small muted", text: "You can change these rules in the Advanced view." })) : null,
    el("p", { class: "small muted", text: "Windows tools that could get around KidsCtrl, like PowerShell, always stay blocked." }),
  ];
}

function simpleWebsites(web, save) {
  const allowList = web.blockedDomains.includes(WEB_ALL);
  const key = allowList ? "allowedDomains" : "blockedDomains", list = web[key].filter((d) => d !== WEB_ALL);
  const put = (sites) => save({ web: { ...web, [key]: sites } });
  const input = el("input", { type: "text", placeholder: "Add a website, for example nasa.gov", "aria-label": "Add a website", autocapitalize: "none", spellcheck: "false" });
  const add = () => { const d = cleanSite(input.value); if (!d) return; if (!list.includes(d)) put(key === "blockedDomains" ? [...web.blockedDomains, d] : [...list, d]); };
  input.addEventListener("keydown", (e) => { if (e.key === "Enter") add(); });
  return [
    el("p", { text: allowList ? "Only the websites you allow open, and the kinds of websites allowed in the Advanced view." : "Every website opens, except the ones you block." }),
    el("h4", { text: allowList ? "Allowed websites" : "Blocked websites" }),
    el("div", { class: "tags" }, ...(list.length ? list.map((d) => el("span", { class: "tag" }, d,
      el("button", { type: "button", "aria-label": "Remove " + d, onclick: () => put(key === "blockedDomains" ? web.blockedDomains.filter((x) => x !== d) : list.filter((x) => x !== d)) }, "×")))
      : [el("span", { class: "muted small", text: "None yet." })])),
    el("div", { class: "row siteadd" }, input, el("button", { type: "button", onclick: add }, "Add")),
  ];
}

function simpleYouTube(yt, save) {
  const { blockMainSite, ...base } = yt;   // derived from enableYouTube: sending it back stale would undo a change
  const put = (change) => save({ youTube: { ...base, ...change } });
  if (!yt.enableYouTube) return [el("p", { text: "YouTube is off on the PCs." }), el("div", {}, el("button", { onclick: () => put({ enableYouTube: true }) }, "Turn YouTube on"))];
  const shorts = el("input", { type: "checkbox", class: "sw", "aria-label": "Hide YouTube Shorts" });
  shorts.checked = !!yt.blockShorts;
  shorts.addEventListener("change", () => put({ blockShorts: shorts.checked }));
  const parts = [];
  if (yt.channelMode === "allowlist") {
    const input = el("input", { type: "text", placeholder: "Paste a channel link or @handle", "aria-label": "Add a channel", autocapitalize: "none", spellcheck: "false" });
    const add = () => { const k = channelKey(input.value); if (!k) { toast("That is not a YouTube channel link or @handle."); return; } if (!yt.channels.includes(k)) put({ channels: [...yt.channels, k] }); };
    input.addEventListener("keydown", (e) => { if (e.key === "Enter") add(); });
    parts.push(el("p", { text: "Only these channels play. Your child can ask for others." }),
      el("div", { class: "tags" }, ...(yt.channels.length ? yt.channels.map((c) => el("span", { class: "tag" }, c,
        el("button", { type: "button", "aria-label": "Remove " + c, onclick: () => put({ channels: yt.channels.filter((x) => x !== c) }) }, "×"))) : [el("span", { class: "muted small", text: "No channels yet." })])),
      el("div", { class: "row siteadd" }, input, el("button", { type: "button", onclick: add }, "Add")));
  } else parts.push(el("p", { text: yt.channelMode === "blocklist" ? "Every channel plays, except the ones blocked in the Advanced view." : "Every channel plays." }));
  parts.push(el("label", { class: "row" }, shorts, el("span", { text: "Hide YouTube Shorts" })));
  return parts;
}

// Before any PC: one step, adding the child's PC.
function simpleEmptyHome() {
  return el("div", { class: "home simple-home" },
    el("div", { class: "pagehead" }, el("div", {}, el("h2", { text: "Welcome to KidsCtrl" }), el("p", { class: "lede", text: "Add your child's PC to start." }))),
    el("section", { class: "card stack" },
      el("h3", { text: "No PCs yet" }),
      el("p", { text: "Install KidsCtrl on the Windows PC your child uses. It takes about five minutes. Then come back here, and Getting started takes you through the rest." }),
      el("div", {}, el("button", { class: "primary", onclick: () => addPcDialog() }, "Add a PC"))));
}

// ---- Getting started: a panel that takes a new parent through setup, step by step ----------------------------------
// The server says which steps are done (GET onboarding: what it sees, and the parent's "Looks good" and "Not for us").
// The panel says what to do and why, with buttons that open the right page. It works in the Simple view: from Advanced,
// a button moves the parent there first and says so. Minimized, it stays a pill for this tab until the next sign-in.
// On a phone, open, it would cover most of the page: there it starts as the pill, and a step's button folds it away.
const ONB_MIN = "kidsctrl.onbMin";   // "1" minimized, "0" opened; unset: minimized on a phone only
const onbPhone = () => matchMedia("(max-width: 899px)").matches;
const ONB_TOUR = [
  ["navHome", "Home", "Shows today at a glance: who is on the PC, how much time is left, and the questions your children ask you."],
  ["navActivity", "Activity", "Shows what each child did today and this week: apps, websites, YouTube videos and searches."],
  ["navHouse", "House rules", "Bedtime, time each day, apps and websites. You set them once, and every PC follows them."],
  ["navSettings", "Settings", "Your PCs, notifications, AI and the other settings of this server."],
  ["viewbar", "View", "Simple shows the basics. Advanced shows every detail. You can switch any time."],
];
const ONB_VIEWS = ["login", "first-run", "reset", "onboarding"];   // pages without the panel: signing in, and the welcome wizard

let onbQueued = false;
function queueOnb() {
  if (onbQueued || (state.onb && !state.onb.show)) return;   // done or hidden: it doesn't come back in this session
  onbQueued = true;
  setTimeout(() => { onbQueued = false; refreshOnb(); }, 0);
}
async function refreshOnb() {
  if (ONB_VIEWS.includes(state.view)) return drawOnb();
  try { setOnb(await GET("onboarding")); } catch { return; }
  drawOnb();
}
// The answer that finds every step done is the only one that still shows the panel: "All set" stays until Close.
function setOnb(o) {
  state.onb = o;
  if (o.complete && o.show && !o.hidden) state.onbAllSet = true;
}
async function onbFlag(flag) {
  try { setOnb(await api("POST", "onboarding/flags", { flag })); } catch (e) { return toast(e.message); }
  drawOnb();
  if (["simple-home", "today"].includes(state.view)) redrawHere();   // Home's status lines follow Getting started
  return state.onb;
}
// Getting started is open and still before its last House rules step (Home leaves turning the rules on to it).
const onbBeforeRules = () => { const o = state.onb; return !!o && o.show && !state.onbClosed &&
  !["bed", "time", "apps", "web"].every((id) => (o.steps.find((x) => x.id === id) || {}).done); };
// A step's button: in the Simple view (moving the parent there first, and saying so), then `fn`.
async function onbGo(fn) {
  if (state.viewMode !== "simple") {
    await setView("simple");
    if (state.viewMode !== "simple") return;
    toast("We moved you to the Simple view to finish this. Switch back any time with View at the top.");
  }
  if (onbPhone()) { sessionStorage.setItem(ONB_MIN, "1"); drawOnb(); }
  fn();
}
// Opens a page and scrolls to one part of it once it is drawn.
function goPart(hash, id) {
  route(hash, { push: true });
  let tries = 0;
  const look = () => { const t = document.getElementById(id); if (t) t.scrollIntoView({ block: "start" }); else if (++tries < 40) setTimeout(look, 100); };
  setTimeout(look, 150);
}

function onbSteps(o) {
  const byId = Object.fromEntries(o.steps.map((s) => [s.id, s]));
  const noChild = o.pcs.filter((p) => !p.hasChild), watching = o.pcs.filter((p) => !p.rulesOn);
  const go = (label, fn) => el("button", { class: "small primary", onclick: () => onbGo(fn) }, label);
  const flag = (label, f) => el("button", { class: "small", onclick: () => onbFlag(f) }, label);
  const house = (id, part, title, what, why) => ({ id, sub: true, title, what, why, acts: () => [go("Show me", () => goPart("#/house", part)), flag("Looks good", "ok:" + id)] });
  return [
    { id: "welcome", title: "Tell us about your home",
      what: "Answer three short questions: your time zone, the name of this server, and whether all PCs share one set of rules.",
      why: "Bedtime and time limits follow your clock, so KidsCtrl needs your time zone. The other two answers decide how your PCs reach this server and get their rules.",
      acts: () => [go("Answer the questions", () => renderOnboarding())] },
    { id: "pc", title: "Add your child's PC",
      what: state.onbWaitPc ? "Run KidsCtrl Setup on the PC with the pairing code. We are waiting for Setup to finish. Come back here when it is done, and we will continue."
        : "Install KidsCtrl on the Windows PC your child uses. Then come back here, and we will continue.",
      why: "KidsCtrl does its work on the child's PC. Until a PC is added, there is nothing to protect.",
      acts: () => [go("Add a PC", () => { state.onbWaitPc = true; drawOnb(); addPcDialog(); })] },
    { id: "kids", title: "Check who is a child",
      what: noChild.length ? "Choose which Windows account your child uses on " + andList(noChild.map((p) => p.name)) + "." : "Make sure each child's Windows account is switched on as a child.",
      why: "The rules only apply to child accounts. KidsCtrl switches on standard accounts by itself. A child who uses an administrator account must be switched on by you.",
      acts: () => noChild.map((p) => go("Choose the child on " + p.name, () => childrenDialog(p.id, () => { refreshOnb(); redrawHere(); }))) },
    { group: "House rules" },
    house("bed", "h-bed", "When the PCs can be used", "Check the times your children may use the PC on school days and on weekends. Change them, or press Looks good.",
      "Outside these times the PC locks your child's account. Screens go off at bedtime without an argument."),
    house("time", "h-time", "Time each day", "Check how long games, YouTube and music may be used each day. Change them, or press Looks good.",
      "When the time is up, those apps close and those websites stop. Your child can ask you for more time."),
    house("apps", "h-apps", "Apps", "Look at the blocked apps, and allow the ones your child needs. Then press Looks good.",
      "Apps that were already on the PC stay allowed. New apps stay blocked until you say yes, so nothing new shows up without you knowing."),
    house("web", "h-web", "Websites and YouTube", "Add the websites and YouTube channels your child may use. Then press Looks good.",
      "Only the websites you allow will open. Any other website shows a page where your child can ask you."),
    { id: "enforce", sub: true, title: "Turn the rules on", what: "Turn the rules on for each PC.",
      why: "A new PC starts by only watching: it reports what happens, but it blocks nothing. That gives you time to set the rules above first. Turning them on starts bedtime, time limits and blocking.",
      acts: () => watching.map((p) => go("Turn rules on for " + p.name, async () => { await turnRulesOn(p); refreshOnb(); })) },
    { id: "ai", title: "AI chat (you can skip this)", what: "If you want it, add an OpenRouter key in Settings. If not, press Not for us.",
      why: "AI chat gives your children an AI helper that explains things instead of doing their homework. You can read every chat. OpenRouter charges a little for each message, so give the key a spending limit.",
      acts: () => [go("Set up AI chat", () => goPart("#/settings", "aiSettings")), flag("Not for us", "skip:ai")] },
    { id: "cf", title: "Website categories (you can skip this)", what: "If you want it, add a Cloudflare API token in Settings. If not, press Not for us.",
      why: "With a free Cloudflare account, KidsCtrl can allow or block whole kinds of websites, like learning sites or adult sites. Then you do not have to list each website yourself.",
      acts: () => [go("Set up website categories", () => goPart("#/settings", "cloudflare")), flag("Not for us", "skip:cf")] },
    { id: "q", title: "Answer your child's first question",
      what: o.waiting ? plural(o.waiting, "question") + (o.waiting > 1 ? " wait" : " waits") + " for you on Home. Answer one with Yes or No."
        : "Nothing to do yet. Your child's first question will show up on Home and on your phone.",
      why: "Your children ask you when something is blocked or their time is up. Answering one shows you how it works.",
      acts: () => o.waiting ? [go("Go to Home", () => route("", { push: true }))] : [] },
  ].map((x) => x.group ? x : { ...x, ...byId[x.id] });
}

function drawOnb() {
  const box = $("onb");
  for (const e of document.querySelectorAll(".tour-on")) e.classList.remove("tour-on");
  document.body.classList.remove("onb-open", "onb-min");
  const o = state.onb;
  if (!o || !(o.show || state.onbAllSet) || state.onbClosed || ONB_VIEWS.includes(state.view) || !state.view) return clear(box);
  const steps = onbSteps(o), list = steps.filter((x) => !x.group), done = list.filter((x) => x.done).length;
  const prog = () => el("div", { class: "onb-prog", "aria-hidden": "true" }, ...list.map((x) => el("span", { class: x.done ? "done" : "" })));
  if ((sessionStorage.getItem(ONB_MIN) ?? (onbPhone() ? "1" : "0")) === "1") {
    document.body.classList.add("onb-min");
    return box.replaceChildren(el("button", { class: "onb-pill", "aria-label": "Open Getting started, " + done + " of " + list.length + " done",
      onclick: () => { sessionStorage.setItem(ONB_MIN, "0"); drawOnb(); } }, el("span", { text: "Getting started · " + done + " of " + list.length }), prog()));
  }
  const note = (...c) => el("div", { class: "onb-note" }, ...c);
  let body;
  const allSet = state.onbAllSet || done === list.length;
  if (!o.tourDone && o.steps[0].done && !allSet) {
    const i = Math.min(state.onbTour || 0, ONB_TOUR.length - 1), [target, name, text] = ONB_TOUR[i];
    const t = target === "viewbar" ? $("viewbar").querySelector(".seg") : $(target);
    if (t) t.classList.add("tour-on");
    body = [note(el("b", { text: "Quick tour, " + (i + 1) + " of " + ONB_TOUR.length + ": " + name }), el("br"), text),
      el("div", { class: "row onb-row" },
        el("button", { class: "small primary", onclick: () => { if (i < ONB_TOUR.length - 1) { state.onbTour = i + 1; drawOnb(); } else onbFlag("tour"); } },
          i < ONB_TOUR.length - 1 ? "Next" : "Start setting up"),
        el("button", { class: "small quiet", onclick: () => onbFlag("tour") }, "Skip the tour"))];
  } else if (allSet) {
    body = [note(el("b", { text: "All set." }), " Every step is done, and KidsCtrl is ready. You can change anything later in House rules and Settings."),
      el("div", { class: "row onb-row" }, el("button", { class: "small primary", onclick: () => { state.onbClosed = true; drawOnb(); } }, "Close"))];
  } else {
    const open = state.onbOpen && list.find((x) => x.id === state.onbOpen && !x.done) ? state.onbOpen : null;
    const cur = open || (list.find((x) => !x.done && !x.blocked) || {}).id;
    body = [state.viewMode !== "simple" ? note("Getting started works in the Simple view. When you press a button below, we move you to Simple. You can switch back any time with View at the top.") : null,
      ...steps.map((x) => x.group ? el("div", { class: "onb-group", text: x.group }) : onbStep(x, x.id === cur))];
  }
  document.body.classList.add("onb-open");
  box.replaceChildren(el("section", { class: "onb", "aria-label": "Getting started" },
    el("div", { class: "onb-h" },
      el("div", { class: "onb-top" }, el("h2", { text: "Getting started" }), el("span", { class: "small muted", text: done + " of " + list.length + " done" }),
        el("button", { class: "small quiet", "aria-label": "Minimize Getting started", title: "Minimize", onclick: () => { sessionStorage.setItem(ONB_MIN, "1"); drawOnb(); } }, "—")),
      prog()),
    el("div", { class: "onb-b" }, ...body),
    allSet ? null : el("div", { class: "onb-f" }, el("button", { class: "small quiet", onclick: async () => {
      if (await onbFlag("hidden")) toast("Getting started will not show again. It counts as done.");
    } }, "Don't show again"))));
}

function onbStep(x, cur) {
  const waits = x.id === "q" && !x.done && !state.onb.waiting;
  return el("div", { class: "step" + (x.sub ? " sub" : "") + (x.done ? " done" : "") + (cur ? " cur" : "") + (waits ? " wait" : "") },
    el("span", { class: "ic", "aria-hidden": "true", text: x.done ? "✓" : "" }),
    el("button", { class: "t", "aria-expanded": String(cur), onclick: () => { state.onbOpen = x.id; drawOnb(); } },
      x.title, x.skipped ? el("span", { class: "small muted", text: " (not for us)" }) : null),
    cur ? [el("p", { class: "d" }, el("span", { class: "lbl", text: "What to do" }), x.what),
      el("p", { class: "d" }, el("span", { class: "lbl", text: "Why" }), x.why),
      x.done ? null : el("div", { class: "act" }, ...x.acts())] : null);
}

// The View toggle: saved with the parent's account, then the same page (or the one that covers it) in the other view.
async function setView(mode) {
  if (mode === state.viewMode) return;
  try { await api("PUT", "account/view-mode", { mode }); }
  catch (e) { toast(e.message); return; }
  state.viewMode = mode;
  applyView();
  toast(mode === "simple" ? "Saved: you use the Simple view now" : "Saved: you use the Advanced view now");
  route(location.hash);
}
function applyView() {
  const simple = state.viewMode === "simple";
  document.body.classList.toggle("view-simple", simple);
  document.body.classList.toggle("view-advanced", !simple);
  for (const [id, on] of [["viewSimple", simple], ["viewAdvanced", !simple]]) { $(id).classList.toggle("active", on); $(id).setAttribute("aria-pressed", String(on)); }
  $("viewbar").classList.remove("hidden");
  drawNav();
}

// The sidebar's link for the view being looked at.
const HOUSE_NAV = { downtime: "navDowntime", limits: "navLimits", programs: "navPrograms", websites: "navWebsites", rules: "navRules" };
function drawNav() {
  document.body.classList.toggle("synced", state.sync);
  const here = state.viewMode === "simple"
    ? { "simple-home": "navHome", "simple-house": "navHouse", "simple-activity": "navActivity", "simple-settings": "navSettings", devices: "navHome", screentime: "navActivity",
        chats: "navChats", notifications: "bellBtn", help: "navHelp" }[state.view]
    // A House rules page lights its own link in the sidebar and the House rules tab on a phone.
    : { today: "navHome", devices: "navPcs", device: "navPcs", logs: "navPcs", screentime: "navActivity", chats: "navChats", notifications: "bellBtn",
        settings: "navSettings", help: "navHelp", house: [HOUSE_NAV[(state.address || "").split("/")[2]], "navHouse"] }[state.view];
  const lit = [].concat(here || []);
  for (const id of ["navHome", "navActivity", "navChats", "navHouse", ...Object.values(HOUSE_NAV), "bellBtn", "navPcs", "navSettings", "navHelp"]) {
    if (lit.includes(id)) $(id).setAttribute("aria-current", "page"); else $(id).removeAttribute("aria-current");
  }
  markRailPc();
}
function markRailPc() {
  for (const a of $("railPcs").querySelectorAll("a")) {
    const here = (state.view === "device" || state.view === "logs") && (state.address === a.getAttribute("href") || (state.address || "").startsWith(a.getAttribute("href") + "/"));
    if (here) a.setAttribute("aria-current", "page"); else a.removeAttribute("aria-current");
  }
}
const pcAddress = (id, tab) => "#/pc/" + encodeURIComponent(id) + (tab && tab !== "overview" ? "/" + tab : "");
// "‹ All PCs › TEST1": the pages above this one, each a link.
const trail = (...links) => el("nav", { class: "trail", "aria-label": "You are here" },
  ...links.flatMap(([text, href], i) => [i ? el("span", { "aria-hidden": "true", text: "›" }) : null, href ? el("a", { href }, text) : el("span", { text })]));

// ---- time zones -------------------------------------------------------------------
const browserZone = () => { try { return Intl.DateTimeFormat().resolvedOptions().timeZone; } catch { return null; } };

// "America/Chicago — Central Daylight Time (GMT-05:00)"
function zoneLabel(tz) {
  const part = (style) => {
    try { return new Intl.DateTimeFormat("en-US", { timeZone: tz, timeZoneName: style }).formatToParts(new Date()).find((p) => p.type === "timeZoneName")?.value || ""; }
    catch { return ""; }
  };
  const long = part("long"), offset = part("longOffset");
  return tz.replace(/_/g, " ") + (long && long !== tz ? " — " + long : "") + (offset ? " (" + offset + ")" : "");
}

// Every IANA time zone this browser knows, with `current` selected.
function zoneSelect(current) {
  let zones = [];
  try { zones = [...Intl.supportedValuesOf("timeZone")]; } catch { /* older browser: the current one and this browser's */ }
  for (const z of [current, browserZone()]) if (z && !zones.includes(z)) zones.push(z);
  zones.sort();
  const sel = el("select", {}, ...zones.map((z) => el("option", { value: z, text: zoneLabel(z) })));
  sel.value = current;
  return sel;
}

function clockText(date, tz) {
  try { return new Intl.DateTimeFormat(undefined, { timeZone: tz, weekday: "short", hour: "numeric", minute: "2-digit", second: "2-digit", timeZoneName: "short" }).format(date); }
  catch { return date.toLocaleTimeString(); }
}

// ---- welcome wizard: after the first sign-in, before any PC is paired ---------------
async function renderOnboarding() {
  const v = beginView("onboarding");
  let s;
  try { s = await GET("server-settings"); } catch { return renderDevices(); }
  if (!v.alive()) return;
  const zone = zoneSelect(s.timeZone);
  const host = el("input", { placeholder: "e.g. kidsctrl.home", value: s.hostname || "", autocapitalize: "none", spellcheck: "false" });
  const msg = el("div", { class: "small msg-error" });
  const card = el("div", { class: "card onboard" });
  let step = 0;
  // One set of settings for all PCs, or each PC its own: asked once, here. It can't be changed afterwards (yet), so
  // neither is chosen for the parent. A server where it is settled already (a PC is paired) doesn't ask.
  let sync = s.syncOpen ? null : s.synced;
  const finish = async () => {
    msg.textContent = "";
    if (sync === null) { msg.textContent = "Choose one of the two."; return; }
    try {
      await api("PATCH", "server-settings", { timeZone: zone.value, hostname: host.value.trim(), onboardingDone: true, ...(s.syncOpen ? { syncSettings: sync } : {}) });
      state.sync = sync;
      step = 3; draw(); refreshStatus();
    } catch (e) { msg.textContent = e.message; }
  };
  const syncOption = (value, title, text) => {
    const r = el("input", { type: "radio", name: "syncSettings" });
    r.checked = sync === value;
    r.addEventListener("change", () => { sync = value; msg.textContent = ""; draw(); });
    return el("label", { class: "mode-option" }, r, el("span", {}, el("strong", { text: title }), el("div", { class: "small muted", text })));
  };
  const draw = () => {
    clear(card);
    card.append(el("h2", { text: "Set up KidsCtrl" }),
      el("div", { class: "steps" }, ...["1 · Time zone", "2 · Server name", "3 · Your PCs' settings", "4 · Your first PC"].map((t, i) => el("span", { class: i === step ? "active" : "", text: t }))));
    if (step === 0) {
      const mine = browserZone();
      card.append(...[
        el("p", { text: "Which time zone does your family live in? Downtime follows it, and KidsCtrl warns you when a PC is set to a different one." }),
        el("label", { class: "field" }, el("span", { text: "Family time zone" }), zone),
        el("p", { class: "small muted", text: "Taken from this server's clock (" + s.serverTimeZone + ")." }),
        mine && mine !== zone.value ? el("button", { class: "small", onclick: () => { zone.value = mine; draw(); } }, "Use this browser's time zone (" + mine + ")") : null,
        el("div", { class: "row mt" }, el("button", { class: "primary", onclick: () => { step = 1; draw(); } }, "Next"))].filter(Boolean));
    } else if (step === 1) {
      card.append(
        el("p", { text: "Optional: a name your PCs use to reach this server, like kidsctrl.home, instead of an IP address that may change. To check it works, open https://<name>:" + s.port + "/ in a browser." }),
        el("label", { class: "field" }, el("span", { text: "Server name (leave empty to use " + location.host + ")" }), host),
        el("div", { class: "row mt" }, el("button", { onclick: () => { step = 0; draw(); } }, "Back"), el("button", { class: "primary", onclick: () => { step = 2; draw(); } }, "Next")));
    } else if (step === 2) {
      card.append(
        el("p", { text: "If you have more than one PC, should they share settings?" }),
        s.syncOpen ? el("div", { class: "mode-options", role: "radiogroup", "aria-label": "Your PCs' settings" },
          syncOption(true, "One set of settings for all PCs",
            "Programs, rules, websites and the downtime schedule are set once, under House rules, for every PC. Each PC still has its own PC settings tab, child accounts, and locks."),
          syncOption(false, "Each PC has its own settings",
            "Every PC has its own programs, rules, websites and downtime schedule. Best for children far apart in age."))
          : el("p", { class: "small", text: s.synced ? "This server keeps one set of settings for all PCs." : "On this server each PC has its own settings." }),
        s.syncOpen ? el("p", { class: "small warn-text", text: "This can't be changed later." }) : null,
        msg,
        el("div", { class: "row mt" }, el("button", { onclick: () => { step = 1; draw(); } }, "Back"),
          el("button", { class: "primary", disabled: sync === null, onclick: finish }, "Next")));
    } else {
      card.append(
        el("p", { text: "All set. A quick tour comes next. Then Getting started takes you through the rest, starting with your child's PC." }),
        el("div", { class: "row mt" }, el("button", { class: "primary", onclick: () => route("", { push: true }) }, "Continue")));
    }
  };
  draw();
  show(el("div", { class: "center" }, card));
}

// ---- House rules (synced settings) ---------------------------------------------------
// What all the PCs share: Downtime, Time limits, Programs, Websites and Rules, each a page with an address of its own
// (#/house/rules) that a PC's page links to. Without synced settings each PC has them on its own page.
const HOUSE_PAGES = {
  downtime: { label: "Downtime", lede: "When your children can use the PCs: one schedule for all your PCs.", render: sharedDowntime },
  limits: { label: "Time limits", lede: "How long a day your children can use groups of apps and websites, on all your PCs.", render: sharedLimits },
  programs: { label: "Programs", lede: "Every program on your PCs, and whether your children can open it.", render: sharedPrograms },
  websites: { label: "Websites", lede: "Which websites your children can open, on all your PCs.", render: sharedWebsites },
  rules: { label: "Rules", lede: "The exact rules behind Programs, for all your PCs.", render: sharedRules },
};

async function renderHouse(tab) {
  if (!state.sync) return renderDevices();
  if (!HOUSE_PAGES[tab]) tab = "downtime";
  const address = "#/house/" + tab;
  const fresh = state.address !== address;
  const v = beginView("house", address);
  const head = (review) => el("div", {},
    el("nav", { class: "subnav", "aria-label": "House rules" }, ...Object.entries(HOUSE_PAGES).map(([key, def]) =>
      el("a", { href: "#/house/" + key, "aria-current": key === tab ? "page" : null, text: def.label + (key === "rules" && review ? " (" + review + " to review)" : "") }))),
    el("div", { class: "pagehead" }, el("div", {}, el("h2", { text: HOUSE_PAGES[tab].label }), el("p", { class: "lede", text: HOUSE_PAGES[tab].lede }))));
  if (fresh) show(el("div", {}, head(0), loadingCard()));
  let shared;
  try { shared = await GET("shared"); } catch (e) { return show(el("div", { class: "card muted", text: e.message })); }
  if (!v.alive()) return;
  const body = el("div", {});
  await HOUSE_PAGES[tab].render(body, shared, v);
  if (!v.alive()) return;
  show(el("div", {}, head(shared.keptToReview), body));
}

// ---- Settings: the server, the parent's account, notifications, AI and the server's log ---------------------------
// One page with buttons that jump to each part. #/server/ai and #/server/log (before 0.31.11) open it at that part.
async function renderSettings(part) {
  const fresh = state.address !== "#/settings";
  const v = beginView("settings", "#/settings");
  const head = el("div", { class: "pagehead" }, el("h2", { text: "Settings" }),
    el("div", { class: "row" },
      el("a", { href: "#/help", class: "small" }, "Help"),   // on a phone, the way to Help: its tab bar has no room
      state.email ? el("span", { class: "small muted", text: "Signed in as " + state.email }) : null,
      el("button", { id: "logoutBtn", class: "small", onclick: signOut }, "Sign out")));
  if (fresh) show(el("div", {}, head, loadingCard()));
  const server = el("div"), ai = el("div"), log = el("div");
  const [devices] = await Promise.all([GET("devices").catch(() => []), serverTab(server), aiTab(ai), logTab(log)]);
  if (!v.alive()) return;
  const cards = [...server.children, ...ai.children, ...log.children];
  const about = cards.find((c) => c.querySelector("h3")?.textContent === "About this server");
  const body = el("div", {}, ...cards.filter((c) => c !== about), about);
  const card = (title) => cards.find((c) => (c.querySelector("h3")?.textContent || "").startsWith(title));
  // The certificate and Cloudflare cards fill in after their own requests: found by id.
  const jumps = [["Server", cards[0]], ["HTTPS certificate", body.querySelector("#certificate")], ["Website categories", body.querySelector("#cloudflare")],
    ["Your account", card("Your account")], ["Parents", card("Parents")], ["Notifications", card("Notifications")], ["Downloads", card("Downloads")],
    ["AI", body.querySelector("#aiSettings")], ["Server log", card("Server log")], ["About", about]].filter(([, c]) => c);
  show(el("div", { class: "settings-page" }, head,
    firefoxCard(devices),
    el("nav", { class: "jump", "aria-label": "Parts of this page" }, ...jumps.map(([label, c]) => el("button", { class: "small", onclick: () => c.scrollIntoView({ block: "start" }) }, label))),
    body));
  const at = fresh && { ai: body.querySelector("#aiSettings"), log: card("Server log") }[part];
  if (at) at.scrollIntoView({ block: "start" });
}
// Redraws the Settings page after a change, in the parent's view.
const redrawSettings = () => state.viewMode === "simple" ? renderSimpleSettings() : renderSettings();

// ---- AI chats: every chat the children had with the AI helper (Settings › AI turns it on) ---------------------
function renderChats() {
  beginView("chats", "#/chats");
  show(el("div", {}, el("div", { class: "pagehead" }, el("div", {}, el("h2", { text: "AI chats" }),
    el("p", { class: "lede", text: "Every chat your children had with the AI helper, newest first. A chat a child removed stays here." }))),
    aiChatsCard()));
}

// ---- Help: Report a problem. With --diag-api-key the report goes with the logs to KidsCtrl's makers (Diagnostics.cs);
// without it the page points to GitHub's issues.
const GITHUB_ISSUES = "https://github.com/mox1/kids-ctrl-pub/issues";
async function renderHelp() {
  const v = beginView("help", "#/help");
  show(el("p", { class: "muted loading" }, spinner(), " Loading…"));
  let diag;
  try { diag = await GET("diagnostics"); } catch (e) { if (v.alive()) show(el("div", { class: "card muted", text: e.message })); return; }
  if (!v.alive()) return;
  show(el("div", { class: "help-page" },
    el("div", { class: "pagehead" }, el("div", {}, el("h2", { text: "Help" }),
      el("p", { class: "lede", text: "Need some assistance? Start Here!" }))),
    helpSiteCard(),
    diag.on ? reportCard(diag.email) : el("div", { class: "card" }, el("h3", { text: "Report a problem" }),
      el("p", {}, "Open an issue on ", el("a", { href: GITHUB_ISSUES, target: "_blank", rel: "noopener" }, "GitHub"),
        ". Tell us what you were doing when the problem happened, what you expected, and what actually happened."),
      el("p", { class: "small muted", text: "Lines from Settings › Server log and from a PC's debugging log help us. Before you paste them, remove the names that you do not want to show. GitHub issues are public." }))));
}

// Help: a search box that opens the help site's search in a new tab, and links to its home and FAQ.
function helpSiteCard() {
  const q = el("input", { type: "search", placeholder: "For example: allow a game", "aria-label": "Search the help" });
  const search = (e) => { e.preventDefault(); window.open(SUPPORT + "/" + (q.value.trim() ? "?q=" + encodeURIComponent(q.value.trim()) : ""), "_blank", "noopener"); };
  return el("form", { class: "card", onsubmit: search }, el("h3", { text: "Help articles" }),
    el("p", { class: "small muted", text: "Short answers with steps, on support.kidsctrl.com." }),
    el("div", { class: "row" }, q, el("button", { class: "primary" }, "Search")),
    el("p", { class: "small" }, helpLink("/", "All help topics"), " · ", helpLink("/faq", "Questions parents ask")));
}

// The report form: the parent's words and an email for the answer. The server adds its log, the PCs' debugging logs and
// the log files of the PCs that are on (Diagnostics.cs).
function reportCard(email) {
  const words = el("textarea", { rows: 6, maxlength: 20000, spellcheck: "true", placeholder: "What did you do, what did you expect, and what happened?" });
  const reply = el("input", { type: "email", value: email || "", autocomplete: "email" });
  const problem = el("p", { class: "small warn-text", role: "alert" });   // a refusal stays: "one report every 4 hours…"
  const send = el("button", { class: "primary", onclick: async () => {
    if (!words.value.trim()) { problem.textContent = "Tell us what went wrong first."; words.focus(); return; }
    send.disabled = true; send.textContent = "Sending…"; problem.textContent = "";
    try {
      const r = await api("POST", "diagnostics/report", { description: words.value, email: reply.value });
      card.replaceChildren(el("h3", { text: "Report sent" }),
        el("p", {}, "Thank you. Your report number is ", el("b", { text: r.id }), ". Give this number if you write to us about this problem."));
    } catch (e) { problem.textContent = e.message; send.disabled = false; send.textContent = "Send report"; }
  } }, "Send report");
  const card = el("div", { class: "card" }, el("h3", { text: "Report a problem" }),
    el("p", { text: "" }),
    el("label", { class: "field" }, el("span", { text: "What went wrong?" }), words),
    el("label", { class: "field" }, el("span", { text: "Your email address" }), reply),
    el("p", { class: "small muted" }, "When you click \"Send Report\" below, a package of diagnostic logs will be sent to us. The logs show the names of your PCs, OS accounts, and the file paths + names of programs and websites that KidsCtrl noted. It will not be shared with anyone and will be permenantely deleted after we read it. You can ",
      el("a", { href: API + "diagnostics/package", download: "" }, "Download the logs"), " to see them first."),
    el("div", { class: "row mt" }, send), problem);
  return card;
}

// Settings, at the top: a warning for each PC that has no Firefox, with Install Firefox (the PC downloads it from Mozilla).
function firefoxCard(devices) {
  const missing = devices.filter((d) => d.status?.firefoxInstalled === false);
  if (!missing.length) return null;
  const install = (d) => confirmDialog("Install Firefox on " + d.name + "?",
    "KidsCtrl downloads Firefox from Mozilla and installs it for every account on " + d.name + ". Firefox becomes the default browser, " +
    "and other browsers, such as Chrome and Edge, are then blocked for the children. You can change that under Websites › Browser settings.",
    "Install Firefox", async () => {
      try { await api("POST", "devices/" + d.id + "/install-firefox"); toast(d.online ? "Sent to " + d.name : d.name + " installs it when it's back online"); redrawSettings(); }
      catch (e) { toast(e.message); }
    });
  return el("div", { class: "card banner-warn" }, cardTitle("Firefox isn't installed", "firefox"),
    ...missing.map((d) => el("div", { class: "spread mt" },
      el("div", {},
        el("div", {}, el("strong", { text: "Warning: " }), d.name + " does not have Firefox installed. Website filtering, including YouTube, works only in Firefox."),
        d.status.firefoxInstalling ? el("div", { class: "small muted", text: "KidsCtrl is installing Firefox on it now." })
          : d.status.firefoxError ? el("div", { class: "small warn-text", text: "The install failed: " + d.status.firefoxError })
          : d.firefoxAskedAt ? el("div", { class: "small muted", text: "Asked " + when(d.firefoxAskedAt) + (d.online ? "." : ". The PC installs it when it's back online.") }) : null),
      d.status.firefoxInstalling ? null : el("button", { class: "primary", onclick: () => install(d) }, d.status.firefoxError ? "Try again" : "Install Firefox"))));
}

// Settings: this server's name, the family's time zone, its certificate, Cloudflare, the parent's account. The Simple
// view shows nothing about certificates.
async function serverTab(body, { simple } = {}) {
  let s;
  try { s = await GET("server-settings"); } catch (e) { body.append(el("div", { class: "card muted", text: e.message })); return; }
  const host = el("input", { placeholder: "e.g. kidsctrl.home", value: s.hostname || "", autocapitalize: "none", spellcheck: "false" });
  const zone = zoneSelect(s.timeZone);
  const email = el("input", { type: "email", id: "accountEmail", value: s.email, autocomplete: "username" });
  const save = async (patch, done) => {
    try { await api("PATCH", "server-settings", patch); toast(done); refreshStatus(); redrawSettings(); }
    catch (e) { toast(e.message); }
  };
  body.append(
    el("div", { class: "card" }, cardTitle("This server's name", "serverName"),
      el("p", { class: "small muted", text: "Your PCs use this name to reach the server instead of an IP address. A PC that can't reach the name keeps its current address." }),
      el("label", { class: "field" }, el("span", { text: "Server name (host, or host:port)" }), host),
      el("div", { class: "small muted", text: s.serverAddress ? "PCs are told to use https://" + s.serverAddress + "/" : "No name set: each PC uses the address it was paired with." }),
      el("div", { class: "row mt" }, el("button", { class: "primary", onclick: () => save({ hostname: host.value.trim() }, "Saved") }, "Save name"))),
    el("div", { class: "card" }, cardTitle("Family time zone", "timeZone"),
      el("p", { class: "small muted", text: "Downtime follows it, and KidsCtrl warns you when a PC is set to a different one. This server's clock is on " + s.serverTimeZone + "." }),
      el("label", { class: "field" }, el("span", { text: "Time zone" }), zone),
      el("div", { class: "row mt" }, el("button", { class: "primary", onclick: () => save({ timeZone: zone.value }, "Saved") }, "Save time zone"))),
    el("div", { class: "card" }, cardTitle("Your PCs' settings", "pcSettings"),
      el("div", {}, el("span", { class: "chip " + (s.synced ? "ok" : ""), text: s.synced ? "one set for all PCs" : "each PC its own" })),
      el("p", { class: "small muted", text: (s.synced
        ? "Programs, rules, websites and the downtime schedule are set once, under House rules, for every PC. Each PC still has its own PC settings tab, child accounts, and locks."
        : "Every PC has its own programs, rules, websites and downtime schedule, on its own page.") +
        " This can't be changed." })),
    simple ? null : certificateCard(),
    cloudflareCard(),
    el("div", { class: "card" }, cardTitle("Your account", "account"),
      el("label", { class: "field" }, el("span", { text: "Email (you sign in with it)" }), email),
      el("div", { class: "row" },
        el("button", { onclick: () => emailDialog(email.value.trim()) }, "Save email"),
        el("button", { onclick: passwordDialog }, "Change password…")),
      el("div", { class: "approw mt" },
        el("span", { class: "grow" }, "Two-step sign-in ", el("span", { class: "chip " + (s.mfa ? "ok" : ""), text: s.mfa ? "on" : "off" })),
        el("button", { onclick: s.mfa ? mfaOffDialog : mfaOnDialog }, s.mfa ? "Turn off…" : "Turn on…"))),
    await parentsCard(),
    notificationsCard(s, simple),
    downloadsCard(s),
    simple ? null : autoUpdateCard(s),
    el("div", { class: "card" }, cardTitle("About this server", simple ? "aboutSimple" : "about"),
      kv("Version", s.serverVersion + (s.buildDate ? " (built " + new Date(s.buildDate).toLocaleString([], { year: "numeric", month: "short", day: "numeric", hour: "numeric", minute: "2-digit" }) + ")" : "")),
      simple ? null : kv("HTTPS key", s.fingerprint),
      simple ? null : kv("Certificate", s.selfSigned ? "this server's own" : "from a certificate authority"),
      kv("Data folder", s.dataDir)));
}

// Settings › HTTPS certificate: a certificate and private key (PEM) pasted here, for a reverse proxy that checks
// the server's certificate (Cloudflare Tunnel with "No TLS Verify" off). It replaces the server's own certificate for
// every connection, and the server deletes its own. The key is kept on the server and never sent back to the page.
function certificateCard() {
  const card = el("div", { class: "card", id: "certificate" });
  const date = (ts) => new Date(ts).toLocaleDateString(undefined, { year: "numeric", month: "short", day: "numeric" });
  // Who loses the server when its key changes: PCs pinned the key they saw at pairing, unless that certificate was public.
  const directPcs = "PCs paired directly with this server (not through Cloudflare)";
  const draw = async (c) => {
    try { c = c || await GET("server-settings/certificate"); }
    catch (e) { card.replaceChildren(cardTitle("HTTPS certificate", "certificate"), el("div", { class: "muted", text: e.message })); return; }
    const up = c.uploaded, fixed = c.inUse === "commandLine";
    const cert = el("textarea", { class: "code pem", rows: 6, spellcheck: "false", autocomplete: "off", autocapitalize: "none",
      placeholder: "-----BEGIN CERTIFICATE-----\n…\n-----END CERTIFICATE-----\n(then the rest of its chain, if it came with one)" });
    const key = el("textarea", { class: "code pem", rows: 4, spellcheck: "false", autocomplete: "off", autocapitalize: "none",
      placeholder: up ? "saved (paste the new certificate's key to replace it)" : "-----BEGIN PRIVATE KEY-----\n…\n-----END PRIVATE KEY-----" });
    const busy = el("span", { class: "small muted" });
    const save = async () => {
      saveBtn.disabled = true; busy.replaceChildren(spinner(), " Checking the certificate and its key…");
      try {
        const saved = await api("PUT", "server-settings/certificate", { certificate: cert.value, privateKey: key.value });
        toast(up ? "Certificate replaced" : "Certificate saved");
        refreshStatus(); draw(saved);
      } catch (e) { toast(e.message); saveBtn.disabled = false; busy.replaceChildren(); }
    };
    const saveBtn = el("button", { class: "primary", onclick: () => up
      ? confirmDialog("Replace the pasted certificate?",
          directPcs + " must be paired again if the new certificate has a different key.",
          "Replace", save, { danger: true })
      : confirmDialog("Replace this server's own certificate?",
          "The server's own certificate is deleted. " + directPcs + " must be paired again.",
          "Replace and delete", save, { danger: true }) }, up ? "Check and replace" : "Check and save");
    const remove = up ? el("button", { onclick: () => confirmDialog("Remove this certificate?",
      "The server goes back to a new certificate of its own. " + directPcs + " while this one was in use must be paired again, and a proxy that checks certificates (Cloudflare Tunnel) stops working until you paste another.", "Remove",
      async () => { try { draw(await api("DELETE", "server-settings/certificate")); toast("Certificate removed"); refreshStatus(); } catch (e) { toast(e.message); } }, { danger: true }) }, "Remove") : null;
    // For Cloudflare Tunnel: the name cloudflared checks the certificate against.
    const proxyName = up && (c.expectedName && up.names.includes(c.expectedName) ? c.expectedName : up.names.find((n) => !n.startsWith("*")) || up.names[0]);
    const inUse = fixed ? null
      : !up ? el("p", { class: "small muted", text: "No certificate pasted: every connection gets this server's own certificate (" + c.current.issuer + ")." })
      : el("p", { class: "small" }, el("span", { class: "chip ok", text: "in use" }), " For Cloudflare Tunnel, set the route's Origin Server Name (Additional application settings › TLS) to " + proxyName + ", then turn No TLS Verify off.");
    card.replaceChildren(...[
      cardTitle("HTTPS certificate", "certificate"),
      fixed ? el("p", { class: "small", text: "This server was started with --cert (" + c.commandLinePath + "), so that certificate is always used: " + c.current.subject + ", issued by " + c.current.issuer + ", valid until " + date(c.current.notAfter) + ". Start the server without --cert and --key to manage the certificate here." })
      : el("p", { class: "small muted", text: up
        ? "Paste a new certificate to replace this one, or remove it to go back to a certificate of the server's own."
        : "This server makes its own certificate, which only your paired PCs trust. A proxy that checks certificates (such as Cloudflare Tunnel) needs one it trusts: for Cloudflare, an Origin CA certificate for this server's name (SSL/TLS › Origin Server › Create Certificate). Paste it and its private key here as PEM text." }),
      fixed || up ? null : el("p", { class: "small warn-text", text: directPcs + " must be paired again after you save." }),
      up ? el("div", {},
        kv("Certificate", up.subject + (up.chain ? " (+" + up.chain + " in its chain)" : "")),
        kv("Issued by", up.issuer),
        kv("For", up.names.join(", ")),
        kv("Valid until", date(up.notAfter) + (up.daysLeft < 0 ? " (ran out)" : up.daysLeft < 60 ? " (" + plural(up.daysLeft, "day") + " left)" : "")),
        kv("Key", up.keyFingerprint)) : null,
      inUse,
      ...c.notes.map((n) => el("p", { class: "small warn-text", text: n })),
      fixed ? null : el("label", { class: "field mt" }, el("span", { text: up ? "New certificate (PEM)" : "Certificate (PEM)" }), cert),
      fixed ? null : el("label", { class: "field" }, el("span", { text: "Private key (PEM, no passphrase; never shown again)" }), key),
      fixed ? null : el("div", { class: "row mt" }, saveBtn, remove, busy)].filter(Boolean));
  };
  draw();
  return card;
}

// A field for another service's API key or token: plain text (a password field makes password managers offer to save it
// as this site's password), and the hints that 1Password, LastPass, Bitwarden and Dashlane use to leave a field alone.
function apiKeyInput(name, placeholder) {
  return el("input", { type: "text", name, id: name, placeholder, autocomplete: "off", autocapitalize: "none", spellcheck: "false",
    "data-1p-ignore": true, "data-lpignore": "true", "data-bwignore": true, "data-form-type": "other" });
}

// Settings › Website categories: the family's Cloudflare account. The server makes each PC a Cloudflare Gateway
// location (its own DNS-over-HTTPS address) and a rule that blocks the PC's categories; the PCs ask that address about
// each new site. The token is kept on this server only and never sent back to the page.
function cloudflareCard() {
  const card = el("div", { class: "card", id: "cloudflare" });
  const draw = async () => {
    let cf;
    try { cf = await GET("cloudflare"); } catch (e) { card.replaceChildren(cardTitle("Website categories", "websiteCategories"), el("div", { class: "muted", text: e.message })); return; }
    const account = el("input", { id: "cfaccount", value: cf.accountId || "", placeholder: "optional: found from the token when it can use one account", autocapitalize: "none", spellcheck: "false", autocomplete: "off" });
    const token = apiKeyInput("apitoken", cf.tokenSet ? "saved (paste a new one to replace it)" : "paste the API token");
    const busy = el("span", { class: "small muted" });
    const saveBtn = el("button", { class: "primary", onclick: async () => {
      saveBtn.disabled = true; busy.replaceChildren(spinner(), " Checking with Cloudflare…");
      try { await api("PUT", "cloudflare", { accountId: account.value.trim(), token: token.value.trim() || null }); toast("Cloudflare is set up"); }
      catch (e) { toast(e.message); }
      draw();
    } }, cf.tokenSet ? "Save and check" : "Check and turn on");
    const refused = cf.status.state === "refused";
    const off = cf.tokenSet ? el("button", { onclick: () => confirmDialog("Turn website categories off?", refused
      ? "The PCs stop filtering by category. Your website lists keep working. Cloudflare refuses the saved token, so KidsCtrl cannot remove its setup there: then delete the locations and the firewall policies whose names start with KidsCtrl on Cloudflare's dashboard (Networks › Locations, and Gateway › Firewall policies)."
      : "KidsCtrl removes its setup at Cloudflare and PCs stop filtering by category. Your website lists keep working.", "Turn off",
      async () => { try { await api("DELETE", "cloudflare"); toast("Website categories are off"); } catch (e) { toast(e.message); } draw(); }, { danger: true }) }, "Turn off") : null;
    const states = { active: ["ok", "on"], pending: ["warn", "being set up"], error: ["block", "problem"], off: ["", "no categories"], needsCloudflare: ["warn", "waiting"] };
    card.replaceChildren(...[
      cardTitle("Website categories (Cloudflare)", "websiteCategories"),
      el("p", { class: "small muted", text: "To block or allow websites by category (Education, Gaming, Adult Themes, Malware…), KidsCtrl uses Cloudflare Gateway. A family account is free." }),
      keyLine(cf.status, {
        on: "Cloudflare accepts the token. The categories work on the PCs below.",
        noKey: "Website categories need a free Cloudflare account and an API token. Press ? to see how to get them.",
        refused: "Cloudflare refused the saved API token ({when}): {why} The categories cannot change until you save a token that works. Until then, the PCs keep the categories they have. Paste a new token, or press Save and check to try this one again.",
      }),
      el("label", { class: "field", for: "cfaccount" }, el("span", { text: "Account ID (optional)" }), account),
      el("label", { class: "field", for: "apitoken" }, el("span", { class: "with-help" }, "API token", helpButton("cloudflareToken")), token),
      el("div", { class: "row mt" }, saveBtn, off, busy),
      cf.tokenSet ? el("div", { class: "mt" }, el("h4", { text: "Categories in Web activity" }),
        el("p", { class: "small" + (cf.siteLookups.state === "error" ? " warn-text" : " muted"),
          text: cf.siteLookups.state === "error" ? cf.siteLookups.message
            : cf.siteLookups.known + " websites known, " + cf.siteLookups.waiting + " being looked up." })) : null,
      cf.tokenSet && cf.devices.length ? el("div", { class: "mt" }, el("h4", { text: "PCs" }), ...cf.devices.map((d) => {
        const [chip, label] = states[d.filter.state] || ["", d.filter.state];
        return el("div", { class: "spread kv" }, el("span", { text: d.name }),
          el("span", {}, el("span", { class: "chip " + chip, text: label }), d.filter.message ? el("div", { class: "small warn-text", text: d.filter.message }) : null));
      })) : null].filter(Boolean));
  };
  draw();
  return card;
}

// Settings › AI: the children's AI features (OpenRouter) and the Code Lab server. It is on while a key is saved: every PC then shows the
// AI-Chat shortcut, which opens the chat page (/chat/) in Firefox. The key stays on this server and never comes back here.
async function aiTab(body, _shared, _view, { simple = false } = {}) {
  let s;
  try { s = await GET("ai"); } catch (e) { body.append(el("div", { class: "card muted", text: e.message })); return; }
  const key = apiKeyInput("apikey", s.keySet ? "saved (paste a new one to replace it)" : "sk-or-v1-…");
  const chatModel = modelPicker("chat", s.model, s.defaultModel);
  const imageModel = modelPicker("image", s.image.model, s.defaultImage.model);
  const prompt = el("textarea", { rows: 14, spellcheck: "true" });
  prompt.value = s.systemPrompt;
  const choices = {
    quality: ["low", "medium", "high", "auto"],
    aspectRatio: ["1:1", "16:9", "9:16", "4:3", "3:4", "3:2", "2:3", "21:9"],
    size: ["1024x1024", "1536x1024", "1024x1536", "512x512", "auto"],
    background: ["opaque", "transparent", "auto"],
    outputFormat: ["png", "jpeg", "webp"],
  };
  const labels = { quality: "Quality", aspectRatio: "Aspect ratio", size: "Size", background: "Background", outputFormat: "Output format" };
  const selects = {};
  for (const [name, values] of Object.entries(choices)) {
    const now = s.image[name] || "";
    selects[name] = el("select", {}, el("option", { value: "", text: "the image model's default" }),
      ...[...new Set([...values, ...(now ? [now] : [])])].map((v) => el("option", { value: v, text: v })));
    selects[name].value = now;
  }
  // AI websites in the children's Firefox: the chatbots (all or none), and Cloudflare's AI category (needs Cloudflare).
  const redirectSites = el("input", { type: "checkbox", id: "aiRedirectSites" });
  redirectSites.checked = s.redirectSites;
  const redirectCategory = el("input", { type: "checkbox", id: "aiRedirectCategory", disabled: !s.cloudflare });
  redirectCategory.checked = s.redirectCategory;
  const websites = el("div", {},
    el("h4", { class: "mt", text: "AI websites" }),
    el("label", { class: "row utility", for: "aiRedirectSites" }, redirectSites, el("span", { text: "Send AI chatbots to AI-Chat" })),
    el("div", { class: "small muted", text: s.aiSiteNames.join(", ") + ". Search engines keep their AI answers above the results, but their chat modes go to AI-Chat. " +
      "In Firefox a page says why, then opens AI-Chat after 10 seconds or when your child clicks OK. Firefox's own AI chatbot sidebar is turned off." }),
    el("label", { class: "row utility mt", for: "aiRedirectCategory" }, redirectCategory,
      el("span", { text: "Also send every website Cloudflare lists as Artificial Intelligence" })),
    el("div", { class: "small muted", text: s.cloudflare
      ? "A site Cloudflare doesn't know yet opens the first time; KidsCtrl looks it up for the next time."
      : "This needs website categories: set up Cloudflare, or save a token that works, under Website categories on this page." }));
  // The AI sorts the apps on the Programs list into kinds (AppCategorizer), for time limits.
  const categorize = el("input", { type: "checkbox", id: "aiCategorize" });
  categorize.checked = s.categorize;
  const programsAi = el("div", {},
    el("h4", { class: "mt", text: "Programs" }),
    el("label", { class: "row utility", for: "aiCategorize" }, categorize, el("span", { text: "Use AI to categorize programs" })),
    el("div", { class: "small muted", text: "The AI sorts each app on the Programs list into a kind, such as Games & Game Platforms, with a sentence about it and its website. " +
      "Then you can put the app in that kind's time limit. Apps already installed: one a minute. New apps: a few minutes after they are installed. " +
      (s.categorized ? plural(s.categorized, "app") + " done so far." : "") }),
    s.categorize && s.categorizeError ? el("div", { class: "small warn-text", text: "The last lookup failed (" + when(s.categorizeError.at) + "): " +
      s.categorizeError.why + " KidsCtrl tries again in an hour, or when you press Save." }) : null);
  // The Code Lab server (KIDSCTRL_CODE_LAB), which runs the children's Python programs: Online when its last check (every
  // 5 minutes) got an answer, else Offline (also without one). The server's log says why.
  const online = !!(s.codeLab?.checked && !s.codeLab.error);
  const codeLab = el("div", {},
    el("h4", { class: "mt", text: "Code Lab server" }),
    el("p", { class: "small key-line" }, el("span", { class: "chip " + (online ? "ok" : "block"), text: online ? "Online" : "Offline" })));
  const busy = el("span", { class: "small muted" });
  const save = el("button", { class: "primary", onclick: async () => {
    save.disabled = true; busy.replaceChildren(spinner(), key.value.trim() ? " Checking the key with OpenRouter…" : " Saving…");
    const image = { model: imageModel.value() };
    for (const name of Object.keys(choices)) image[name] = selects[name].value || null;
    try {
      await api("PUT", "ai", { key: key.value.trim() || null, model: chatModel.value(), systemPrompt: prompt.value, image,
        redirectSites: redirectSites.checked, redirectCategory: redirectCategory.checked && !redirectCategory.disabled, categorize: categorize.checked });
      toast(!s.keySet && s.enabled ? "AI chat is on" : "Saved");
      redrawSettings();
    } catch (e) { toast(e.message); save.disabled = false; busy.replaceChildren(); }
  } }, s.keySet ? "Save" : "Check the key and turn on");
  // OpenRouter's all-time total for the key, asked after the rest so a slow answer doesn't hold the tab up.
  const spent = el("span", {}, spinner());
  if (s.keySet) GET("ai/spend").then((r) => spent.replaceChildren(r.spent == null ? "unknown" : "$" + r.spent.toFixed(2)),
    (e) => spent.replaceChildren(el("span", { class: "small warn-text", text: e.message })));
  const off = s.keySet ? el("button", { onclick: () => confirmDialog("Remove the OpenRouter key?",
    "KidsCtrl forgets the key, and the AI features stop on every PC until you save another key. The children's chats are kept.", "Remove key",
    async () => { try { await api("DELETE", "ai"); toast("The key is removed"); } catch (e) { toast(e.message); } redrawSettings(); }, { danger: true }) }, "Remove key") : null;
  // The switch for every AI feature, now and later. It works with or without a key.
  const enabled = el("input", { type: "checkbox", id: "aiEnabled" });
  enabled.checked = s.enabled;
  enabled.addEventListener("change", async () => {
    enabled.disabled = true;
    try { await api("PUT", "ai/enabled", { enabled: enabled.checked }); toast(enabled.checked ? "The AI features are on" : "The AI features are off"); }
    catch (e) { toast(e.message); }
    redrawSettings();
  });
  const aiExtras = () => [
      el("h4", { text: "Chat model" }),
    chatModel.el,
    el("h4", { text: "Instructions for the AI (sent with every chat)" }),
    el("label", { class: "field" }, el("span", { text: "Who the AI is and what it must not do. The default tutors instead of doing homework and avoids adult topics." }), prompt),
    el("div", { class: "row" }, el("button", { onclick: () => { prompt.value = s.defaultSystemPrompt; toast("The default is back; Save to keep it"); } }, "Use the default")),
    el("h4", { class: "mt", text: "Pictures" }),
    el("p", { class: "small muted", text: "The AI makes pictures with OpenRouter's image tool when a child asks for one. Which settings work depends on the image model." }),
    imageModel.el,
    el("div", { class: "ai-image-grid" }, ...Object.keys(choices).map((name) => el("label", { class: "field" }, el("span", { text: labels[name] }), selects[name]))),
  ];
  body.append(
    el("div", { class: "card", id: "aiSettings" },
      cardTitle("AI", "aiChat"),
      el("p", { class: "small muted" }, "A chat with an AI helper for your children. It opens in Firefox from the AI-Chat icon on each PC's desktop and taskbar. Children can start, continue and remove chats. You can read every chat, also the removed ones, under ",
        el("a", { href: "#/chats" }, "AI chats"), "."),
      el("label", { class: "row utility", for: "aiEnabled" }, enabled, el("span", {}, el("strong", { text: "Turn on AI features" }),
        el("div", { class: "small muted", text: "AI-Chat, the Code Lab, voice typing, pictures, and sending AI websites to AI-Chat. Off turns all of them off on every PC, and also AI features that KidsCtrl adds later. Your key and settings are kept." }))),
      keyLine(s.status, {
        on: "The AI features work on every PC.",
        off: "The AI features are turned off on every PC.",
        noKey: "The AI features need an OpenRouter API key. Press ? to see how to get one.",
        refused: "OpenRouter refused the saved key ({when}): {why} The AI features are off on every PC until you save a key that works. Paste a new key, or press Save to check this one again.",
      }),
      s.keySet ? el("div", { class: "spread kv" }, el("span", { text: "Spent with this key so far (from OpenRouter)" }), spent) : null,
      el("label", { class: "field", for: "apikey" }, el("span", { class: "with-help" }, "OpenRouter API key", helpButton("openrouterKey")), key),
      simple ? null : el("p", { class: "small muted", text: "To control costs, we recommend setting a 30 day budget limit on your API key." }),
      ...(simple ? [el("details", { class: "house-more" }, el("summary", { text: "Chat model, instructions and pictures" }), ...aiExtras())] : aiExtras()),
      s.on ? websites : null,
      s.on ? programsAi : null,
      codeLab,
      el("div", { class: "row mt" }, save, off, busy)));
}

// Settings › Server log: the server's last lines since it started (the console and a --log file keep everything), and
// how much it logs. The level works at once and stays after a restart.
async function logTab(body) {
  let s;
  try { s = await GET("server-settings/log"); } catch (e) { body.append(el("div", { class: "card muted", text: e.message })); return; }
  const names = { debug: "Debug: everything, also each web request", info: "Info (the default)", warn: "Warnings and errors", error: "Errors only" };
  const level = el("select", { onchange: async () => {
    try { s = await api("PUT", "server-settings/log", { level: level.value }); toast("Saved"); }
    catch (e) { toast(e.message); level.value = s.level; }
  } }, ...Object.entries(names).map(([value, text]) => el("option", { value, text })));
  level.value = s.level;
  const kind = (line) => /^\S+ \S+ (fail|crit):/.test(line) ? "bad" : /^\S+ \S+ warn:/.test(line) ? "warn-text" : "";
  const box = el("div", { class: "server-log" }, ...(s.lines.length ? s.lines.map((line) => el("div", { class: kind(line), text: line }))
    : [el("div", { class: "muted", text: "Nothing logged since the server started." })]));
  body.append(el("div", { class: "card" },
    cardTitle("Server log", "serverLog"),
    el("p", { class: "small muted", text: "The server's last " + s.keep + " lines since it started, newest at the bottom." }),
    el("div", { class: "row" }, el("label", { class: "field" }, el("span", { text: "How much to log" }), level),
      el("button", { onclick: () => redrawSettings() }, "Refresh")),
    box));
  requestAnimationFrame(() => { box.scrollTop = box.scrollHeight; });
}

// A searchable list of OpenRouter's models (chat models that can make pictures through the tool, or image models).
function modelPicker(kind, current, fallback) {
  let chosen = current || fallback, models = [];
  const search = el("input", { type: "search", placeholder: "Search " + (kind === "image" ? "image" : "chat") + " models by name…", autocomplete: "off" });
  const list = el("select", { size: 8, class: "model-list", "aria-label": kind === "image" ? "Image model" : "Chat model" });
  const note = el("div", { class: "small muted" });
  const perMillion = (p) => p == null ? null : Number(p) === 0 ? "free" : "$" + (Number(p) * 1e6).toFixed(2);
  const price = (m) => kind === "image"
    ? (m.image != null && Number(m.image) > 0 ? "$" + Number(m.image).toFixed(3) + " per picture" : perMillion(m.prompt) && perMillion(m.prompt) !== "free" ? perMillion(m.prompt) + " per 1M tokens" : "")
    : m.prompt == null ? "" : perMillion(m.prompt) === "free" && perMillion(m.completion) === "free" ? "free" : perMillion(m.prompt) + " in / " + perMillion(m.completion) + " out per 1M tokens";
  const say = () => { note.textContent = "Chosen: " + chosen + (chosen === fallback ? " (the default)" : ""); };
  const fill = () => {
    const q = search.value.trim().toLowerCase();
    const shown = models.filter((m) => !q || m.id.toLowerCase().includes(q) || m.name.toLowerCase().includes(q));
    list.replaceChildren(...shown.map((m) => el("option", { value: m.id, text: m.name + (price(m) ? " · " + price(m) : "") })));
    list.value = chosen;
  };
  list.addEventListener("change", () => { chosen = list.value; say(); });
  search.addEventListener("input", fill);
  GET("ai/models?kind=" + kind).then((m) => {
    models = m;
    if (!models.some((x) => x.id === chosen)) models.unshift({ id: chosen, name: chosen + " (not in OpenRouter's list now)" });
    fill();
  }).catch((e) => { list.replaceWith(el("div", { class: "small warn-text", text: "OpenRouter's list of models couldn't be loaded: " + e.message })); });
  say();
  return { el: el("div", { class: "model-picker" }, search, list, note), value: () => chosen };
}

// Every chat on the server, newest first; a click shows it with its pictures. Removed = the child took it off their list.
function aiChatsCard() {
  const card = el("div", { class: "card", id: "aiChats" }, el("h3", { text: "Your children's chats" }));
  GET("ai/chats").then((chats) => {
    if (!chats.length) { card.append(el("p", { class: "small muted", text: "No chats yet." })); return; }
    card.append(el("table", { class: "ai-chats" },
      el("thead", {}, el("tr", {}, ...["Chat", "Who", "Last message"].map((h) => el("th", { text: h })))),
      el("tbody", {}, ...chats.map((c) => el("tr", {},
        el("td", {}, el("button", { class: "linkish", onclick: () => showChat(c.id) }, c.title), c.hidden ? el("span", { class: "chip warn", text: "removed by the child" }) : null),
        el("td", { text: (c.account || "?") + " on " + c.pcName }),
        el("td", { text: when(c.updated) }))))));
  }).catch((e) => card.append(el("p", { class: "small muted", text: e.message })));
  return card;
}

async function showChat(id) {
  let c;
  try { c = await GET("ai/chats/" + encodeURIComponent(id)); } catch (e) { toast(e.message); return; }
  const close = modal(c.title,
    el("p", { class: "small muted", text: (c.account || "?") + " on " + c.pcName + " · started " + new Date(c.created).toLocaleString() +
      (c.hidden ? " · removed by the child " + new Date(c.hidden).toLocaleString() : "") }),
    el("div", { class: "ai-transcript" }, ...c.messages.map((m) => el("div", { class: "ai-msg " + m.role },
      el("div", { class: "small muted", text: (m.role === "user" ? (c.account || "Child") : "AI") + " · " + new Date(m.at).toLocaleString() }),
      m.kind === "help" ? el("span", { class: "chip warn", text: "Pressed Help! in the Code Lab" }) : null,
      el("div", { class: "ai-text", text: m.text }),
      // The Code Lab: the program it sent with the child's message and that Run's output, or the program the AI put in it.
      m.code ? codeDetails(m.role === "user" ? "The program in the Code Lab" : "The program the AI put in the Code Lab", m.code) : null,
      m.output ? codeDetails("The output of the last Run", m.output) : null,
      ...m.images.map((img) => el("a", { href: API + "ai/images/" + encodeURIComponent(img.id), target: "_blank", rel: "noopener" },
        el("img", { src: API + "ai/images/" + encodeURIComponent(img.id), alt: img.prompt || "A picture the AI made", loading: "lazy" })))))),
    c.program ? codeDetails("The program in the Code Lab now", c.program) : null,
    el("div", { class: "row mt" }, el("button", { onclick: () => close() }, "Close")));
  close.box.classList.add("wide");
}

const codeDetails = (title, text) => el("details", { class: "ai-code" }, el("summary", { text: title }), el("pre", { text }));

// Settings › Notifications. Two levels: while a KidsCtrl tab is open the page shows notifications itself (any
// browser that allows them); with a certificate the browser trusts, Web Push brings them with the page closed, on
// computers and phones, with Allow / Say no buttons where the browser has them. Simple: without the certificate part.
function notificationsCard(s, simple) {
  const card = el("div", { class: "card" });
  const draw = async () => {
    let cfg;
    try { cfg = await GET("push"); } catch (e) { card.replaceChildren(cardTitle("Notifications", "notifications"), el("div", { class: "muted", text: e.message })); return; }
    state.pushOn = cfg.enabled;
    const sub = await pushSubscription(cfg);
    state.pushHere = !!sub && !cfg.contactProblem;
    const perm = "Notification" in window ? Notification.permission : "unsupported";
    const toggle = el("input", { type: "checkbox", id: "notifyToggle" });
    toggle.checked = cfg.enabled;
    toggle.addEventListener("change", async () => {
      try { await api("PUT", "push/enabled", { enabled: toggle.checked }); toast(toggle.checked ? "Browser notifications on" : "Browser notifications off"); draw(); }
      catch (e) { toast(e.message); toggle.checked = !toggle.checked; }
    });

    // This browser: what it can do, and the button that does it.
    const here = el("div", { class: "notify-here" });
    const say = (text, ...buttons) => here.replaceChildren(el("p", { class: "small", text }), ...(buttons.length ? [el("div", { class: "row" }, ...buttons)] : []));
    const subscribe = async () => {
      try {
        if ((await Notification.requestPermission()) !== "granted") {
          toast("Notifications are blocked. Click the crossed-out bell in the address bar, choose Allow, and try again.");
          return draw();
        }
        const fresh = await subscribePush(cfg.publicKey);
        await api("POST", "push/subscriptions", Object.assign(fresh.toJSON(), { userAgent: navigator.userAgent }));
        toast("Notifications on in this browser"); draw();
      } catch (e) { toast("Couldn't turn them on: " + e.message); }
    };
    const unsubscribe = async () => {
      try { await api("DELETE", "push/subscriptions?endpoint=" + encodeURIComponent(sub.endpoint)); await sub.unsubscribe(); toast("Off in this browser"); draw(); }
      catch (e) { toast(e.message); }
    };
    const addEmail = () => el("button", { class: "primary", onclick: () => { const f = $("accountEmail"); if (f) { f.scrollIntoView({ block: "center" }); f.focus(); } } }, "Add your email");
    if (perm === "unsupported") say("This browser can't show notifications.");
    else if (perm === "denied") say("This browser blocks notifications from KidsCtrl. Allow them in its site settings (the icon next to the address), then reload.");
    else if (sub && cfg.contactProblem) say("Paused: " + cfg.contactProblem, addEmail(), el("button", { onclick: unsubscribe }, "Turn off in this browser"));
    else if (sub) say("On, even when KidsCtrl is closed" + (/Firefox|Safari/.test(navigator.userAgent) && !/Chrome/.test(navigator.userAgent) ? ". Click one to answer it here." : ", with Allow and Say no buttons."),
      el("button", { onclick: unsubscribe }, "Turn off in this browser"));
    else if (state.sw && state.sw.pushManager && cfg.contactProblem) say(cfg.contactProblem, addEmail());
    else if (state.sw && state.sw.pushManager) say("This browser can get notifications even when KidsCtrl is closed.", el("button", { class: "primary", onclick: subscribe }, "Turn on in this browser"));
    else {
      const closed = simple ? " To get them when it's closed, see Settings › Notifications in the Advanced view." : " To get them when it's closed, this browser must trust the server's certificate (below).";
      if (perm === "granted") say("Notifications show while KidsCtrl is open." + closed);
      else say("Get notifications while KidsCtrl is open." + closed,
      el("button", { class: "primary", onclick: async () => { try { await Notification.requestPermission(); } catch { /* unsupported */ } draw(); } }, "Allow notifications"));
    }

    const browsers = cfg.subscriptions.length ? el("div", {}, ...cfg.subscriptions.map((b) => el("div", { class: "spread kv" },
      el("div", {}, el("div", { text: b.service + (sub && sub.endpoint === b.endpoint ? " · this browser" : "") }),
        el("div", { class: "small muted", text: shortAgent(b.userAgent) + " · added " + when(b.created) + (b.lastSent ? " · last notification " + when(b.lastSent) : "") }),
        b.lastError ? el("div", { class: "small warn-text", text: "Last try failed: " + b.lastError }) : null),
      el("button", { class: "small", onclick: async () => { try { await api("DELETE", "push/subscriptions?id=" + b.id); draw(); } catch (e) { toast(e.message); } } }, "Remove"))))
      : el("p", { class: "small muted", text: "No browsers yet." });

    const caUrl = "/download/kidsctrl-ca.crt";
    const address = "https://" + (s.serverAddress || location.host) + "/";
    const cert = simple ? null : cfg.selfSigned ? el("details", { class: "mt" }, el("summary", { text: "Notifications when KidsCtrl is closed: trust this server's certificate" }),
      el("p", { class: "small", text: "Browsers only send notifications in the background for sites they trust. Install this server's certificate once on each computer or phone, then open KidsCtrl at " + address + "." }),
      el("div", { class: "row" }, el("a", { class: "button", href: caUrl, download: "kidsctrl-ca.crt" }, "Download the certificate"),
        el("span", { class: "small muted code", text: "SHA-256 " + (cfg.caFingerprint || "") })),
      el("ul", { class: "small steps-list" },
        el("li", { text: "Windows: open the file › Install Certificate › Local Machine › Place all certificates in: Trusted Root Certification Authorities. Restart the browser (Chrome, Edge and Firefox use it)." }),
        el("li", { text: "Mac: open the file (Keychain Access), double-click the certificate › Trust › When using this certificate: Always Trust." }),
        el("li", { text: "iPhone/iPad: open " + address + "download/kidsctrl-ca.crt in Safari › Allow › Settings › Profile Downloaded › Install; then Settings › General › About › Certificate Trust Settings › turn it on. Add KidsCtrl to the Home Screen (Share › Add to Home Screen): iPhones send web notifications only to apps there." }),
        el("li", { text: "Android: Settings › Security › More security settings › Encryption & credentials › Install a certificate › CA certificate, and pick the file." })),
      el("p", { class: "small muted", text: "Or start the server with a trusted certificate (--cert and --key, e.g. from Let's Encrypt)." }))
      : el("p", { class: "small muted", text: "With a Cloudflare Origin CA certificate, open KidsCtrl at its Cloudflare address to get notifications in the background." });

    card.replaceChildren(...[cardTitle("Notifications", simple ? "notificationsSimple" : "notifications"),
      el("p", { class: "small muted", text: "Requests, new programs and alerts appear under the bell in the top bar. They can also show as browser notifications." }),
      el("label", { class: "row utility", for: "notifyToggle" }, toggle, el("span", {}, el("strong", { text: "Browser notifications" }),
        el("div", { class: "small muted", text: "In every browser where you turn them on." }))),
      cfg.enabled ? here : null,
      cfg.enabled ? el("h4", { text: "Browsers with notifications when KidsCtrl is closed" }) : null,
      cfg.enabled ? browsers : null,
      cfg.enabled ? el("div", { class: "row mt" }, el("button", {
        onclick: async (ev) => {
          const button = ev.currentTarget;
          button.disabled = true;
          try {
            const r = await api("POST", "push/test");
            const failed = r.pushes.filter((p) => !p.ok);
            toast(!r.browsers ? "Sent: it shows under the bell" + (Notification.permission === "granted" ? " and as a notification here" : "")
              : !failed.length ? "Sent to " + plural(r.browsers, "browser")
              : "Sent to " + (r.browsers - failed.length) + " of " + plural(r.browsers, "browser") + (failed.some((p) => p.removed)
                ? ". " + failed.filter((p) => p.removed).map((p) => p.service).join(", ") + " no longer had a subscription and was removed."
                : ": the list below says why."));
            pollNotifications(); draw();
          } catch (e) { toast(e.message); button.disabled = false; }
        },
      }, "Send a test notification")) : null,
      cert].filter(Boolean));   // replaceChildren would show a null as the text "null"
  };
  card.append(cardTitle("Notifications", simple ? "notificationsSimple" : "notifications"), el("div", { class: "small muted", text: "Loading…" }));
  draw();
  return card;
}

// A push subscription's key (base64url) as the bytes PushManager.subscribe wants.
function b64urlBytes(text) {
  const b64 = text.replace(/-/g, "+").replace(/_/g, "/").padEnd(Math.ceil(text.length / 4) * 4, "=");
  return Uint8Array.from(atob(b64), (c) => c.charCodeAt(0));
}

// "Mozilla/5.0 (Windows NT 10.0; ...) ... Edg/140" -> "Edge on Windows".
function shortAgent(ua) {
  if (!ua) return "a browser";
  const browser = /Edg\//.test(ua) ? "Edge" : /Firefox\//.test(ua) ? "Firefox" : /Chrome\//.test(ua) ? "Chrome" : /Safari\//.test(ua) ? "Safari" : "A browser";
  const os = /Android/.test(ua) ? "Android" : /iPhone|iPad/.test(ua) ? "iPhone/iPad" : /Windows/.test(ua) ? "Windows" : /Mac OS X/.test(ua) ? "Mac" : /Linux/.test(ua) ? "Linux" : "";
  return browser + (os ? " on " + os : "");
}

// Settings › Downloads: what the child's PC downloads, from this server's public /download page.
function downloadsCard(s) {
  const list = el("div", {}, el("div", { class: "small muted", text: "Loading…" }));
  const url = "https://" + (s.serverAddress || location.host) + "/download";
  (async () => {
    let data;
    try { data = await (await fetch("/download/files")).json(); } catch (e) { list.replaceChildren(el("div", { class: "small muted", text: e.message })); return; }
    list.replaceChildren(...(data.files.length ? data.files.map((f) => el("div", { class: "spread kv" },
      el("div", {}, el("div", { text: f.title }), el("div", { class: "small muted code", text: f.name + " · " + (f.size < 1048576 ? Math.max(1, Math.round(f.size / 1024)) + " KB" : (f.size / 1048576).toFixed(0) + " MB") + (f.kind === "extension" && !f.signed ? " · not signed by Mozilla" : "") })),
      el("a", { class: "button", href: f.url, text: "Download" })))
      : [el("div", { class: "small muted", text: "No downloads on this server." })]));
  })();
  return el("div", { class: "card" }, cardTitle("Downloads", "downloads"),
    el("p", { class: "small muted" }, "Open ", el("a", { href: "/download", target: "_blank", rel: "noopener", class: "code", text: url }),
      " on the child's PC to install KidsCtrl. No sign-in needed."),
    list);
}

// Settings › KidsCtrl updates (Advanced view): the server updates KidsCtrl on every PC to its own version, once nobody
// uses the PC or at downtime. On by default; off takes back the requests PCs haven't carried out yet.
function autoUpdateCard(s) {
  const on = el("input", { type: "checkbox" });
  on.checked = !!s.autoUpdate;
  on.addEventListener("change", async () => {
    try { await api("PATCH", "server-settings", { autoUpdate: on.checked }); toast(on.checked ? "Automatic updates are on" : "Automatic updates are off"); redrawSettings(); }
    catch (e) { on.checked = !on.checked; toast(e.message); }
  });
  return el("div", { class: "card" }, cardTitle("KidsCtrl updates", "clientUpdates"),
    el("label", { class: "row" }, on, el("span", { text: "Update KidsCtrl on every PC to this server's version, " + s.serverVersion })),
    el("p", { class: "small muted", text: "A PC updates when nobody used it for 15 minutes, or at downtime. KidsCtrl restarts there for a moment." }),
    s.autoUpdate && s.autoUpdateProblem ? el("div", { class: "warnbox", text: s.autoUpdateProblem + " PCs are not updated." }) : null);
}

// Saving a new sign-in email asks for the password: password resets go to that email.
function emailDialog(email) {
  const pw = el("input", { type: "password", autocomplete: "current-password" });
  const msg = el("div", { class: "small msg-error" });
  const close = modal("Sign in with " + email,
    el("p", { class: "small muted", text: "From now on you sign in with this email." }),
    el("label", { class: "field" }, el("span", { text: "Your password" }), pw),
    msg,
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: async () => {
        msg.textContent = "";
        try { await api("PATCH", "account", { email, password: pw.value }); close(); state.email = email; toast("Saved"); refreshStatus(); redrawSettings(); }
        catch (e) { msg.textContent = e.message; }
      } }, "Save email"),
      el("button", { onclick: () => close() }, "Cancel")));
}

// Settings › Parents: every parent who can sign in here (all of them can change everything), invite one, remove one.
async function parentsCard() {
  let p;
  try { p = await GET("parents"); } catch (e) { return el("div", { class: "card muted", text: e.message }); }
  const email = el("input", { type: "email", autocapitalize: "none", spellcheck: "false", placeholder: "another.parent@example.com" });
  const invite = async (address) => {
    try { await api("POST", "parents", { email: address }); toast("Invitation sent to " + address); redrawSettings(); }
    catch (e) { toast(e.message); }
  };
  const remove = (x) => confirmDialog("Remove " + x.email + "?", x.email + " can't sign in here any more. Their notifications and browsers are removed too.",
    "Remove", async () => { try { await api("DELETE", "parents/" + x.id); toast("Removed " + x.email); redrawSettings(); } catch (e) { toast(e.message); } }, { danger: true });
  return el("div", { class: "card" }, cardTitle("Parents", "parents"),
    ...p.parents.map((x) => el("div", { class: "approw" },
      el("span", { class: "grow" }, el("b", { text: x.email }), el("br"),
        el("span", { class: "small muted", text: x.me ? "You" : x.invited ? "Invited, has not chosen a password yet" : "Since " + new Date(x.created).toLocaleDateString() })),
      x.invited && p.canInvite ? el("button", { class: "small", onclick: () => invite(x.email) }, "Send again") : null,
      x.me ? null : el("button", { class: "small", onclick: () => remove(x) }, "Remove…"))),
    p.canInvite
      ? el("div", { class: "row mt" }, email, el("button", { class: "primary", onclick: () => email.value.trim() && invite(email.value.trim()) }, "Invite"))
      : el("p", { class: "small muted", text: "This server can't send email, so it can't invite. On the server, run: kidsctrl-server set-password --email <their email> --password <a password>" }));
}

function passwordDialog() {
  const cur = el("input", { type: "password", autocomplete: "current-password" });
  const pw = el("input", { type: "password", autocomplete: "new-password" });
  const pw2 = el("input", { type: "password", autocomplete: "new-password" });
  const msg = el("div", { class: "small msg-error" });
  const close = modal("Change your password",
    el("label", { class: "field" }, el("span", { text: "Current password" }), cur),
    el("label", { class: "field" }, el("span", { text: "New password (at least 8 characters)" }), pw),
    el("label", { class: "field" }, el("span", { text: "New password again" }), pw2),
    msg,
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: async () => {
        msg.textContent = "";
        if (pw.value !== pw2.value) { msg.textContent = "The two new passwords don't match."; return; }
        try { await api("POST", "account/password", { current: cur.value, password: pw.value }); close(); toast("Password changed"); }
        catch (e) { msg.textContent = e.message; }
      } }, "Change password"),
      el("button", { onclick: () => close() }, "Cancel")));
}

// Settings › Your account › Two-step sign-in. The server makes the secret. The page shows it as a QR code (drawn here,
// so it goes nowhere else) and as a key to type, and turns it on with the password and the app's first code.
async function mfaOnDialog() {
  let setup;
  try {
    if (!window.qrcode) await new Promise((ok, fail) => document.head.append(el("script", { src: "qrcode.js", onload: ok,
      onerror: () => fail(new Error("The QR code didn't load. Reload the page and try again.")) })));
    setup = await api("POST", "account/mfa/start");
  } catch (e) { toast(e.message); return; }
  const code = el("input", { type: "text", inputmode: "numeric", autocomplete: "one-time-code", maxlength: "7", spellcheck: "false", placeholder: "123456" });
  const pw = el("input", { type: "password", autocomplete: "current-password" });
  const msg = el("div", { class: "small msg-error" });
  const close = modal("Turn on two-step sign-in",
    el("p", { class: "small muted", text: "Scan this QR code with an authenticator app, for example Google Authenticator, Microsoft Authenticator or your password manager. From then on, you sign in with your password and the 6-digit code that the app shows." }),
    el("a", { href: setup.uri, title: "On a phone, tap to open your authenticator app" }, qrSvg(setup.uri)),
    el("p", { class: "small muted" }, "On a phone, tap the QR code: many authenticator apps open it. Or type this key into the app: ",
      el("code", { text: setup.key.match(/.{1,4}/g).join(" ") })),
    el("label", { class: "field" }, el("span", { text: "The code that the app shows now" }), code),
    el("label", { class: "field" }, el("span", { text: "Your password" }), pw),
    msg,
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: async () => {
        msg.textContent = "";
        try { await api("POST", "account/mfa", { password: pw.value, code: code.value.trim() }); close(); toast("Two-step sign-in is on"); redrawSettings(); }
        catch (e) { msg.textContent = e.message; }
      } }, "Turn on"),
      el("button", { onclick: () => close() }, "Cancel")));
  code.focus();
}

function mfaOffDialog() {
  const pw = el("input", { type: "password", autocomplete: "current-password" });
  const msg = el("div", { class: "small msg-error" });
  const close = modal("Turn off two-step sign-in",
    el("p", { class: "small muted", text: "You then sign in with your password only. Every other browser must sign in again." }),
    el("label", { class: "field" }, el("span", { text: "Your password" }), pw),
    msg,
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: async () => {
        msg.textContent = "";
        try { await api("POST", "account/mfa/off", { password: pw.value }); close(); toast("Two-step sign-in is off"); redrawSettings(); }
        catch (e) { msg.textContent = e.message; }
      } }, "Turn off"),
      el("button", { onclick: () => close() }, "Cancel")));
  pw.focus();
}

// The QR code as SVG, from qrcode.js's grid of modules. Its own SVG has style attributes, which the CSP refuses.
function qrSvg(text) {
  const qr = qrcode(0, "M");
  qr.addData(text);
  qr.make();
  const n = qr.getModuleCount(), ns = "http://www.w3.org/2000/svg", q = 4;   // q: the quiet zone that scanners need
  let d = "";
  for (let r = 0; r < n; r++) for (let c = 0; c < n; c++) if (qr.isDark(r, c)) d += `M${c + q} ${r + q}h1v1h-1z`;
  const svg = document.createElementNS(ns, "svg"), bg = document.createElementNS(ns, "rect"), dots = document.createElementNS(ns, "path");
  for (const [k, v] of [["viewBox", `0 0 ${n + 2 * q} ${n + 2 * q}`], ["class", "qr"], ["role", "img"], ["aria-label", "QR code for your authenticator app"], ["shape-rendering", "crispEdges"]]) svg.setAttribute(k, v);
  for (const [k, v] of [["width", "100%"], ["height", "100%"], ["fill", "#fff"]]) bg.setAttribute(k, v);
  dots.setAttribute("d", d);
  dots.setAttribute("fill", "#000");
  svg.append(bg, dots);
  return svg;
}

// ---- status bar: server, PCs online, problems, the server's clock ---------------------
function startStatusPoll() {
  stopStatusPoll();
  $("statusbar").classList.remove("hidden");
  refreshStatus();
  state.statusTimer = setInterval(refreshStatus, 15000);
  state.clockTimer = setInterval(drawClock, 1000);
}

function stopStatusPoll() {
  if (state.statusTimer) { clearInterval(state.statusTimer); state.statusTimer = null; }
  if (state.clockTimer) { clearInterval(state.clockTimer); state.clockTimer = null; }
  $("statusbar").classList.add("hidden");
}

async function refreshStatus() {
  let s;
  try { s = await GET("status"); }
  catch (e) {
    if (e.message === "Signed out") return;
    const server = $("sbServer"); clear(server);
    server.append(el("span", { class: "dot err" }), " Server not answering");
    return;
  }
  state.serverStatus = s;
  state.clockOffset = new Date(s.serverTime).getTime() - Date.now();
  const serverErrors = s.problems.filter((p) => p.level === "error" && !p.deviceId);
  const server = $("sbServer"); clear(server);
  server.append(el("span", { class: "dot " + (serverErrors.length ? "err" : "on") }), serverErrors.length ? " Server: " + plural(serverErrors.length, "problem") : " Server OK");
  const pcs = $("sbPcs"); clear(pcs);
  pcs.title = "Online: checked in within the last 30 minutes";
  pcs.append(s.pcsTotal ? s.pcsOnline + " of " + plural(s.pcsTotal, "PC") + " online" : "No PCs yet");
  state.familyWeek = s.week || null;
  const pcsNav = $("railPcs"); clear(pcsNav);
  for (const pc of s.pcs || [])
    pcsNav.append(el("a", { class: "railpc", href: pcAddress(pc.id), "data-pc": pc.id },
      el("span", { class: "dot " + (pc.online ? "on" : "off"), "aria-hidden": "true" }),
      el("span", { class: "railpc-name" }, pc.name, el("small", { text: pc.online ? "Online" : "Offline" }))));
  markRailPc();
  const user = $("sbUser"); clear(user);
  user.append("Signed in as " + state.email + " · ", el("a", { href: "#", onclick: (e) => { e.preventDefault(); signOut(); } }, "Sign out"));
  $("rulesReview").classList.toggle("hidden", !s.problems.some((p) => p.page === "house/rules"));   // kept blocks to review
  if (state.onb && state.onb.show) refreshOnb();
  const box = $("sbProblems"); clear(box);
  box.classList.toggle("error", s.problems.some((p) => p.level === "error"));
  if (s.problems.length)
    box.append(el("a", { href: "#", title: s.problems.map((p) => p.text).join("\n"), onclick: (e) => { e.preventDefault(); problemsDialog(); } },
      "⚠ " + s.problems[0].text + (s.problems.length > 1 ? " (+" + (s.problems.length - 1) + " more)" : "")));
  drawClock();
  $("sbVersion").textContent = "KidsCtrl " + s.version;
}

// The family's clock in the sidebar: the time on the family's time zone, today's day ribbon (with synced settings, where
// the schedule is the family's) and when downtime starts or ends. The ribbon redraws once a minute.
function drawClock() {
  const s = state.serverStatus;
  if (!s) return;
  const t = familyTime(new Date(Date.now() + state.clockOffset), s.timeZone);
  $("sbClock").textContent = t.time;
  $("sbClock").title = "The family's time zone: " + s.timeZone;
  $("clockDate").textContent = t.date;
  const key = t.day * 1440 + t.min + JSON.stringify(state.familyWeek);
  if (state.clockKey === key) return;
  state.clockKey = key;
  const box = $("clockRibbon"), next = $("clockNext");
  clear(box); clear(next);
  if (!state.familyWeek) return;
  const slots = weekToSlots(state.familyWeek), n = nextChange(slots, t.day, t.min);
  const at = n.days === null ? "" : (n.days === 0 ? "" : n.days === 1 ? "tomorrow " : DT_DAY_NAMES[(t.day + n.days) % 7] + " ") + clockLabel(n.min);
  const first = n.days === null ? (n.can ? "No downtime this week" : "Downtime all week") : n.can ? "Downtime at " + at : "Downtime now, until " + at;
  box.append(ribbon(slots[t.day], null, t.min, "Today. " + first));
  next.append(el("div", { text: first }), n.days === null ? null : el("div", { class: "clock-in", text: "in " + dur(n.inMin * 60) }));
}

// A moment on the family's clock: weekday (0 = Monday), minute of the day, and the time and date for people.
function familyTime(date, tz) {
  const p = {};
  try { for (const x of new Intl.DateTimeFormat("en-US", { timeZone: tz, weekday: "short", hour: "numeric", minute: "numeric", hourCycle: "h23" }).formatToParts(date)) p[x.type] = x.value; }
  catch { /* an unknown zone: this browser's clock */ }
  const fmt = (o) => { try { return new Intl.DateTimeFormat(undefined, { timeZone: tz, ...o }).format(date); } catch { return new Intl.DateTimeFormat(undefined, o).format(date); } };
  const day = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"].indexOf(p.weekday);
  return { day: day < 0 ? (date.getDay() + 6) % 7 : day, min: p.hour === undefined ? date.getHours() * 60 + date.getMinutes() : (Number(p.hour) % 24) * 60 + Number(p.minute),
    time: fmt({ hour: "numeric", minute: "2-digit" }), date: fmt({ weekday: "long", month: "long", day: "numeric" }) };
}

// When the schedule next changes from `day`/`min` (both on the schedule's clock): can = the PC can be used now, days =
// how many days ahead (null: no change all week), min = the minute of that day, inMin = minutes from now.
function nextChange(slots, day, min) {
  const can = (i) => slots[Math.floor(i / DT_SLOTS) % 7][i % DT_SLOTS];
  const start = day * DT_SLOTS + Math.floor(min / 15), now = can(start);
  for (let i = start + 1; i < start + 7 * DT_SLOTS; i++)
    if (can(i) !== now) return { can: now, days: Math.floor(i / DT_SLOTS) - day, min: (i % DT_SLOTS) * 15, inMin: i * 15 - (day * 1440 + min) };
  return { can: now, days: null };
}

// The day ribbon: one day of 24 hours, the times it can be used (sun) over downtime (dusk), the minutes used in each
// hour as bars (dark; tangerine during downtime) and a tangerine mark at `nowMin`. `row` is a day of weekToSlots().
function ribbon(row, use, nowMin, label) {
  const box = el("div", { class: "rib", role: label ? "img" : null, "aria-label": label || null, "aria-hidden": label ? null : "true" });
  const at = (m) => (m / 1440 * 100) + "%";
  const part = (cls, left, width, height) => { const s = el("span", { class: cls }); s.style.left = at(left); s.style.width = at(width); if (height) s.style.height = height; box.append(s); };
  for (const [a, b] of dayWindows(row)) part("dy", a, b - a);
  (use || []).forEach((m, h) => { if (m > 0) part("u" + (row[h * 4 + 2] ? "" : " late"), h * 60 + 5, 50, Math.max(14, Math.min(100, m / 60 * 100)) + "%"); });
  if (nowMin != null) { const s = el("span", { class: "now" }); s.style.left = at(nowMin); box.append(s); }
  return box;
}

function problemsDialog() {
  const problems = (state.serverStatus && state.serverStatus.problems) || [];
  const close = modal("Needs your attention",
    ...problems.map((p) => el("div", { class: "problem-row spread" },
      el("span", { class: p.level === "error" ? "msg-error" : "warn-text", text: p.text }),
      p.deviceId ? el("button", { class: "small", onclick: () => { close(); renderDevice(p.deviceId); } }, "Open PC")
        : p.page ? el("button", { class: "small", onclick: () => { close(); route("#/" + p.page, { push: true }); } }, "Open") : null)),
    el("div", { class: "row mt" }, el("button", { onclick: () => close() }, "Close")));
}

async function signOut() {
  try { await api("POST", "logout"); } catch { /* signed out anyway */ }
  history.replaceState(null, "", location.pathname);   // the next sign-in starts at All PCs
  state.address = null;
  renderLogin();
}

// ---- notifications: the bell, its panel, the Notifications page and each PC's tab -----------------------------------
// The server keeps every notification (a child's request, new programs, an alert, a PC on another time zone). Most wait
// for an answer ("Needs your answer") and stay at the top until it comes, from any channel. The bell counts the unread
// ones: red when there are some, ringing when a new one arrives, with a dot while something still waits for an answer.
// See DESIGN.md, "Notifications".

function startNotificationPoll() {
  stopNotificationPoll();
  pollNotifications();
  state.notifTimer = setInterval(pollNotifications, 5000);
}

function stopNotificationPoll() {
  if (state.notifTimer) { clearInterval(state.notifTimer); state.notifTimer = null; }
}

async function pollNotifications() {
  let sum;
  try { sum = await GET("notifications/summary"); } catch { return; /* next poll */ }
  const first = state.notif === null;
  const seen = first ? new Map() : state.notif.seen;
  const fresh = sum.latest.filter((n) => seen.get(n.id) !== n.updated);
  for (const n of sum.latest) seen.set(n.id, n.updated);
  state.notif = { unread: sum.unread, open: sum.open, seen };
  drawBell(sum.unread, sum.open, !first && fresh.length > 0);
  // Something new while the page is open: a browser notification, unless this browser gets them pushed (the service
  // worker shows those), and the open panel or list follows.
  if (!first && fresh.length) {
    for (const n of fresh) pageNotification(n);
    if (!$("bellPanel").classList.contains("hidden")) drawBellPanel(false);
    if (state.view === "notifications" && state.refreshNotifications) state.refreshNotifications();
  }
}

// The bell: the unread count on it, red while there are unread ones, a dot while something waits for an answer.
function drawBell(unread, open, ring) {
  const bell = $("bellBtn"), count = $("bellCount");
  count.textContent = unread > 99 ? "99+" : String(unread);
  count.classList.toggle("hidden", unread === 0);
  bell.classList.toggle("unread", unread > 0);
  bell.classList.toggle("waiting", unread === 0 && open > 0);
  bell.setAttribute("aria-label", "Notifications: " + unread + " unread" + (open ? ", " + open + " waiting for your answer" : ""));
  bell.title = unread ? plural(unread, "unread notification") + (open ? " · " + open + " waiting for your answer" : "")
    : open ? plural(open, "notification") + " waiting for your answer" : "Notifications";
  if (ring) { bell.classList.remove("ring"); void bell.offsetWidth; bell.classList.add("ring"); }
}

// A browser notification for a new one while a KidsCtrl tab is open (level 1). Clicking it opens it here.
function pageNotification(n) {
  if (!state.pushOn || state.pushHere || !("Notification" in window) || Notification.permission !== "granted") return;
  const opts = { body: n.body || "", tag: n.id, requireInteraction: n.open, icon: "/icon-192.png", data: { id: n.id, url: "/#n=" + n.id },
    actions: state.sw ? n.actions.filter((a) => a.quick).slice(0, 2).map((a) => ({ action: a.id, title: a.label })) : undefined };
  try {
    if (state.sw) state.sw.showNotification(n.title, opts);   // the service worker handles the click (and buttons)
    else {
      const shown = new Notification(n.title, opts);
      shown.onclick = () => { window.focus(); markRead([n.id], "browser"); renderNotifications({ highlight: n.id }); shown.close(); };
    }
    api("POST", "notifications/" + n.id + "/delivered", { via: "browser" }).catch(() => {});
  } catch { /* the browser refused: the bell still shows it */ }
}

function markRead(ids, via) {
  if (!ids.length) return Promise.resolve();
  return api("POST", "notifications/read", { ids, via }).then(pollNotifications).catch(() => {});
}

// The panel under the bell: what waits for an answer, then the latest. Opening it reads what it shows.
function toggleBellPanel() {
  const panel = $("bellPanel");
  if (panel.classList.contains("hidden")) drawBellPanel(true); else closeBellPanel();
}
function closeBellPanel() { $("bellPanel").classList.add("hidden"); $("bellBtn").setAttribute("aria-expanded", "false"); }

async function drawBellPanel(opening) {
  const panel = $("bellPanel");
  let list;
  try { list = await GET("notifications?limit=12"); } catch (e) { return toast(e.message); }
  const open = list.filter((n) => n.open), rest = list.filter((n) => !n.open);
  panel.replaceChildren(
    el("div", { class: "spread bell-head" }, el("strong", { text: "Notifications" }),
      el("div", { class: "row" },
        el("button", { class: "small", onclick: async () => { await api("POST", "notifications/read", { all: true, via: "panel" }); drawBellPanel(false); pollNotifications(); } }, "Mark all read"))),
    open.length ? el("div", { class: "bell-section", text: "Needs your answer (" + open.length + ")" }) : null,
    ...open.map((n) => notifCard(n, { compact: true, via: "panel", onDone: () => drawBellPanel(false) })),
    rest.length ? el("div", { class: "bell-section", text: "Latest" }) : null,
    ...rest.map((n) => notifCard(n, { compact: true, via: "panel", onDone: () => drawBellPanel(false) })),
    list.length ? null : el("p", { class: "muted small", text: "Nothing yet. Requests, new programs and alerts show up here." }),
    el("div", { class: "bell-foot" }, el("a", { href: "#", onclick: (e) => { e.preventDefault(); closeBellPanel(); renderNotifications(); } }, "See all notifications")));
  if (opening) {
    panel.classList.remove("hidden");
    $("bellBtn").setAttribute("aria-expanded", "true");
  }
  // What the parent just saw counts as read (it keeps its "unread" look until the panel is drawn again).
  markRead(list.filter((n) => !n.read).map((n) => n.id), "panel");
}

document.addEventListener("click", (e) => {
  const panel = $("bellPanel");
  if (!panel.classList.contains("hidden") && !e.target.closest(".bell-wrap") && !e.target.closest(".modal-back")) closeBellPanel();
});

const NOTIF_ICONS = { request: "?", newPrograms: "+", alert: "!", timeZone: "◷", info: "i", test: "✓", temporaryAllow: "⏱" };
const RESOLUTIONS = { approved: "allowed", denied: "said no", reviewed: "reviewed", fixed: "fixed", ruleMade: "rule made", keptTemporary: "kept temporary" };
const VIA = { panel: "in the bell", page: "on the Notifications page", tab: "on the PC's page", browser: "in a browser notification", push: "in a browser notification" };

// One notification, with its buttons. compact: the bell's panel. via: where the parent is (recorded when they act).
function notifCard(n, { compact = false, via = "page", highlight = false, onDone = () => {} } = {}) {
  const r = n.request;
  const done = async (promise, okText) => {
    try { const res = await promise; toast((res && res.message) || okText); }
    catch (e) { toast(e.message); }
    pollNotifications(); onDone();
  };
  const act = (a) => done(api("POST", "notifications/" + n.id + "/act", { action: a.id, via }), "Done");
  const buttons = [];
  for (const a of n.actions) {
    let onclick = () => act(a);
    if (a.id === "choose" && r) onclick = () => approveRequest(r, onDone);
    if (a.id === "review" && n.target.deviceId) onclick = () => { closeBellPanel(); markRead([n.id], via); openPrograms(n.target.deviceId); };
    if (a.id === "deny" && r && !compact) onclick = () => denyRequest(r, onDone);
    if (a.id === "allowRule" && r && r.program) onclick = () => {
      closeBellPanel(); markRead([n.id], via);
      const program = { path: r.program.path, title: r.program.title, on: [{ deviceId: r.deviceId, path: r.program.path }] };
      decideProgram(state.sync ? sharedScope() : pcScope(r.deviceId), program, "allow", () => act({ id: "ruleMade" }));
    };
    buttons.push(el("button", { class: "small" + (a.primary ? " primary" : "") + (a.danger ? " danger" : ""), onclick }, a.id === "deny" && !compact ? "Say no…" : a.label));
  }
  if (r && r.kind === "unlock" && n.open && !compact) buttons.splice(1, 0, el("button", { class: "small", onclick: () => approveUnlock(r, onDone) }, "Allow…"));
  const open = () => {
    closeBellPanel();
    markRead([n.id], via);
    if (n.target.view === "pc" && n.target.deviceId && n.target.tab === "programs") openPrograms(n.target.deviceId);
    else if (n.target.view === "pc" && n.target.deviceId) renderDevice(n.target.deviceId, n.target.tab || "overview");
    else renderNotifications({ highlight: n.id });
  };
  const meta = [n.deviceName, when(n.updated)].filter(Boolean).join(" · ");
  const resolution = n.resolution === "approved" && r && r.until ? "allowed until " + untilText(r.until) + (r.onPc ? " (parent password)" : "")
    : RESOLUTIONS[n.resolution] || n.resolution;
  const status = n.resolution ? el("span", { class: "chip " + (n.resolution === "denied" ? "block" : "ok"), text: resolution })
    : n.open && !compact ? el("span", { class: "chip warn", text: "needs your answer" }) : null;
  return el("div", { class: "notif" + (n.read ? "" : " unread") + (n.open ? " open" : "") + (highlight ? " highlight" : "") + (compact ? " compact" : ""), "data-id": n.id },
    el("span", { class: "notif-icon k-" + n.kind, "aria-hidden": "true", text: NOTIF_ICONS[n.kind] || "•" }),
    el("div", { class: "notif-main" },
      el("a", { href: "#", class: "notif-title", onclick: (e) => { e.preventDefault(); open(); } }, n.title),
      n.body ? el("div", { class: "small notif-body", text: n.body }) : null,
      r && r.kind === "youtube" && r.youTube && !compact ? youTubeFacts(r) : null,
      el("div", { class: "small muted row notif-meta" }, meta, status,
        !compact && n.readAt ? el("span", { text: "· read " + when(n.readAt) + " " + (VIA[n.readVia] || "") }) : null,
        !compact && !n.readAt && n.deliveredAt ? el("span", { text: "· shown " + when(n.deliveredAt) + " " + (VIA[n.deliveredVia] || "") }) : null),
      buttons.length ? el("div", { class: "row notif-actions" }, ...buttons) : null));
}

// A YouTube request: the video's picture, title and channel (the picture comes from YouTube's image server).
function youTubeFacts(r) {
  const y = r.youTube;
  return el("div", { class: "yt-facts" },
    el("a", { href: "https://www.youtube.com/watch?v=" + encodeURIComponent(y.videoId), target: "_blank", rel: "noopener noreferrer", class: "small" },
      "Open the video on YouTube"),
    el("span", { class: "small muted", text: " · channel " + (y.channelName || y.channelHandle || y.channelId || "unknown") +
      (r.channelMode === "allowlist" ? " (not on the allowed list)" : r.channelMode === "blocklist" ? " (on the blocked list)" : "") }));
}

// The Notifications page (all PCs): what waits for an answer first, then everything else, newest first.
const NOTIF_FILTERS = ["all", "open", "questions", "unread"];
async function renderNotifications({ filter = "all", highlight = null } = {}) {
  const v = beginView("notifications", "#/notifications" + (filter === "all" ? "" : "/" + filter));
  const box = el("div", {});
  let shown = 30;
  const draw = async () => {
    let list;
    try { list = await GET("notifications?filter=" + filter + "&limit=" + shown); } catch (e) { return toast(e.message); }
    if (!v.alive()) return;
    box.replaceChildren(notifList(list, { via: "page", highlight, onDone: draw, more: list.length >= shown ? () => { shown += 30; draw(); } : null }));
    markRead(list.filter((n) => !n.read).map((n) => n.id), "page");
  };
  const seg = el("div", { class: "seg" }, ...[["all", "All"], ["open", "Needs your answer"], ["questions", "Questions"], ["unread", "Unread"]].map(([f, label]) =>
    el("button", { class: f === filter ? "active" : "", "aria-pressed": String(f === filter), onclick: () => renderNotifications({ filter: f }) }, label)));
  show(el("div", {},
    el("div", { class: "spread" }, el("h2", { text: "Notifications" }),
      el("button", { class: "small", onclick: async () => { await api("POST", "notifications/read", { all: true, via: "page" }); draw(); pollNotifications(); } }, "Mark all read")),
    el("div", { class: "filters" }, seg, el("span", { class: "small muted", text: filter === "questions"
      ? "Your children's questions from every PC, today's and earlier, with your answers." : "Requests, new programs and alerts from every PC." })),
    box));
  state.refreshNotifications = draw;
  await draw();
  if (highlight) { const card = box.querySelector('[data-id="' + CSS.escape(highlight) + '"]'); if (card) card.scrollIntoView({ block: "center" }); }
  v.every(10000, draw);
}

// A PC's Notifications tab: the same list for that PC.
async function tabNotifications(id, device, body) {
  let list;
  try { list = await GET("notifications?deviceId=" + encodeURIComponent(id) + "&limit=50"); } catch (e) { body.append(el("div", { class: "card muted", text: e.message })); return; }
  body.append(notifList(list, { via: "tab", onDone: () => renderDevice(id, "notifications") }));
  markRead(list.filter((n) => !n.read).map((n) => n.id), "tab");
}

function notifList(list, { via, highlight = null, onDone, more = null }) {
  const open = list.filter((n) => n.open), rest = list.filter((n) => !n.open);
  return el("div", {},
    el("h3", { text: "Needs your answer" + (open.length ? " (" + open.length + ")" : "") }),
    open.length ? el("div", { class: "card notif-list" }, ...open.map((n) => notifCard(n, { via, highlight: n.id === highlight, onDone })))
      : el("div", { class: "card muted", text: "Nothing waits for your answer." }),
    el("h3", { text: "Earlier" }),
    rest.length ? el("div", { class: "card notif-list" }, ...rest.map((n) => notifCard(n, { via, highlight: n.id === highlight, onDone })))
      : el("div", { class: "card muted", text: "No other notifications." }),
    more ? el("div", { class: "row mt" }, el("button", { onclick: more }, "Show older")) : null);
}

// ---- browser notifications: the service worker (Web Push, buttons) --------------------------------------------------
// A service worker needs a certificate the browser trusts. With the server's own certificate untrusted, registering
// fails and the page shows notifications itself while a tab is open (no buttons, nothing when closed).
async function registerServiceWorker() {
  if (!("serviceWorker" in navigator)) { state.swError = "This browser has no service workers."; return; }
  try {
    state.sw = await navigator.serviceWorker.register("/sw.js");
    state.swError = null;
  } catch (e) { state.sw = null; state.swError = e.message || String(e); }
  try {
    const cfg = await GET("push");
    state.pushOn = cfg.enabled;
    state.pushHere = !!(await pushSubscription(cfg)) && !cfg.contactProblem;
  } catch { /* keep the defaults */ }
}

// This browser's push subscription if the server sends to it: made with the server's key and on this parent's list.
// One made for an earlier server at this address (a server set up again from scratch has a new key and an empty list)
// can never get a notification from this one, so it is dropped. One with this key that the list doesn't have (removed
// there, or another parent's) is kept: "Turn on in this browser" adds it to this parent's list.
async function pushSubscription(cfg) {
  const sub = state.sw && state.sw.pushManager ? await state.sw.pushManager.getSubscription().catch(() => null) : null;
  if (!sub) return null;
  if (!madeWithKey(sub, cfg.publicKey)) { await dropSubscription(sub); return null; }
  return cfg.subscriptions.some((b) => b.endpoint === sub.endpoint) ? sub : null;
}

// A subscription with the server's key. A browser keeps one per site: one with this key comes back as it is; one with
// another key (an earlier server's, where the browser doesn't say which key it has) makes the browser refuse
// (InvalidStateError), or comes back unchanged, so it is dropped and the browser asked again.
async function subscribePush(publicKey) {
  const pm = state.sw.pushManager, options = { userVisibleOnly: true, applicationServerKey: b64urlBytes(publicKey) };
  const sub = await pm.subscribe(options).catch(async (e) => { if (await pm.getSubscription()) return null; throw e; });
  if (sub && madeWithKey(sub, publicKey)) return sub;
  const old = sub || await pm.getSubscription();
  if (old) await dropSubscription(old);
  return pm.subscribe(options);
}

// Whether a subscription was made with this key (a browser that doesn't say is taken at its word).
function madeWithKey(sub, publicKey) {
  const key = sub.options && sub.options.applicationServerKey;
  if (!key) return true;
  const have = new Uint8Array(key), want = b64urlBytes(publicKey);
  return have.length === want.length && have.every((b, i) => b === want[i]);
}

// Forgets a subscription on both sides: off this parent's list on the server (if it is there), and in the browser.
async function dropSubscription(sub) {
  try { await api("DELETE", "push/subscriptions?endpoint=" + encodeURIComponent(sub.endpoint)); } catch { /* offline: it fails there and can be removed */ }
  try { await sub.unsubscribe(); } catch { /* gone already */ }
}
if ("serviceWorker" in navigator)
  navigator.serviceWorker.addEventListener("message", (e) => {
    if (e.data && e.data.type === "openNotification") renderNotifications({ highlight: e.data.id });
  });

// ---- PCs list --------------------------------------------------------------------
async function renderDevices() {
  const v = beginView("devices", "#/pcs");
  const draw = async () => {
    let devices, requests, codes, usage;
    try { [devices, requests, codes, usage] = await Promise.all([GET("devices"), GET("requests?status=pending"), GET("pairing-codes"), GET("usage?today=" + today())]); }
    catch { return; }
    if (!v.alive()) return;
    const container = el("div", {});
    container.append(el("div", { class: "spread" },
      el("h2", { text: "PCs" }),
      el("button", { class: "primary", onclick: addPcDialog }, "Add a PC")));
    if (requests.length) container.append(requestsBanner(requests));
    if (codes.length) container.append(pairingCodesCard(codes));
    if (!devices.length) container.append(el("div", { class: "card muted", text: "No PCs yet. Click “Add a PC” to add one." }));
    for (const d of devices) container.append(deviceCard(d, usage.filter((u) => u.deviceId === d.id && u.isChild)));
    show(container);
  };
  await draw();
  v.every(5000, draw);
}

// The PC's Windows time zone isn't the family's: say so, with "Fix time zone!", which tells the PC to switch.
function timeZoneBanner(id, s) {
  const family = s.status && s.status.family;
  if (!family) return null;
  const asked = state.tzFixAsked[id];
  if (family.timeZoneMatches !== false) { delete state.tzFixAsked[id]; return null; }
  const pcZone = (s.status.timeZone && (s.status.timeZone.name || s.status.timeZone.id)) || "another time zone";
  const familyZone = (state.serverStatus && state.serverStatus.timeZone) || "the family's";
  const waiting = asked && Date.now() - asked < 120000 && !family.timeZoneFixError;
  return el("div", { class: "card banner-danger" },
    el("div", { class: "spread" },
      el("div", {},
        el("strong", { text: "This PC's time zone isn't the family's" }),
        el("div", { class: "small", text: "This PC is set to " + pcZone + ", but your family's time zone is " + familyZone + "." }),
        family.timeZoneFixError ? el("div", { class: "small msg-error", text: "The PC couldn't change it: " + family.timeZoneFixError }) : null,
        waiting ? el("div", { class: "small muted", text: "Sent" + (s.online ? "." : ". The PC changes when it's back online.") }) : null),
      el("button", { class: "primary", disabled: waiting, onclick: async () => {
        try { await api("POST", "devices/" + id + "/fix-time-zone"); state.tzFixAsked[id] = Date.now(); toast("Sent to the PC"); renderDevice(id); }
        catch (e) { toast(e.message); }
      } }, "Fix time zone!")));
}

function deviceCard(d, children) {
  const flags = el("div", { class: "row" });
  flags.append(el("span", { class: "pill" }, el("span", { class: "dot " + (d.online ? "on" : "off") }), " ", d.online ? "online" : "offline · " + when(d.lastSeen)));
  flags.append(el("span", { class: "chip " + (d.mode === "enforce" ? "block" : "warn"), text: d.mode === "enforce" ? "enforcing" : "audit (nothing closed)" }));
  if (d.pendingRequests) flags.append(el("span", { class: "chip block", text: plural(d.pendingRequests, "request") }));
  if (d.newPrograms) flags.append(el("span", { class: "chip warn", text: plural(d.newPrograms, "new program") }));
  if (d.alerts) flags.append(el("span", { class: "chip block", text: plural(d.alerts, "alert") }));
  if (d.status && d.status.family && d.status.family.timeZoneMatches === false) flags.append(el("span", { class: "chip warn", text: "time zone differs" }));
  if (d.off) flags.append(el("span", { class: "chip warn", text: offText(d.off) }));
  const dtChip = downtimeChip(d.downtime);
  if (dtChip) flags.append(dtChip);   // the DOM's append() would print a null as "null"
  const scan = scanState(d);
  if (scan) flags.append(el("span", { class: "chip scan", title: scanText(scan) }, spinner(), scan.requested ? " scan requested" : " scanning"));
  const kids = (d.children || []).join(", ") || "no child accounts set";
  return el("div", { class: "card deviceCard", onclick: () => renderDevice(d.id) },
    el("div", { class: "spread" }, el("strong", { text: d.name }), el("span", { class: "small muted", text: (d.os && d.os.product) || "" })),
    el("div", { class: "small muted", text: "Children: " + kids + " · agent " + (d.agentVersion || "?") + " · policy " + d.latestRevision }),
    children.length ? el("div", { class: "small", text: "Screen time today: " + children.map((c) => c.userName + " " + dur(c.today)).join(", ") }) : null,
    flags);
}

function requestsBanner(requests) {
  return el("div", { class: "card banner-danger" },
    el("div", { class: "spread" },
      el("strong", { text: plural(requests.length, "request") + " waiting for your answer" }),
      el("button", { class: "primary", onclick: () => renderNotifications({ filter: "open" }) }, "Answer")));
}

function pairingCodesCard(codes) {
  const card = el("div", { class: "card" }, el("h3", { text: "Pairing codes not used yet" }));
  for (const c of codes)
    card.append(el("div", { class: "spread kv" },
      el("span", {}, el("span", { class: "code", text: c.code }), el("span", { class: "small muted", text: " · expires " + new Date(c.expires).toLocaleTimeString() })),
      el("button", { class: "small", onclick: async () => { try { await api("DELETE", "pairing-codes/" + c.id); renderDevices(); } catch (e) { toast(e.message); } } }, "Cancel")));
  return card;
}

// ---- add a PC (pairing code) ----------------------------------------------------
async function addPcDialog() {
  let code, named = null;
  try { code = await api("POST", "pairing-codes"); } catch (e) { return toast(e.message); }
  try { named = (await GET("server-settings")).serverAddress; } catch { /* use the page's address */ }
  // The server's name (Settings) is the one to type; else the address this page was opened with, unless it was
  // opened on the server itself.
  const local = !named && ["localhost", "127.0.0.1", "[::1]"].includes(location.hostname);
  // Where the child's PC downloads KidsCtrl: this server's /download page, under its name when it has one.
  const downloadUrl = "https://" + (named || location.host) + "/download";
  const close = modal("Pair a new PC",
    el("p", { class: "small" }, "1. On the child's PC, download and run KidsCtrl from ",
      local ? el("span", { class: "code", text: "https://<this server>:" + (location.port || "443") + "/download" })
        : el("a", { href: "/download", target: "_blank", rel: "noopener", class: "code", text: downloadUrl }),
      " (no sign-in needed)."),
    el("p", { class: "small", text: "2. In the setup window, enter this code. It works once, for an hour." }),
    el("p", { class: "small" }, helpLink("/get-started/install-on-a-pc", "Step-by-step help")),
    el("div", { class: "spread kv" }, el("span", { class: "muted small", text: "Server address" }),
      local ? el("span", { class: "small", text: "this server's name or IP address on your network, port " + (location.port || "443") })
        : el("span", { class: "code", text: named || location.host })),
    el("div", { class: "big-code code", text: code.code }),
    el("div", { class: "small muted", text: "Expires at " + new Date(code.expires).toLocaleTimeString() + "." }),
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: () => { close(); renderDevices(); } }, "Done"),
      el("button", { onclick: async () => { try { await api("DELETE", "pairing-codes/" + code.id); } catch { /* expired anyway */ } close(); renderDevices(); } }, "Cancel this code")));
  // Refreshes pause while a dialog is open, so the dialog itself watches for the code being used.
  // A code also disappears when it expires or is cancelled elsewhere: only a PC added since the code was made counts.
  const codeMade = new Date(code.expires).getTime() - 3600 * 1000;
  const watch = setInterval(async () => {
    if (!modalStack.includes(close)) return clearInterval(watch);
    let devices;
    try {
      if ((await GET("pairing-codes")).some((c) => c.id === code.id)) return;
      devices = await GET("devices");
    } catch { return; }
    if (!modalStack.includes(close)) return;
    clearInterval(watch); close();
    const paired = devices.filter((d) => new Date(d.created).getTime() >= codeMade).sort((a, b) => new Date(b.created) - new Date(a.created))[0];
    toast(paired ? paired.name + " is paired" : "That pairing code can't be used any more");
    renderDevices();
  }, 3000);
}

// ---- one PC ---------------------------------------------------------------------
const TABS = {
  overview: { label: "Today", render: tabToday, live: false },
  screentime: { label: "Activity", render: tabScreenTime, live: false },
  downtime: { label: "Downtime", render: tabDowntime, live: false },
  limits: { label: "Time limits", render: tabLimits, live: false },
  programs: { label: "Programs", render: tabPrograms, live: false, followsScans: true },
  rules: { label: "Rules", render: tabRules, live: false },
  websites: { label: "Websites", render: tabWebsites, live: false },
  activity: { label: "Event log", render: tabActivity, live: true },
  notifications: { label: "Notifications", render: tabNotifications, live: false },
  settings: { label: "PC settings", render: tabSettings, live: false },
};
// Synced settings: what these tabs set is the family's, under House rules, so the PC page has no such tabs. Where
// downtime and the time limits stand on the PC is on its Today tab.
const SYNCED_TABS = ["downtime", "limits", "programs", "rules", "websites"];
const isSyncedTab = (tab) => state.sync && SYNCED_TABS.includes(tab);

// A PC's programs: its Programs tab, or with synced settings the shared list under House rules (each line says which PCs).
function openPrograms(id) {
  if (!state.sync) return renderDevice(id, "programs");
  renderHouse("programs");
}

// Draws the PC page. The header refreshes every 5 s; the body only on tabs that don't hold edits or long lists.
async function renderDevice(id, tab = "overview") {
  if (isSyncedTab(tab)) tab = "overview";   // an old link to a tab that is under House rules now
  const fresh = state.address !== pcAddress(id, tab);
  const v = beginView("device", pcAddress(id, tab));
  const headSlot = el("div", {});
  const body = el("div", {});
  let shown = false;
  let scanSeen = null; // "idle|<last scan>", "requested|…" or "scanning|…" at the previous refresh
  let listSeen = null; // "<programs changed>|<latest revision>" at the previous refresh
  let live = null;     // what the tab's render returned: { refresh(device) } updates parts of a tab that holds edits
  const draw = async (withBody) => {
    let device;
    try { device = await GET("devices/" + id); }
    catch (e) { if (!shown) toast(e.message); return; }
    if (!v.alive()) return;
    const scan = scanState(device.summary);
    const scanNow = (scan ? (scan.scanning ? "scanning" : "requested") : "idle") + "|" + (device.summary.lastScan || "");
    if (scanSeen !== null && scanNow !== scanSeen) {
      // A scan started or finished: tabs that show its results (or its button) redraw. A quick scan can start and
      // finish between two refreshes, so a new "last scan" time counts as finished too.
      if (TABS[tab].followsScans) withBody = true;
      const [was, wasLast] = scanSeen.split("|");
      if (scanNow.startsWith("idle") && (was === "scanning" || wasLast !== (device.summary.lastScan || "")))
        toast("The scan of " + device.summary.name + " finished");
    }
    scanSeen = scanNow;
    // A program that ran for the first time, an install, a removal or a new rule changes the list too.
    const listNow = (device.summary.programsChanged || "") + "|" + device.summary.latestRevision;
    if (listSeen !== null && listNow !== listSeen && TABS[tab].followsScans) withBody = true;
    listSeen = listNow;
    headSlot.replaceChildren(deviceHead(id, tab, device.summary));
    if (!shown && fresh) show(el("div", {}, headSlot, loadingCard()));
    if (withBody) {
      const fresh = el("div", {});
      live = await TABS[tab].render(id, device, fresh, { opened: !shown, tab });
      if (!v.alive()) return;
      body.replaceChildren(...fresh.childNodes);
    } else if (live && live.refresh) live.refresh(device);
    if (!shown) { show(el("div", {}, headSlot, body)); shown = true; }
  };
  await draw(true);
  v.every(5000, () => draw(TABS[tab].live));
}

function deviceHead(id, current, s) {
  const scan = scanState(s);
  const tabs = el("div", { class: "tabs" });
  for (const [key, def] of Object.entries(TABS)) {
    if (isSyncedTab(key)) continue;
    const label = key === "programs" && s.newPrograms ? def.label + " (" + s.newPrograms + " new)" : def.label;
    tabs.append(el("button", { class: key === current ? "active" : "", onclick: () => renderDevice(id, key) }, label));
  }
  return el("div", {},
    trail(["‹ All PCs", "#/pcs"]),
    el("div", { class: "spread devhead" },
      el("h2", { text: s.name }),
      el("div", { class: "row" },
        el("span", { class: "pill" }, el("span", { class: "dot " + (s.online ? "on" : "off") }), " ", s.online ? "online" : "offline"),
        downtimeChip(s.downtime),
        s.mode === "enforce" ? el("span", { class: "chip ok", title: "KidsCtrl closes what the rules block", text: "Rules on" })
          : el("span", { class: "chip warn", title: "Report only: KidsCtrl notes what the rules would block, and blocks nothing. Turn the rules on under PC settings.", text: "Only watching" }),
        s.off ? el("span", { class: "chip warn", text: offText(s.off) }) : null,
        s.off ? el("button", { class: "small primary", onclick: () => turnOn(id, s.name, () => renderDevice(id, current)) }, "Turn back on")
          : el("button", { class: "small", disabled: !s.offSupported, title: s.offSupported ? "Stop blocking anything on this PC for a while"
            : "Needs KidsCtrl " + s.minOffVersion + " or later on this PC", onclick: () => turnOffDialog(id, s.name, () => renderDevice(id, current)) }, "Turn off KidsCtrl…"))),
    el("div", { class: "small muted", text: [(s.os && s.os.product), (s.appliedRevision === s.latestRevision ? "settings up to date" : "settings update pending"), "last seen " + when(s.lastSeen)].filter(Boolean).join(" · ") }),
    scan ? el("div", { class: "scanline", role: "status" }, spinner(), scanText(scan)) : null,
    tabs);
}

function kv(k, v) { return el("div", { class: "spread kv" }, el("span", { class: "muted small", text: k }), el("span", { text: v })); }

// ---- turn KidsCtrl off on a PC (notes item 12) -------------------------------------
const offText = (off) => "KidsCtrl off " + (off.until ? "until " + untilText(off.until) : "until you turn it back on");

// "Until I turn it back on" or "For a limited time": 5 minutes, an hour, a day, or a custom number of minutes, hours or days.
function turnOffDialog(id, name, onDone) {
  const send = async (body) => {
    try { await api("POST", "devices/" + id + "/off", body); toast("KidsCtrl is off on " + name); close(); onDone(); }
    catch (e) { msg.textContent = e.message; }
  };
  const msg = el("div", { class: "small msg-error" });
  const presets = [[5, "5 minutes"], [60, "1 hour"], [1440, "1 day"]];
  const amount = el("input", { type: "number", min: 1, class: "num-in", "aria-label": "How long" });
  amount.value = 2;
  const unit = el("select", { "aria-label": "Unit" }, ...[[1, "minutes"], [60, "hours"], [1440, "days"]].map(([v, t]) => el("option", { value: v, text: t })));
  unit.value = "60";
  const limited = el("div", { class: "field hidden" },
    el("span", { class: "small muted", text: "For how long?" }),
    el("div", { class: "choices", role: "group", "aria-label": "For how long" },
      ...presets.map(([m, label]) => el("button", { type: "button", onclick: () => send({ minutes: m }) }, label))),
    el("div", { class: "row mt" }, el("span", { class: "small", text: "Or" }), amount, unit,
      el("button", { type: "button", onclick: () => {
        const n = Number(amount.value);
        if (!Number.isInteger(n) || n < 1) { msg.textContent = "Type a whole number, 1 or more."; return; }
        send({ minutes: n * Number(unit.value) });
      } }, "Turn off")));
  const close = modal("Turn off KidsCtrl on " + name + "?",
    el("p", { class: "small muted", text: "While it's off, nothing is blocked on " + name + ": no program, downtime, website or YouTube limits. Screen time and activity are still recorded." }),
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: () => send({}) }, "Until I turn it back on"),
      el("button", { onclick: () => limited.classList.remove("hidden") }, "For a limited time…")),
    limited, msg,
    el("div", { class: "row mt" }, el("button", { onclick: () => close() }, "Cancel")));
}

async function turnOn(id, name, onDone) {
  try { await api("DELETE", "devices/" + id + "/off"); toast("KidsCtrl is on again on " + name); onDone(); }
  catch (e) { toast(e.message); }
}

// A PC's Today tab: each child's day on it; with synced settings also where downtime stands on it, with its own Lock…,
// Unlock… and Delay (the schedule is the family's, under House rules). Then the PC itself, its accounts, and Remove.
async function tabToday(id, device, body) {
  const s = device.summary;
  if (s.alerts) {
    body.append(el("div", { class: "card banner-danger" },
      el("div", { class: "spread" }, el("strong", { text: plural(s.alerts, "alert") + " (tamper / failed close)" }),
        el("button", { onclick: () => renderDevice(id, "activity") }, "See the Event log"))));
  }
  const tzBanner = timeZoneBanner(id, s);
  if (tzBanner) body.append(tzBanner);
  const os = s.os ? [s.os.product, s.os.displayVersion, s.os.build ? "build " + s.os.build : null].filter(Boolean).join(" ") : "";
  const info = el("div", { class: "card" },
    el("h3", { text: "This PC" }),
    el("div", { class: "spread kv" }, el("span", { class: "muted small", text: "Name" }),
      el("span", { class: "row" }, el("span", { text: s.name }), el("button", { class: "small", onclick: () => renameDialog(id, s.name) }, "Rename…"))),
    kv("Operating system", os || "—"),
    kv("Agent version", s.agentVersion || "—"), kv("Mode", s.mode === "enforce" ? "Rules on" : "Only watching: nothing is blocked yet. Turn the rules on under PC settings."),
    kv("Last full scan", scanState(s)?.scanning ? (s.lastScan ? when(s.lastScan) + " · scanning again now" : "scanning now") : s.lastScan ? when(s.lastScan) : "not yet"),
    kv("Browsers", (device.browsers || []).map((b) => b.name).join(", ") || "—"));
  const accounts = el("div", { class: "card" }, el("h3", { text: "Accounts" }),
    el("p", { class: "small muted", text: "Tick the accounts the rules apply to. A child can use an administrator account, but could then stop or remove KidsCtrl: a standard account protects best." }));
  const table = el("table", {}, el("tr", {}, el("th", { text: "Account" }), el("th", { text: "Type" }), el("th", { text: "Child (rules apply)" })));
  for (const u of device.users) {
    const cb = el("input", { type: "checkbox" });
    cb.checked = u.isChild;
    cb.addEventListener("change", async () => {
      try { await api("PUT", "devices/" + id + "/users/" + encodeURIComponent(u.sid), { isChild: cb.checked }); toast("Saved"); }
      catch (e) { cb.checked = !cb.checked; toast(e.message); }
    });
    table.append(el("tr", {}, el("td", { text: u.name + (u.disabled ? " (disabled)" : "") }),
      el("td", {}, el("span", { class: "chip " + (u.isAdmin ? "block" : "ok"), text: u.isAdmin ? "administrator" : "standard" })),
      el("td", {}, cb)));
  }
  if (!device.users.length) table.append(el("tr", {}, el("td", { class: "muted", text: "No accounts yet." })));
  accounts.append(table);
  const day = today();
  const kids = (await GET("usage?today=" + day).catch(() => [])).filter((p) => p.isChild && p.deviceId === id);
  const hours = await Promise.all(kids.map((p) => GET("devices/" + id + "/usage?user=" + encodeURIComponent(p.userSid) + "&from=" + day + "&to=" + day)
    .then((r) => r.hours).catch(() => null)));
  const status = state.sync ? downtimeStatus(id, device) : null;
  body.append(...kids.map((p, i) => simpleKidCard(p, device, hours[i], { lock: !status })), status ? status.node : null, info, accounts, removePcCard(id, s));
  return status ? { refresh: status.refresh } : undefined;
}

// Two PCs can share a Windows name (the same PC paired again after a reinstall, say): the parent can tell them apart.
function renameDialog(id, name) {
  const input = el("input", { value: name, maxlength: 100 });
  const save = async () => {
    if (!input.value.trim()) return toast("Enter a name");
    try { await api("PATCH", "devices/" + id, { name: input.value.trim() }); close(); toast("Renamed"); redrawHere(); }
    catch (e) { toast(e.message); }
  };
  input.addEventListener("keydown", (e) => { if (e.key === "Enter") save(); });
  const close = modal("Rename this PC",
    el("p", { class: "small muted", text: "The name is only used on this page." }),
    el("label", { class: "field" }, el("span", { text: "Name" }), input),
    el("div", { class: "row mt" }, el("button", { class: "primary", onclick: save }, "Save"), el("button", { onclick: () => close() }, "Cancel")));
}

function removePcCard(id, s) {
  return el("div", { class: "card" }, el("h3", { text: "Remove this PC" }),
    el("div", { class: "spread" },
      el("span", { class: "small muted", text: "The PC keeps its last rules but stops getting updates. Pair it again to reconnect." }),
      el("button", {
        class: "danger", onclick: () => confirmDialog("Remove " + s.name + "?", "The PC keeps its last rules until it is paired again.", "Remove PC",
          async () => { try { await api("DELETE", "devices/" + id); renderDevices(); } catch (e) { toast(e.message); } }, { danger: true }),
      }, "Remove PC")));
}

async function markReviewed(scope, paths) {
  try { await api("POST", scope.base + "/programs/seen", { paths }); scope.back("programs"); }
  catch (e) { toast(e.message); }
}

// A program's path on each PC that has it (the shared list: the same program can sit in another account's profile there).
const pathsOf = (p) => p.on ? [...new Set(p.on.map((x) => x.path))] : [p.path];

// The Programs tab: one row per app (an install folder, or a Store package) with what's allowed and blocked, the time
// it was used and room for what KidsCtrl will learn about it later (last run, safety, what it is). A row opens in place
// to its program files, each with its own Allow…/Block…. New programs and apps with something blocked come first.
function tabPrograms(id, device, body) { return programsList(pcScope(id), body, { device }); }

// House rules › Programs (synced settings): every PC's programs as one list. A program several PCs have is one line
// that says which; Allow… and Block… make a rule for all of them. The list reloads when a PC's scan starts or finishes,
// its programs change or its rules do.
async function sharedPrograms(body, shared, v) {
  await programsList(sharedScope(), body, { shared });
  const scans = () => shared.devices.map((d) => [d.summary.id, d.summary.lastScan, scanState(d.summary) ? "busy" : "idle", d.summary.programsChanged, d.summary.latestRevision].join("|")).join(",");
  let seen = scans();
  v.every(5000, async () => {
    const fresh = await GET("shared");
    Object.assign(shared, fresh);
    if (scans() !== seen) { seen = scans(); renderHouse("programs"); }
  });
}

// `scope`: one PC (then `device` is it) or all PCs (`shared` is GET shared).
async function programsList(scope, body, { device, shared }) {
  const id = scope.key;
  let list, rules;
  try { [list, rules] = await Promise.all([GET(scope.base + "/programs"), GET(scope.base + "/rules")]); }
  catch (e) { body.append(el("div", { class: "card muted", text: e.message })); return; }
  const ruleById = new Map(rules.map((r) => [r.id, r]));
  const groups = list.groups;
  const all = groups.flatMap((g) => g.programs);
  const isBlocked = (p) => p.on ? p.on.some((x) => x.block) : p.decision.block;
  const newPaths = [...new Set(all.filter((p) => p.isNew).flatMap(pathsOf))];
  const newCount = all.filter((p) => p.isNew).length;
  const blocked = all.filter(isBlocked).length;
  // Apps with something new start open, so the new file is in view; the parent's own opening and closing is kept.
  if (!state.programOpen || state.programOpen.id !== id) state.programOpen = { id, keys: new Set(groups.filter((g) => g.new).map((g) => g.key)) };
  const open = state.programOpen.keys;

  const pcs = shared ? shared.devices.map((d) => d.summary) : [];
  // The time limits, to say which hold an app and to add one to the limit of its kind.
  const limitCats = (shared ? shared.limits && shared.limits.categories : device.limits && device.limits.settings.categories) || [];
  const controls = el("div", { class: "spread" },
    el("div", { class: "row" },
      el("strong", { text: plural(groups.length, "app") }),
      el("span", { class: "small muted", text: plural(all.length, "program file") + (newCount ? " · " + newCount + " new" : "") +
        (blocked ? " · " + blocked + " blocked" : "") + (scope.shared ? "" : " · last scan " + (device.summary.lastScan ? when(device.summary.lastScan) : "not yet")) })),
    el("div", { class: "row" },
      newPaths.length ? el("button", { onclick: () => markReviewed(scope, newPaths) }, "Mark all new as reviewed") : null,
      ...(scope.shared ? pcs.map((d) => rescanButton(d.id, d, pcs.length > 1 ? "Rescan " + d.name : "Rescan now")) : [rescanButton(scope.id, device.summary)])));
  const filter = el("input", { class: "filter", placeholder: "Filter by app, file or folder…" });
  // Keep the filter and the open apps when the tab redraws after Allow/Block/Reviewed on the same PC.
  if (state.programFilter && state.programFilter.id === id) filter.value = state.programFilter.q;
  // Which apps show: all, the ones with a new program that waits for the parent, the ones with something blocked, or
  // the ones with everything allowed. Kept like the filter.
  if (!state.programShow || state.programShow.id !== id) state.programShow = { id, show: "all" };
  const SHOWS = { all: ["All", () => true], waits: ["Waits for you", (g) => g.new > 0], blocked: ["Blocked", (g) => g.blocked > 0], allowed: ["Allowed", (g) => g.blocked === 0] };
  const showPick = el("div", { class: "seg show-pick", role: "group", "aria-label": "Which apps" });
  const drawShows = () => showPick.replaceChildren(...Object.entries(SHOWS).map(([key, [label, test]]) => {
    const on = state.programShow.show === key;
    return el("button", { class: on ? "active" : "", "aria-pressed": String(on), onclick: () => { state.programShow.show = key; draw(); } },
      key === "all" ? label : label + " (" + groups.filter(test).length + ")");
  }));
  const listBox = el("div", { class: "apps" });
  // Sorting: a column's name, or (on a phone, where the columns are hidden) the select beside the filter.
  const sort = state.programSort;
  const headRow = el("div", { class: "app-head small muted" });
  const sortPick = el("select", { class: "sort-narrow", "aria-label": "Sort the apps" },
    ...PROGRAM_SORT_PICKS.map(([value, text]) => el("option", { value, text })));
  sortPick.addEventListener("change", () => { const [key, desc] = sortPick.value.split(":"); Object.assign(sort, { key, desc: desc === "desc" }); draw(); });
  const drawHead = () => {
    const head = (key, label, cls) => {
      if (!key) return el("span", { class: cls || "", text: label });
      const on = sort.key === key;
      return el("button", { class: "sort" + (on ? " on" : "") + (cls ? " " + cls : ""), title: PROGRAM_SORTS[key].title, "aria-sort": on ? (sort.desc ? "descending" : "ascending") : "none",
        onclick: () => { Object.assign(sort, on ? { desc: !sort.desc } : { key, desc: PROGRAM_SORTS[key].desc }); draw(); } },
        el("span", { class: "label", text: label }), el("span", { class: "arrow", "aria-hidden": "true", text: on ? (sort.desc ? " ▼" : " ▲") : "" }));
    };
    headRow.replaceChildren(head("name", "App"), head("lastRun", "Last run", "hide-narrow"), head("used", "Used (30 days)", "hide-narrow"),
      head(null, "Safety", "hide-narrow"), head("status", "Allowed or blocked", "head-status"));
    sortPick.value = sort.key + ":" + (sort.desc ? "desc" : "asc");
  };

  const usedText = (s) => s == null ? "—" : s < 60 ? "< 1 min" : dur(s);
  const statusChip = (g) => g.blocked === 0 ? el("span", { class: "chip ok", text: g.programs.length === 1 ? "allowed" : "all allowed" })
    : g.allowed === 0 ? el("span", { class: "chip block", text: g.programs.length === 1 ? "blocked" : "all blocked" })
    : el("span", { class: "chip warn", text: g.blocked + " of " + g.programs.length + " blocked" });
  // The program a whole-app Allow…/Block… is offered for: its folder choice covers the app.
  const lead = (g) => g.programs.find((p) => p.isNew) || g.programs.find((p) => /\.exe$/i.test(p.path)) || g.programs[0];

  // The shared list: which PCs have the program, and what the rules decide on each when they differ (a PC's own
  // "newly installed programs" setting, or the apps Windows installed there, can make the same rules decide differently).
  const mixedOn = (p) => !!p.on && p.on.some((x) => x.block) && p.on.some((x) => !x.block);
  const onLine = (p) => {
    if (!p.on || pcs.length < 2) return null;
    const mixed = mixedOn(p);
    return el("div", { class: "small muted on-pcs" }, "on ",
      ...p.on.flatMap((x, i) => [i ? ", " : "", el("span", { class: mixed ? (x.block ? "warn-text" : "") : "", text: x.name + (mixed ? (x.block ? " (blocked)" : " (allowed)") : "") + (x.isNew && !p.on.every((y) => y.isNew) ? " (new)" : "") })]));
  };

  function fileRow(p, g) {
    const dec = p.decision;
    const any = scope.shared ? p.path.replace(/^(C:\\Users\\)[^\\]+(?=\\)/i, "$1*") : p.path;
    const rel = any.toLowerCase().startsWith(g.folder.toLowerCase()) ? any.slice(g.folder.length) : p.path;
    const mixed = mixedOn(p);
    return el("div", { class: "file-row st-" + (mixed ? "mixed" : dec.block ? "blocked" : "allowed") },
      el("div", { class: "file-main" },
        el("div", {}, el("strong", { text: p.title }), p.isNew ? [" ", el("span", { class: "chip warn", text: "new" })] : null),
        el("div", { class: "small muted code", text: rel }),
        el("div", { class: "small muted" }, (p.publisher || (p.packageFamilyName ? "app package" : p.signatureStatus !== "Valid" ? "not signed" : "—")) +
          (p.fileVersion ? " · version " + p.fileVersion : "")),
        p.userWritable ? el("div", { class: "small warn-text", text: "in a folder the child can change" }) : null,
        onLine(p),
        p.about ? el("div", { class: "small", text: p.about }) : null,
        relevantRules(p, dec)),
      el("span", { class: "small muted hide-narrow", title: "When it last ran (coming later)", text: p.lastRun ? when(p.lastRun) : "—" }),
      el("span", { class: "small hide-narrow num", title: "Time it was in front in the last 30 days", text: usedText(p.used) }),
      el("span", { class: "small muted hide-narrow", title: "How safe it is for a child (coming later)", text: p.safetyLevel || "—" }),
      el("div", { class: "file-side" },
        mixed ? el("span", { class: "chip warn", text: "blocked on some PCs" })
          : el("span", { class: "chip " + (dec.block ? "block" : "ok"), text: dec.block ? "blocked" : "allowed" }),
        dec.kept ? el("span", { class: "chip warn", title: keptText(dec.kept), text: dec.kept.reviewedAt ? "kept blocked" : "kept blocked · review" }) : null,
        el("div", { class: "row file-actions" },
          mixed || dec.block ? el("button", { class: "small", onclick: () => decideProgram(scope, p, "allow") }, "Allow…") : null,
          mixed || !dec.block ? el("button", { class: "small", onclick: () => decideProgram(scope, p, "block") }, "Block…") : null,
          p.isNew ? el("button", { class: "small", onclick: () => markReviewed(scope, pathsOf(p)) }, "Reviewed") : null)));
  }

  // Relevant rules: the rule that decides the program, then the rules that matched at the same level (one it beat, or
  // one that agrees), each with Modify…. With no rule, what decided instead: the PC's "new programs" setting, or Windows.
  function relevantRules(p, dec) {
    const line = (r, chip, cls) => el("div", { class: "rel-rule" },
      el("span", { class: "chip " + cls, text: chip }),
      el("span", { text: r.sentence }), el("span", { class: "muted", text: "(" + (RULE_SOURCES[r.source] || "rule") + ")" }),
      el("button", { class: "small", onclick: () => editRule(scope, r, "programs") }, "Modify…"));
    const decides = dec.ruleId ? ruleById.get(dec.ruleId) : null;
    const lines = [];
    if (decides) lines.push(line(decides, "decides", decides.action === "block" ? "block" : "ok"));
    else {
      const pc = scope.shared ? (p.on || []).find((x) => x.path === p.path) || (p.on || [])[0] : { deviceId: scope.id };
      lines.push(el("div", {}, decisionText(dec), dec.ruleText.startsWith("default:") && pc
        ? [" · ", el("a", { href: pcAddress(pc.deviceId, "settings") }, (scope.shared && pc.name ? pc.name + "'s " : "") + "Settings")] : null));
    }
    if (dec.kept) lines.push(el("div", { class: "muted", text: decisionText(dec) }));
    for (const rid of dec.overridden || []) {
      const r = ruleById.get(rid);
      if (r) lines.push(line(r, decides && r.action === decides.action ? "also matches" : "overruled", ""));
    }
    return el("div", { class: "relevant small" }, el("div", { class: "muted", text: "Relevant rules" }), ...lines);
  }

  // The row's Allow | Block switch: the lit side is what the rules decide for the whole app (neither, for some of each).
  // A press opens Allow… or Block… for the whole app, with the recommended rule. An app whose files have no shared
  // folder or package has no whole-app rule: its chip says how it stands, and each file has its own buttons.
  function appSwitch(g) {
    if (!(g.ruleFolder || g.packageFamilyName || g.programs.length === 1)) return statusChip(g);
    const st = groupStatus(g);
    const side = (action, label) => {
      const on = st === (action === "allow" ? "allowed" : "blocked");
      return el("button", { class: action + (on ? " active" : ""), "aria-pressed": String(on), title: on ? "" : (action === "allow" ? "Allow " : "Block ") + g.name + "…",
        onclick: () => { if (!on) decideProgram(scope, lead(g), action); } }, label);
    };
    return el("div", {}, st === "mixed" ? el("div", { class: "small warn-text", text: g.blocked + " of " + g.programs.length + " blocked" }) : null,
      el("div", { class: "seg state", role: "group", "aria-label": g.name }, side("allow", "Allow"), side("block", "Block")));
  }

  function groupRow(g, q) {
    const files = q ? g.programs.filter((p) => (p.title || "").toLowerCase().includes(q) || p.path.toLowerCase().includes(q)) : g.programs;
    const isOpen = open.has(g.key) || (q && files.length && files.length < g.programs.length);
    const toggle = () => { if (open.has(g.key)) open.delete(g.key); else open.add(g.key); draw(); };
    const head = el("div", { class: "app-row" + (isOpen ? " open" : ""), role: "button", tabindex: "0", "aria-expanded": isOpen ? "true" : "false",
      onclick: (e) => { if (!e.target.closest("button")) toggle(); },
      onkeydown: (e) => { if ((e.key === "Enter" || e.key === " ") && e.target === e.currentTarget) { e.preventDefault(); toggle(); } } },
      el("div", { class: "app-name" },
        el("span", { class: "chev", "aria-hidden": "true", text: isOpen ? "▾" : "▸" }),
        el("span", { class: "avatar av-" + (hashCode(g.name) % 8), "aria-hidden": "true", text: (g.name.match(/[A-Za-z0-9]/) || ["?"])[0].toUpperCase() }),
        el("div", { class: "app-title" },
          el("div", {}, el("strong", { text: g.name }), g.new ? [" ", el("span", { class: "chip warn", text: g.new === 1 ? "new" : g.new + " new" })] : null),
          el("div", { class: "small muted" }, (g.publisher || (g.packageFamilyName ? "Store app" : "not signed")) + " · " + plural(g.programs.length, "file") +
            (g.info && g.info.kind ? " · " + g.info.kind : "") + (limitsOf(limitCats, g).length ? " · time limit: " + limitsOf(limitCats, g).map((c) => c.name).join(", ") : "")))),
      el("span", { class: "small muted hide-narrow", title: "When it last ran (coming later)", text: g.lastRun ? when(g.lastRun) : "—" }),
      el("span", { class: "small hide-narrow num", title: "Time it was in front in the last 30 days", text: usedText(g.used) }),
      el("span", { class: "small muted hide-narrow", title: "How safe it is for a child (coming later)", text: "—" }),
      el("div", { class: "app-actions" }, appSwitch(g)));
    const box = el("div", { class: "app st-" + groupStatus(g) + (g.new ? " has-new" : "") }, head);
    // Open: where it is and how it came, what the app is (filled by a lookup service later), Allow… and Block… for the
    // whole app, then its files.
    if (isOpen) box.append(el("div", { class: "app-files" },
      g.installedBy ? el("div", { class: "small install-note", text: "Installed with " + g.installedBy + (g.installed ? " on " + when(g.installed) : "") +
        ", which you allowed." }) : null,
      el("div", { class: "small muted code app-folder" + (g.folders && g.folders.length > 1 ? " pre-lines" : ""),
        text: g.packageFamilyName ? g.packageFamilyName : g.folders && g.folders.length ? g.folders.join("\n") : g.folder }),
      appAbout(g, list.categorize, limitCats, scope),
      g.ruleFolder || g.packageFamilyName ? el("div", { class: "row app-whole" },
        el("span", { class: "small muted", text: "The whole app:" }),
        g.blocked ? el("button", { class: "small", title: "Allow this whole app", onclick: () => decideProgram(scope, lead(g), "allow") }, "Allow…") : null,
        g.allowed || g.programs.some(mixedOn) ? el("button", { class: "small", title: "Block this whole app", onclick: () => decideProgram(scope, lead(g), "block") }, "Block…") : null) : null,
      el("div", { class: "small muted files-head", text: plural(g.programs.length, "program file") + (files.length < g.programs.length ? " (" + files.length + " match the filter)" : "") }),
      ...files.map((p) => fileRow(p, g))));
    return box;
  }

  function draw() {
    clear(listBox);
    drawHead();
    const q = filter.value.toLowerCase().trim();
    drawShows();
    const shownGroups = groups.filter(SHOWS[state.programShow.show][1]).filter((g) => !q || g.name.toLowerCase().includes(q) || g.folder.toLowerCase().includes(q) ||
      (g.publisher || "").toLowerCase().includes(q) || g.programs.some((p) => (p.title || "").toLowerCase().includes(q) || p.path.toLowerCase().includes(q)))
      .sort(programSorter(sort));
    if (!shownGroups.length) listBox.append(el("p", { class: "muted", text: state.programShow.show === "waits" && !q ? "Nothing waits for you."
      : groups.length ? "No app matches."
      : scope.shared && !pcs.length ? "No PCs yet. Programs show up here after a PC is paired and scanned." : "No programs found yet." }));
    for (const g of shownGroups) listBox.append(groupRow(g, q));
  }
  filter.addEventListener("input", () => { state.programFilter = { id, q: filter.value }; draw(); });
  draw();
  // What KidsCtrl's built-in policy decides isn't listed; say so once, quietly, so a missing Notepad isn't a mystery.
  const hiddenNote = list.hidden ? el("p", { class: "small muted", text: plural(list.hidden, "more program") + " " + onPcs() + " " + (list.hidden === 1 ? "isn't" : "aren't") +
    " listed: parts of Windows that are always allowed, and the built-in utilities (" + (scope.shared ? "each PC's " : "") + "PC settings › Built-in utilities)." }) : null;
  const sharedNote = scope.shared ? el("p", { class: "small muted", text: "Allow… and Block… apply to all your PCs. Whether new programs run before you decide is set on each PC's PC settings tab." }) : null;
  const scanCards = await Promise.all((scope.shared ? pcs : [device.summary]).map((d) => scanResultsCard(scope, d)));
  body.append(...[controls, ...scanCards, sharedNote, el("div", { class: "row filter-row" }, showPick, filter, sortPick), el("div", { class: "card apps-card" }, headRow, listBox), hiddenNote].filter(Boolean));
}

// An app's rules decide: every file allowed, every file blocked, or some of each (the row's color).
const groupStatus = (g) => g.blocked === 0 ? "allowed" : g.allowed === 0 ? "blocked" : "mixed";
// The Programs list's sorts: a value per app, which way first, and what the column's button says.
const PROGRAM_SORTS = {
  name: { value: (g) => g.name.toLowerCase(), desc: false, title: "Sort by name" },
  lastRun: { value: (g) => g.lastRun ? Date.parse(g.lastRun) : null, desc: true, title: "Sort by when it last ran" },
  used: { value: (g) => g.used, desc: true, title: "Sort by time used in the last 30 days" },
  // Blocked first (ascending), then the apps with some files blocked, then allowed.
  status: { value: (g) => ({ blocked: 0, mixed: 1, allowed: 2 })[groupStatus(g)], desc: false, title: "Sort by allowed or blocked" },
};
const PROGRAM_SORT_PICKS = [["name:asc", "Name (A–Z)"], ["name:desc", "Name (Z–A)"], ["lastRun:desc", "Last run"], ["used:desc", "Most used"],
  ["status:asc", "Blocked first"], ["status:desc", "Allowed first"]];
// Apps with no value for the sort (never run, no time) go last either way; ties go by name.
function programSorter({ key, desc }) {
  const value = (PROGRAM_SORTS[key] || PROGRAM_SORTS.name).value;
  return (a, b) => {
    const va = value(a), vb = value(b);
    if (va == null || vb == null) return va == null && vb == null ? a.name.localeCompare(b.name) : va == null ? 1 : -1;
    return (va < vb ? -1 : va > vb ? 1 : 0) * (desc ? -1 : 1) || a.name.localeCompare(b.name);
  };
}

// An app's keys in time limits: an install the parent allowed stands for the apps it installed (appKeys).
const appKeysOf = (g) => g.appKeys && g.appKeys.length ? g.appKeys : [g.key];
// The time limits that hold the app.
const limitsOf = (cats, g) => cats.filter((c) => c.apps.some((a) => appKeysOf(g).includes(a.key)));

// What an app is, for the parent: a description, its website, its kind and its time limit (the AI fills in the first
// three when "Use AI to categorize programs" is on: AppCategorizer), and its age rating (a placeholder for now). An app of
// a kind with no time limit yet offers to add it to that kind's limit, or to create the limit; Built-in apps (Windows
// needs them) never get one.
function appAbout(g, categorize, cats, scope) {
  const info = g.info || {};
  const item = (label, value) => el("div", { class: "about-item" }, el("div", { class: "small muted", text: label }), value);
  const unknown = info.at ? "—" : categorize ? "Not looked up yet" : "—";
  const inLimits = limitsOf(cats, g);
  const same = info.kind && cats.find((c) => c.name.trim().toLowerCase() === info.kind.toLowerCase());
  const limit = inLimits.length ? el("div", { text: inLimits.map((c) => c.name).join(", ") })
    : info.builtIn ? el("div", { class: "small", text: "None: Windows needs this program, so it gets no time limit." })
    : info.kind ? el("button", { class: "small", onclick: () => addToLimit(scope, cats, g, info.kind) }, same ? "Add to " + same.name : "Create " + info.kind + " and add")
    : el("div", { text: "None" });
  const note = info.at ? null
    : !categorize ? el("div", { class: "small muted about-note" }, "To fill these in, turn on Use AI to categorize programs under ", el("a", { href: "#/settings" }, "Settings › AI"), ".")
    : info.error ? el("div", { class: "small warn-text about-note", text: "The AI could not look up this app: " + info.error + " KidsCtrl tries again later." })
    : el("div", { class: "small muted about-note", text: "KidsCtrl's AI looks up this app soon." });
  return el("div", { class: "app-about" },
    item("Description", el("div", { class: "about-text", text: info.description || unknown })),
    item("Website", info.website ? el("a", { href: info.website, target: "_blank", rel: "noopener noreferrer", text: info.website }) : el("div", { text: unknown })),
    item("Kind of program", el("div", { text: info.kind || unknown })),
    item("Time limit", limit),
    item("Age rating", el("div", { text: info.ageRating || "Placeholder" })),
    note);
}

// Puts an app in the time limit named like its kind, made first when there is none (no limit on any day until the parent
// sets one). The same save as the Time limits tab.
async function addToLimit(scope, cats, g, kind) {
  const all = JSON.parse(JSON.stringify(cats));
  let c = all.find((x) => x.name.trim().toLowerCase() === kind.toLowerCase());
  if (!c) all.push(c = { id: null, name: kind, week: {}, apps: [], sites: [] });
  for (const key of appKeysOf(g)) if (!c.apps.some((a) => a.key === key)) c.apps.push({ key, name: g.name });
  try {
    await api("PATCH", scope.base, { limits: { categories: all.map((x) => ({ id: x.id || null, name: x.name, week: x.week, apps: x.apps, sites: x.sites })) } });
    toast(g.name + " is in " + c.name + "." + (Object.values(c.week).some((m) => m < 1440) ? "" : " It has no limit yet: set its minutes on the Time limits tab."));
    scope.back("programs");
  } catch (e) { toast(e.message); }
}

// Why KidsCtrl made a block rule when a PC joined (synced settings).
const keptText = (k) => k.program + " was blocked on " + k.blockedOn + (k.denied ? " (you said no when it was asked for there)" : " (nothing allowed it there)") +
  (k.copy ? ", at " + k.path + ". " + k.joined + " joined with its own copy, at " + k.copy + (k.allowedBy ? ", which a rule from " + k.joined + " would have allowed: " + k.allowedBy : ".")
    : ". " + k.joined + " joined with it installed" + (k.allowedBy ? ", and a rule from " + k.joined + " would have allowed it everywhere: " + k.allowedBy : ".")) +
  " KidsCtrl kept it blocked on all PCs.";

// Why a program is allowed or blocked: the deciding rule in words, and whose rule it is.
const RULE_SOURCES = { scan: "the first scan", baseline: "the first scan", parent: "your rule", request: "a request you approved", safety: "Block non-Firefox browsers (Websites page)",
  installer: "came with an installer you allowed" };
function decisionText(dec) {
  if (dec.kept) return "Kept blocked when " + dec.kept.joined + " joined: it was blocked on " + dec.kept.blockedOn + " (House rules › Rules).";
  if (!dec.ruleSentence) return ruleLabel(dec.ruleText);
  return dec.ruleSentence + " (" + (RULE_SOURCES[dec.ruleSource] || "rule") + ")";
}

// A small stable number for a name (the app's avatar color).
function hashCode(text) { let h = 0; for (const c of text) h = (h * 31 + c.charCodeAt(0)) >>> 0; return h; }

// While a scan runs the button waits; the list reloads by itself when the scan finishes (see renderDevice). The parent
// picks what the scan does with programs that aren't on the list: show them above it (scanResultsCard), or add them.
function rescanButton(id, summary, label = "Rescan now") {
  const scan = scanState(summary);
  const start = async (reportOnly) => {
    try {
      await api("POST", "devices/" + id + "/rescan" + (reportOnly ? "?reportOnly=true" : ""));
      state.rescanAsked[id] = { at: Date.now(), lastScan: summary.lastScan };
      btn.disabled = true; btn.replaceChildren(spinner(), " Scan requested…");
      toast("Rescan started. It can take a few minutes.");
    } catch (e) { toast(e.message); }
  };
  const btn = el("button", {
    disabled: !!scan,
    onclick: () => {
      const close = modal("Scan " + summary.name,
        el("p", { text: "What should KidsCtrl do with programs it finds that aren't on the list?" }),
        el("ul", { class: "small" },
          el("li", { text: "Show me the results: shown above the list. Nothing is added." }),
          el("li", { text: "Add them to the list as new programs." })),
        el("div", { class: "row mt" },
          el("button", { class: "primary", onclick: () => { close(); start(true); } }, "Show me the results"),
          el("button", { onclick: () => { close(); start(false); } }, "Add them to the list"),
          el("button", { onclick: () => close() }, "Cancel")));
    },
  }, scan ? [spinner(), scan.requested ? " Scan requested…" : " Scanning…"] : label);
  return btn;
}

// A PC's latest "Show me the results" scan: what it found that isn't on the list, until the parent dismisses it.
async function scanResultsCard(scope, pc) {
  let r;
  try { r = await GET("devices/" + pc.id + "/scan-results"); } catch { return null; }
  if (!r) return null;
  const dismiss = el("button", { class: "small", onclick: async () => {
    try { await api("DELETE", "devices/" + pc.id + "/scan-results"); scope.back("programs"); } catch (e) { toast(e.message); }
  } }, "Dismiss");
  const hidden = r.hidden ? " " + r.hidden + " more that KidsCtrl's built-in rules decide " + (r.hidden === 1 ? "isn't" : "aren't") + " shown." : "";
  return el("div", { class: "card" },
    el("div", { class: "spread" }, el("strong", { text: "Scan results" + (scope.shared ? " · " + pc.name : "") + " · " + when(r.scannedAt) }), dismiss),
    el("p", { class: "small muted", text: (r.programs.length
      ? plural(r.programs.length, "program") + " not on the list. Each one is added when it first runs."
      : "Everything the scan found is on the list.") + hidden }),
    r.programs.length ? el("details", {}, el("summary", { text: "Show them" }),
      ...r.programs.map((p) => el("div", { class: "spread kv" },
        el("div", { class: "file-main" },
          el("div", {}, el("strong", { text: p.title }), " ", el("span", { class: "small muted", text: p.app })),
          el("div", { class: "small muted code", text: p.path }),
          el("div", { class: "small muted", text: (p.publisher || "—") + (p.fileVersion ? " · version " + p.fileVersion : "") })),
        el("div", {}, el("span", { class: "chip " + (p.decision.block ? "block" : "ok"), title: decisionText(p.decision), text: p.decision.block ? "would be blocked" : "allowed" }))))) : null);
}

// ---- rules: the Allow… / Block… dialog and the rule builder ------------------------------------------------------

// The Allow… / Block… dialog for one of a PC's programs: the program's folder (recommended), only this program, or
// Custom (Advanced), the rule builder.
async function decideProgram(scope, program, action, afterAdd) {
  let opts;
  // The program's facts come from a PC that has it; with synced settings the choices cover every PC all the same.
  const at = program.on ? program.on[0] : { deviceId: scope.id, path: program.path };
  try { opts = await GET("devices/" + at.deviceId + "/programs/choices?action=" + action + "&path=" + encodeURIComponent(at.path)); } catch (e) { return toast(e.message); }
  // The server refuses (409) a rule that another rule would overrule for this program, and names that rule. A custom rule
  // may mean something else on purpose (its check already showed what it changes), so it isn't held to this program.
  const add = async (body, removeRuleIds, custom = false) => {
    try {
      await api("POST", scope.base + "/rules", { ...body, forPrograms: custom ? undefined : pathsOf(program), removeRuleIds });
      toast(scope.shared ? "Rule added for all PCs" : "Rule added"); scope.back("programs");
      if (afterAdd) afterAdd();
      return true;
    } catch (e) {
      if (e.status === 409 && e.data && e.data.blockedBy && !removeRuleIds) {
        offerRemoveBlockers(action === "allow" ? "Another rule still blocks it" : "Another rule still allows it", e.data.detail, e.data.blockedBy,
          "Remove those rules and " + action, (ids) => add(body, ids, custom));
        return false;
      }
      toast(e.message);
      return false;
    }
  };
  ruleDialog({ scope, title: (action === "allow" ? "Allow " : "Block ") + program.title + (scope.shared ? " on all PCs" : ""), action, options: opts, onPick: add,
    onCustom: (body) => add(body, undefined, true) });
}

const ruleBody = (r) => ({ action: r.action, type: r.type, value: r.value || "", conditions: r.conditions || null, allowChildren: r.allowChildren || undefined, description: r.description || null });
const coverText = (n) => n === 0 ? "It matches no program " + onPcs() + " yet." : "Covers " + plural(n, "program") + " " + onPcs() + ".";

// The three choices: `options` is the server's ChoicesView. `onPick(body)` adds the rule (and may return false to keep
// the builder open). `extra` is shown under the choices (e.g. the message to the child when approving a request).
function ruleDialog({ scope, title, action, options, onPick, onCustom, extra }) {
  let close;
  const list = el("div", {});
  const now = options.current;
  if (now) list.append(el("div", { class: "reqrow choice" + (now.recommended ? " recommended" : "") },
    el("div", { class: "spread" },
      el("div", {},
        now.recommended ? el("span", { class: "chip ok", text: "Recommended" }) : null,
        el("div", {}, el("strong", { text: now.label })),
        el("div", { class: "small muted", text: now.sentence + " " + coverText(now.matches) + (now.recommended
          ? " Change this rule instead of adding another one."
          : " Changing it changes all of them. To change only this program, use a choice below.") })),
      el("button", { class: now.recommended ? "primary" : "", onclick: () => { close(); editRule(scope, { ...now.rule, sentence: now.sentence }, "programs"); } }, "Modify…"))));
  for (const c of options.choices) {
    list.append(el("div", { class: "reqrow choice" + (c.recommended ? " recommended" : "") },
      el("div", { class: "spread" },
        el("div", {},
          c.recommended ? el("span", { class: "chip ok", text: "Recommended" }) : null,
          el("div", {}, el("strong", { text: c.label })),
          el("div", { class: "small muted", text: c.sentence + " " + coverText(c.matches) })),
        el("button", { class: c.recommended ? "primary" : "", onclick: async () => { close(); await onPick(ruleBody(c.rule)); } }, "Use")),
      c.warning ? el("div", { class: "warnbox", text: c.warning }) : null));
  }
  const start = options.choices.find((c) => c.recommended) || options.choices[0];
  list.append(el("div", { class: "reqrow choice" },
    el("div", { class: "spread" },
      el("div", {}, el("strong", { text: "Custom (Advanced)" }),
        el("div", { class: "small muted", text: "Build your own rule from folders, file names, publishers, packages and signatures." })),
      el("button", {
        onclick: () => {
          close();
          ruleBuilder({ scope, title, rule: start ? start.rule : { action, type: "conditions", conditions: {} }, program: options.program,
            presets: options.presets, choices: options.choices, extra, onSave: onCustom || onPick });
        },
      }, "Build…"))));
  close = modal(title, list,
    state.sync ? el("p", { class: "small muted", text: "Your PCs share their rules: this goes to all of them." }) : null,
    options.noPublisherRule ? el("div", { class: "small muted", text: "No publisher rule is possible: " + options.noPublisherRule }) : null,
    extra || null,
    el("div", { class: "row mt" }, el("button", { onclick: () => close() }, "Cancel")));
}

// The rule builder's conditions, in the order they are offered. Lists: any value will do; flags: yes or no.
const COND_KINDS = [
  { key: "paths", label: "Path or folder", ph: "C:\\Games\\*", hint: "C:\\Games\\* is a folder and everything below it; C:\\Games\\game.exe is one file. * and ? are wildcards." },
  { key: "names", label: "File name", ph: "game.exe", hint: "The file's name, like steam.exe (wildcards allowed). Renamed copies match too." },
  { key: "signers", label: "Signed by", ph: "Valve Corp.", hint: "The publisher that signed the file, like Valve Corp. Only signatures Windows trusts count." },
  { key: "packages", label: "App package", ph: "Publisher.App_abc123xyz", hint: "A Store app's package family name, like Microsoft.WindowsCalculator_8wekyb3d8bbwe (stays the same across updates)." },
  { key: "issuers", label: "Certificate issued by", ph: "CN=…", hint: "The certificate authority that issued the publisher's certificate. Usually shared by thousands of publishers." },
  { key: "signed", label: "Signature", flag: [["true", "has a valid signature"], ["false", "isn't signed, or Windows doesn't trust the signature"]] },
  { key: "adminOnlyFolder", label: "Folder", flag: [["true", "is in a folder only administrators can change"], ["false", "is in a folder the child can change"]] },
];
const COND = Object.fromEntries(COND_KINDS.map((k) => [k.key, k]));
const TYPE_KEY = { path: "paths", name: "names", package: "packages", signer: "signers", issuer: "issuers" };

// A rule as the builder's draft conditions (a copy).
function toConditions(rule) {
  if (rule.type === "conditions") return JSON.parse(JSON.stringify(rule.conditions || {}));
  const key = TYPE_KEY[rule.type];
  return key ? { [key]: [rule.value] } : {};
}

// Keys of the conditions that are set (a list with values, or a flag).
const condKeys = (c) => COND_KINDS.map((k) => k.key).filter((k) => COND[k].flag ? c[k] === true || c[k] === false : Array.isArray(c[k]) && c[k].length > 0);

// Custom (Advanced): builds a rule from conditions, with exceptions and (allow) "and any program it starts", as a form or as JSON. While it is edited, the
// server checks it (problems, the rule in one sentence, what it does on this PC). Saving needs no errors, and an OK
// for the warnings. `onSave(body)` returns true when the rule was saved (the builder then closes).
function ruleBuilder({ scope, title, rule, ruleId, program, presets, choices, extra, onSave, onDelete }) {
  const draft = { action: rule.action || "allow", conditions: toConditions(rule), description: rule.description || "", allowChildren: rule.allowChildren === true,
    muted: rule.muted === true };
  let seq = 0, checked = -1, lastCheck = null, timer = null;

  const actionSeg = el("div", { class: "seg" });
  const drawAction = () => {
    clear(actionSeg);
    for (const a of ["allow", "block"])
      actionSeg.append(el("button", { class: draft.action === a ? "active" : "", onclick: () => { draft.action = a; drawAction(); changed(); } }, a === "allow" ? "Allow" : "Block"));
    childrenRow.classList.toggle("hidden", draft.action !== "allow");
    mutedRow.classList.toggle("hidden", draft.action !== "block");
  };
  const matchBox = el("div", {}), exceptBox = el("div", {});
  // "And any program it starts" (allow rules only; a blocked program is closed as it starts, so it starts nothing).
  const childrenBox = el("input", { type: "checkbox", id: "rb-children" });
  childrenBox.checked = draft.allowChildren;
  const childrenWarn = el("div", { class: "warnbox small" + (draft.allowChildren ? "" : " hidden"),
    text: "Anything these programs start runs too: a browser opening a download, a launcher starting any game. " +
      "Your block rules and blocked utilities still win. Needs KidsCtrl 0.21 on the PC." });
  childrenBox.addEventListener("change", () => { draft.allowChildren = childrenBox.checked; childrenWarn.classList.toggle("hidden", !childrenBox.checked); changed(); });
  const childrenRow = el("div", { class: "mt" },
    el("label", { class: "row utility", for: "rb-children" }, childrenBox, el("span", { text: "And any program it starts" })),
    el("div", { class: "small muted", text: "Also allows every program these programs start, and what those start." }),
    childrenWarn);
  // "Mute notifications" (block rules only): no card on the PC when it closes something.
  const mutedBox = el("input", { type: "checkbox", id: "rb-muted" });
  mutedBox.checked = draft.muted;
  mutedBox.addEventListener("change", () => { draft.muted = mutedBox.checked; changed(false); });
  const mutedRow = el("div", { class: "mt" },
    el("label", { class: "row utility", for: "rb-muted" }, mutedBox, el("span", { text: "Mute notifications" })),
    el("div", { class: "small muted", text: "No message on the PC when this rule closes a program, so there is nothing to ask about either. It is still closed and listed in the Event log." }));
  const note = el("input", { placeholder: "what the rule is for (optional)", maxlength: 2000 });
  note.value = draft.description;
  note.addEventListener("input", () => { draft.description = note.value; changed(false); });

  // One condition: its kind, then its values ("or") or its yes/no.
  function condRow(cond, key, redraw) {
    const kind = COND[key];
    const kindSel = el("select", { "aria-label": "Condition" }, ...COND_KINDS.filter((k) => k.key === key || !condKeys(cond).includes(k.key))
      .map((k) => el("option", { value: k.key, text: k.label })));
    kindSel.value = key;
    kindSel.addEventListener("change", () => {
      const next = kindSel.value, old = cond[key];
      delete cond[key];
      cond[next] = COND[next].flag ? true : (Array.isArray(old) ? old : [""]);
      redraw(); changed();
    });
    const values = el("div", { class: "cond-values" });
    if (kind.flag) {
      const sel = el("select", {}, ...kind.flag.map(([v, t]) => el("option", { value: v, text: t })));
      sel.value = String(cond[key]);
      sel.addEventListener("change", () => { cond[key] = sel.value === "true"; changed(); });
      values.append(sel);
    } else {
      cond[key].forEach((v, i) => {
        const input = el("input", { class: "code", placeholder: kind.ph, value: v, "aria-label": kind.label });
        input.addEventListener("input", () => { cond[key][i] = input.value; changed(); });
        values.append(el("div", { class: "cond-value" }, i > 0 ? el("span", { class: "small muted", text: "or" }) : null, input,
          cond[key].length > 1 ? el("button", { class: "small", title: "Remove this value", onclick: () => { cond[key].splice(i, 1); redraw(); changed(); } }, "×") : null));
      });
      values.append(el("button", { class: "small", onclick: () => { cond[key].push(""); redraw(); changed(); } }, "+ or another"));
      values.append(el("div", { class: "small muted", text: kind.hint }));
    }
    return el("div", { class: "cond-row" },
      el("div", { class: "cond-kind" }, kindSel),
      values,
      el("button", { class: "small danger", title: "Remove this condition", onclick: () => { delete cond[key]; redraw(); changed(); } }, "Remove"));
  }

  // `part`: "" for the rule's own conditions, or "except".
  function drawConds(box, cond, part) {
    clear(box);
    const redraw = () => drawConds(box, cond, part);
    const keys = condKeys(cond).concat(COND_KINDS.map((k) => k.key).filter((k) => Array.isArray(cond[k]) && cond[k].length === 0));
    if (!keys.length) box.append(el("p", { class: "small muted", text: part === "except" ? "No exceptions." : "No conditions yet: add one here." }));
    keys.forEach((key, i) => {
      if (i > 0) box.append(el("div", { class: "cond-and small muted", text: "and" }));
      box.append(condRow(cond, key, redraw));
    });
    const free = COND_KINDS.filter((k) => !keys.includes(k.key));
    if (free.length) {
      const sel = el("select", { "aria-label": "Condition to add" }, ...free.map((k) => el("option", { value: k.key, text: k.label })));
      box.append(el("div", { class: "row mt" }, sel,
        el("button", { class: "small", onclick: () => { cond[sel.value] = COND[sel.value].flag ? true : [""]; redraw(); changed(); } },
          part === "except" ? "+ Add an exception condition" : "+ Add a condition")));
    }
  }

  // Start from: the dialog's choices and the program's presets (name, path, package, signer, issuer).
  const startRow = el("div", { class: "choices" });
  for (const c of (choices || []))
    startRow.append(el("button", { class: "small", title: c.label, onclick: () => { setChildren(c.rule.allowChildren === true); setConditions(toConditions(c.rule), c.rule.description); } },
      c.kind === "folder" ? "This folder" + (c.rule.type === "conditions" ? " + publisher" : "") : c.kind === "package" ? "The app package"
        : c.kind === "starter" ? "What started it + what it starts" : "Only this program"));
  for (const p of (presets || []).filter((p) => p.type !== "path"))
    startRow.append(el("button", { class: "small", title: p.label, onclick: () => setConditions(toConditions(p)) }, p.label));

  function setChildren(on) {
    draft.allowChildren = on; childrenBox.checked = on; childrenWarn.classList.toggle("hidden", !on);
  }

  function setConditions(c, description) {
    draft.conditions = c;
    if (description !== undefined) { draft.description = description || ""; note.value = draft.description; }
    drawAll(); changed();
  }

  // The check: the rule in plain words, problems, and what it does on this PC.
  const sentence = el("div", { class: "sentence" });
  const effect = el("div", { class: "small" });
  const issuesBox = el("div", {});
  const ackBox = el("input", { type: "checkbox", id: "rb-ack" });
  const ackRow = el("label", { class: "row utility hidden", for: "rb-ack" }, ackBox, el("span", { class: "small", text: "I've read the warnings and want this rule anyway." }));
  ackBox.addEventListener("change", () => updateSave());
  const saveBtn = el("button", { class: "primary", disabled: true }, "Save rule");
  const msg = el("div", { class: "small msg-error" });

  const json = el("textarea", { class: "code json-edit", rows: 10, spellcheck: "false", "aria-label": "The rule as JSON" });
  const jsonMsg = el("div", { class: "small msg-error" });
  const jsonOf = () => { const b = body(); return JSON.stringify({ action: b.action, conditions: b.conditions, allowChildren: b.allowChildren, muted: b.muted, description: b.description || undefined }, null, 2); };
  const applyJson = () => {
    let v;
    try { v = JSON.parse(json.value); } catch (e) { jsonMsg.textContent = "Not valid JSON: " + e.message; return; }
    if (!v || typeof v !== "object" || Array.isArray(v)) { jsonMsg.textContent = "The rule must be a JSON object: { \"action\": …, \"conditions\": { … } }."; return; }
    if (v.action !== "allow" && v.action !== "block") { jsonMsg.textContent = "\"action\" must be \"allow\" or \"block\"."; return; }
    const c = v.type && v.type !== "conditions" ? toConditions(v) : v.conditions;
    if (!c || typeof c !== "object" || Array.isArray(c)) { jsonMsg.textContent = "\"conditions\" must be an object, like { \"paths\": [ \"C:\\\\Games\\\\*\" ] }."; return; }
    const unknown = Object.keys(c).filter((k) => k !== "except" && !COND[k]);
    if (unknown.length) { jsonMsg.textContent = "Unknown condition: " + unknown.join(", ") + ". Known: " + COND_KINDS.map((k) => k.key).join(", ") + " and except."; return; }
    jsonMsg.textContent = "";
    draft.action = v.action;
    setChildren(v.allowChildren === true);
    draft.muted = mutedBox.checked = v.muted === true;
    draft.description = typeof v.description === "string" ? v.description : draft.description;
    note.value = draft.description;
    drawAction();
    setConditions(c);
  };

  function drawAll() {
    drawConds(matchBox, draft.conditions, "");
    if (!draft.conditions.except) draft.conditions.except = {};
    drawConds(exceptBox, draft.conditions.except, "except");
  }

  // What goes to the server: the conditions without an empty exception.
  function body() {
    const c = JSON.parse(JSON.stringify(draft.conditions));
    const empty = (x) => x && !condKeys(x).length && !Object.values(x).some((v) => Array.isArray(v) && v.length);
    if (empty(c.except)) delete c.except;
    return { action: draft.action, type: "conditions", conditions: c, allowChildren: draft.action === "allow" && draft.allowChildren ? true : undefined,
      muted: draft.action === "block" ? draft.muted : undefined, description: draft.description.trim() || null };
  }

  function changed(recheck = true) {
    if (document.activeElement !== json) json.value = jsonOf();
    if (!recheck) return;
    seq++;
    saveBtn.disabled = true;
    clearTimeout(timer);
    timer = setTimeout(runCheck, 350);
  }

  async function runCheck() {
    const mine = seq;
    let res;
    try { res = await api("POST", scope.base + "/rules/check" + (ruleId ? "?ruleId=" + encodeURIComponent(ruleId) : ""), body()); }
    catch (e) { if (mine === seq) { clear(issuesBox); issuesBox.append(el("div", { class: "issue error", text: e.message })); } return; }
    if (mine !== seq) return;
    checked = mine; lastCheck = res;
    sentence.textContent = res.sentence;
    clear(effect); clear(issuesBox);
    const errors = res.issues.filter((i) => i.level === "error"), warnings = res.issues.filter((i) => i.level === "warning");
    for (const i of res.issues)
      issuesBox.append(el("div", { class: "issue " + i.level }, el("strong", { text: i.level === "error" ? "Problem: " : i.level === "warning" ? "Check: " : "Note: " }), i.message));
    if (!errors.length) {
      effect.append(el("div", {}, el("strong", { text: plural(res.matches, "program") }), " " + onPcs() + " " + (res.matches === 1 ? "matches" : "match") + " it" +
        (res.matches ? ": " + res.allowed + " allowed and " + res.blocked + " blocked with it; " + plural(res.changes, "program") + " would change." : ".")));
      if (res.examples.length) {
        const t = el("table", { class: "effect" }, el("tr", {}, el("th", { text: "Program" }), el("th", { text: "Now" }), el("th", { text: "With this rule" })));
        for (const x of res.examples)
          t.append(el("tr", {},
            el("td", {}, el("div", { text: x.title + (x.pc ? " · on " + x.pc : "") }), el("div", { class: "small muted code", text: x.path })),
            el("td", {}, el("span", { class: "chip " + (x.blockedNow ? "block" : "ok"), text: x.blockedNow ? "blocked" : "allowed" })),
            el("td", {}, el("span", { class: "chip " + (x.blockedAfter ? "block" : "ok"), text: x.blockedAfter ? "blocked" : "allowed" }),
              el("div", { class: "small muted", text: "by " + x.decidedBy }))));
        effect.append(t);
      }
    }
    ackRow.classList.toggle("hidden", !warnings.length || errors.length > 0);
    if (!warnings.length) ackBox.checked = false;
    updateSave();
  }

  function updateSave() {
    const ok = lastCheck && checked === seq && !lastCheck.issues.some((i) => i.level === "error")
      && (!lastCheck.issues.some((i) => i.level === "warning") || ackBox.checked);
    saveBtn.disabled = !ok;
  }

  saveBtn.addEventListener("click", async () => {
    saveBtn.disabled = true; msg.textContent = "";
    try { if (await onSave(body())) close(); else updateSave(); }
    catch (e) { msg.textContent = e.message; updateSave(); }
  });

  const forWhat = program ? el("div", { class: "small muted mb" }, "For ", el("strong", { text: program.title }), " · ", el("span", { class: "code", text: program.path }),
    program.publisher ? " · signed by " + program.publisher : " · " + (program.signatureStatus === "Valid" ? "signed" : "not signed")) : null;
  const close = modal(program ? "Custom rule for " + program.title : title,
    forWhat,
    startRow.childNodes.length ? el("div", { class: "mb" }, el("div", { class: "small muted", text: "Start from" }), startRow) : null,
    el("div", { class: "row mb" }, el("span", { class: "small muted", text: "This rule will" }), actionSeg),
    el("h4", { text: "Programs that match all of these" }), matchBox,
    el("details", { class: "except mt" }, el("summary", { text: "Except programs that match all of these (optional)" }), exceptBox),
    childrenRow,
    mutedRow,
    el("label", { class: "field mt" }, el("span", { text: "Note" }), note),
    el("div", { class: "check-panel" },
      el("div", { class: "small muted", text: "In plain words" }), sentence, effect, issuesBox, ackRow),
    el("details", { class: "mt" }, el("summary", { text: "JSON (advanced)" }),
      el("p", { class: "small muted", text: "The same rule as JSON. Edit it and press Apply. Conditions: " + COND_KINDS.map((k) => k.key).join(", ") + " and except (the same conditions); allowChildren: true for \u201cand any program it starts\u201d (allow only)." }),
      json, jsonMsg, el("button", { class: "small", onclick: applyJson }, "Apply JSON")),
    extra || null,
    msg,
    el("div", { class: "row mt" }, saveBtn, el("button", { onclick: () => close() }, "Cancel"),
      onDelete ? el("button", { class: "danger push-end", onclick: () => onDelete(close) }, "Delete rule…") : null));
  close.box.classList.add("wide");
  if (draft.conditions.except && condKeys(draft.conditions.except).length) close.box.querySelector("details.except").open = true;
  drawAction(); drawAll(); changed();
}

function tabRules(id, device, body) {
  const s = device.summary, rules = (s.status && s.status.unsupportedRules) || [];
  return rulesList(pcScope(id), body, { unsupported: rules.length ? [{ name: s.name, agentVersion: s.agentVersion, rules }] : [] });
}

// House rules › Rules (synced settings): the one list of rules every PC follows.
function sharedRules(body, shared) {
  return rulesList(sharedScope(), body, {
    unsupported: shared.devices.map((d) => d.summary).filter((d) => d.status && (d.status.unsupportedRules || []).length)
      .map((d) => ({ name: d.name, agentVersion: d.agentVersion, rules: d.status.unsupportedRules })) });
}

// `unsupported`: per PC, the rules its agent can't use (it is older than the rule).
async function rulesList(scope, body, { unsupported }) {
  let rules;
  try { rules = await GET(scope.base + "/rules"); } catch (e) { body.append(el("div", { class: "card muted", text: e.message })); return; }
  body.append(el("div", { class: "spread" },
    el("p", { class: "small muted", text: (scope.shared ? "One list for all your PCs. " : "") + "The more specific rule wins: a path, name or package beats a publisher, and block beats allow." }),
    el("button", { class: "primary nowrap", onclick: () => editRule(scope, null) }, "Add a rule")),
    el("p", { class: "small muted", text: "Windows and its built-in apps are always allowed, so they aren't listed. Command Prompt, PowerShell and similar tools are under " + (scope.shared ? "each PC's " : "") + "PC settings › Built-in utilities." }));
  // Rules a PC's agent can't use (it is older than the rule): say so, they do nothing there until it is updated.
  for (const u of unsupported)
    body.append(el("div", { class: "warnbox mb", text: (scope.shared ? u.name + "'s" : "This PC's") + " KidsCtrl (" + (u.agentVersion || "an older version") + ") can't use " +
      plural(u.rules.length, "rule") + " yet, so " + (u.rules.length === 1 ? "it does" : "they do") + " nothing there until KidsCtrl is updated on the PC: " +
      u.rules.map((r) => r.text).join("; ") }));
  // Blocks KidsCtrl kept when a PC joined come first, open, until a parent has looked at them: each is a "no" that the
  // joining PC's rules would have turned into a "yes" on every PC.
  const toReview = rules.filter((r) => r.kept && !r.kept.reviewedAt);
  if (toReview.length) {
    const reload = () => scope.back("rules");
    body.append(el("div", { class: "card kept-blocks", id: "keptBlocks" },
      el("h3", { text: plural(toReview.length, "program") + " kept blocked when a PC joined" }),
      el("p", { class: "small", text: (toReview.length === 1 ? "This program was" : "These programs were") +
        " installed on a new PC but blocked on another, so KidsCtrl kept " + (toReview.length === 1 ? "it" : "them") + " blocked. Keep each blocked, or allow it on all PCs." }),
      ...toReview.map((r) => el("div", { class: "kept-row" },
        el("div", { class: "kept-main" },
          el("div", {}, el("strong", { text: r.kept.program }), " ", el("span", { class: "chip block", text: "blocked on all PCs" }),
            r.kept.denied ? [" ", el("span", { class: "chip warn", text: "you said no on " + r.kept.blockedOn })] : null),
          el("div", { class: "small", text: keptText(r.kept) }),
          el("div", { class: "small muted", text: "The rule: " + r.sentence + " · " + when(r.kept.at) }),
          el("div", { class: "small muted code", text: r.kept.copy || r.kept.path })),
        el("div", { class: "row kept-actions" },
          el("button", { class: "primary small", title: "The block rule stays, as one of your own rules", onclick: async () => {
            try { await api("POST", "shared/rules/" + r.id + "/keep"); toast("Kept blocked"); refreshStatus(); reload(); } catch (e) { toast(e.message); }
          } }, "Keep blocked"),
          el("button", { class: "small", title: "Removes the block rule and allows the program on every PC", onclick: () => confirmDialog("Allow " + r.kept.program + " on all PCs?",
            "The block rule is removed. " + (r.kept.allowedBy ? "This rule then allows it everywhere: " + r.kept.allowedBy : "KidsCtrl adds the recommended allow rule for it."), "Allow on all PCs",
            async () => { try { await api("POST", "shared/rules/" + r.id + "/allow"); toast("Allowed on all PCs"); refreshStatus(); reload(); } catch (e) { toast(e.message); } }) }, "Allow on all PCs…"))))));
  }
  // The parent's own rules come first; the first scan's rules (to keep what was already installed working) wait, closed,
  // in their own sections below, so the list a parent reads is the list they wrote. "Block non-Firefox browsers" isn't
  // listed: it is a switch on the Websites page.
  const fromScan = (r) => r.source === "scan" || r.source === "baseline";
  const own = rules.filter((r) => !fromScan(r) && r.source !== "safety" && r.source !== "installer" && !(r.kept && !r.kept.reviewedAt)),
    scanned = rules.filter(fromScan), installed = rules.filter((r) => r.source === "installer");
  const sourceText = (r) => (r.kept ? "kept when " + r.kept.joined + " joined" : RULE_SOURCES[r.source] || r.source) +
    (r.origin && !r.kept ? " · " + r.origin : "");
  // One compact row per rule: the action, the rule in words with where it came from, and its buttons; the exact rule
  // text is folded.
  const table = (list) => {
    const t = el("div", { class: "rules" });
    for (const r of list) {
      const paths = r.type === "conditions" && r.conditions && r.conditions.paths;
      t.append(el("div", { class: "rule" },
        el("div", { class: "rule-act" }, el("span", { class: "chip " + (r.action === "block" ? "block" : "ok"), text: r.action === "block" ? "Block" : "Allow" }),
          r.muted ? el("span", { class: "chip", title: "No message on the PC when this rule closes a program", text: "muted" }) : null),
        el("div", { class: "rule-main" },
          el("div", { class: "rule-sentence", text: r.sentence }),
          r.description ? el("div", { class: "small muted", text: r.description }) : null,
          el("div", { class: "small muted rule-src", text: sourceText(r) }),
          el("details", { class: "rule-text" }, el("summary", { class: "small", text: "Rule text" }),
            el("div", { class: "code small pre-lines", text: paths ? paths.join("\n") : r.text }))),
        el("div", {}, el("div", { class: "row rule-btns" },
          el("button", { class: "small", onclick: () => editRule(scope, r) }, "Edit"),
          r.action === "block" ? el("button", { class: "small", title: r.muted ? "Show a message on the PC again when this rule closes a program" : "No message on the PC when this rule closes a program",
            onclick: async () => {
              try { await api("PUT", scope.base + "/rules/" + r.id, { ...ruleBody(r), muted: !r.muted }); toast(r.muted ? "Notifications on" : "Muted"); scope.back("rules"); }
              catch (e) { toast(e.message); }
            } }, r.muted ? "Unmute" : "Mute") : null,
          el("button", { class: "small danger", onclick: () => deleteRule(scope, r) }, "Delete")))));
    }
    return t;
  };
  body.append(el("div", { class: "card" }, own.length ? table(own)
    : el("p", { class: "muted", text: "No rules yet. Use Allow… or Block… on the Programs tab, or Add a rule." })));
  if (installed.length) {
    // One entry per install: the rules an installer you allowed brought, together (the Programs tab shows it as one app).
    const byInstall = new Map();
    for (const r of installed) { const k = r.installId || r.id; if (!byInstall.has(k)) byInstall.set(k, []); byInstall.get(k).push(r); }
    body.append(el("details", { class: "card subdued" },
      el("summary", { text: "Allowed with installers you allowed (" + plural(byInstall.size, "install") + ")" }),
      el("p", { class: "small muted", text: "When an installer you allowed runs, KidsCtrl allows what it installs. You can edit or delete these rules, or block a program on the Programs tab." }),
      ...[...byInstall.values()].map((list) => el("div", { class: "install-rules" },
        el("strong", { text: list[0].description || "An install" }), table(list)))));
  }
  if (scanned.length && scope.shared) {
    // One section per PC, in the order they joined: what each one's first scan added for all of them.
    const byPc = new Map();
    for (const r of scanned) { const k = r.origin || "a PC"; if (!byPc.has(k)) byPc.set(k, []); byPc.get(k).push(r); }
    for (const [pc, list] of byPc)
      body.append(el("details", { class: "card subdued" },
        el("summary", { text: "Allowed by the first scan of " + pc + " (" + list.length + ")" }),
        el("p", { class: "small muted", text: "When " + pc + " joined, KidsCtrl allowed what was already installed, so nothing stopped working. These rules apply to all your PCs. You can edit or delete them, or block a program on the Programs tab." }),
        table(list)));
  } else if (scanned.length) {
    body.append(el("details", { class: "card subdued" },
      el("summary", { text: "Allowed by the first scan (" + scanned.length + ")" }),
      el("p", { class: "small muted", text: "When this PC was set up, KidsCtrl allowed what was already installed, so nothing stopped working. You can edit or delete these rules, or block a program on the Programs tab." }),
      table(scanned)));
  }
}

// "Add a rule" and "Edit" on the Rules tab, and Modify… on the Programs tab: the rule builder. `back`: the tab after saving.
function editRule(scope, rule, back = "rules") {
  ruleBuilder({
    scope, ruleId: rule ? rule.id : null, title: rule ? "Edit rule" : "Add a rule",
    rule: rule || { action: "block", type: "conditions", conditions: { paths: [""] } },
    onSave: async (body) => {
      await api(rule ? "PUT" : "POST", scope.base + "/rules" + (rule ? "/" + rule.id : ""), body);
      toast("Saved"); refreshStatus(); scope.back(back);
      return true;
    },
    onDelete: rule && rule.id ? (closeBuilder) => deleteRule(scope, rule, back, closeBuilder) : null,
  });
}

// Delete on the Rules tab, and Delete rule… in Edit and Modify…: the confirmation says what happens to the programs the
// rule decides. `done` closes the rule builder.
function deleteRule(scope, r, back = "rules", done = null) {
  const after = r.action === "block"
    ? "The programs it blocks can run again, unless another rule blocks them."
    : "The programs it allows are then decided by your other rules, by KidsCtrl's built-in rules (parts of Windows " +
      "stay allowed), or by the PC's setting for newly installed programs. A program that nothing else allows is then " +
      "blocked if that setting blocks new programs.";
  confirmDialog("Delete this rule?",
    (r.sentence ? "“" + r.sentence + "” " : "") + after +
      (scope.shared ? " The rule is removed for all your PCs." : " The rule is removed from this PC.") +
      " You cannot undo this. To get it back, add the rule again.",
    "Delete rule",
    async () => {
      try {
        await api("DELETE", scope.base + "/rules/" + r.id);
        if (done) done();
        toast("Rule deleted"); refreshStatus(); scope.back(back);
      } catch (e) { toast(e.message); }
    }, { danger: true });
}

// Accepts a video ID or a YouTube link and returns the 11-character ID (anything else is left for the server to reject).
function videoId(text) {
  const m = text.match(/(?:[?&]v=|youtu\.be\/|\/shorts\/|\/embed\/|\/live\/)([A-Za-z0-9_-]{11})/);
  return m ? m[1] : text;
}

async function tabSettings(id, device, body) {
  const s = device.settings;
  const select = (value, options) => {
    const sel = el("select", {}, ...options.map(([v, text]) => el("option", { value: v, text })));
    sel.value = value;
    return sel;
  };
  const checkbox = (checked) => { const c = el("input", { type: "checkbox" }); c.checked = !!checked; return c; };
  const textarea = (rows, placeholder, values) => { const t = el("textarea", { rows, placeholder }); t.value = (values || []).join("\n"); return t; };

  const mode = select(s.mode, [["audit", "Audit — only report, close nothing"], ["enforce", "Enforce — close blocked programs"]]);
  const def = select(s.defaultAction, [["block", "Block until a parent allows"], ["allow", "Allow"]]);
  const utilities = s.utilities.map((u) => ({ u, box: checkbox(u.blocked) }));
  const logOn = checkbox(s.logging.enabled);
  const logLevel = select(s.logging.minLevel, LOG_LEVELS);

  // Websites and YouTube have a tab of their own (Websites).
  const save = async () => {
    try {
      await api("PATCH", "devices/" + id, {
        mode: mode.value, defaultAction: def.value,
        utilities: Object.fromEntries(utilities.map(({ u, box }) => [u.id, box.checked])),
        logging: { enabled: logOn.checked, minLevel: logLevel.value },
      });
      toast("Settings saved"); renderDevice(id, "settings");
    } catch (e) { toast(e.message); }
  };
  body.append(
    clientVersionCard(id, device),
    el("div", { class: "card" }, el("h3", { text: "Enforcement" }),
      el("label", { class: "field" }, el("span", { text: "Mode" }), mode),
      el("label", { class: "field" }, el("span", { text: "Newly installed programs" }), def)),
    el("div", { class: "card" }, el("h3", { text: "Built-in utilities" }),
      el("p", { class: "small muted", text: "Windows tools that could be used to get around KidsCtrl. Checked = blocked for children." }),
      ...utilities.map(({ u, box }) => el("label", { class: "row utility" }, box,
        el("span", {}, el("strong", { text: "Block " + u.label }), u.blockByDefault ? "" : " (allowed by default)",
          el("div", { class: "small muted", text: u.description }))))),
    el("div", { class: "card" }, el("h3", { text: "Debugging logs" }),
      el("p", { class: "small muted", text: "Problems KidsCtrl on this PC reports, for troubleshooting. The server keeps the newest 500 lines." }),
      s.logsSupported ? null : el("div", { class: "warnbox", text: "This PC's KidsCtrl is too old to send a log (it needs 0.9 or later)." }),
      el("label", { class: "row" }, logOn, el("span", { text: "Send this PC's debugging log to the server" })),
      el("label", { class: "field" }, el("span", { text: "Send from this level up" }), logLevel),
      el("button", { onclick: () => renderDeviceLogs(id) }, "View debugging logs")),
    el("div", { class: "row" }, el("button", { class: "primary", onclick: save }, "Save settings")));
}

// The PC's KidsCtrl against the setup this server offers. KidsCtrl 0.24 and later update themselves when asked: now, or
// once downtime locks the PC (the request waits in the PC's policy while it is offline).
function clientVersionCard(id, device) {
  const s = device.summary, c = device.settings.client, p = c.pending;
  const card = el("div", { class: "card" }, el("h3", { text: "KidsCtrl version" }),
    kv("On this PC", s.agentVersion || "—"),
    kv("On the server", c.available || "no setup in its downloads folder"));
  if (p) card.append(el("p", { class: "small", text: "Updating to " + p.version + " " +
    (p.whenIdle ? "automatically, once nobody uses the PC or at downtime" : p.atDowntime ? "at the next downtime" : s.online ? "now" : "when the PC is online again") +
    " (asked " + when(p.requestedAt) + ")." }));
  else if (c.auto && c.newer && c.supported) card.append(el("p", { class: "small muted", text: "The server asks it to update to " + c.available + " within 15 minutes." }));
  if (!c.newer) return card;
  if (!c.supported) {
    card.append(el("p", { class: "small muted", text: "KidsCtrl " + (s.agentVersion || "on this PC") + " can't update itself: run the new setup on the PC once. From " + c.minVersion + " on, it updates from here." }));
    return card;
  }
  card.append(el("div", { class: "row mt" }, el("button", { class: "primary", onclick: () => updateClientDialog(id, s, c.available, device.downtime) }, "Update client…")));
  return card;
}

function updateClientDialog(id, s, version, dt) {
  const st = dt.state && dt.state.enabled ? dt.state : null;
  const send = async (atDowntime) => {
    try {
      await api("POST", "devices/" + id + "/update", { atDowntime });
      close(); toast(s.name + " updates " + (atDowntime ? "at the next downtime" : "now")); renderDevice(id, "settings");
    } catch (e) { toast(e.message); }
  };
  const close = modal("Update KidsCtrl on " + s.name + " to " + version + "?",
    el("p", { class: "small muted", text: "The PC downloads the new version from this server and installs it by itself. KidsCtrl restarts there for a moment, and an open Firefox restarts if the YouTube extension changed." }),
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: () => send(false) }, "Update now"),
      el("button", { disabled: !st, onclick: () => send(true) }, "At next downtime")),
    el("p", { class: "small muted", text: !st ? "Downtime is off on this PC." : st.active ? "Downtime is on now: it updates right away."
      : st.next ? "Next downtime: " + pcClock(st.next, dt.clockOffsetMinutes) + "." : "" }),
    el("div", { class: "row mt" }, el("button", { onclick: () => close() }, "Cancel")));
}

// ---- debugging logs ----------------------------------------------------------------------
// A PC's debugging log (PC › Settings › View debugging logs): the newest lines its KidsCtrl sent, as its log settings
// allowed. Refreshes every 5 s; the level filter only narrows what is shown here.

const LOG_LEVELS = [["error", "Errors only"], ["warn", "Warnings and errors"], ["info", "Everything (information, warnings and errors)"]];
const LOG_CHIP = { error: "block", warn: "warn", info: "" };

async function renderDeviceLogs(id, filter = "info") {
  const v = beginView("logs", pcAddress(id, "logs"));
  let device;
  try { device = await GET("devices/" + id); } catch (e) { return toast(e.message); }
  if (!v.alive()) return;
  const name = device.summary.name;
  const status = el("p", { class: "small muted" });
  const list = el("div", { class: "card loglines" });
  const filters = el("div", { class: "seg", role: "tablist", "aria-label": "Show" },
    ...[["info", "All"], ["warn", "Warnings and errors"], ["error", "Errors"]].map(([key, label]) =>
      el("button", { class: key === filter ? "active" : "", role: "tab", "aria-selected": key === filter ? "true" : "false",
        onclick: () => renderDeviceLogs(id, key) }, label)));
  const draw = async () => {
    let logs;
    try { logs = await GET("devices/" + id + "/logs?level=" + filter); } catch (e) { list.replaceChildren(el("div", { class: "muted", text: e.message })); return; }
    if (!v.alive()) return;
    const st = logs.settings;
    status.textContent = (!logs.supported ? "This PC's KidsCtrl is too old to send a log (it needs 0.9 or later). "
      : st.enabled ? "This PC sends " + (LOG_LEVELS.find(([k]) => k === st.minLevel) || [, st.minLevel])[1].toLowerCase() + ". "
      : "The log is off: this PC sends nothing. ") + "The server keeps the newest " + logs.kept + " lines.";
    if (!logs.lines.length) { list.replaceChildren(el("div", { class: "muted", text: "No lines yet." })); return; }
    list.replaceChildren(el("table", { class: "logtable" },
      el("tr", {}, el("th", { text: "When" }), el("th", { text: "Level" }), el("th", { text: "From" }), el("th", { text: "Message" })),
      ...logs.lines.map((l) => el("tr", {},
        el("td", { class: "small nowrap", title: "Received " + new Date(l.received).toLocaleString(), text: new Date(l.time).toLocaleString() }),
        el("td", {}, el("span", { class: "chip " + (LOG_CHIP[l.level] || ""), text: l.level.toUpperCase() })),
        el("td", { class: "small nowrap", text: l.source }),
        el("td", { class: "small logmsg", text: l.message })))));
  };
  show(el("div", {},
    trail(["‹ All PCs", "#/pcs"], [name, pcAddress(id)], ["PC settings", pcAddress(id, "settings")], ["Debugging logs"]),
    el("div", { class: "spread" }, el("h2", { text: "Debugging logs — " + name }),
      el("div", { class: "row" },
        el("button", { onclick: () => draw() }, "Refresh"),
        el("button", { class: "danger", onclick: () => confirmDialog("Clear the log?", "The lines kept for " + name + " are deleted.", "Clear",
          async () => { try { await api("DELETE", "devices/" + id + "/logs"); toast("Cleared"); draw(); } catch (e) { toast(e.message); } }, { danger: true }) }, "Clear"))),
    el("div", { class: "filters" }, filters, status),
    list));
  await draw();
  v.every(5000, draw);
}

// ---- websites --------------------------------------------------------------------------
// A PC's Websites tab: its website filter, its YouTube settings and its browser settings. The filter either allows
// every site except the blocked ones, or blocks every site except the allowed ones (then the policy's blocked list
// holds "*", which the agent writes as the browsers' "every site" and the Firefox extension enforces live). A family
// with several PCs can save the same settings to the others.

const WEB_ALL = "*";
// What the server would keep of a typed or pasted entry: the site's name ("https://www.example.com/a" -> example.com).
function cleanSite(raw) {
  let d = raw.trim();
  if (!d) return "";
  if (d.includes("://")) { try { d = new URL(d).hostname; } catch { /* the server explains what's wrong */ } }
  d = d.split("/")[0].replace(/^\*\./, "").replace(/\.$/, "").toLowerCase();
  if (d.startsWith("www.") && d.indexOf(".", 4) > 0) d = d.slice(4);
  return d;
}

// An editable list of websites: one row per site with its remove button, and a box that takes one or more (separated by
// spaces, commas or new lines, or a pasted link).
function siteList(values, { placeholder, empty, onChange }) {
  const items = values.filter((d) => d !== WEB_ALL);
  const list = el("ul", { class: "sitelist" });
  const input = el("input", { placeholder, "aria-label": placeholder });
  const draw = () => list.replaceChildren(...(items.length
    ? items.map((d, i) => el("li", {},
        el("span", { class: "site", text: d }),
        el("button", { class: "small", title: "Remove " + d, "aria-label": "Remove " + d, onclick: () => { items.splice(i, 1); draw(); onChange(); } }, "Remove")))
    : [el("li", { class: "muted small empty", text: empty })]));
  const add = () => {
    const fresh = input.value.split(/[\s,;]+/).map(cleanSite).filter((d) => d && d !== WEB_ALL && !items.includes(d));
    input.value = "";
    if (!fresh.length) return;
    items.push(...new Set(fresh)); draw(); onChange();
  };
  input.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); add(); } });
  draw();
  return { node: el("div", { class: "sitebox" }, list, el("div", { class: "row siteadd" }, input, el("button", { onclick: add }, "Add"))), values: () => [...items] };
}

// A channel entry as the extension reads it (see parseChannelEntry): "UC…" or "@handle", from either one or a link to
// the channel; null for anything else.
function channelKey(raw) {
  let s = raw.trim();
  if (/^(https?:\/\/)?([\w-]+\.)?youtube\.com\//i.test(s)) {
    const m = s.match(/youtube\.com\/(@[^/?#]+)/i) || s.match(/youtube\.com\/channel\/(UC[\w-]{22})/);
    if (!m) return null;
    try { s = decodeURIComponent(m[1]); } catch { return null; }
  }
  if (/^UC[\w-]{22}$/.test(s)) return s;
  if (!s || /[\s/?#%\\]/.test(s)) return null;
  return s.startsWith("@") ? s : "@" + s;
}

// A YouTube list as tiles: each video or channel with its picture and title (the server asks YouTube), linked to YouTube,
// with an × to remove it. The box adds one or more links, IDs or @handles; YouTube must know each one, but when YouTube
// can't be asked, it's added with its ID only.
function ytList(values, { video, placeholder, empty, onChange }) {
  const what = video ? "video" : "channel";
  const keyOf = (raw) => { const id = video ? videoId(raw.trim()) : channelKey(raw); return video && !/^[\w-]{11}$/.test(id) ? null : id; };
  const look = (key) => GET("youtube/" + what + "s/" + encodeURIComponent(key)).catch(() => ({ status: "unreachable" }));
  // Everything that names an entry, so the same channel by ID and by @handle counts as one.
  const names = (it) => [it.value, it.key, it.info && it.info.id, it.info && it.info.handle].filter(Boolean).map((x) => x.toLowerCase());
  const items = values.map((value) => ({ value, key: keyOf(value), info: null }));
  const grid = el("ul", { class: "yt-tiles" });
  const input = el("input", { placeholder, "aria-label": placeholder });
  const note = el("p", { class: "small yt-note", role: "status" });
  const tile = (it) => {
    const i = it.info || {};
    const href = it.key && (video ? "https://www.youtube.com/watch?v=" + it.key : "https://www.youtube.com/" + (it.key.startsWith("@") ? it.key : "channel/" + it.key));
    const title = i.title || (video ? "Video " + it.value : it.value);
    const picture = i.picture || (video && it.key ? "https://i.ytimg.com/vi/" + it.key + "/mqdefault.jpg" : null);
    const sub = !it.key ? "Not a " + what + " link KidsCtrl can use"
      : i.status === "missing" ? "YouTube does not know this " + what
      : !it.info ? "Looking it up…"
      : video ? i.channel || it.key : i.handle || it.key;
    const link = (cls, ...kids) => href ? el("a", { class: cls, href, target: "_blank", rel: "noopener noreferrer" }, ...kids) : el("span", { class: cls }, ...kids);
    it.node = el("li", { class: "yt-tile" + (video ? "" : " channel") + (!it.key || i.status === "missing" ? " missing" : "") },
      link("yt-pic", picture ? el("img", { src: picture, alt: "", loading: "lazy" }) : el("span", { class: "yt-avatar", "aria-hidden": "true", text: title.replace(/^@/, "").charAt(0).toUpperCase() })),
      el("div", { class: "yt-text" },
        link("yt-title", title),
        el("span", { class: "small muted yt-line", text: sub })),
      el("button", { type: "button", class: "yt-remove", title: "Remove " + title, "aria-label": "Remove " + title, onclick: () => {
        items.splice(items.indexOf(it), 1); draw(); onChange();
      } }, "×"));
    return it.node;
  };
  const draw = () => grid.replaceChildren(...(items.length ? items.map(tile) : [el("li", { class: "muted small empty", text: empty })]));
  const fill = async (it) => { it.info = await look(it.key); if (it.node && it.node.isConnected) it.node.replaceWith(tile(it)); };
  const addBtn = el("button", { type: "button" }, "Add");
  const add = async () => {
    const raw = input.value.split(/[\s,]+/).filter(Boolean);
    if (!raw.length) return;
    addBtn.disabled = true;
    note.textContent = "Looking it up on YouTube…";
    const problems = [], kept = [];
    const fresh = raw.map((r) => ({ r, key: keyOf(r) }));
    const infos = await Promise.all(fresh.map((f) => f.key ? look(f.key) : null));
    let unreachable = 0, added = 0;
    fresh.forEach((f, n) => {
      const it = { value: f.key, key: f.key, info: infos[n] };
      if (!f.key) { problems.push("“" + f.r + "” isn't a " + what + " link or ID."); kept.push(f.r); return; }
      if (it.info.status === "missing") { problems.push("YouTube does not know the " + what + " “" + f.r + "”."); kept.push(f.r); return; }
      if (items.some((x) => names(x).some((nm) => names(it).includes(nm)))) { problems.push("“" + (it.info.title || f.r) + "” is already on the list."); return; }
      if (it.info.status === "unreachable") unreachable++;
      items.push(it); added++;
    });
    if (unreachable) problems.push("YouTube could not be reached, so " + (unreachable === 1 ? "the new " + what + " shows only its ID." : unreachable + " new " + what + "s show only their IDs."));
    if (items.length && grid.querySelector(".empty")) grid.replaceChildren();
    for (const it of items) if (!it.node || !it.node.isConnected) grid.append(tile(it));
    if (added) onChange();
    input.value = kept.join(" ");
    note.textContent = problems.join(" ");
    addBtn.disabled = false;
  };
  addBtn.addEventListener("click", add);
  input.addEventListener("keydown", (e) => { if (e.key === "Enter") { e.preventDefault(); add(); } });
  draw();
  for (const it of items) if (it.key) fill(it);
  return { node: el("div", { class: "yt-list" }, grid, el("div", { class: "row siteadd" }, input, addBtn), note), values: () => items.map((it) => it.value) };
}

// ---- website categories (Cloudflare) ---------------------------------------------------
// A category list as the parent picks it: a top-level category stands for all of its subcategories (and any Cloudflare
// adds later); a subcategory on its own is just that one; ticking every subcategory becomes the whole category. The
// tab shows a table of what is chosen and what each covers; the dialog has the categories on the left and the one
// being looked at on the right, with its description and each subcategory's.
const catHasSubs = (c) => c.subcategories.length > 1 || (c.subcategories.length === 1 && c.subcategories[0].name !== c.name);
const catDesc = (c) => c.description || (c.subcategories[0] && c.subcategories[0].description) || "";
function catState(sel, c) {
  if (sel.has(c.id)) return "all";
  const n = c.subcategories.filter((s) => sel.has(s.id)).length;
  return n === 0 ? "none" : n === c.subcategories.length || !catHasSubs(c) ? "all" : "some";
}
function catSetAll(sel, c, on) {
  for (const s of c.subcategories) sel.delete(s.id);
  if (on) sel.add(c.id); else sel.delete(c.id);
}
function catSetSub(sel, c, s, on) {
  if (sel.has(c.id)) { sel.delete(c.id); for (const o of c.subcategories) sel.add(o.id); }
  if (on) sel.add(s.id); else sel.delete(s.id);
  if (c.subcategories.every((o) => sel.has(o.id))) catSetAll(sel, c, true);
}
const catSorted = (catalog) => catalog ? [...catalog.categories].sort((a, b) => a.name.localeCompare(b.name)) : [];

// What is chosen, in the dialog's order: whole categories, and single subcategories under their category's name. An ID
// Cloudflare's list doesn't have (any more) is still shown, so it can be removed.
function catEntries(catalog, ids) {
  const sel = new Set(ids), out = [];
  for (const c of catSorted(catalog)) {
    if (sel.has(c.id)) { out.push({ id: c.id, name: c.name, description: catDesc(c) }); sel.delete(c.id); }
    for (const s of c.subcategories) if (sel.delete(s.id)) out.push({ id: s.id, name: s.name, parent: c.name, description: s.description || "" });
  }
  for (const id of sel) out.push({ id, name: "Category " + id, description: catalog ? "Not in Cloudflare's list any more." : "" });
  return out;
}

// The chosen categories as buttons grouped by their parent category (a whole parent shows as "All of …"): an allowed
// one green with a check mark, a blocked one red. Each has ✕ to take it off; its description is its tooltip. Choose
// categories… opens the full list with search and what each covers.
// locked: shown, but not changeable (website categories don't work now: no Cloudflare, or a refused token).
function categoryPicker(catalog, values, { title, verb, empty, onChange, locked = false }) {
  let chosen = [...new Set(values)];
  const box = el("div", {});
  const draw = () => {
    const groups = new Map();
    for (const e of catEntries(catalog, chosen)) {
      const g = e.parent || e.name;
      (groups.get(g) || groups.set(g, []).get(g)).push(e);
    }
    box.replaceChildren(...[   // replaceChildren would show a null as the text "null"
      groups.size ? el("div", { class: "cat-groups" }, ...[...groups].map(([g, list]) => el("div", { class: "cat-group" },
        el("div", { class: "cat-group-name", text: g }),
        el("div", { class: "pills" }, ...list.map((e) => el("span", { class: "catpill " + (verb === "Allow" ? "allowed" : "blocked"), title: e.description || "" },
          el("span", { class: "cat-name", text: e.parent ? e.name : "All of " + e.name }),
          locked ? null : el("button", { class: "pill-x", "aria-label": "Remove " + e.name, title: "Remove " + e.name,
            onclick: () => { chosen = chosen.filter((x) => x !== e.id); draw(); onChange(); } }, "✕")))))))
        : el("div", { class: "muted small empty-note", text: empty }),
      locked ? null : el("div", { class: "row" }, el("button", { onclick: open }, "Choose categories…"))].filter(Boolean));
  };
  const open = () => {
    if (!catalog) return toast("The category list couldn't be loaded. Reload the page.");
    const work = new Set(chosen);
    const cats = catSorted(catalog);
    let current = cats.find((c) => catState(work, c) !== "none") || cats[0];
    const search = el("input", { type: "search", placeholder: "Find a category: games, chat, school…", "aria-label": "Find a category" });
    const nav = el("nav", { class: "pc-nav", "aria-label": "Categories" });
    const detail = el("section", { class: "pc-detail" });
    const count = el("span", { class: "small muted grow" });
    const matches = (q, ...texts) => !q || texts.some((t) => (t || "").toLowerCase().includes(q));
    const catMatches = (q, c) => matches(q, c.name, c.description) || c.subcategories.some((s) => matches(q, s.name, s.description));
    const markLabel = { all: "chosen", some: "partly chosen", none: "" };
    const drawNav = (shown) => {
      const group = (label, list) => list.length ? [el("div", { class: "pc-groupname", text: label }), ...list.map((c) => {
        const st = catState(work, c);
        return el("button", { class: c === current ? "active" : "", "aria-current": c === current ? "true" : null, onclick: () => { current = c; redraw(); } },
          el("span", { text: c.name }), el("span", { class: "pc-mark " + st, title: markLabel[st], "aria-label": markLabel[st] }));
      })] : [];
      nav.replaceChildren(...(shown.length ? [...group("Content", shown.filter((c) => !c.security)), ...group("Security", shown.filter((c) => c.security))]
        : [el("div", { class: "muted small empty-note", text: "No category matches." })]));
    };
    const drawDetail = (c) => {
      if (!c) return detail.replaceChildren();
      const st = catState(work, c);
      const row = (input, name, description, cls) => el("label", { class: "pc-row " + cls }, input, el("span", { class: "pc-subname", text: name }), el("p", { class: "desc", text: description }));
      const all = el("input", { type: "checkbox" });
      all.checked = st === "all"; all.indeterminate = st === "some";
      all.addEventListener("change", () => { catSetAll(work, c, all.checked); redraw(); });
      detail.replaceChildren(
        el("h4", { text: c.name }), el("p", { class: "desc", text: catDesc(c) }),
        el("div", { class: "pc-rows" },
          row(all, catHasSubs(c) ? verb + " all of " + c.name : verb + " " + c.name,
            catHasSubs(c) ? "Every subcategory, including new ones." : "", "head" + (st === "all" ? " on" : "")),
          catHasSubs(c) ? c.subcategories.map((s) => {
            const b = el("input", { type: "checkbox" });
            b.checked = work.has(c.id) || work.has(s.id);
            b.addEventListener("change", () => { catSetSub(work, c, s, b.checked); redraw(); });
            return row(b, s.name, s.description || "", b.checked ? "on" : "");
          }) : null));
    };
    const redraw = () => {
      const q = search.value.trim().toLowerCase();
      const shown = cats.filter((c) => catMatches(q, c));
      if (shown.length && !shown.includes(current)) current = shown[0];
      drawNav(shown);
      drawDetail(shown.length ? current : null);
      count.textContent = plural(catEntries(catalog, [...work]).length, "category").replace("categorys", "categories") + " chosen";
    };
    search.addEventListener("input", redraw);
    const close = modal(title,
      el("p", { class: "small muted", text: "Pick a category on the left to see what it covers. Tick the whole category, or only some of it." }),
      search,
      el("div", { class: "pc-panes" }, nav, detail),
      el("div", { class: "modal-foot" }, count,
        el("button", { onclick: () => close() }, "Cancel"),
        el("button", { class: "primary", onclick: () => { chosen = [...work]; close(); draw(); onChange(); } }, "Done")));
    close.box.classList.add("wide", "pc-modal");
    redraw();
  };
  draw();
  return { node: box, values: () => [...chosen], set: (ids) => { chosen = [...new Set(ids)]; draw(); } };
}

// What the Websites tab says about the PC's category filter.
function categoryStatus(st, cloud, supported) {
  const line = (chip, text, ...extra) => el("p", { class: "small cat-status with-help" },
    el("span", {}, chip ? el("span", { class: "chip " + chip, text: chip === "ok" ? "on" : chip === "block" ? "problem" : "not yet" }) : null, " ", text), ...extra);
  if (cloud?.status?.state === "refused") return line("block", "Cloudflare refused the saved API token, so the categories cannot change. Save a token that works under Settings › Website categories. Until then, the PCs keep the categories they have.");
  if (!cloud || !cloud.tokenSet) return line("warn", "Categories need a free Cloudflare account: set it up under Settings › Website categories.", helpButton("cloudflareToken"));
  if (!supported) return line("warn", "Update KidsCtrl on this PC to use categories.");
  if (!st || st.state === "off") return line(null, "Choose categories to use them on this PC.");
  if (st.state === "active") return line("ok", "Categories work on this PC (Cloudflare Gateway) since " + when(st.since) + ".");
  if (st.state === "pending") return line("warn", "Setting the categories up at Cloudflare…");
  if (st.state === "error") return line("block", "Cloudflare: " + st.message + " (tried " + when(st.since) + ")");
  return line("warn", "Waiting for Cloudflare.");
}

function tabWebsites(id, device, body) {
  return websitesForm(pcScope(id), body, {
    name: device.summary.name, web: device.settings.web, yt: device.settings.youTube, browsers: device.settings.blockOtherBrowsers,
    noFirefox: device.summary.status?.firefoxInstalled === false ? [device.summary.name] : [],
    filters: [{ name: device.summary.name, status: device.settings.categories, supported: device.settings.webSupported }] });
}

// House rules › Websites (synced settings): one website filter, YouTube and browser settings for all PCs.
function sharedWebsites(body, shared) {
  return websitesForm(sharedScope(), body, {
    name: "all PCs", web: shared.web, yt: shared.youTube, browsers: shared.blockOtherBrowsers,
    noFirefox: shared.devices.filter((d) => d.summary.status?.firefoxInstalled === false).map((d) => d.summary.name),
    filters: shared.devices.map((d) => ({ name: d.summary.name, status: d.categories, supported: d.webSupported })) });
}

// `filters`: per PC, where its category filter stands at Cloudflare and whether its KidsCtrl has one. `browsers`: "Block
// non-Firefox browsers" is on; `noFirefox`: the PCs where it isn't in force, because Firefox isn't installed there.
async function websitesForm(scope, body, { name, web, yt, browsers, noFirefox, filters }) {
  const id = scope.id;
  let devices = [], catalog = null, cloud = null;
  [devices, catalog, cloud] = await Promise.all([
    scope.shared ? [] : GET("devices").catch(() => []),   // without the list, no "Other PCs"
    GET("web/categories").catch(() => null), // without it, categories show as numbers
    GET("cloudflare").catch(() => null)]);

  const dirtyNote = el("span", { class: "small muted", text: "" });
  const changed = () => { dirtyNote.textContent = "Unsaved changes"; };

  // The filter: allow all except… / block all except…
  const radio = (value, title, text) => {
    const r = el("input", { type: "radio", name: "webmode", value });
    return { r, node: el("label", { class: "mode-option" }, r, el("span", {}, el("strong", { text: title }), el("div", { class: "small muted", text }))) };
  };
  const allowAll = radio("blocklist", "Allow all websites, except the ones I block",
    "Every site opens, except the blocked ones below (and their subdomains).");
  const blockAll = radio("allowlist", "Block all websites, except the ones I allow",
    "Only the sites below (and their subdomains) open; everything else shows a block page.");
  let modeNow = web.blockedDomains.includes(WEB_ALL) ? "allowlist" : "blocklist";
  (modeNow === "allowlist" ? blockAll : allowAll).r.checked = true;
  const blocked = siteList(web.blockedDomains, { placeholder: "a site to block, e.g. tiktok.com", empty: "Nothing blocked yet.", onChange: changed });
  const allowed = siteList(web.allowedDomains, { placeholder: "a site to allow, e.g. wikipedia.org", empty: "Nothing allowed yet: every site is blocked.", onChange: changed });
  const exceptions = siteList(web.allowedDomains, { placeholder: "e.g. music.youtube.com", empty: "No exceptions.", onChange: changed });
  // Categories: blocked ones while every site is allowed, allowed ones while every site is blocked; both are kept. They
  // can't change while website categories don't work (the server refuses that too).
  const locked = !!cloud?.status && cloud.status.state !== "on";
  const blockedCats = categoryPicker(catalog, web.blockedCategories || [], { title: "Blocked categories", verb: "Block", empty: "No category blocked.", onChange: changed, locked });
  const allowedCats = categoryPicker(catalog, web.allowedCategories || [], { title: "Allowed categories", verb: "Allow", empty: "No category allowed: only the sites above open.", onChange: changed, locked });
  const alwaysCount = el("span", { class: "small muted" });
  const countAlways = (n) => { alwaysCount.textContent = " · " + n + (n === 1 ? " category" : " categories") + ", in both filter modes"; };
  const alwaysCats = categoryPicker(catalog, web.alwaysBlockedCategories || [], { title: "Always blocked", verb: "Block", empty: "Nothing is always blocked.",
    onChange: () => { countAlways(alwaysCats.values().length); changed(); }, locked });
  countAlways(alwaysCats.values().length);
  // Each PC has its own filter at Cloudflare, fed the same categories.
  const catStatus = filters.length === 1 && !scope.shared ? categoryStatus(filters[0].status, cloud, filters[0].supported)
    : el("div", {}, ...(filters.length ? filters.map((f) => el("div", { class: "row" }, el("strong", { class: "small", text: f.name + ":" }), categoryStatus(f.status, cloud, f.supported)))
      : [el("div", { class: "small muted", text: "No PC yet: the categories wait for the first one." })]));
  const catNote = "Your own lists above always win; categories decide the other sites.";
  const listSlot = el("div", {});
  const drawLists = () => {
    if (modeNow === "allowlist") {
      listSlot.replaceChildren(
        el("h4", { text: "Allowed websites" }), allowed.node,
        el("p", { class: "small muted", text: "A site includes its subdomains: wikipedia.org also allows en.wikipedia.org. Some sites need others: signing in with Google needs google.com." }),
        // The blocked list (kept from "allow all") still blocks a site whose category is allowed.
        el("details", { class: "exceptions", open: blocked.values().length > 0 },
          el("summary", { class: "small", text: "Exceptions: always blocked, even if their category is allowed" }), blocked.node),
        el("h4", { text: "Allowed categories" }),
        el("p", { class: "small muted", text: "Sites in these categories open too, e.g. Education. " + catNote }),
        allowedCats.node, catStatus);
    } else {
      listSlot.replaceChildren(
        el("h4", { text: "Blocked websites" }), blocked.node,
        el("details", { class: "exceptions", open: exceptions.values().length > 0 },
          el("summary", { class: "small", text: "Exceptions: always allowed, even inside a blocked site or category" }), exceptions.node),
        el("h4", { text: "Blocked categories" }),
        el("p", { class: "small muted", text: "Sites in these categories are blocked too, e.g. Gaming or Social Networks. " + catNote }),
        blockedCats.node, catStatus);
    }
  };
  for (const o of [allowAll, blockAll]) o.r.addEventListener("change", () => {
    // The allowed list and the exceptions are the same list: what was allowed stays allowed after switching.
    const keep = modeNow === "allowlist" ? allowed.values() : exceptions.values();
    modeNow = o.r.value;
    const fresh = siteList(keep, modeNow === "allowlist"
      ? { placeholder: "a site to allow, e.g. wikipedia.org", empty: "Nothing allowed yet: every site is blocked.", onChange: changed }
      : { placeholder: "e.g. music.youtube.com", empty: "No exceptions.", onChange: changed });
    if (modeNow === "allowlist") Object.assign(allowed, fresh); else Object.assign(exceptions, fresh);
    drawLists(); changed();
  });
  drawLists();

  const checkbox = (checked) => { const c = el("input", { type: "checkbox" }); c.checked = !!checked; c.addEventListener("change", changed); return c; };
  const select = (value, options) => {
    const sel = el("select", {}, ...options.map(([val, text]) => el("option", { value: val, text })));
    sel.value = value; sel.addEventListener("change", changed);
    return sel;
  };
  const otherBrowsers = checkbox(browsers);
  const doh = checkbox(web.disableBrowserDoh);
  const priv = checkbox(web.disablePrivateBrowsing);
  const safeMode = checkbox(web.disableFirefoxSafeMode !== false);
  const ytMode = select(yt.channelMode, [["off", "Off — every channel plays"], ["allowlist", "Only the channels below"], ["blocklist", "Every channel except the ones below"]]);
  const channels = ytList(yt.channels || [], { video: false, placeholder: "a channel link, ID (UC…) or @handle", empty: "No channels yet.", onChange: changed });
  const videos = ytList(yt.allowedVideos || [], { video: true, placeholder: "a video link or ID that may always play", empty: "No videos yet.", onChange: changed });
  const shorts = checkbox(yt.blockShorts);
  const restricted = select(yt.restrictedMode || "off", [["off", "Off"], ["moderate", "Moderate"], ["strict", "Strict"]]);
  const enableYt = checkbox(yt.enableYouTube);
  const enableMusic = checkbox(yt.enableYouTubeMusic !== false);
  const musicVideos = checkbox(yt.allowYouTubeMusicVideos);
  const installExt = checkbox(yt.installExtension);
  // What only matters while YouTube, or YouTube Music, is on: greyed out under its switch while it's off.
  const ytOnly = el("fieldset", { class: "yt-sub" });
  const musicOnly = el("fieldset", { class: "yt-sub" });
  const fill = (node, ...children) => { node.append(...children); return node; };
  const greyOut = () => { ytOnly.disabled = !enableYt.checked; musicOnly.disabled = !enableMusic.checked; };
  enableYt.addEventListener("change", greyOut);
  enableMusic.addEventListener("change", greyOut);
  greyOut();

  // Several PCs: save the same settings to others too.
  const others = devices.filter((d) => d.id !== id).map((d) => ({ d, box: el("input", { type: "checkbox" }) }));
  const settings = () => {
    const allowList = modeNow === "allowlist";
    return {
      web: {
        // Block all: "*" plus whatever was blocked before (kept for switching back; the allowed list wins anyway).
        blockedDomains: allowList ? [WEB_ALL, ...blocked.values()] : blocked.values(),
        allowedDomains: allowList ? allowed.values() : exceptions.values(),
        disableBrowserDoh: doh.checked, disablePrivateBrowsing: priv.checked, disableFirefoxSafeMode: safeMode.checked,
        blockedCategories: blockedCats.values(), allowedCategories: allowedCats.values(), alwaysBlockedCategories: alwaysCats.values(),
      },
      youTube: { channelMode: ytMode.value, channels: channels.values(), allowedVideos: videos.values(), blockShorts: shorts.checked,
        restrictedMode: restricted.value, enableYouTube: enableYt.checked, enableYouTubeMusic: enableMusic.checked, allowYouTubeMusicVideos: musicVideos.checked,
        installExtension: installExt.checked, extensionXpiPath: yt.extensionXpiPath || null },
      blockOtherBrowsers: otherBrowsers.checked,
    };
  };
  const saveBtn = el("button", { class: "primary", onclick: async () => {
    const changes = settings();
    try {
      await api("PATCH", scope.base, changes);
      const also = others.filter((o) => o.box.checked);
      for (const o of also) await api("PATCH", "devices/" + o.d.id, { web: changes.web, youTube: { ...changes.youTube, extensionXpiPath: null }, blockOtherBrowsers: changes.blockOtherBrowsers });
      toast(scope.shared ? "Saved for all PCs" : also.length ? "Saved for " + [name, ...also.map((o) => o.d.name)].join(", ") : "Saved");
      scope.back("websites");
    } catch (e) { toast(e.message); }
  } }, "Save");

  // Buttons that jump to each part of the long form; the categories' heading changes with the filter mode.
  const jump = (label, target) => el("button", { class: "small", onclick: () => { const t = target(); if (t) t.scrollIntoView({ block: "start" }); } }, label);
  const part = (title) => () => [...body.querySelectorAll(".websites h3, .websites summary strong")].find((h) => h.textContent === title)?.closest(".card");
  body.append(el("div", { class: "websites" },
    el("p", { class: "small muted", text: "These apply to every account on " + (scope.shared ? "every PC" : "the PC") + ", parents' included." }),
    el("nav", { class: "jump", "aria-label": "Parts of this page" },
      jump("Browser", part("Browser settings")),
      jump("Website filter", part("Website filter")),
      jump("Categories", () => [...listSlot.querySelectorAll("h4")].find((h) => h.textContent.endsWith("categories"))),
      jump("YouTube", part("YouTube")),
      others.length ? jump("Other PCs", part("Other PCs")) : null,
      jump("Always blocked", () => { const d = part("Always blocked")(); if (d) d.open = true; return d; })),
    el("div", { class: "card" }, cardTitle("Browser settings", "browsers"),
      el("label", { class: "row" }, otherBrowsers, el("span", { text: "Block non-Firefox browsers (Recommended)" })),
      el("p", { class: "small muted", text: "Chrome, Edge and the other browsers close when a child opens them, and Firefox becomes the default browser. " +
        "Website filtering and the YouTube settings work only in Firefox. To allow one browser, allow it on the Programs tab: your own rule wins." }),
      noFirefox.length ? el("p", { class: "small warn-text", text: "Not in force on " + noFirefox.join(", ") + ": Firefox isn't installed there. Install it from Settings." }) : null,
      el("label", { class: "row" }, priv, el("span", { text: "Turn off private / incognito windows" })),
      el("label", { class: "row" }, doh, el("span", { text: "Turn off the browsers' built-in DNS-over-HTTPS" })),
      el("label", { class: "row" }, safeMode, el("span", { text: "Turn off Firefox's Troubleshoot Mode" })),
      el("p", { class: "small muted", text: "Troubleshoot Mode starts Firefox without the KidsCtrl extension, which filters websites in Firefox. Firefox applies these settings when it next starts." })),
    el("div", { class: "card" }, el("h3", { text: "Website filter" }),
      el("div", { class: "mode-options", role: "radiogroup", "aria-label": "Website filter" }, allowAll.node, blockAll.node),
      listSlot),
    el("div", { class: "card" }, el("h3", { text: "YouTube" }),
      el("p", { class: "small muted", text: "Everything here is enforced in Firefox by the KidsCtrl extension." }),
      el("label", { class: "row" }, installExt, el("span", { text: "Install and enable the KidsCtrl YouTube extension in Firefox on " + (scope.shared ? "every PC" : "this PC") })),
      el("p", { class: "small muted", text: "For every account, and it can't be removed. Turning it on also allows youtube.com in the website filter, unless you already have a rule for it." +
        (scope.shared ? " A PC set up with it ticked turns it on here." : "") }),
      el("label", { class: "row yt-switch" }, enableYt, el("span", { text: "Enable YouTube" })),
      el("p", { class: "small muted", text: "youtube.com, and YouTube videos in other websites. YouTube Music has its own switch below." }),
      fill(ytOnly,
        el("label", { class: "field" }, el("span", { text: "Channels" }), ytMode),
        el("div", { class: "field" }, el("span", { text: "Channel list" }), channels.node),
        el("div", { class: "field" }, el("span", { text: "Always allowed videos" }), videos.node),
        el("label", { class: "row" }, shorts, el("span", { text: "Block Shorts" })),
        el("label", { class: "field" }, el("span", { text: "YouTube Restricted Mode" }), restricted),
        el("p", { class: "small muted", text: "YouTube's own filter for mature videos and comments. Strict hides the most; Moderate hides less. It can't be switched off in YouTube, but it isn't perfect, and it doesn't apply to YouTube Music." })),
      el("label", { class: "row yt-switch" }, enableMusic, el("span", { text: "Enable YouTube Music" })),
      el("p", { class: "small muted", text: "music.youtube.com. When it's off, it's blocked." }),
      fill(musicOnly,
        el("label", { class: "row" }, musicVideos, el("span", { text: "Allow videos on YouTube Music" })),
        el("p", { class: "small muted", text: "When it's off, YouTube Music plays sound only and hides the video." }))),
    others.length ? el("div", { class: "card" }, el("h3", { text: "Other PCs" }),
      el("p", { class: "small muted", text: "Also save these settings (the filter, YouTube and browser settings) to:" }),
      ...others.map((o) => el("label", { class: "row" }, o.box, el("span", { text: o.d.name })))) : null,
    // Last and folded: what every PC blocks whatever the filter says (malware, phishing, adult sites, ...).
    el("details", { class: "card always-blocked" },
      el("summary", {}, el("strong", { text: "Always blocked" }), alwaysCount),
      el("p", { class: "small muted", text: "Dangerous and adult sites: malware, scams, adult content, gambling, drugs and violence. Blocked in both filter modes unless a site is on your allowed list." }),
      alwaysCats.node,
      locked ? null : el("div", { class: "row mt" }, el("button", { class: "small", onclick: () => { alwaysCats.set(catalog ? catalog.alwaysBlockedDefaults : []); countAlways(alwaysCats.values().length); changed(); } }, "Back to KidsCtrl's list"))),
    el("div", { class: "row savebar" }, saveBtn, dirtyNote)));
}

// ---- downtime ------------------------------------------------------------------------
// The weekly schedule is a grid of quarter hours: green = the PC can be used, dark = downtime. Its times are the
// schedule's own clock (the PC's time zone, pinned when downtime was set up); the server sends that clock's offset from
// UTC, so times on this page read the same as on the child's screen wherever the parent is.

const DT_DAYS = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];
const DT_DAY_NAMES = ["Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"];
const DT_SLOTS = 96; // quarter hours in a day
const DT_WEEKDAYS = [0, 1, 2, 3, 4], DT_WEEKEND = [5, 6];
const everyDay = (windows) => Object.fromEntries(DT_DAYS.map((d) => [d, windows]));
const DT_PRESETS = [
  { label: "School week", hint: "Weekdays 7–8 AM and 3–8 PM, weekends 7 AM – 8 PM",
    week: { ...everyDay(["07:00-08:00", "15:00-20:00"]), sat: ["07:00-20:00"], sun: ["07:00-20:00"] } },
  { label: "Every day 7 AM – 8 PM", hint: "The same hours every day", week: everyDay(["07:00-20:00"]) },
  { label: "All downtime", hint: "Start from nothing and paint the times the PC can be used", week: {} },
];

const hm = (m) => pad2(Math.floor(m / 60)) + ":" + pad2(m % 60);
const parseHm = (t) => { const [h, m] = t.split(":").map(Number); return h * 60 + m; };
function weekToSlots(week) {
  return DT_DAYS.map((d) => {
    const row = new Array(DT_SLOTS).fill(false);
    for (const w of (week && week[d]) || []) {
      const [a, b] = w.split("-").map(parseHm);
      for (let m = a; m < b && m < 1440; m += 15) row[m / 15] = true;
    }
    return row;
  });
}
// A day's can-use times as [start, end) minute pairs.
function dayWindows(row) {
  const out = [];
  let start = -1;
  for (let i = 0; i <= DT_SLOTS; i++) {
    const on = i < DT_SLOTS && row[i];
    if (on && start < 0) start = i;
    if (!on && start >= 0) { out.push([start * 15, i * 15]); start = -1; }
  }
  return out;
}
function slotsToWeek(slots) {
  const week = {};
  slots.forEach((row, d) => { const w = dayWindows(row); if (w.length) week[DT_DAYS[d]] = w.map(([a, b]) => hm(a) + "-" + hm(b)); });
  return week;
}
// "7:00 AM" (or "07:00") the way this browser writes times; the end of the day is "midnight".
const clockLabel = (m) => m >= 1440 ? "midnight" : new Date(2000, 0, 1, 0, m).toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });
const windowsText = (row) => { const w = dayWindows(row); return w.length ? w.map(([a, b]) => clockLabel(a) + " – " + clockLabel(b)).join(", ") : "Downtime all day"; };
const canUseText = (row) => { const n = row.filter(Boolean).length; return n ? dur(n * 900) : "none"; };

// A time on the schedule's clock: "7:00 AM", "tomorrow 7:00 AM", "Monday 7:00 AM". `offset` is that clock minus UTC
// in minutes. With `at`, for a sentence: "at 7:00 AM", "tomorrow at 7:00 AM", "on Monday at 7:00 AM".
function pcClock(iso, offset, at = false) {
  const shift = (ms) => new Date(ms + offset * 60000);
  const t = shift(new Date(iso).getTime()), now = shift(Date.now());
  const time = (at ? "at " : "") + t.toLocaleTimeString([], { hour: "numeric", minute: "2-digit", timeZone: "UTC" });
  const day = (d) => d.toISOString().slice(0, 10);
  if (day(t) === day(now)) return time;
  if (day(t) === day(shift(Date.now() + 86400000))) return "tomorrow " + time;
  return (at ? "on " : "") + t.toLocaleDateString([], { weekday: "long", timeZone: "UTC" }) + " " + time;
}
const left = (iso) => dur(Math.max(0, (new Date(iso) - Date.now()) / 1000));

// A parent's lock that hasn't started yet.
const lockComing = (st) => !!(st && st.lockFrom && !st.locked);
// An unlock lasts at most a day (the server's DowntimeRules.MaxUnlock), so a delay ends within a day too.
const DAY_MS = 86400000;
// An unlock given before downtime started (Delay next downtime…): downtime starts when it ends.
const delayed = (st) => !!(st && st.unlockedUntil && !st.scheduled && !st.locked && st.next === st.unlockedUntil);
// A parent's lock is what locks the PC now (not the schedule).
const lockedByParent = (st) => !!(st && st.locked && !st.scheduled);

// Where downtime stands, as a chip (PC cards, the PC's header): only while it locks the PC, a lock is coming or an
// unlock runs.
function downtimeChip(st) {
  if (!st || !st.enabled) return null;
  const rest = st.next ? " · " + left(st.next) + " left" : "";
  if (st.active) return lockedByParent(st)
    ? el("span", { class: "chip dt-chip", title: "A parent locked the PC", text: "locked" + rest })
    : el("span", { class: "chip dt-chip", title: "Downtime: the PC is locked for the children", text: "downtime" + rest });
  if (lockComing(st)) return el("span", { class: "chip warn", title: "A parent locked the PC from a time to come", text: "locks in " + left(st.lockFrom) });
  if (delayed(st)) return el("span", { class: "chip warn", title: "Downtime delayed", text: "downtime in " + left(st.unlockedUntil) });
  if (st.unlockedUntil) return el("span", { class: "chip warn", title: "Unlocked during downtime", text: "unlocked · " + left(st.unlockedUntil) + " left" });
  return null;
}

// The same, in a sentence on the PC's clock.
function downtimeSentence(st, offset) {
  if (!st || !st.enabled) return "Downtime is off: the PC can be used at any time.";
  const again = st.next ? " The PC can be used again " + pcClock(st.next, offset, true) + " (in " + left(st.next) + ")." : null;
  if (st.active && lockedByParent(st)) return "Locked by a parent." + (again || " It stays locked until you unlock it or end the lock.");
  if (st.active) return again ? "Downtime now." + again
    : "Downtime now, with no free time set this week. Unlock it, or add some green to the schedule.";
  if (lockComing(st)) return "Locks " + pcClock(st.lockFrom, offset, true) + " (in " + left(st.lockFrom) + ")"
    + (st.availableAgain ? ", and can be used again " + pcClock(st.availableAgain, offset, true) + "." : ", until you end the lock.")
    + (st.unlockedUntil ? " The unlock running now ends then." : "");
  if (delayed(st)) return "The PC can be used now. Downtime is delayed until " + pcClock(st.unlockedUntil, offset, true) + " (in " + left(st.unlockedUntil) + "), "
    + (st.unlockedBy === "password" ? "with the unlock password on the PC." : "by a parent.");
  if (st.unlockedUntil) return "Unlocked until " + pcClock(st.unlockedUntil, offset) + " (" + left(st.unlockedUntil) + " left), "
    + (st.unlockedBy === "password" ? "with the unlock password on the PC." : "by a parent.")
    + (st.next && st.next !== st.unlockedUntil ? " Downtime starts " + pcClock(st.next, offset, true) + "." : "");
  return st.next ? "The PC can be used now. Downtime starts " + pcClock(st.next, offset, true) + " (in " + left(st.next) + ")."
    : "The PC can be used now; no downtime in the next week.";
}

// How long to unlock: quick choices, until the schedule's downtime ends, until a time on the PC's clock, or hours
// and minutes. value() returns { minutes } or { until }, or throws an Error with a message for the parent.
function durationChooser({ offset, scheduledEnd, endLabel = "Until downtime ends", suggested, label = "For how long?" }) {
  const quick = [[15, "15 min"], [30, "30 min"], [60, "1 hour"], [120, "2 hours"]];
  const options = [...quick];
  if (scheduledEnd) options.push(["end", endLabel + " (" + pcClock(scheduledEnd, offset) + ")"]);
  options.push(["until", "Until a time…"], ["custom", "Other…"]);
  let picked = suggested ? (quick.some(([m]) => m === suggested) ? suggested : "custom") : 30;
  const untilInput = el("input", { type: "time", step: 900, "aria-label": "Until (the PC's clock)" });
  untilInput.value = hm((Math.floor((new Date(Date.now() + offset * 60000).getUTCHours() * 60 + 60) / 15) * 15) % 1440);
  const hours = el("input", { type: "number", min: 0, max: 24, class: "num-in", "aria-label": "Hours" });
  const minutes = el("input", { type: "number", min: 0, max: 59, step: 5, class: "num-in", "aria-label": "Minutes" });
  if (suggested) { hours.value = Math.floor(suggested / 60); minutes.value = suggested % 60; } else { hours.value = 1; minutes.value = 0; }
  const untilRow = el("div", { class: "row mt" }, el("span", { class: "small", text: "Until" }), untilInput, el("span", { class: "small muted", text: "on the PC's clock" }));
  const customRow = el("div", { class: "row mt" }, hours, el("span", { class: "small", text: "hours" }), minutes, el("span", { class: "small", text: "minutes" }));
  const buttons = options.map(([value, label]) => el("button", { type: "button", onclick: () => { picked = value; sync(); } }, label));
  const sync = () => {
    buttons.forEach((b, i) => { const on = options[i][0] === picked; b.classList.toggle("selected", on); b.setAttribute("aria-pressed", on ? "true" : "false"); });
    untilRow.classList.toggle("hidden", picked !== "until");
    customRow.classList.toggle("hidden", picked !== "custom");
  };
  sync();
  return {
    node: el("div", { class: "field" }, el("span", { class: "small muted", text: label }),
      el("div", { class: "choices", role: "group", "aria-label": label }, buttons), untilRow, customRow),
    value() {
      if (typeof picked === "number") return { minutes: picked };
      if (picked === "end") return { until: scheduledEnd };
      if (picked === "until") {
        if (!untilInput.value) throw new Error("Choose a time.");
        // That time today on the PC's clock, or tomorrow if it has passed.
        const now = new Date(Date.now() + offset * 60000);
        let t = Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate()) + parseHm(untilInput.value) * 60000 - offset * 60000;
        if (t <= Date.now()) t += 86400000;
        return { until: new Date(t).toISOString() };
      }
      const total = (Number(hours.value) || 0) * 60 + (Number(minutes.value) || 0);
      if (total < 1 || total > 24 * 60) throw new Error("Choose between 1 minute and 24 hours.");
      return { minutes: total };
    },
  };
}

// "Until downtime ends" (or the lock) in the unlock choosers: while the PC is locked, when it could be used again.
const unlockEnd = (st) => ({ scheduledEnd: st.active ? st.next : null, endLabel: st.locked ? "Until the lock ends" : "Until downtime ends" });

function unlockDialog(id, name, dt, onDone) {
  const st = dt.state || {};
  const chooser = durationChooser({ offset: dt.clockOffsetMinutes, ...unlockEnd(st) });
  const note = el("input", { placeholder: "a short message to your child (optional)", maxlength: 500 });
  const msg = el("div", { class: "small msg-error" });
  const close = modal("Unlock " + name,
    el("p", { class: "small muted", text: st.locked ? "The PC can be used until then. Afterwards your lock applies again."
      : "The PC can be used until then. Afterwards the schedule applies again." }),
    chooser.node,
    el("label", { class: "field" }, el("span", { text: "Message" }), note),
    msg,
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: async () => {
        try { await api("POST", "devices/" + id + "/unlock", { ...chooser.value(), note: note.value.trim() || null }); close(); toast("Unlocked"); onDone(); }
        catch (e) { msg.textContent = e.message; }
      } }, "Unlock"),
      el("button", { onclick: () => close() }, "Cancel")));
}

// Delay next downtime: an unlock from now until the downtime's start plus the delay (an unlock given before downtime
// moves its start), or until a time on the PC's clock.
function delayDialog(id, name, dt, onDone) {
  const offset = dt.clockOffsetMinutes, next = dt.state.next;
  const chooser = durationChooser({ offset, suggested: 30, label: "Delay it by" });
  const msg = el("div", { class: "small msg-error" });
  const close = modal("Delay next downtime on " + name,
    el("p", { text: "Next downtime starts " + pcClock(next, offset, true) + " (in " + left(next) + ")." }),
    chooser.node,
    el("p", { class: "small muted", text: "The children can use " + name + " until then. Afterwards the schedule applies again." }),
    msg,
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: async () => {
        try {
          const v = chooser.value();
          const until = v.until || new Date(Date.parse(next) + v.minutes * 60000).toISOString();
          if (Date.parse(until) <= Date.parse(next)) throw new Error("Choose a time after " + pcClock(next, offset) + ".");
          if (Date.parse(until) - Date.now() > DAY_MS) throw new Error("Downtime can start at most 24 hours from now.");
          await api("POST", "devices/" + id + "/unlock", { until });
          close(); toast("Downtime now starts " + pcClock(until, offset, true)); onDone();
        } catch (e) { msg.textContent = e.message; }
      } }, "Delay"),
      el("button", { onclick: () => close() }, "Cancel")));
}

// Lock: when it starts (now, in 1 or 5 minutes, at a time, or in some minutes); it lasts until the next downtime ends.
function lockDialog(id, name, dt, onDone) {
  const offset = dt.clockOffsetMinutes, st = dt.state || {};
  const options = [[0, "Now"], [1, "In 1 min"], [5, "In 5 min"], ["at", "At a time…"], ["custom", "Custom…"]];
  let picked = 0;
  const atInput = el("input", { type: "time", "aria-label": "At (the PC's clock)" });
  atInput.value = hm((Math.floor((new Date(Date.now() + offset * 60000).getUTCHours() * 60 + 60) / 15) * 15) % 1440);
  const minutes = el("input", { type: "number", min: 1, max: 1440, class: "num-in", "aria-label": "Minutes" });
  minutes.value = 15;
  const atRow = el("div", { class: "row mt" }, el("span", { class: "small", text: "At" }), atInput, el("span", { class: "small muted", text: "on the PC's clock" }));
  const customRow = el("div", { class: "row mt" }, el("span", { class: "small", text: "In" }), minutes, el("span", { class: "small", text: "minutes" }));
  const until = el("p", { class: "small" });
  const buttons = options.map(([value, label]) => el("button", { type: "button", onclick: () => { picked = value; sync(); } }, label));
  const sync = () => {
    buttons.forEach((b, i) => { const on = options[i][0] === picked; b.classList.toggle("selected", on); b.setAttribute("aria-pressed", on ? "true" : "false"); });
    atRow.classList.toggle("hidden", picked !== "at");
    customRow.classList.toggle("hidden", picked !== "custom");
    // When a lock that starts now would end; a later start may end with a later downtime.
    until.textContent = !dt.lockEnd ? "No downtime in the next week, so it stays locked until you unlock it or end the lock."
      : typeof picked === "number" && picked <= 5 ? "It stays locked until downtime ends, " + pcClock(dt.lockEnd, offset, true) + "."
      : "It stays locked until the downtime after that ends.";
  };
  sync();
  const value = () => {
    if (typeof picked === "number") return { minutes: picked };
    if (picked === "custom") {
      const m = Number(minutes.value);
      if (!Number.isInteger(m) || m < 1 || m > 1440) throw new Error("Choose between 1 and 1440 minutes.");
      return { minutes: m };
    }
    if (!atInput.value) throw new Error("Choose a time.");
    // That time today on the PC's clock, or tomorrow if it has passed.
    const now = new Date(Date.now() + offset * 60000);
    let t = Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate()) + parseHm(atInput.value) * 60000 - offset * 60000;
    if (t <= Date.now()) t += 86400000;
    return { at: new Date(t).toISOString() };
  };
  const msg = el("div", { class: "small msg-error" });
  const close = modal("Lock " + name,
    el("p", { class: "small muted", text: "Children's accounts on " + name + " get the lock screen, after a countdown. They can still use the unlock password, or ask you to unlock." }),
    el("div", { class: "field" }, el("span", { class: "small muted", text: "When?" }),
      el("div", { class: "choices", role: "group", "aria-label": "When" }, buttons), atRow, customRow),
    until,
    st.unlockedUntil ? el("p", { class: "small muted", text: "The unlock running now ends when the lock starts." }) : null,
    msg,
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: async () => {
        try {
          const body = value();
          await api("POST", "devices/" + id + "/lock", body);
          close();
          toast(body.minutes === 0 ? "Locked" : "Locks " + (body.at ? pcClock(body.at, offset, true) : "in " + dur(body.minutes * 60)));
          onDone();
        } catch (e) { msg.textContent = e.message; }
      } }, "Lock"),
      el("button", { onclick: () => close() }, "Cancel")));
}

function unlockPasswordDialog(isSet, onDone) {
  const pw = el("input", { type: "password", autocomplete: "new-password", minlength: 4 });
  const again = el("input", { type: "password", autocomplete: "new-password" });
  const msg = el("div", { class: "small msg-error" });
  const close = modal(isSet ? "Change the unlock password" : "Set an unlock password",
    el("p", { class: "small muted", text: "Typed on a child's PC to unlock downtime for a while. The same on all your PCs. Four or more characters; a PIN is fine." }),
    el("label", { class: "field" }, el("span", { text: "New unlock password" }), pw),
    el("label", { class: "field" }, el("span", { text: "Type it again" }), again),
    msg,
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: async () => {
        if (pw.value !== again.value) { msg.textContent = "The two passwords don't match."; return; }
        try {
          const r = await api("PUT", "settings/unlock-password", { password: pw.value });
          close(); toast("Unlock password saved" + (r.updated ? " and sent to " + plural(r.updated, "PC") : "")); onDone(true);
        } catch (e) { msg.textContent = e.message; }
      } }, "Save password"),
      el("button", { onclick: () => close() }, "Cancel")));
}

// The day editor: exact times for one day, and the same times for other days. Also the phone's way to edit.
function dayEditor(draft, d, onDone) {
  const rows = el("div", {});
  const add = (a, b) => {
    const from = el("input", { type: "time", step: 900, "aria-label": "From" });
    const to = el("input", { type: "time", step: 900, "aria-label": "To" });
    from.value = hm(a); to.value = b >= 1440 ? "00:00" : hm(b);
    const row = el("div", { class: "row dt-range" }, from, el("span", { class: "muted small", text: "to" }), to,
      el("button", { class: "small", onclick: () => row.remove() }, "Remove"));
    rows.append(row);
  };
  dayWindows(draft.slots[d]).forEach(([a, b]) => add(a, b));
  const copy = DT_DAYS.map((_, i) => { const c = el("input", { type: "checkbox", disabled: i === d }); return c; });
  const tick = (days) => copy.forEach((c, i) => { if (i !== d) c.checked = days.includes(i); });
  const msg = el("div", { class: "small msg-error" });
  const close = modal(DT_DAY_NAMES[d] + ": when can the PC be used?",
    el("p", { class: "small muted", text: "Add the times the PC can be used; the rest of the day is downtime. For midnight, enter 12:00 AM." }),
    rows,
    el("button", { class: "small", onclick: () => {
      const last = [...rows.querySelectorAll(".dt-range input:last-of-type")].map((i) => i.value ? parseHm(i.value) : 0).pop();
      const a = last ? Math.min(last, 1425) : 15 * 60;
      add(a, Math.min(a + 60, 1440));
    } }, "+ Add a time"),
    el("div", { class: "field mt" }, el("span", { class: "small muted", text: "Use the same times on" }),
      el("div", { class: "row dt-copy" }, ...copy.map((c, i) => el("label", { class: "row nowrap" }, c, DT_DAY_NAMES[i].slice(0, 3)))),
      el("div", { class: "row mt" },
        el("button", { class: "small", onclick: () => tick(DT_WEEKDAYS) }, "Weekdays"),
        el("button", { class: "small", onclick: () => tick(DT_WEEKEND) }, "Weekend"),
        el("button", { class: "small", onclick: () => tick([0, 1, 2, 3, 4, 5, 6]) }, "Every day"),
        el("button", { class: "small", onclick: () => tick([]) }, "None"))),
    msg,
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: () => {
        const row = new Array(DT_SLOTS).fill(false);
        for (const r of rows.querySelectorAll(".dt-range")) {
          const [from, to] = r.querySelectorAll("input");
          if (!from.value || !to.value) { msg.textContent = "Fill in both times, or remove the line."; return; }
          const a = parseHm(from.value), b = parseHm(to.value) || 1440;
          if (a % 15 || b % 15) { msg.textContent = "Use times in steps of 15 minutes, like 7:15 or 7:30."; return; }
          if (b <= a) { msg.textContent = clockLabel(a) + " – " + clockLabel(b) + " ends before it starts."; return; }
          for (let m = a; m < b; m += 15) row[m / 15] = true;
        }
        draft.slots[d] = row;
        copy.forEach((c, i) => { if (c.checked && i !== d) draft.slots[i] = row.slice(); });
        close(); onDone();
      } }, "Done"),
      el("button", { onclick: () => close() }, "Cancel")));
}

// The week grid: drag to paint a rectangle of days × times. Starting on a downtime cell paints "can use" and the
// other way round. Day names open the day editor (the keyboard's way in).
function scheduleGrid(draft, nowMinute, onChange, editDay) {
  const readout = el("div", { class: "readout small", "aria-live": "polite" });
  const idle = () => readout.replaceChildren(el("span", { class: "muted", text: "Drag across the grid to paint. Click a day for exact times." }));
  idle();
  const grid = el("div", { class: "dt-grid" });
  grid.append(el("div", {}));
  for (let h = 0; h < 24; h += 3) grid.append(el("div", { class: "dt-tick small muted" + (h % 6 ? " minor" : ""), text: hourLabel(h) }));
  grid.append(el("div", {}));
  const nowDay = Math.floor(nowMinute / 1440), nowSlot = Math.floor((nowMinute % 1440) / 15);
  const cells = [], totals = [], names = [];
  for (let d = 0; d < 7; d++) {
    names[d] = el("button", { class: "dt-dayname" + (d === nowDay ? " today" : ""), onclick: () => editDay(d) }, DT_DAY_NAMES[d].slice(0, 3));
    grid.append(names[d]);
    cells[d] = [];
    for (let i = 0; i < DT_SLOTS; i++) {
      const c = el("div", { class: "dt-cell" + (i % 4 === 0 ? " hr" : "") + (i % 24 === 0 ? " hr6" : "") + (d === nowDay && i === nowSlot ? " now" : ""), "data-d": d, "data-i": i });
      cells[d].push(c);
      grid.append(c);
    }
    totals[d] = el("div", { class: "dt-total small muted" });
    grid.append(totals[d]);
  }
  let drag = null; // { brush, d0, i0, before }
  const cellAt = (e) => {
    const t = document.elementFromPoint(e.clientX, e.clientY);
    return t && t.classList.contains("dt-cell") && grid.contains(t) ? [Number(t.dataset.d), Number(t.dataset.i)] : null;
  };
  const describe = ([d, i]) => readout.replaceChildren(el("strong", { text: DT_DAY_NAMES[d] + " " + clockLabel(i * 15) + " – " + clockLabel(i * 15 + 15) }), " ",
    el("span", { class: "muted", text: (draft.slots[d][i] ? "can use" : "downtime") + (drag ? " · painting " + (drag.brush ? "can use" : "downtime") : "") }));
  const apply = ([d1, i1]) => {
    const [da, db] = [Math.min(drag.d0, d1), Math.max(drag.d0, d1)], [ia, ib] = [Math.min(drag.i0, i1), Math.max(drag.i0, i1)];
    draft.slots = drag.before.map((row, d) => row.map((v, i) => (d >= da && d <= db && i >= ia && i <= ib ? drag.brush : v)));
    paint();
  };
  grid.addEventListener("pointerdown", (e) => {
    const at = cellAt(e);
    if (!at || e.button !== 0) return;
    e.preventDefault();
    grid.setPointerCapture(e.pointerId);
    drag = { brush: !draft.slots[at[0]][at[1]], d0: at[0], i0: at[1], before: draft.slots.map((r) => r.slice()) };
    apply(at); describe(at);
  });
  grid.addEventListener("pointermove", (e) => {
    const at = cellAt(e);
    if (drag && at) apply(at);
    if (at) describe(at);
  });
  const end = () => { if (drag) { drag = null; onChange(); } };
  grid.addEventListener("pointerup", end);
  grid.addEventListener("pointercancel", end);
  grid.addEventListener("pointerleave", () => { if (!drag) idle(); });
  function paint() {
    for (let d = 0; d < 7; d++) {
      for (let i = 0; i < DT_SLOTS; i++) cells[d][i].classList.toggle("can", draft.slots[d][i]);
      totals[d].textContent = canUseText(draft.slots[d]);
      names[d].setAttribute("aria-label", DT_DAY_NAMES[d] + ": " + windowsText(draft.slots[d]) + ". Edit exact times.");
    }
  }
  return { node: el("div", { class: "dt-wrap" }, readout, grid), paint };
}

// The phone's view of the week: a bar and the times for each day; tapping a day opens the day editor.
function scheduleList(draft, nowMinute, editDay) {
  const node = el("div", { class: "dt-list" });
  const items = DT_DAY_NAMES.map((name, d) => {
    const segs = [];
    const bar = el("div", { class: "dt-mini", "aria-hidden": "true" });
    for (let i = 0; i < DT_SLOTS; i++) { const sp = el("span", {}); segs.push(sp); bar.append(sp); }
    const total = el("span", { class: "small muted" }), text = el("div", { class: "small" });
    node.append(el("button", { class: "dt-listday" + (d === Math.floor(nowMinute / 1440) ? " today" : ""), onclick: () => editDay(d) },
      el("div", { class: "spread" }, el("strong", { text: name }), total), bar, text));
    return { segs, total, text };
  });
  return {
    node,
    paint() {
      items.forEach((it, d) => {
        it.segs.forEach((sp, i) => sp.classList.toggle("can", draft.slots[d][i]));
        it.total.textContent = "can use " + canUseText(draft.slots[d]);
        it.text.textContent = windowsText(draft.slots[d]);
      });
    },
  };
}

// Where downtime stands on one PC, with Lock… and Unlock…: the first card of the PC's Downtime tab (with synced
// settings the schedule is the family's, under House rules, and this card is what is left of the tab). The buttons
// follow the PC: Lock… while it can be used, Unlock… while it is locked, Cancel lock while a lock is coming, End lock
// while a parent's lock (not the schedule) locks it. Returns the card and how to refresh it; `onChange(device)` hears
// about a lock or an unlock made here.
function downtimeStatus(id, device, onChange) {
  const s = device.summary;
  let dt = device.downtime;
  const statusChip = el("span", {});
  const sentence = el("p", {});
  const source = el("div", { class: "small muted" });
  const lockNote = el("div", { class: "warnbox mt" });
  const reload = async () => {
    try { const fresh = await GET("devices/" + id); refresh(fresh); if (onChange) onChange(fresh); } catch { /* the next refresh */ }
  };
  const endLock = (title, text, label, done) => confirmDialog(title, text, label,
    async () => { try { await api("DELETE", "devices/" + id + "/lock"); toast(done); reload(); } catch (e) { toast(e.message); } });
  const lockBtn = el("button", { onclick: () => lockDialog(id, s.name, dt, reload) }, "Lock…");
  const unlockBtn = el("button", { onclick: () => unlockDialog(id, s.name, dt, reload) }, "Unlock…");
  const delayBtn = el("button", { onclick: () => delayDialog(id, s.name, dt, reload) }, "Delay next downtime…");
  const cancelBtn = el("button", { onclick: () => endLock("Cancel the lock?",
    s.name + " won't lock then.", "Cancel the lock", "Lock cancelled") }, "Cancel lock");
  const endBtn = el("button", { onclick: () => endLock("End the lock?",
    "The children can use " + s.name + " again now. Downtime still follows the schedule.", "End the lock", "Lock ended") }, "End lock");
  const draw = () => {
    const st = dt.state || {}, on = dt.schedule.enabled;
    statusChip.replaceChildren(downtimeChip(st) || el("span", { class: "chip " + (st.enabled ? "ok" : ""), text: st.enabled ? "can use now" : "off" }));
    sentence.textContent = downtimeSentence(dt.state, dt.clockOffsetMinutes);
    source.textContent = !st.enabled ? ""
      : dt.stateFromPc ? "As the PC reports it. Times are the PC's clock."
      : "From the schedule (the PC isn't connected). Times are " + (state.sync ? "the family's time zone." : "the PC's clock.");
    const off = state.sync ? "Downtime is off for all PCs (House rules › Downtime)" : "Turn downtime on and save first";
    // Locked now (by the schedule or a lock): Unlock…. Otherwise (it can be used, maybe with an unlock running): Lock….
    unlockBtn.disabled = !on || !st.active;
    unlockBtn.title = !on ? off : st.active ? "" : s.name + " isn't locked right now";
    unlockBtn.className = st.active ? "primary" : "";
    lockBtn.disabled = !on || st.active || !dt.lockSupported;
    lockBtn.title = !on ? off : st.active ? s.name + " is locked already" : !dt.lockSupported ? "Needs KidsCtrl " + dt.minLockVersion + " or later on the PC" : "";
    lockBtn.className = on && !st.active ? "primary" : "";
    lockBtn.textContent = lockComing(st) ? "Change lock…" : "Lock…";
    const soon = st.next && Date.parse(st.next) - Date.now() < DAY_MS;
    delayBtn.disabled = !on || st.active || lockComing(st) || !soon;
    delayBtn.title = !on ? off : st.active ? s.name + " is locked now: use Unlock…" : lockComing(st) ? "A lock is coming: cancel it first"
      : !st.next ? "No downtime in the next week" : !soon ? "The next downtime is more than a day away" : "";
    cancelBtn.classList.toggle("hidden", !lockComing(st));
    endBtn.classList.toggle("hidden", !lockedByParent(st));
    lockNote.textContent = "This PC runs KidsCtrl " + (s.agentVersion || "(unknown)") + ". Locking it from here needs " + dt.minLockVersion + " or later.";
    lockNote.classList.toggle("hidden", !on || !dt.agentSupported || !!dt.lockSupported);
  };
  function refresh(fresh) { dt = fresh.downtime; draw(); }
  draw();
  const node = el("div", { class: "card", id: "downtimeStatus" },
    el("div", { class: "spread" }, el("h3", { text: state.sync ? "Downtime on this PC" : "Downtime" }), statusChip),
    sentence, source,
    state.sync ? el("p", { class: "small muted", text: "Lock…, Unlock… and Delay next downtime… are for " + s.name + " only." }) : null,
    !dt.agentSupported ? el("div", { class: "warnbox mt", text: "This PC runs KidsCtrl " + (s.agentVersion || "(unknown)") + ". Downtime needs " + dt.minAgentVersion + " or later: it starts working once KidsCtrl is updated on the PC." }) : null,
    lockNote,
    el("div", { class: "row mt" }, lockBtn, unlockBtn, delayBtn, cancelBtn, endBtn));
  return { node, refresh };
}

// The Downtime tab of a PC that has its own schedule: where it stands, then the schedule.
async function tabDowntime(id, device, body) {
  let editor = null;
  const status = downtimeStatus(id, device, (fresh) => editor && editor.refresh(fresh.downtime));
  editor = downtimeEditor(pcScope(id), device.downtime, body, { first: status.node });
  return { refresh(fresh) { status.refresh(fresh); editor.refresh(fresh.downtime); } };
}

// House rules › Downtime (synced settings): one schedule for all PCs, on the family's time zone. Where each PC
// stands, and locking or unlocking one of them, is on that PC's Downtime tab.
async function sharedDowntime(body, shared) {
  downtimeEditor(sharedScope(), shared.downtime, body, { first: null });
}

// The schedule, its time zone and the family's unlock password, for one PC or (synced settings) for all of them. `dt` is
// the DowntimeView; `first` goes above the schedule.
function downtimeEditor(scope, dt, body, { first }) {
  const sched = dt.schedule;
  const draft = {
    enabled: !!sched.enabled, timeZone: sched.timeZone || null, timeZoneIana: sched.timeZoneIana || null,
    timeZoneName: sched.timeZoneName || null, slots: weekToSlots(sched.week),
  };
  const payload = () => ({ enabled: draft.enabled, timeZone: draft.timeZone, timeZoneIana: draft.timeZoneIana, timeZoneName: draft.timeZoneName, week: slotsToWeek(draft.slots) });
  const saved = JSON.stringify(payload());
  const reload = async () => {
    try { Object.assign(dt, (await GET(scope.shared ? "shared" : scope.base)).downtime); showPassword(); } catch { /* the next refresh */ }
  };

  // The schedule.
  const enabled = el("input", { type: "checkbox" });
  enabled.checked = draft.enabled;
  const grid = scheduleGrid(draft, dt.nowMinuteOfWeek, changed, (d) => dayEditor(draft, d, changed));
  const list = scheduleList(draft, dt.nowMinuteOfWeek, (d) => dayEditor(draft, d, changed));
  const scheduleCard = el("div", { class: "card" },
    el("div", { class: "spread" }, el("h3", { text: scope.shared ? "When can the PCs be used?" : "When can the PC be used?" }),
      el("div", { class: "legend" }, el("span", {}, el("span", { class: "key dt-key-can" }), "Can use"), el("span", {}, el("span", { class: "key dt-key-down" }), "Downtime"),
        el("span", {}, el("span", { class: "key dt-key-now" }), "Now"))),
    el("label", { class: "row dt-enable" }, enabled, el("span", {}, el("strong", { text: scope.shared ? "Use downtime on all PCs" : "Use downtime on this PC" }),
      el("div", { class: "small muted", text: "Outside the yellow times, children's accounts are locked. Parents' accounts never are." }))),
    el("div", { class: "row dt-presets" }, el("span", { class: "small muted", text: "Start from:" }),
      ...DT_PRESETS.map((p) => el("button", { class: "small", title: p.hint, onclick: () => { draft.slots = weekToSlots(p.week); changed(); } }, p.label))),
    grid.node, list.node);
  enabled.addEventListener("change", () => { draft.enabled = enabled.checked; changed(); });

  // The schedule's time zone.
  const zoneBox = el("div", {});
  const zoneName = (z) => z.timeZoneName || z.timeZone || z.timeZoneIana;
  const showZone = () => {
    if (scope.shared) {
      // One clock for every PC: the family's time zone.
      zoneBox.replaceChildren(
        el("p", { class: "small" }, "Times are the family's time zone, " + (sched.timeZoneIana || sched.timeZoneName || "set under Settings") + ", on every PC. Change it under ",
          el("a", { href: "#/settings" }, "Settings › Family time zone"), "."),
        el("p", { class: "small muted", text: "A PC set to another time zone still follows this one, so a child can't get around downtime by changing it." }));
      return;
    }
    const pc = dt.pcTimeZone;
    const pinned = draft.timeZone || draft.timeZoneIana;
    const differs = pc && pinned && pc.id !== draft.timeZone && (!pc.iana || pc.iana !== draft.timeZoneIana);
    zoneBox.replaceChildren(...[
      el("p", { class: "small", text: pinned ? "Times are " + zoneName(draft) + "." : "Times follow the PC's own clock." }),
      differs ? el("div", { class: "warnbox" },
        el("div", { text: "The PC's Windows is now set to " + (pc.name || pc.id) + ". Downtime keeps following " + zoneName(draft) + "." }),
        el("button", { class: "small mt", onclick: () => { Object.assign(draft, { timeZone: pc.id, timeZoneIana: pc.iana || null, timeZoneName: pc.name || null }); changed(); } },
          "Use " + (pc.name || pc.id))) : null,
      el("p", { class: "small muted", text: "The schedule stays on this time zone, so a child can't get around it by changing the PC's. When you travel with the PC, change it here." }),
    ].filter(Boolean));
  };

  // The family's unlock password.
  const passwordBox = el("div", {});
  const showPassword = () => passwordBox.replaceChildren(
    el("div", { class: "spread" },
      el("span", { class: "chip " + (dt.passwordSet ? "ok" : "warn"), text: dt.passwordSet ? "set" : "not set" }),
      el("div", { class: "row" },
        el("button", { class: "small", onclick: () => unlockPasswordDialog(dt.passwordSet, reload) }, dt.passwordSet ? "Change…" : "Set a password…"),
        dt.passwordSet ? el("button", { class: "small danger", onclick: () => confirmDialog("Remove the unlock password?",
          "Unlock with password stops working on all your PCs. Asking to unlock still works.", "Remove",
          async () => { try { await api("DELETE", "settings/unlock-password"); toast("Unlock password removed"); reload(); } catch (e) { toast(e.message); } }, { danger: true }) }, "Remove") : null)),
    el("p", { class: "small muted", text: dt.passwordSet
      ? "Typed on a child's PC to unlock downtime for a while. The same on all your PCs."
      : "Without it, Unlock with password is off. Asking to unlock still works." }));

  const dirty = el("span", { class: "small warn-text" });
  const saveBtn = el("button", { class: "primary", onclick: async () => {
    try {
      const r = await api("PATCH", scope.base, { downtime: payload() });
      toast(scope.shared ? (r && r.updated ? "Downtime saved for " + plural(r.updated, "PC") : "Downtime saved") : r ? "Downtime saved" : "Nothing changed");
      scope.back("downtime");
    } catch (e) { toast(e.message); }
  } }, scope.shared ? "Save downtime for all PCs" : "Save downtime");
  const undoBtn = el("button", { onclick: () => scope.back("downtime") }, "Undo changes");
  function changed() {
    enabled.checked = draft.enabled;
    scheduleCard.classList.toggle("dt-off", !draft.enabled);
    grid.paint(); list.paint(); showZone();
    const isDirty = JSON.stringify(payload()) !== saved;
    dirty.textContent = isDirty ? "Unsaved changes" : "";
    saveBtn.disabled = !isDirty; undoBtn.disabled = !isDirty;
  }
  changed(); showPassword();

  body.append(...[first, scheduleCard,
    el("div", { class: "card" }, el("h3", { text: "Time zone" }), zoneBox),
    el("div", { class: "card" }, cardTitle("Unlock password", "unlockPassword"), passwordBox),
    el("div", { class: "row savebar" }, saveBtn, undoBtn, dirty)].filter(Boolean));
  return { refresh(fresh) { Object.assign(dt, fresh); showPassword(); showZone(); } };
}

// ---- time limits (0.25) ------------------------------------------------------------
// A category of programs and websites with minutes a day per weekday (Apple's Screen Time "App Limits"). A program counts
// while its window is in front, a website while its tab is in front in Firefox. At the limit the programs close and the
// websites are blocked until the next day, unless a parent gives more time. Downtime is separate and always wins.

const limitMinutes = (m) => m >= 1440 ? "the rest of the day" : m % 60 === 0 ? (m === 60 ? "1 hour" : m / 60 + " hours") : m + " min";
const EXTRA_CHOICES = [5, 15, 30, 60, 1440];

// The choices for extra time as buttons; pick(minutes) sends one.
function extraButtons(pick) {
  return el("div", { class: "choices", role: "group", "aria-label": "How much more time" },
    ...EXTRA_CHOICES.map((m) => el("button", { type: "button", onclick: () => pick(m) }, m === 1440 ? "Rest of today" : limitMinutes(m))));
}

// Answers "Ask for more time": how much (or no, through Say no…).
function approveTime(r, onDone = () => {}) {
  const name = (r.limit && r.limit.name) || "it";
  const message = el("input", { placeholder: "message to your child (optional)" });
  const msg = el("div", { class: "small msg-error" });
  const close = modal("More time for " + name + "?",
    el("p", { class: "small muted", text: (r.user || "Your child") + " used up today's time for " + name + (r.program ? " (" + r.program.title + ")" : "") +
      ". Extra time counts for today only. Downtime still starts on time." }),
    el("label", { class: "field" }, el("span", { text: "Message" }), message),
    extraButtons(async (minutes) => {
      try {
        await api("POST", "requests/" + r.id + "/decision", { decision: "approve", minutes, message: message.value.trim() || null });
        close(); toast(minutes >= 1440 ? "No limit for " + name + " today" : limitMinutes(minutes) + " more of " + name); pollNotifications(); onDone();
      } catch (e) { msg.textContent = e.message; }
    }), msg,
    el("div", { class: "row mt" }, el("button", { onclick: () => close() }, "Cancel")));
}

// "Add time…" on the Time limits tab: more of a category today for one child, without an ask.
function addTimeDialog(id, children, category, onDone) {
  const who = el("select", { "aria-label": "Child" }, ...children.map((u) => el("option", { value: u.sid, text: u.name })));
  const msg = el("div", { class: "small msg-error" });
  const close = modal("Add time for " + category.name,
    children.length > 1 ? el("label", { class: "field" }, el("span", { text: "For" }), who) : el("p", { class: "small", text: "For " + children[0].name + ", today only." }),
    extraButtons(async (minutes) => {
      try {
        await api("POST", "devices/" + id + "/limits/extra", { userSid: who.value, categoryId: category.id, minutes });
        close(); toast("Time added"); onDone();
      } catch (e) { msg.textContent = e.message; }
    }), msg,
    el("div", { class: "row mt" }, el("button", { onclick: () => close() }, "Cancel")));
}

// Where each child stands today on one PC (as the PC last reported it), with Add time….
function limitsToday(id, device) {
  const node = el("div", { class: "card" });
  const draw = (dev) => {
    const lv = dev.limits, cats = lv.settings.categories.filter((c) => c.apps.length || c.sites.length);
    const children = dev.users.filter((u) => u.isChild);
    const day = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"][new Date(lv.today + "T12:00:00").getDay()];
    node.replaceChildren(el("h3", { text: state.sync ? "Today on " + dev.summary.name : "Today" }));
    if (!lv.agentSupported)
      node.append(el("div", { class: "warnbox", text: "This PC runs KidsCtrl " + (dev.summary.agentVersion || "(unknown)") + ". Time limits need " + lv.minAgentVersion + " or later: they start working once KidsCtrl is updated on the PC." }));
    if (!cats.length) { node.append(el("p", { class: "small muted", text: "No categories with apps or websites yet." })); return; }
    if (!children.length) { node.append(el("p", { class: "small muted", text: "No child accounts on this PC." })); return; }
    for (const u of children) {
      node.append(el("div", { class: "lim-child", text: u.name }));
      for (const c of cats) {
        const st = lv.states.find((s) => s.userSid && s.userSid.toLowerCase() === u.sid.toLowerCase() && s.categoryId === c.id);
        const limit = c.week[day] >= 1440 ? undefined : c.week[day];
        const extra = lv.extraToday.filter((e) => e.userSid.toLowerCase() === u.sid.toLowerCase() && e.categoryId === c.id).reduce((a, e) => a + e.minutes, 0);
        const used = st ? Math.floor(st.usedSeconds / 60) : 0;
        const text = limit === undefined ? "no limit today"
          : used + " of " + limit + " min used" + (extra ? " · " + (extra >= 1440 ? "no limit for the rest of today" : "+" + limitMinutes(extra) + " extra") : "");
        node.append(el("div", { class: "spread kv" },
          el("span", {}, el("strong", { text: c.name }), " ", el("span", { class: "small muted", text: text }), " ",
            st && st.reached ? el("span", { class: "chip block", text: "time's up" }) : null),
          limit === undefined ? null : el("button", { class: "small", onclick: () => addTimeDialog(id, [u], c, reload) }, "Add time…")));
      }
    }
    node.append(el("p", { class: "small muted", text: "As KidsCtrl on the PC last reported it. Extra time counts for today only." }));
  };
  const reload = async () => { try { draw(await GET("devices/" + id)); } catch { /* the next refresh */ } };
  draw(device);
  return { node, refresh: draw };
}

async function tabLimits(id, device, body) {
  const today = limitsToday(id, device);
  limitsEditor(pcScope(id), device.limits.settings, body, { first: today.node });
  return { refresh: today.refresh };
}

// House rules › Time limits (synced settings): one set for all PCs. Where each child stands is on their PC's tab.
async function sharedLimits(body, shared) {
  limitsEditor(sharedScope(), shared.limits, body, { first: null });
}

// The categories, for one PC or (synced settings) for all of them. A category is a group of apps and websites with one
// daily time limit per weekday (painted on a grid like Downtime's), apps from the Programs list and websites.
function limitsEditor(scope, settings, body, { first }) {
  const draft = JSON.parse(JSON.stringify(settings.categories || []));
  const payload = () => ({ categories: draft.map((c) => ({ id: c.id || null, name: c.name, week: c.week, apps: c.apps, sites: c.sites })) });
  const saved = JSON.stringify(payload());
  const list = el("div", {});
  const dirty = el("span", { class: "small warn-text" });
  const saveBtn = el("button", { class: "primary", onclick: async () => {
    try {
      const r = await api("PATCH", scope.base, { limits: payload() });
      toast(scope.shared ? (r && r.updated ? "Categories saved for " + plural(r.updated, "PC") : "Categories saved") : r ? "Categories saved" : "Nothing changed");
      scope.back("limits");
    } catch (e) { toast(e.message); }
  } }, scope.shared ? "Save categories for all PCs" : "Save categories");
  const undoBtn = el("button", { onclick: () => scope.back("limits") }, "Undo changes");
  const changed = () => {
    const isDirty = JSON.stringify(payload()) !== saved;
    dirty.textContent = isDirty ? "Unsaved changes" : "";
    saveBtn.disabled = !isDirty; undoBtn.disabled = !isDirty;
  };

  function categoryCard(c) {
    const name = el("input", { value: c.name, maxlength: 60, "aria-label": "Category", placeholder: "e.g. Gaming" });
    name.addEventListener("input", () => { c.name = name.value; changed(); });
    const grid = limitGrid(c, changed);
    const apps = el("div", { class: "row lim-apps" });
    const drawApps = () => apps.replaceChildren(...(c.apps.length ? c.apps.map((a) => el("span", { class: "chip lim-app", title: a.key }, a.name, " ",
      el("button", { "aria-label": "Remove " + a.name, onclick: () => { c.apps = c.apps.filter((x) => x !== a); drawApps(); changed(); } }, "×")))
      : [el("span", { class: "small muted", text: "No apps yet." })]));
    drawApps();
    const sites = el("textarea", { rows: 3, placeholder: "websites, one per line, e.g. poki.com" });
    sites.value = c.sites.join("\n");
    sites.addEventListener("input", () => { c.sites = lines(sites); changed(); });
    return el("div", { class: "card lim-category" },
      el("div", { class: "spread" }, el("label", { class: "field lim-name" }, el("span", { text: "Category" }), name),
        el("button", { class: "small danger", onclick: () => { draft.splice(draft.indexOf(c), 1); draw(); changed(); } }, "Remove category")),
      el("div", { class: "field" }, el("span", { text: "Time each day" }), grid.node),
      el("div", { class: "field" }, el("span", { text: "Apps in this category" }), apps,
        el("div", {}, el("button", { class: "small mt", onclick: () => pickApps(scope, c, () => { drawApps(); changed(); }) }, "Add apps…"))),
      el("label", { class: "field" }, el("span", { text: "Websites in this category" }), sites,
        el("span", { class: "small muted", text: "A website covers its subdomains. To give a subdomain its own time, put it in another category: music.youtube.com in Music overrides youtube.com in Videos. Websites count in Firefox." })));
  }
  function draw() { list.replaceChildren(...draft.map(categoryCard)); }
  draw(); changed();
  body.append(...[first,
    el("div", { class: "card" }, el("h3", { text: "Categories" }),
      el("p", { text: "A category is a group of apps and websites that share one daily time limit, like Gaming or Videos." }),
      el("p", { class: "small muted", text: "Each child has their own time. An app counts while its window is in front, a website while its tab is in front in Firefox. When a category's time is up, its apps close and its websites are blocked until tomorrow. Your child can ask for more time. Downtime still applies." })),
    list,
    el("div", { class: "row" }, el("button", { onclick: () => {
      draft.push({ id: null, name: "", week: Object.fromEntries(DT_DAYS.map((d) => [d, 60])), apps: [], sites: [] });
      draw(); changed();
      const inputs = list.querySelectorAll(".lim-name input");
      inputs[inputs.length - 1].focus();
    } }, "Add a category")),
    el("div", { class: "row savebar" }, saveBtn, undoBtn, dirty)].filter(Boolean));
}

// The time-limit grid's steps (minutes): 5 min up to an hour, 15 min up to 4 hours, 30 min up to 24 hours. A full row
// (24 hours) is no limit.
const LIMIT_STEPS = [];
for (let m = 5; m <= 60; m += 5) LIMIT_STEPS.push(m);
for (let m = 75; m <= 240; m += 15) LIMIT_STEPS.push(m);
for (let m = 270; m <= 1440; m += 30) LIMIT_STEPS.push(m);
// How many of a row's cells a day's minutes fill (a missing day has no limit: all of them).
const limitFilled = (m) => m === undefined || m === null || m >= 1440 ? LIMIT_STEPS.length : LIMIT_STEPS.filter((x) => x <= m).length;
const limitOf = (filled) => filled <= 0 ? 0 : LIMIT_STEPS[Math.min(filled, LIMIT_STEPS.length) - 1];
const limitText = (m) => m === undefined || m === null || m >= 1440 ? "No limit" : m === 0 ? "Not allowed" : dur(m * 60);

// "Mon–Fri: 30 min a day · Sat–Sun: 1 h a day": the week in a line, days with the same time together.
function limitWeekText(week) {
  const parts = [];
  for (let d = 0; d < 7;) {
    const v = limitText(week[DT_DAYS[d]]);
    let last = d;
    while (last + 1 < 7 && limitText(week[DT_DAYS[last + 1]]) === v) last++;
    const days = d === 0 && last === 6 ? "Every day" : DT_DAY_NAMES[d].slice(0, 3) + (last > d ? "–" + DT_DAY_NAMES[last].slice(0, 3) : "");
    parts.push(days + ": " + (v === "No limit" ? "no limit" : v === "Not allowed" ? "not allowed" : v + " a day"));
    d = last + 1;
  }
  return parts.join(" · ");
}

// A category's time each weekday, painted in the colors of Downtime's grid: a column per day, filled from the bottom up
// to the day's time. Dragging up or down a column sets it; dragging across sets the days passed over to the same time;
// dragging onto the day's name is "not allowed", onto the time above the column "no limit". The days' names are sliders
// for the keyboard (arrows, Home, End).
function limitGrid(c, onChange) {
  const N = LIMIT_STEPS.length;
  const readout = el("div", { class: "readout small", "aria-live": "polite" });
  const idle = () => readout.replaceChildren(el("span", { class: "muted", text: "Drag up or down a day's column to set its time. Drag across to set several days at once." }));
  idle();
  const summary = el("p", { class: "small lim-summary", "aria-live": "polite" });
  const grid = el("div", { class: "lim-grid" });
  // Row 1 has each day's time; cell n (1 = the first 5 minutes) counts up from the bottom; the last row has the days.
  const rowOf = (n) => N - n + 2;
  const put = (node, col, row) => { node.style.gridColumn = String(col); node.style.gridRow = String(row); grid.append(node); return node; };
  // Ticks at a cell's lower edge: where 30 min, 1 h, 2 h, 4 h, 8 h, 12 h and 20 h start.
  const ticks = { 0: "0", 6: "30m", 12: "1h", 16: "2h", 24: "4h", 32: "8h", 40: "12h", 56: "20h" };
  for (const [i, label] of Object.entries(ticks)) put(el("div", { class: "lim-tick small muted", text: label }), 1, rowOf(Number(i) + 1));
  put(el("div", { class: "lim-tick top small muted", text: "24h" }), 1, rowOf(N));
  const rows = DT_DAYS.map((day, d) => {
    const value = put(el("div", { class: "lim-value small", "data-d": d, "data-n": N }), d + 2, 1);
    const cells = [];
    for (let i = 0; i < N; i++) cells.push(put(el("div", { class: "lim-cell" + (i === 12 || i === 24 ? " sep" : ""), "data-d": d, "data-n": i + 1 }), d + 2, rowOf(i + 1)));
    const name = put(el("button", { class: "lim-dayname", role: "slider", "aria-valuemin": 0, "aria-valuemax": N, "data-d": d, "data-n": 0 }, DT_DAY_NAMES[d].slice(0, 3)), d + 2, N + 2);
    name.addEventListener("keydown", (e) => {
      const now = limitFilled(c.week[day]);
      const n = { ArrowRight: now + 1, ArrowUp: now + 1, ArrowLeft: now - 1, ArrowDown: now - 1, Home: 0, End: N }[e.key];
      if (n === undefined) return;
      e.preventDefault();
      c.week[day] = limitOf(Math.max(0, Math.min(N, n)));
      paint(); onChange();
    });
    return { name, cells, value };
  });
  // Where the pointer is: a day and how many cells up to it (the day's name: none; the time at the end: all).
  const at = (e) => {
    const t = document.elementFromPoint(e.clientX, e.clientY);
    return t && grid.contains(t) && t.dataset.d !== undefined ? [Number(t.dataset.d), Number(t.dataset.n)] : null;
  };
  let drag = null; // { d0, before }
  const describe = ([d, n]) => readout.replaceChildren(el("strong", { text: DT_DAY_NAMES[d] + ": " + limitText(limitOf(n)) }),
    drag ? el("span", { class: "muted", text: " · setting " + (drag.d0 === d ? "this day" : "the days you pass over") }) : "");
  const apply = ([d1, n]) => {
    const [da, db] = [Math.min(drag.d0, d1), Math.max(drag.d0, d1)];
    DT_DAYS.forEach((day, d) => { if (d >= da && d <= db) c.week[day] = limitOf(n); else if (day in drag.before) c.week[day] = drag.before[day]; else delete c.week[day]; });
    paint();
  };
  grid.addEventListener("pointerdown", (e) => {
    const p = at(e);
    if (!p || e.button !== 0) return;
    e.preventDefault();
    grid.setPointerCapture(e.pointerId);
    drag = { d0: p[0], before: { ...c.week } };
    apply(p); describe(p);
  });
  grid.addEventListener("pointermove", (e) => {
    const p = at(e);
    if (drag && p) apply(p);
    if (p) describe(p);
  });
  const end = () => { if (drag) { drag = null; onChange(); } };
  grid.addEventListener("pointerup", end);
  grid.addEventListener("pointercancel", end);
  grid.addEventListener("pointerleave", () => { if (!drag) idle(); });
  function paint() {
    rows.forEach((r, d) => {
      const m = c.week[DT_DAYS[d]], filled = limitFilled(m);
      r.cells.forEach((cell, i) => cell.classList.toggle("on", i < filled));
      r.value.textContent = limitText(m);
      r.name.setAttribute("aria-valuenow", filled);
      r.name.setAttribute("aria-valuetext", limitText(m));
      r.name.setAttribute("aria-label", DT_DAY_NAMES[d] + ": " + limitText(m) + ". Arrow keys change it.");
    });
    summary.textContent = limitWeekText(c.week);
  }
  paint();
  return { node: el("div", { class: "lim-wrap" }, readout, grid, summary) };
}

// Picks a category's apps from the Programs list (one row per app, as on the Programs tab).
async function pickApps(scope, c, done) {
  let groups;
  try { groups = (await GET(scope.base + "/programs")).groups; } catch (e) { return toast(e.message); }
  const chosen = new Set(c.apps.map((a) => a.key));
  const filter = el("input", { class: "filter", placeholder: "Filter by app, file or folder…" });
  const box = el("div", { class: "lim-pick" });
  const draw = () => {
    const q = filter.value.trim().toLowerCase();
    box.replaceChildren(...groups.filter((g) => !q || (g.name + " " + g.folder + " " + g.programs.map((p) => p.title).join(" ")).toLowerCase().includes(q))
      .sort((a, b) => a.name.localeCompare(b.name)).map((g) => {
        const tick = el("input", { type: "checkbox" });
        tick.checked = appKeysOf(g).every((k) => chosen.has(k));
        tick.addEventListener("change", () => { for (const k of appKeysOf(g)) if (tick.checked) chosen.add(k); else chosen.delete(k); });
        return el("label", { class: "row lim-pick-row" }, tick, el("span", {}, el("strong", { text: g.name }), " ",
          el("span", { class: "small muted", text: (g.publisher || (g.packageFamilyName ? "Store app" : "")) + " · " + g.folder })));
      }));
  };
  filter.addEventListener("input", draw);
  draw();
  const close = modal("Apps in " + (c.name || "this time limit"), filter, box,
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: () => {
        const byKey = new Map(groups.flatMap((g) => appKeysOf(g).map((k) => [k, g.name])));
        c.apps = [...c.apps.filter((a) => chosen.has(a.key)),
          ...[...chosen].filter((k) => !c.apps.some((a) => a.key === k)).map((k) => ({ key: k, name: byKey.get(k) || k }))];
        close(); done();
      } }, "Done"),
      el("button", { onclick: () => close() }, "Cancel")));
}

const EVENT_LABELS = {
  block: "closed", wouldBlock: "would close (audit)", tamper: "TAMPER", killFailed: "close failed", agentStarted: "agent started",
  agentStopped: "agent stopped", serverAddressChanged: "server address", policyApplied: "policy applied", scanFinished: "scan finished", error: "error", uninstalled: "uninstalled",
  downtime: "downtime", trayClosed: "tray closed", installerDetected: "installer", limit: "time limit",
};
const ALERT_TYPES = ["tamper", "killFailed", "error", "uninstalled", "trayClosed"];

// What an event was about: its program, a scan's count, or a policy revision with what changed in it (`changes`).
const eventWhat = (e, changes = new Map()) => e.type === "scanFinished" ? plural(e.count || 0, "program") + " found"
  : e.type === "policyApplied" ? "revision " + e.revision + (changes.has(e.revision) ? ": " + changes.get(e.revision) : "")
  : (e.displayName || e.path || e.message || "") + (e.count > 1 ? " (×" + e.count + ")" : "");

async function tabActivity(id, device, body, { opened } = {}) {
  let events, history;
  try { [events, history] = await Promise.all([GET("devices/" + id + "/events?limit=200"), GET("devices/" + id + "/policy/history")]); }
  catch (e) { body.append(el("div", { class: "card muted", text: e.message })); return; }
  // A "policy applied" event only carries the revision; the history says what changed in it.
  const changes = new Map(history.map((h) => [h.revision, h.reason]));
  // Only when the parent opens the tab: an alert that arrives while the tab sits open (and maybe unwatched) stays
  // flagged on the PCs page until they come back to it.
  if (opened) try { await api("POST", "devices/" + id + "/alerts/seen"); } catch { /* not important */ }
  if (!events.length) { body.append(el("div", { class: "card muted", text: "No activity yet." })); return; }
  const table = el("table", {}, el("tr", {}, el("th", { text: "When" }), el("th", { text: "What" }), el("th", { text: "Details" })));
  for (const row of events) {
    const e = row.event;
    const alert = ALERT_TYPES.includes(e.type) || (e.type === "downtime" && e.reason === "screenFailed");
    const what = eventWhat(e, changes);
    // Who and why; a tamper or error event's message (what happened, what was repaired) when the path took the first line.
    // A downtime event's reason is a code ("passwordUnlock"); its message already says it in words.
    const detail = [e.userName, e.startedBy ? "started by " + e.startedBy.split("\\").pop() : null, e.type === "downtime" ? null : e.reason,
      e.message && e.message !== what ? e.message : null].filter(Boolean).join(" · ");
    table.append(el("tr", {},
      el("td", { class: "small muted nowrap", text: when(e.time) }),
      el("td", {}, el("span", { class: "chip " + (alert ? "block" : e.type === "block" ? "warn" : ""), text: EVENT_LABELS[e.type] || e.type }),
        e.muted ? el("span", { class: "chip", title: "Its rule's notifications are muted: no message was shown on the PC", text: "muted" }) : null),
      el("td", { class: "small", title: e.startedBy ? "Started by " + e.startedBy : "" }, what, detail ? el("div", { class: "muted", text: detail }) : null)));
  }
  body.append(el("div", { class: "card" }, table));
}

// ---- web activity -------------------------------------------------------------------
// What the children did in Firefox on this PC: each site's time (its tab was in front while they used Firefox), visits
// (pages opened and blocked tries), when they were last there, and their searches. The extension counts it; only the
// site's name and the words searched for are kept. Each site's name is green or red: whether the PC allows it now.
const ENGINES = { google: "Google", bing: "Bing", duckduckgo: "DuckDuckGo", yahoo: "Yahoo", ecosia: "Ecosia", brave: "Brave Search",
  startpage: "Startpage", yandex: "Yandex", youtube: "YouTube" };
const SITES_SHOWN = 50;
const visitsOf = (x) => x.pages + x.blocked;
// The site's kinds, as the kinds card and its filter count them: its categories, or why it has none.
const kindsOfSite = (x) => x.lookup === "known"
  ? (x.categories.length ? x.categories.map((c) => ({ key: "c" + c.id, name: c.name, parent: c.parent })) : [{ key: "none", name: "No category at Cloudflare" }])
  : [{ key: "unknown", name: "Not known yet" }];
// Total usage by kind (a site of two kinds counts in both), most time first.
function siteKinds(sites) {
  const by = new Map();
  for (const x of sites) for (const k of kindsOfSite(x)) {
    const e = by.get(k.key) || by.set(k.key, { ...k, seconds: 0, visits: 0, sites: 0 }).get(k.key);
    e.seconds += x.seconds; e.visits += visitsOf(x); e.sites++;
  }
  return [...by.values()].sort((a, b) => b.seconds - a.seconds || b.visits - a.visits || a.name.localeCompare(b.name));
}

const KINDS_SHOWN = 8;
function kindsCard(kinds, total, sel, draw) {
  const most = Math.max(1, ...kinds.map((k) => k.seconds));
  const row = (k) => el("li", {}, el("button", { class: "kind" + (sel.kind === k.key ? " active" : ""), "aria-pressed": sel.kind === k.key ? "true" : "false",
      onclick: () => { sel.kind = sel.kind === k.key ? null : k.key; draw(); } },
    el("span", { class: "kind-name" }, k.name, k.parent && k.parent !== k.name ? el("span", { class: "small muted", text: " · " + k.parent }) : null),
    el("progress", { class: "share", max: most, value: k.seconds, "aria-hidden": "true" }),
    el("span", { class: "kind-time nowrap", text: k.seconds ? dur(k.seconds) : "—" }),
    el("span", { class: "small muted nowrap", text: plural(k.sites, "site") })));
  // The rest folded, unless the kind being shown is among them.
  const rest = kinds.slice(KINDS_SHOWN);
  return el("div", { class: "card" }, el("h3", { text: "Kinds of websites" }),
    el("p", { class: "small muted", text: "Time spent by category" + (total ? "" : " (none yet)") + ". Pick one to see its sites." }),
    el("ul", { class: "kindlist" }, kinds.slice(0, KINDS_SHOWN).map(row)),
    rest.length ? el("details", { class: "more-kinds", open: rest.some((k) => k.key === sel.kind) },
      el("summary", { class: "small", text: plural(rest.length, "more kind") }), el("ul", { class: "kindlist" }, rest.map(row))) : null);
}

// The sorts a column header gives: [label, key, ascending first].
const SITE_SORTS = {
  site: ["Website", (x) => x.host, true],
  usage: ["Total usage", (x) => x.seconds, false],
  visits: ["Total visits", visitsOf, false],
  last: ["Last visited", (x) => x.last ? Date.parse(x.last) : parseDay(x.lastDay).getTime(), false],
};
// Whether the PC allows the site now (when this page was loaded): the name in green or red, and why on hover.
const SITE_STATUS = { allowed: "Allowed now", blocked: "Blocked now", unknown: "Not known yet whether it's allowed" };

function sitesCard(id, rep, sel, kinds, isNew, draw, redraw) {
  const sort = SITE_SORTS[sel.sort] ? sel.sort : "usage";
  const [, key] = SITE_SORTS[sort];
  const dir = sel.desc === undefined ? (SITE_SORTS[sort][2] ? 1 : -1) : (sel.desc ? -1 : 1);
  const kind = sel.kind ? kinds.find((k) => k.key === sel.kind) : null;
  const shown = rep.sites.filter((x) => !kind || kindsOfSite(x).some((k) => k.key === kind.key))
    .sort((a, b) => { const ka = key(a), kb = key(b); return (ka < kb ? -1 : ka > kb ? 1 : 0) * dir || b.seconds - a.seconds || visitsOf(b) - visitsOf(a) || a.host.localeCompare(b.host); });
  // The time-limit categories that had a website visited, as their own tinted lines above the sites (all kinds shown only).
  const cats = kind ? [] : (rep.limitCategories || []).filter((c) => c.seconds || c.visits);
  const most = Math.max(1, ...rep.sites.map((x) => x.seconds), ...cats.map((c) => c.seconds));
  const head = (k) => {
    const [label, , asc] = SITE_SORTS[k];
    const on = k === sort, desc = on ? dir < 0 : !asc;
    return el("th", { "aria-sort": on ? (desc ? "descending" : "ascending") : "none" },
      el("button", { class: "sort" + (on ? " on" : ""), title: "Sort by " + label.toLowerCase(),
        onclick: () => { sel.desc = on ? dir > 0 : !asc; sel.sort = k; draw(); } },
        el("span", { class: "label", text: label }), el("span", { class: "arrow", "aria-hidden": "true", text: on ? (desc ? " ▼" : " ▲") : "" })));
  };
  const table = el("table", { class: "webtable sitetable" }, el("tr", {}, ...Object.keys(SITE_SORTS).map(head)));
  // Each site's Cloudflare categories (looked up once by the server, then kept).
  const siteCats = (x) => x.lookup === "known"
    ? (x.categories.length ? el("div", { class: "site-cats" }, x.categories.map((c) => el("span", { class: "chip", text: c.name })))
      : el("div", { class: "small muted", text: "No category at Cloudflare" }))
    : x.lookup === "waiting" ? el("div", { class: "small muted", text: "Looking up its category…" })
    : x.lookup === "failed" ? el("div", { class: "small muted", text: "Category not found" }) : null;
  const siteName = (x) => el("div", { class: "site " + x.status, title: SITE_STATUS[x.status] + (x.statusWhy ? ": " + x.statusWhy : "") },
    x.host, el("span", { class: "sr-only", text: " (" + SITE_STATUS[x.status] + ")" }));
  // "Thu, Oct 9, 14:05" (only the day from PCs older than this server's agent).
  const lastVisit = (x) => x.last
    ? new Date(x.last).toLocaleString([], { weekday: "short", month: "short", day: "numeric", hour: "2-digit", minute: "2-digit", hourCycle: "h23" })
    : parseDay(x.lastDay).toLocaleDateString([], { weekday: "short", month: "short", day: "numeric" });
  const action = (x) => el("button", { class: "small site-act", "aria-label": (x.status === "blocked" ? "Allow " : x.status === "allowed" ? "Block " : "Allow or block ") + x.host,
    onclick: () => siteChoicesDialog(id, x.host, redraw) }, x.status === "blocked" ? "Allow…" : x.status === "allowed" ? "Block…" : "Allow or block…");
  for (const c of cats)
    table.append(el("tr", { class: "cat-row" },
      el("td", {},
        el("div", { class: "site-head" }, el("span", { class: "chip cat", text: "Category" }), el("strong", { text: c.name })),
        el("div", { class: "small muted", text: plural(c.members, "website") + " in this category" }),
        el("progress", { class: "share", max: most, value: c.seconds, "aria-hidden": "true" })),
      el("td", { class: "nowrap", "data-label": "Total usage", text: c.seconds ? dur(c.seconds) : "—" }),
      el("td", { "data-label": "Total visits", text: String(c.visits) }),
      el("td", { class: "nowrap", "data-label": "Last visited", text: "—" })));
  for (const x of shown.slice(0, SITES_SHOWN))
    table.append(el("tr", {},
      el("td", {},
        el("div", { class: "site-head" }, siteName(x), isNew(x) ? el("span", { class: "chip new", text: "New", title: "First visited in these days" }) : null,
          el("span", { class: "grow" }), action(x)),
        siteCats(x), el("progress", { class: "share", max: most, value: x.seconds, "aria-hidden": "true" })),
      el("td", { class: "nowrap", "data-label": "Total usage", text: x.seconds ? dur(x.seconds) : "—" }),
      el("td", { "data-label": "Total visits", text: String(visitsOf(x)) }),
      el("td", { class: "nowrap", "data-label": "Last visited", text: lastVisit(x) })));
  return el("div", { class: "card" },
    el("div", { class: "row card-head" }, el("h3", { text: kind ? "Websites: " + kind.name : "Websites" }),
      kind ? el("button", { class: "small", onclick: () => { sel.kind = null; draw(); } }, "Show every site") : null),
    el("p", { class: "small muted", text: "Total usage is the time the site's tab was in front in Firefox. A visit is each page opened or blocked." +
      (cats.length ? " A category line adds up its websites (Time limits tab)." : "") +
      (rep.siteLookups.state === "off" ? "" : " Categories are Cloudflare's.") + " Sort by a column's name." }),
    el("p", { class: "small muted status-key" }, el("span", { class: "site allowed", text: "Green" }), ": allowed now; ",
      el("span", { class: "site blocked", text: "red" }), ": blocked now (point at a name to see why). ",
      el("span", { class: "chip new", text: "New" }), ": first visited in these days."),
    rep.siteLookups.state === "error" ? el("p", { class: "small warn-text", text: "Categories: " + rep.siteLookups.message }) : null,
    table,
    shown.length > SITES_SHOWN ? el("p", { class: "small muted", text: "and " + plural(shown.length - SITES_SHOWN, "more site") }) : null);
}

// Allow or block a website on this PC from the Web activity tab: the server says what would work (just the site, its
// kind, the site above it…), each a change to the PC's Websites settings; the tab is drawn again with the new colors.
async function siteChoicesDialog(id, host, redraw) {
  const path = "devices/" + id + "/web/sites/" + encodeURIComponent(host);
  let info;
  try { info = await GET(path); } catch (e) { toast(e.message); return; }
  const verbs = [...new Set(info.choices.map((c) => c.verb))];
  const title = verbs.length === 1 ? (verbs[0] === "allow" ? "Allow " : "Block ") + host + "?" : host;
  const options = info.choices.map((c, i) => {
    const r = el("input", { type: "radio", name: "sitechoice", value: c.id });
    r.checked = i === 0;
    return { c, r, node: el("label", { class: "mode-option" }, r, el("span", {}, el("strong", { text: c.label }), el("div", { class: "small muted", text: c.detail }))) };
  });
  const ok = el("button", { class: "primary" });
  const chosen = () => options.find((o) => o.r.checked);
  const label = () => { const o = chosen(); ok.textContent = o && o.c.verb === "block" ? "Block" : "Allow"; };
  for (const o of options) o.r.addEventListener("change", label);
  label();
  const close = modal(title,
    el("p", { class: "small" }, el("strong", { text: SITE_STATUS[info.status] }), info.statusWhy ? ": " + info.statusWhy + "." : "."),
    options.length ? el("div", { class: "mode-options", role: "radiogroup", "aria-label": "What to change" }, options.map((o) => o.node))
      : el("p", { class: "muted", text: "Nothing here would change it; see the PC's Websites tab." }),
    info.note ? el("p", { class: "small warn-text", text: info.note }) : null,
    el("p", { class: "small muted", text: state.sync ? "This changes the Websites settings for all your PCs."
      : "This changes this PC's Websites settings." }),
    el("div", { class: "row modal-foot" }, el("span", { class: "grow" }), el("button", { onclick: () => close() }, "Cancel"), options.length ? ok : null));
  ok.addEventListener("click", async () => {
    const o = chosen();
    if (!o) return;
    ok.disabled = true;
    try {
      await api("POST", path, { choice: o.c.id });
      close();
      toast("Saved: " + o.c.label);
      redraw();
    } catch (e) { ok.disabled = false; toast(e.message); }
  });
}

// The web part of a Screen time report (`web` is GET devices/{id}/web for the same child and days): its tiles, then
// the kinds of websites, the websites, the searches, and the YouTube videos and YouTube Music songs played.
function webTiles(web) {
  if (!web) return [];
  const total = web.sites.reduce((n, x) => n + x.seconds, 0), visits = web.sites.reduce((n, x) => n + visitsOf(x), 0);
  const blockedTries = web.sites.reduce((n, x) => n + x.blocked, 0);
  const newCount = web.sites.filter((x) => x.firstDay >= web.from).length;
  const watched = (list) => list.reduce((n, x) => n + x.seconds, 0);
  return [
    tile("Time on websites", dur(total), "while Firefox was in front"),
    tile("Websites", String(web.sites.length), [plural(visits, "visit"), newCount ? newCount + " new" : null, blockedTries ? blockedTries + (blockedTries === 1 ? " blocked try" : " blocked tries") : null].filter(Boolean).join(" · ")),
    tile("Searches", String(web.searches.length), web.searches[0] ? "last: " + web.searches[0].query : "none"),
    web.videos.length ? tile("YouTube", plural(web.videos.length, "video"), dur(watched(web.videos)) + " watched") : null,
    web.music.length ? tile("YouTube Music", plural(web.music.length, "song"), dur(watched(web.music)) + " played") : null,
  ].filter(Boolean);
}

function webSections(body, web, deviceId, redraw) {
  body.append(el("h3", { class: "section-head", text: "Web activity" }));
  if (!web) { body.append(el("div", { class: "card muted small", text: "The web activity couldn't be loaded." })); return; }
  if (!web.supported) body.append(el("div", { class: "card banner-warn small", text: "Update KidsCtrl on this PC to see web activity." }));
  if (!web.sites.length && !web.searches.length && !web.videos.length && !web.music.length) {
    body.append(el("div", { class: "card muted" },
      el("p", { text: "No web activity " + (web.from === web.to ? "on this day." : "in these days.") }),
      el("p", { class: "small", text: "Activity in Firefox shows up here about a minute later." })));
    return;
  }
  // The kinds of websites (each site's most specific Cloudflare categories) and the sites: drawn again, without asking the
  // server, when the parent picks a kind or sorts. A kind picked for another child or PC is let go.
  const sel = state.web;
  const key = deviceId + "|" + web.userSid;
  if (sel.key !== key) Object.assign(sel, { key, kind: null });
  const isNew = (x) => x.firstDay >= web.from;
  const total = web.sites.reduce((n, x) => n + x.seconds, 0);
  const kinds = web.sites.some((x) => x.categories.length) ? siteKinds(web.sites) : [];
  if (sel.kind && !kinds.some((k) => k.key === sel.kind)) sel.kind = null;
  const kindsSlot = el("div", {}), sitesSlot = el("div", {});
  const draw = () => {
    kindsSlot.replaceChildren(kinds.length ? kindsCard(kinds, total, sel, draw) : "");
    sitesSlot.replaceChildren(web.sites.length ? sitesCard(deviceId, web, sel, kinds, isNew, draw, redraw) : "");
  };
  draw();
  body.append(kindsSlot, sitesSlot);

  const searchList = web.searches.length
    ? el("ul", { class: "searchlist" }, web.searches.map((q) => el("li", {},
        el("span", { class: "small muted nowrap", text: new Date(q.time).toLocaleString([], { weekday: "short", hour: "numeric", minute: "2-digit" }) }),
        el("span", { class: "chip", text: ENGINES[q.engine] || q.engine }),
        el("span", { class: "query", text: q.query }))))
    : el("p", { class: "small muted", text: "No searches." });
  body.append(el("div", { class: "card" }, el("h3", { text: "Searches" }),
    el("p", { class: "small muted", text: "Newest first." }),
    searchList));
  body.append(videosCard(web, "video"), videosCard(web, "music"));
}

// The YouTube videos, or the YouTube Music songs, played in the days shown: most time first, each a link.
const VIDEOS_SHOWN = 50;
function videosCard(web, kind) {
  const music = kind === "music";
  const list = music ? web.music : web.videos;
  const title = music ? "YouTube Music" : "YouTube videos";
  const lastPlayed = (x) => x.last
    ? new Date(x.last).toLocaleString([], { weekday: "short", month: "short", day: "numeric", hour: "2-digit", minute: "2-digit", hourCycle: "h23" })
    : parseDay(x.lastDay).toLocaleDateString([], { weekday: "short", month: "short", day: "numeric" });
  const name = (x) => el("a", { href: x.url, target: "_blank", rel: "noopener noreferrer", class: "video-title", text: x.title || x.videoId });
  const head = music ? ["Song", "Artist", "Album", "Time", "Last played"] : ["Video", "Channel", "Time", "Last watched"];
  const row = (x) => music
    ? el("tr", {}, el("td", {}, name(x)), el("td", { "data-label": "Artist", text: x.artist || "—" }),
        el("td", { "data-label": "Album", text: x.album || "—" }), el("td", { class: "nowrap", "data-label": "Time", text: dur(x.seconds) }),
        el("td", { class: "nowrap", "data-label": "Last played", text: lastPlayed(x) }))
    : el("tr", {}, el("td", {}, name(x)), el("td", { "data-label": "Channel", text: x.channel || "—" }),
        el("td", { class: "nowrap", "data-label": "Time", text: dur(x.seconds) }), el("td", { class: "nowrap", "data-label": "Last watched", text: lastPlayed(x) }));
  return el("div", { class: "card", id: music ? "musicCard" : "videosCard" }, el("h3", { text: title }),
    el("p", { class: "small muted", text: (music ? "Songs played on music.youtube.com" : "Videos played on YouTube, and in YouTube players on other websites") +
      ", most time first." }),
    !web.videosSupported ? el("p", { class: "small warn-text", text: "Update KidsCtrl on this PC to see these." }) : null,
    list.length
      ? el("table", { class: "webtable videotable" }, el("tr", {}, head.map((h) => el("th", { text: h }))), list.slice(0, VIDEOS_SHOWN).map(row))
      : el("p", { class: "small muted", text: music ? "No songs played." : "No videos watched." }),
    list.length > VIDEOS_SHOWN ? el("p", { class: "small muted", text: "and " + plural(list.length - VIDEOS_SHOWN, music ? "more song" : "more video") }) : null);
}

// ---- screen time -------------------------------------------------------------------
// The PCs send hourly totals in their local time; the page asks for days by the parent's local date (the same date in
// a family that lives in one time zone). The Screen time page shows every child; a PC's Screen time tab only its own.

const SVG_NS = "http://www.w3.org/2000/svg";
// Like el(), for chart marks: geometry goes in SVG attributes (allowed by the CSP), colors in style.css classes.
function svgEl(tag, attrs, ...children) {
  const n = document.createElementNS(SVG_NS, tag);
  if (attrs) for (const [k, v] of Object.entries(attrs)) {
    if (k === "style") throw new Error('svgEl(): "style" is not allowed; use a CSS class');
    if (k.startsWith("on") && typeof v === "function") n.addEventListener(k.slice(2), v);
    else if (v !== null && v !== undefined && v !== false) n.setAttribute(k, v);
  }
  for (const c of children.flat()) if (c !== null && c !== undefined && c !== false) n.append(c.nodeType ? c : document.createTextNode(String(c)));
  return n;
}

const pad2 = (n) => String(n).padStart(2, "0");
const isoDay = (d) => d.getFullYear() + "-" + pad2(d.getMonth() + 1) + "-" + pad2(d.getDate());
const parseDay = (s) => { const [y, m, d] = s.split("-").map(Number); return new Date(y, m - 1, d); };
const addDays = (s, n) => { const d = parseDay(s); d.setDate(d.getDate() + n); return isoDay(d); };
const today = () => isoDay(new Date());

// "1 h 25 min", "40 min", "less than a minute".
function dur(seconds) {
  const m = Math.floor((seconds || 0) / 60);
  if (m < 1) return seconds > 0 ? "less than a minute" : "0 min";
  const h = Math.floor(m / 60), rest = m % 60;
  return h ? h + " h" + (rest ? " " + rest + " min" : "") : m + " min";
}
// Axis ticks: "30m", "2h", "1h30".
function durTick(seconds) {
  const m = Math.round(seconds / 60), h = Math.floor(m / 60);
  return m < 60 ? m + "m" : h + "h" + (m % 60 ? pad2(m % 60) : "");
}
const hourLabel = (h) => new Date(2000, 0, 1, h).toLocaleTimeString([], { hour: "numeric" });
const dayLabel = (s, opts) => parseDay(s).toLocaleDateString([], opts);

const PERIODS = { day: { label: "Day", days: 1 }, week: { label: "7 days", days: 7 }, month: { label: "30 days", days: 30 } };
// The chart's series: the three most used programs, then the rest of the programs, then screen time with no
// program in front (the desktop, the Start menu). Classes s1..s3/sOther/sRest carry the colors (style.css).
const TOP_SERIES = 3;

async function renderScreenTime() {
  const v = beginView("screentime", "#/activity");
  const page = el("div", {});
  let shown = false;
  const draw = async () => {
    const fresh = el("div", {}, el("h2", { text: "Activity" }));
    await screenTimeReport(fresh, null, draw, v);
    if (!v.alive()) return;
    page.replaceChildren(...fresh.childNodes);
    if (!shown) { show(page); shown = true; }
  };
  await draw();
  // New totals arrive about once a minute while a child uses a PC.
  v.every(60000, draw);
}

async function tabScreenTime(id, device, body) {
  await screenTimeReport(body, id, () => renderDevice(id, "screentime"), { alive: () => true });
}

// Draws the account picker, the period controls and the report into `body`. `redraw` draws it again after a change.
async function screenTimeReport(body, deviceId, redraw, v) {
  const sel = state.report;
  if (!sel.end || sel.end > today()) sel.end = today();
  let people;
  try { people = await GET("usage?today=" + today()); }
  catch (e) { body.append(el("div", { class: "card muted", text: e.message })); return; }
  if (deviceId) people = people.filter((p) => p.deviceId === deviceId);
  if (!people.length) {
    body.append(el("div", { class: "card muted", text: deviceId
      ? "No child accounts on this PC yet. Tick one under Overview › Accounts."
      : "No children yet. Add a PC and tick the children's accounts on its Today tab." }));
    return;
  }
  const person = people.find((p) => p.deviceId === sel.deviceId && p.userSid === sel.userSid) || people.find((p) => p.isChild) || people[0];
  sel.deviceId = person.deviceId; sel.userSid = person.userSid;
  const from = addDays(sel.end, 1 - PERIODS[sel.period].days);
  let rep, web = null, dev = null;
  const whose = "user=" + encodeURIComponent(person.userSid) + "&from=" + from + "&to=" + sel.end;
  try {
    [rep, web, dev] = await Promise.all([GET("devices/" + person.deviceId + "/usage?" + whose),
      GET("devices/" + person.deviceId + "/web?" + whose).catch(() => null),
      GET("devices/" + person.deviceId).catch(() => null)]);   // its downtime schedule, for the day ribbons
  }
  catch (e) { body.append(el("div", { class: "card muted", text: e.message })); return; }
  if (!v.alive()) return;

  const multiplePcs = new Set(people.map((p) => p.deviceId)).size > 1 && !deviceId;
  const pick = (p) => { sel.deviceId = p.deviceId; sel.userSid = p.userSid; redraw(); };
  body.append(el("div", { class: "people", role: "group", "aria-label": "Whose screen time" }, people.map((p) =>
    el("button", { class: "person" + (p === person ? " selected" : ""), "aria-pressed": p === person ? "true" : "false", onclick: () => pick(p) },
      el("strong", { text: p.userName }), multiplePcs || !deviceId ? el("span", { class: "small muted", text: " on " + p.deviceName }) : null,
      el("div", { class: "small" }, el("span", { class: "nowrap" }, "Today ", el("strong", { text: dur(p.today) })), " ",
        el("span", { class: "muted nowrap", text: "· 7 days " + dur(p.week) })),
      el("div", { class: "small muted", text: p.topProgram ? "Most used today: " + p.topProgram : p.isChild ? "Nothing used today" : "Not a child account" })))));

  body.append(periodControls(sel, redraw));
  drawReport(body, rep, web, sel.period, person.deviceId, redraw, dev);
}

// Activity's top: the days in one sentence, then a day ribbon per day (its use per hour on the PC's downtime schedule:
// yellow can be used, dusk is downtime, orange use is use in downtime) with its total.
function reportSummary(rep, top, dev) {
  const name = rep.userName || "This account", days = rep.days.length;
  const dt = dev && dev.downtime, slots = dt && dt.schedule.enabled ? weekToSlots(dt.schedule.week) : null;
  const rowOf = (day) => slots ? slots[(parseDay(day).getDay() + 6) % 7] : new Array(DT_SLOTS).fill(true);   // Monday first
  const late = slots ? rep.days.reduce((n, d) => n + d.hours.filter((s, h) => s > 0 && !rowOf(d.day)[h * 4 + 2]).length, 0) : 0;
  const span = days === 1 ? (rep.to === today() ? "today" : "on " + dayLabel(rep.to, { weekday: "long", month: "long", day: "numeric" }))
    : "in " + days + " days, about " + dur(rep.screen / days) + " a day";
  const nowMin = dt ? dt.nowMinuteOfWeek % 1440 : null;
  const label = (day) => day === today() ? "Today" : dayLabel(day, { weekday: "short", day: "numeric", month: "short" });
  return [
    el("div", { class: "report-sum" },
      el("p", { class: "report-line", text: name + " used the PC for " + dur(rep.screen) + " " + span + "." }),
      el("p", { class: "lede", text: [top ? "Most of it in " + top.title + "." : null,
        slots ? (late ? plural(late, "hour") + " touched downtime." : "Nothing during downtime.") : null].filter(Boolean).join(" ") })),
    el("div", { class: "card day-ribbons" + (days > 7 ? " month" : "") },
      el("h3", { text: "When " + name + " used the PC" }),
      el("div", { class: "rib-days" },
        ...rep.days.slice().reverse().flatMap((d) => [
          el("span", { class: "small rib-day" + (d.day === today() ? " today" : ""), text: label(d.day) }),
          ribbon(rowOf(d.day), d.hours.map((s) => Math.round(s / 60)), d.day === today() ? nowMin : null, label(d.day) + ": " + dur(d.screen)),
          el("span", { class: "small num", text: d.screen ? dur(d.screen) : "—" })]),
        el("span"), el("div", { class: "rib-axis small muted" }, ...["12 AM", "6 AM", "12 PM", "6 PM", "12 AM"].map((t) => el("span", { text: t }))), el("span")))];
}

function periodControls(sel, redraw) {
  const days = PERIODS[sel.period].days;
  const set = (changes) => { Object.assign(sel, changes); redraw(); };
  const from = addDays(sel.end, 1 - days);
  const label = days === 1
    ? (sel.end === today() ? "Today" : sel.end === addDays(today(), -1) ? "Yesterday" : dayLabel(sel.end, { weekday: "short", day: "numeric", month: "short" }))
    : dayLabel(from, { day: "numeric", month: "short" }) + " – " + dayLabel(sel.end, { day: "numeric", month: "short" });
  return el("div", { class: "filters" },
    el("div", { class: "seg", role: "group", "aria-label": "Period" }, Object.entries(PERIODS).map(([key, p]) =>
      el("button", { class: key === sel.period ? "active" : "", "aria-pressed": key === sel.period ? "true" : "false", onclick: () => set({ period: key }) }, p.label))),
    el("div", { class: "row" },
      el("button", { class: "small", "aria-label": "Earlier", onclick: () => set({ end: addDays(sel.end, -days) }) }, "‹"),
      el("strong", { class: "range-label", text: label }),
      el("button", { class: "small", "aria-label": "Later", disabled: sel.end >= today(), onclick: () => set({ end: [addDays(sel.end, days), today()].sort()[0] }) }, "›"),
      sel.end !== today() ? el("button", { class: "small", onclick: () => set({ end: today() }) }, "Back to today") : null));
}

// A child's screen time and web activity in the days chosen: every summary tile first, then Program activity (the chart
// and the programs) and Web activity (websites, searches, YouTube and YouTube Music).
function drawReport(body, rep, web, period, deviceId, redraw, dev) {
  const days = rep.days.length;
  const used = rep.programs.filter((p) => p.used > 0);
  const hasWeb = web && (web.sites.length || web.searches.length || web.videos.length || web.music.length);
  if (!rep.screen && !rep.programs.length && !hasWeb) {
    body.append(el("div", { class: "card muted" },
      el("p", { text: (rep.userName || "This account") + " has no screen time " + (days === 1 ? "on this day." : "in these days.") }),
      el("p", { class: "small", text: "Screen time shows up here about a minute after it's used." })));
    return;
  }
  const top = used[0];
  body.append(...reportSummary(rep, top, dev));
  body.append(el("div", { class: "tiles" },
    tile("Screen time", dur(rep.screen), days > 1 ? "about " + dur(rep.screen / days) + " a day" : null),
    tile("Most used", top ? top.title : "—", top ? dur(top.used) + " in use" : "no program was in front"),
    tile("Programs used", String(used.length), plural(rep.programs.length, "program") + " open at some point"),
    ...webTiles(web)));
  body.append(el("h3", { class: "section-head", text: "Program activity" }),
    usageChart(rep, period), programsTable(rep, used.slice(0, TOP_SERIES)),
    el("p", { class: "small muted", text: "Screen time counts while " + (rep.userName || "the child") + " is actively using the PC (or a video or game is playing). In use: the program was in front. Open: it was on the taskbar." }));
  webSections(body, web, deviceId, redraw);
  const updated = [rep.updated, web && web.updated].filter(Boolean).sort().pop();
  if (updated) body.append(el("p", { class: "small muted", text: "Updated " + when(updated) + "." }));
}

function tile(label, value, sub) {
  return el("div", { class: "tile" }, el("div", { class: "small muted", text: label }), el("div", { class: "tile-value", text: value }),
    sub ? el("div", { class: "small muted", text: sub }) : null);
}

// Stacked columns: one per hour (a day) or per day (a range), up to 24px wide, with a 2px gap between the stacked
// parts. Pointing at (or focusing) a column shows its numbers in the readout line above the chart.
function usageChart(rep, period) {
  const byHour = period === "day";
  const top = rep.programs.filter((p) => p.used > 0).slice(0, TOP_SERIES);
  const n = byHour ? 24 : rep.days.length;
  const cols = [];
  for (let i = 0; i < n; i++) {
    const at = (p) => (byHour ? p.hours[i] : p.days[i]) || 0;
    const screen = byHour ? rep.hours[i] : rep.days[i].screen;
    const tops = top.map(at);
    const allUsed = rep.programs.reduce((s, p) => s + at(p), 0);
    const other = Math.max(0, allUsed - tops.reduce((a, b) => a + b, 0));
    const rest = Math.max(0, screen - allUsed);
    cols.push({
      label: byHour ? hourLabel(i) + "–" + hourLabel((i + 1) % 24) : dayLabel(rep.days[i].day, { weekday: "long", day: "numeric", month: "short" }),
      total: Math.max(screen, allUsed), parts: [...tops, other, rest],
    });
  }
  const series = [...top.map((p, i) => ({ name: p.title, cls: "s" + (i + 1) })), { name: "Other programs", cls: "sOther" }, { name: "No program in front", cls: "sRest" }];
  const shownSeries = series.filter((s, j) => cols.some((c) => c.parts[j] > 0));

  const card = el("div", { class: "card" });
  const title = byHour ? "By hour" : "By day";
  const readout = el("div", { class: "readout small", "aria-live": "polite" });
  const idle = () => readout.replaceChildren(el("span", { class: "muted", text: "Point at a column to see " + (byHour ? "that hour." : "that day.") }));
  const show = (c) => readout.replaceChildren(el("strong", { text: dur(c.total) }), " ", el("span", { class: "muted", text: c.label }),
    ...c.parts.flatMap((v, j) => v > 0 ? [el("span", { class: "readout-item" }, el("span", { class: "line-key " + series[j].cls }), series[j].name + " " + dur(v))] : []));
  idle();
  const box = el("div", { class: "chart" });
  card.append(el("div", { class: "chart-head" }, el("h3", { text: title }),
    el("div", { class: "legend" }, shownSeries.map((s) => el("span", {}, el("span", { class: "key " + s.cls }), s.name)))), readout, box);

  // Drawn at the box's real width (and again when it changes), so text stays readable on a phone.
  let drawnWidth = 0;
  const draw = (width) => {
    const H = 180, top_ = 8, axis = 22, left = 40, right = 6;
    const plotW = Math.max(60, width - left - right), plotH = H - top_;
    // A day's hours are drawn against a full hour, so a short evening looks short. Ranges get a round maximum.
    const max = Math.max(...cols.map((c) => c.total), 1);
    const steps = [300, 600, 900, 1800, 3600, 7200, 10800, 14400, 21600];
    const step = byHour ? (max > 3600 ? 1800 : 900) : steps.find((s) => max / s <= 4) || 21600;
    const yMax = byHour ? Math.max(3600, Math.ceil(max / step) * step) : Math.ceil(max / step) * step;
    const y = (s) => top_ + plotH - (s / yMax) * plotH;
    const band = plotW / n, w = Math.min(24, Math.max(3, band * 0.62));
    const svg = svgEl("svg", { width, height: H + axis, role: "img", "aria-label": title + ": screen time, " + dur(rep.screen) + " in all" });
    for (let t = 0; t <= yMax; t += step) {
      svg.append(svgEl("line", { class: t ? "grid" : "base", x1: left, x2: left + plotW, y1: y(t) + 0.5, y2: y(t) + 0.5 }),
        svgEl("text", { x: left - 6, y: y(t) + 4, "text-anchor": "end" }, durTick(t)));
    }
    const every = byHour ? (band * 3 >= 40 ? 3 : 6) : n <= 7 ? 1 : Math.ceil(44 / band);
    const marks = svgEl("g", {});
    cols.forEach((c, i) => {
      const x = left + i * band + (band - w) / 2;
      const g = svgEl("g", { class: "col" });
      // Bottom to top; the top part gets the 4px rounded end, the others a 2px gap above them.
      let base = y(0);
      const drawn = c.parts.map((v, j) => ({ v, j })).filter((p) => (p.v / yMax) * plotH >= 0.5);
      drawn.forEach(({ v, j }, k) => {
        const topY = y(0) - ((c.parts.slice(0, j + 1).reduce((a, b) => a + b, 0)) / yMax) * plotH;
        const last = k === drawn.length - 1;
        const t = last ? topY : Math.min(base, topY + 2);
        const h = base - t;
        if (h > 0) {
          const r = last ? Math.min(4, h, w / 2) : 0;
          g.append(svgEl("path", { class: series[j].cls, d: `M${x},${base}V${t + r}Q${x},${t} ${x + r},${t}H${x + w - r}Q${x + w},${t} ${x + w},${t + r}V${base}Z` }));
        }
        base = topY;
      });
      const hit = svgEl("rect", {
        class: "hit", x: left + i * band, y: top_, width: band, height: plotH, tabindex: 0, "aria-label": c.label + ": " + dur(c.total),
        onpointerenter: () => { box.classList.add("hovering"); g.classList.add("hover"); show(c); },
        onpointerleave: () => { box.classList.remove("hovering"); g.classList.remove("hover"); idle(); },
        onfocus: () => { box.classList.add("hovering"); g.classList.add("hover"); show(c); },
        onblur: () => { box.classList.remove("hovering"); g.classList.remove("hover"); idle(); },
      });
      marks.append(g);
      svg.append(hit);
      if (i % every === 0)
        svg.append(svgEl("text", { x: left + i * band + band / 2, y: H + 16, "text-anchor": "middle" },
          byHour ? hourLabel(i) : n <= 7 ? dayLabel(rep.days[i].day, { weekday: "short" }) : dayLabel(rep.days[i].day, { day: "numeric", month: "short" })));
    });
    svg.insertBefore(marks, svg.querySelector(".hit"));
    box.replaceChildren(svg);
  };
  new ResizeObserver((entries) => {
    const width = Math.floor(entries[0].contentRect.width);
    if (width > 0 && width !== drawnWidth) { drawnWidth = width; draw(width); }
  }).observe(box);
  return card;
}

// The table view: every program, most used first, with the chart's color key for the top three.
function programsTable(rep, top) {
  // The time-limit categories (Time limits tab) that had a program open, as their own tinted lines above the programs.
  const cats = (rep.categories || []).filter((c) => c.seconds || c.open);
  const maxUsed = Math.max(...rep.programs.map((p) => p.used), ...cats.map((c) => c.seconds), 1);
  const meter = (used) => svgEl("svg", { class: "meter", width: 80, height: 6, "aria-hidden": "true" },
    svgEl("rect", { class: "track", x: 0, y: 0, width: 80, height: 6, rx: 3 }),
    used > 0 ? svgEl("rect", { class: "fill", x: 0, y: 0, width: Math.max(3, (used / maxUsed) * 80), height: 6, rx: 3 }) : null);
  const share = (used) => rep.screen && used ? Math.round((used / rep.screen) * 100) + "%" : "—";
  const table = el("table", {}, el("tr", {}, el("th", { text: "Program" }), el("th", { text: "In use" }), el("th", { class: "hide-narrow", text: "Open" }),
    el("th", { class: "hide-narrow", text: "Share" })));
  for (const c of cats)
    table.append(el("tr", { class: "cat-row" },
      el("td", {}, el("div", { class: "row nowrap-row" }, el("span", { class: "chip cat", text: "Category" }), el("strong", { text: c.name })),
        el("div", { class: "small muted", text: plural(c.members, "program") + " in this category" })),
      el("td", { class: "nowrap" }, el("div", { class: "num", text: c.seconds ? dur(c.seconds) : "—" }), meter(c.seconds)),
      el("td", { class: "nowrap num hide-narrow", text: dur(c.open) }),
      el("td", { class: "nowrap num muted hide-narrow", text: share(c.seconds) })));
  for (const p of rep.programs) {
    const rank = top.indexOf(p);
    const file = p.paths[0].split("\\").pop();
    table.append(el("tr", {},
      el("td", {}, el("div", { class: "row nowrap-row" }, rank >= 0 ? el("span", { class: "key s" + (rank + 1), title: "Colour in the chart" }) : el("span", { class: "key blank" }),
        el("strong", { text: p.title })),
        el("div", { class: "small muted", text: [p.publisher, file + (p.paths.length > 1 ? " (" + p.paths.length + " versions)" : "")].filter(Boolean).join(" · ") })),
      el("td", { class: "nowrap" }, el("div", { class: "num", text: p.used ? dur(p.used) : "—" }), meter(p.used)),
      el("td", { class: "nowrap num hide-narrow", text: dur(p.open) }),
      el("td", { class: "nowrap num muted hide-narrow", text: share(p.used) })));
  }
  return el("div", { class: "card" }, el("h3", { text: "Programs" }),
    el("p", { class: "small muted", text: "Only programs on the taskbar count." + (cats.length ? " A category line adds up its programs (Time limits tab)." : "") }), table);
}

// ---- answering a child's request: the dialogs behind "Allow…" and "Say no…" -----------------------------------------
// After an answer, `onDone` redraws whatever is showing (the bell's panel, the Notifications page or a PC's tab).

async function approveUnlock(r, onDone = () => {}) {
  let device;
  try { device = await GET("devices/" + r.deviceId); } catch (e) { return toast(e.message); }
  const dt = device.downtime, st = dt.state || {};
  const chooser = durationChooser({ offset: dt.clockOffsetMinutes, ...unlockEnd(st), suggested: r.minutes });
  const message = el("input", { placeholder: "a short message to your child (optional)", maxlength: 500 });
  const msg = el("div", { class: "small msg-error" });
  const close = modal("Let " + (r.user || "your child") + " use " + r.deviceName + "?",
    el("p", { class: "small muted", text: (r.minutes ? "They asked for " + dur(r.minutes * 60) + ". " : "") + "Choose how long." }),
    chooser.node,
    el("label", { class: "field" }, el("span", { text: "Message" }), message),
    msg,
    el("div", { class: "row mt" },
      el("button", { class: "primary", onclick: async () => {
        try {
          await api("POST", "requests/" + r.id + "/decision", { decision: "approve", ...chooser.value(), message: message.value.trim() || null });
          close(); toast("Unlocked"); pollNotifications(); onDone();
        } catch (e) { msg.textContent = e.message; }
      } }, "Allow"),
      el("button", { onclick: () => close() }, "Cancel")));
}

async function approveRequest(r, onDone = () => {}) {
  if (r.kind === "time") return approveTime(r, onDone);
  let detail;
  try { detail = await GET("requests/" + r.id); } catch (e) { return toast(e.message); }
  const message = el("input", { placeholder: "message to your child (optional)" });
  const req = detail.request;
  ruleDialog({
    scope: pcScope(r.deviceId), title: "Allow " + r.program.title + "?", action: "allow", options: detail.options,
    extra: el("div", {},
      req.startedBy ? el("p", { class: "small muted", text: "Started by " + req.startedBy.title + (req.startedBy.publisher ? " (" + req.startedBy.publisher + ")" : "") + " · " + req.startedBy.path }) : null,
      el("label", { class: "field" }, el("span", { text: "Message" }), message)),
    onPick: (body) => sendApproval(r, { rule: body, message: message.value.trim() }, undefined, onDone),
  });
}

// "9:00 PM", "tomorrow 9:00 PM" or "Tue 9:00 PM" (this browser's clock, which is normally the family's).
function untilText(iso) {
  const t = new Date(iso), now = new Date();
  const time = t.toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });
  if (t.toDateString() === now.toDateString()) return time;
  const tomorrow = new Date(now); tomorrow.setDate(now.getDate() + 1);
  return (t.toDateString() === tomorrow.toDateString() ? "tomorrow" : t.toLocaleDateString([], { weekday: "short" })) + " " + time;
}

async function sendApproval(r, choice, removeRuleIds, onDone = () => {}) {
  try {
    await api("POST", "requests/" + r.id + "/decision", { decision: "approve", ...choice, removeRuleIds });
    toast("Allowed"); pollNotifications(); onDone();
    return true;
  } catch (e) {
    if (e.status === 409 && e.data && e.data.blockedBy && !removeRuleIds) {
      offerRemoveBlockers("Another rule still blocks it", e.data.detail, e.data.blockedBy, "Remove those rules and allow", (ids) => sendApproval(r, choice, ids, onDone));
      return false;
    }
    toast(e.message);
    return false;
  }
}

// Shows the rules that would overrule the parent's choice; `retry(ids)` repeats the choice with those rules removed.
function offerRemoveBlockers(title, detail, blockers, label, retry) {
  const ids = blockers.map((b) => b.id).filter(Boolean);
  // No rule to name: the program is protected, or the chosen rule doesn't match it.
  const close = modal(blockers.length ? title : "This wouldn't change anything",
    el("p", { class: "small", text: detail }),
    ...blockers.map((b) => el("div", { class: "reqrow code small", text: b.text + (b.description ? " — " + b.description : "") })),
    el("div", { class: "row mt" },
      ids.length ? el("button", { class: "primary", onclick: () => { close(); retry(ids); } }, label) : null,
      el("button", { onclick: () => close() }, "Cancel")));
}

function denyRequest(r, onDone = () => {}) {
  const message = el("input", { placeholder: "a short message to your child (optional)" });
  const what = r.kind === "unlock" ? "using the PC now" : r.kind === "youtube" ? "“" + ((r.youTube && r.youTube.title) || "this video") + "”"
    : r.kind === "time" ? "more time for " + ((r.limit && r.limit.name) || "it") : r.program.title;
  const close = modal("Say no to " + what + "?",
    el("label", { class: "field" }, el("span", { text: "Message" }), message),
    el("div", { class: "row mt" },
      el("button", {
        class: "danger", onclick: async () => {
          try { await api("POST", "requests/" + r.id + "/decision", { decision: "deny", message: message.value.trim() }); close(); toast("Answered"); pollNotifications(); onDone(); }
          catch (e) { toast(e.message); }
        },
      }, "Say no"),
      el("button", { onclick: () => close() }, "Cancel")));
}

// ---- boot ------------------------------------------------------------------------
// Back and Forward (and an address typed or pasted while signed in) draw the view the address names.
const signedIn = () => state.view && !["login", "first-run", "reset"].includes(state.view);
function addressChanged() { if (signedIn() && sameAddress(location.hash) !== state.address) route(); }
window.addEventListener("popstate", addressChanged);
window.addEventListener("hashchange", addressChanged);
// A click on a link to a view (the top bar, "‹ All PCs", a PC's "House rules › Rules") opens it as a new history entry.
// With Ctrl, Shift or a middle click the browser opens it in a new tab as usual.
document.addEventListener("click", (e) => {
  const a = e.target.closest && e.target.closest('a[href^="#/"]');
  if (!a || e.defaultPrevented || e.button !== 0 || e.ctrlKey || e.metaKey || e.shiftKey || e.altKey || !signedIn()) return;
  e.preventDefault();
  route(a.getAttribute("href"), { push: true });
});
$("bellBtn").addEventListener("click", (e) => { e.stopPropagation(); toggleBellPanel(); });
$("viewSimple").addEventListener("click", () => setView("simple"));
$("viewAdvanced").addEventListener("click", () => setView("advanced"));

(async function () {
  // A link from a password reset or invitation email: the token leaves the address bar and the history at once.
  const link = /^#(reset|invite)=([\w-]+)$/.exec(location.hash);
  if (link) { history.replaceState(null, "", location.pathname); return renderNewPassword(link[1], link[2]); }
  try {
    const session = await GET("session");
    if (session.loggedIn) start(); else renderLogin();
  } catch { renderLogin(); }
})();
