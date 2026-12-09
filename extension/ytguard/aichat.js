"use strict";
// Says why the AI chatbot didn't open, then opens AI-Chat after 10 seconds or at OK. The KidsCtrl service gives the
// sign-in address for this Windows account (as the AI-Chat icon does).
const p = new URLSearchParams(location.search);
const name = p.get("name") || "This website";
document.getElementById("why").textContent = p.get("category") === "1"
  ? name + " is an AI website (Cloudflare lists it as Artificial Intelligence). AI websites aren't used on this PC."
  : name + " isn't used on this PC.";
document.getElementById("url").textContent = p.get("url") || "";
const go = document.getElementById("go"), count = document.getElementById("count"), problem = document.getElementById("problem");
const SECONDS = 10;
let left = SECONDS, opening = false;
const say = () => { count.textContent = "AI-Chat opens in " + left + (left === 1 ? " second." : " seconds."); };
say();
const timer = setInterval(() => { left--; if (left <= 0) open(); else say(); }, 1000);

async function open() {
  if (opening) return;
  opening = true;
  clearInterval(timer);
  go.disabled = true;
  problem.hidden = true;
  count.textContent = "Opening AI-Chat…";
  let r = null;
  try { r = await browser.runtime.sendMessage({ type: "openAiChat" }); } catch (e) { /* the extension is restarting */ }
  if (r && r.ok && r.url) { location.replace(r.url); return; }
  problem.textContent = (r && r.message) || "AI-Chat can't be opened right now. Try again in a moment.";
  problem.hidden = false;
  count.textContent = "";
  go.textContent = "Try again";
  go.disabled = false;
  opening = false;
}
go.addEventListener("click", open);
go.focus();
