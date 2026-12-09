"use strict";
// The public downloads page (/download): lists what the server offers. Server data only reaches the DOM through
// textContent, like the parent page.
function el(tag, props, ...children) {
  const n = document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (k === "class") n.className = v; else if (k === "text") n.textContent = v; else n.setAttribute(k, v);
  }
  for (const c of children) if (c) n.append(c);
  return n;
}
const mb = (n) => n < 1048576 ? Math.max(1, Math.round(n / 1024)) + " KB" : (n / 1048576).toFixed(n < 10485760 ? 1 : 0) + " MB";
(async () => {
  const box = document.getElementById("files");
  try {
    const resp = await fetch("/download/files");
    if (!resp.ok) throw new Error("The server answered " + resp.status + ".");
    const data = await resp.json();
    box.replaceChildren();
    if (!data.files.length) box.append(el("div", { class: "card muted", text: "No downloads on this server." }));
    for (const f of data.files)
      box.append(el("div", { class: "card download" + (f.kind === "setup" ? " main" : "") },
        el("div", { class: "spread" },
          el("div", {}, el("strong", { text: f.title }), el("div", { class: "small muted code", text: f.name + " · " + mb(f.size) })),
          // The server names the setup after its own address (the setup reads it from there), so no download name here.
          el("a", { class: "button" + (f.kind === "setup" ? " primary" : ""), href: f.url, text: "Download" })),
        el("p", { class: "small", text: f.description }),
        el("div", { class: "small muted code sha", text: "SHA-256 " + f.sha256 })));
    document.getElementById("version").textContent = "KidsCtrl " + data.serverVersion + " (the same version as this server).";
  } catch (e) {
    box.replaceChildren(el("div", { class: "card muted", text: "Couldn't list the downloads: " + e.message }));
  }
})();
