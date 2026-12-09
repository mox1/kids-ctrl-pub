"use strict";
// The "Ask a parent" window for one held video: the child asks for the video or its whole channel (the request goes to
// the parents through KidsCtrl), and sees the answer here when it comes. A parent at the PC can allow it at once with the
// family's unlock password. Everything the server or YouTube says reaches the page through textContent only.
const p = new URLSearchParams(location.search);
const videoId = p.get("videoId") || "";
const $ = (id) => document.getElementById(id);
let info = { title: "", channel: "", channelId: "", channelHandle: "" };

$("title").textContent = `Video ${videoId}`;
$("channel").textContent = "looking it up…";
if (/^[\w-]{11}$/.test(videoId)) $("thumb").src = `https://i.ytimg.com/vi/${videoId}/hqdefault.jpg`;
for (const b of ["askChannel", "allowChannel"]) $(b).disabled = true;

function say(text, error = false) { $("status").textContent = text; $("status").classList.toggle("error", error); }

// Where this video's ask stands: waiting, allowed or not. The ask buttons go once it is on its way.
function showAsk(ask) {
  const box = $("state");
  box.className = "state";
  if (!ask) { box.classList.add("hidden"); $("askBox").classList.remove("hidden"); return; }
  const what = ask.scope === "channel" ? "the whole channel" : "this video";
  let text;
  switch (ask.state) {
    case "sending": text = "This PC is offline: request will be sent once internet access is available."; box.classList.add("wait"); break;
    case "waiting": case "approving": text = "Waiting for your parents… You can close this window: the video starts when they say yes."; box.classList.add("wait"); break;
    case "approved": text = ask.allowed === "channel" ? `Yes! ${ask.channelName || "The channel"} is allowed now.` : "Yes! This video is allowed now."; box.classList.add("yes"); break;
    case "denied": text = "Your parents said no."; box.classList.add("no"); break;
    default: text = ask.message ? "Error, couldn't send the request: " + ask.message : "Error, couldn't send the request. Try again."; box.classList.add("no");
  }
  if (ask.message && ask.state !== "failed") text += ` “${ask.message}”`;
  box.textContent = text;
  // A new ask is possible after an answer (e.g. the whole channel after "no" for the video), not while one waits.
  $("askBox").classList.toggle("hidden", ["sending", "waiting", "approving", "approved"].includes(ask.state));
  if (ask.state === "approved") setTimeout(() => window.close(), 2500);
}

async function refresh() {
  try {
    const i = await browser.runtime.sendMessage({ type: "askInfo", videoId });
    info = i;
    if (i.title) $("title").textContent = i.title;
    $("channel").textContent = i.channel || "couldn't be identified";
    const hasChannel = !!(i.channelId || i.channelHandle);
    $("askVideo").disabled = false;   // usable again after an answer (it was switched off while the last ask was sent)
    for (const b of ["askChannel", "allowChannel"]) {
      $(b).disabled = !hasChannel;
      $(b).title = hasChannel ? "" : "Couldn't find this video's channel.";
    }
    $("parentBox").classList.toggle("hidden", !i.passwordSet);
    if (!i.connected && !i.ask) say("Error, KidsCtrl isn't running right now. Try again in a moment.", true);
    if (i.allowed && !i.ask) { say("This video can play now."); $("askBox").classList.add("hidden"); }
    // A yes the parents have since taken back (the video is held again) isn't an answer any more: the child can ask anew.
    showAsk(i.ask && i.ask.state === "approved" && !i.allowed ? null : i.ask);
  } catch (e) {
    $("channel").textContent = "couldn't be identified";
  }
}

const payload = (scope) => ({ videoId, scope, title: info.title, channelId: info.channelId, channelHandle: info.channelHandle, channelName: info.channel });

async function ask(scope) {
  for (const b of document.querySelectorAll("#askBox button")) b.disabled = true;
  say("Sending…");
  const r = await browser.runtime.sendMessage(Object.assign({ type: "ask", note: $("note").value.trim() }, payload(scope)));
  if (r.ok) say("");
  else { say(r.message, true); for (const b of document.querySelectorAll("#askBox button")) b.disabled = false; }
  await refresh();
}

async function allow(scope) {
  const pw = $("password").value;
  if (!pw) { say("Type the password first.", true); $("password").focus(); return; }
  for (const b of document.querySelectorAll("#parentBox button")) b.disabled = true;
  say("Checking…");
  const r = await browser.runtime.sendMessage(Object.assign({ type: "approveWithPassword", password: pw }, payload(scope)));
  $("password").value = "";
  for (const b of document.querySelectorAll("#parentBox button")) b.disabled = false;
  if (!r.ok) { say(r.message, true); return; }
  say(r.message);
  setTimeout(() => window.close(), 1500);
}

$("askVideo").addEventListener("click", () => ask("video"));
$("askChannel").addEventListener("click", () => ask("channel"));
$("allowVideo").addEventListener("click", () => allow("video"));
$("allowChannel").addEventListener("click", () => allow("channel"));
$("password").addEventListener("keydown", (e) => { if (e.key === "Enter") allow("video"); });
$("close").addEventListener("click", () => window.close());
// An answer (or the agent's new settings) arrives while the window is open.
browser.runtime.onMessage.addListener((msg) => { if (msg && (msg.type === "asksChanged" || msg.type === "approvalsChanged")) refresh(); });
refresh();
