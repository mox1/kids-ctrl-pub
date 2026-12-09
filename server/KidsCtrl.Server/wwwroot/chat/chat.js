// The child's AI chat: this account's chats on the left, one of them on the right. The server serves this page only with
// the chat cookie (the AI-Chat shortcut's sign-in); without it every address here is a 404. Text only goes into the page
// as text (never as HTML).
"use strict";
// Signing in (/chat/signin?c=) answers this page: show /chat/ instead, so a reload works and the used code is gone.
if (location.pathname !== "/chat/") history.replaceState(null, "", "/chat/");
const API = "/api/v1/chat/";
const $ = (id) => document.getElementById(id);
const state = { chats: [], current: null, busy: false };

function el(tag, props = {}, ...kids) {
  const e = document.createElement(tag);
  for (const [k, v] of Object.entries(props)) {
    if (k === "text") e.textContent = v;
    else if (k.startsWith("on")) e.addEventListener(k.slice(2), v);
    else e.setAttribute(k, v);
  }
  e.append(...kids.filter((k) => k != null));
  return e;
}

// A Blob body (a recording) goes as it is, with its own type; anything else as JSON. `signal` can end the wait (Stop).
async function call(method, path, body, signal) {
  const blob = body instanceof Blob;
  const res = await fetch(API + path, {
    method, credentials: "same-origin", signal,
    headers: { "X-KidsCtrl": "1", ...(body ? { "Content-Type": blob ? body.type : "application/json" } : {}) },
    body: body ? (blob ? body : JSON.stringify(body)) : undefined,
  });
  if (res.status === 204) return null;
  const data = await res.json().catch(() => null);
  if (!res.ok) throw Object.assign(new Error((data && (data.detail || data.title)) || "Something went wrong. Try again."), { status: res.status, bare: !data });
  return data;
}

function block(message) {
  $("blocked").replaceChildren(el("div", {}, el("img", { src: "icon.svg", alt: "", width: "96", height: "96" }), el("p", { text: message })));
  $("blocked").classList.remove("hidden");
}

const day = (ts) => {
  const d = new Date(ts), today = new Date();
  const yesterday = new Date(today); yesterday.setDate(today.getDate() - 1);
  if (d.toDateString() === today.toDateString()) return "Today";
  if (d.toDateString() === yesterday.toDateString()) return "Yesterday";
  return d.toLocaleDateString([], { month: "short", day: "numeric" });
};

function drawList() {
  const list = $("list");
  list.replaceChildren(...(state.chats.length ? state.chats.map((c) => el("li", { class: state.current && state.current.id === c.id ? "current" : "" },
    el("button", { class: "open", type: "button", title: c.title, onclick: () => openChat(c.id) }, el("span", { text: c.title }), el("small", { text: day(c.updated) })),
    el("button", { class: "remove", type: "button", title: "Remove this chat", "aria-label": "Remove " + c.title, onclick: () => removeChat(c) }, "×")))
    : [el("li", { class: "empty", text: "Your chats will show here." })]));
}

// Web addresses in a message become links (a Markdown link shows its label); the rest stays text. Only http(s) links.
// The PC's website rules still decide when the link opens. One pair of brackets is kept inside an address: ..._(planet).
const LINK = /\[([^\]\n]{1,200})\]\((https?:\/\/(?:[^\s()]|\([^\s()]*\))+)\)|https?:\/\/[^\s<>"'[\]]+/g;
function withLinks(text) {
  const out = [];
  let at = 0;
  for (const m of text.matchAll(LINK)) {
    let href = m[2] || m[0];
    if (!m[2]) {
      // A bare address ends before trailing punctuation and before a ")" that closes the sentence's own bracket.
      while (/[.,;:!?'"]$/.test(href) || (href.endsWith(")") && href.split("(").length < href.split(")").length)) href = href.slice(0, -1);
    }
    out.push(text.slice(at, m.index), el("a", { href, target: "_blank", rel: "noopener noreferrer", text: m[1] || href }));
    at = m.index + (m[2] ? m[0].length : href.length);
  }
  out.push(text.slice(at));
  return out;
}

// The AI's code blocks become code cards (Try it! for Python); a Help! message looks like one; "Changed your program"
// marks an answer that put a program in the Code Lab.
function messageView(m) {
  const box = el("div", { class: "msg " + (m.kind === "help" ? "help" : m.role) });
  if (m.role === "assistant") {
    for (const part of splitFences(m.text || "")) box.append(part.code !== undefined ? codeCard(part.code, part.python) : el("span", {}, ...withLinks(part.text)));
  } else if (m.text) box.append(el("span", {}, ...withLinks(m.text)));
  if (m.code) box.append(el("div", {}, el("span", { class: "chip", text: "Changed your program" })));
  for (const img of m.images || []) {
    const src = API + "images/" + encodeURIComponent(img.id);
    box.append(el("a", { href: src, target: "_blank", rel: "noopener" }, el("img", { src, alt: img.prompt || "A picture the AI made", loading: "lazy" })));
  }
  return box;
}

function drawMessages(extra = []) {
  const box = $("messages");
  const msgs = state.current ? state.current.messages : [];
  for (const v of cardViews.splice(0)) v.destroy();
  if (!msgs.length && !extra.length) {
    box.replaceChildren(el("div", { class: "welcome" }, el("img", { src: "icon.svg", alt: "" }), el("h2", { text: "What would you like to know?" }),
      el("p", { text: "Ask me about animals, space, how things work, or anything you are curious about. You can ask me to draw a picture, or to help you write a program in Python!" })));
  } else box.replaceChildren(...msgs.map(messageView), ...extra);
  box.scrollTop = box.scrollHeight;
}

async function loadList() { state.chats = await call("GET", "chats"); drawList(); }

async function openChat(id) {
  closeMenu();
  const same = state.current && state.current.id === id;
  flushSave();
  try { state.current = await call("GET", "chats/" + encodeURIComponent(id)); }
  catch (e) { state.current = null; drawMessages([el("div", { class: "msg error", text: e.message })]); return; }
  // The same chat again keeps the editor as it is (a save may still be on its way).
  if (!same) loadProgram(state.current);
  drawList(); drawMessages(); $("text").focus();
}

function newChat() { closeMenu(); flushSave(); state.current = null; loadProgram(null); drawList(); drawMessages(); $("text").focus(); }

async function removeChat(c) {
  if (!confirm("Remove the chat \"" + c.title + "\"? It leaves your list.")) return;
  try { await call("DELETE", "chats/" + encodeURIComponent(c.id)); } catch (e) { alert(e.message); return; }
  if (state.current && state.current.id === c.id) state.current = null;
  await loadList(); drawMessages();
}

async function send(ev) {
  ev.preventDefault();
  if (voice.mode) return stopVoice(true);   // Send while talking: stop, then send what was heard
  $("voiceBar").classList.add("hidden");
  const input = $("text"), text = input.value.trim();
  if (!text || state.busy) return;
  input.value = ""; grow();
  if (!(await ask(text, false))) { input.value = text; grow(); }
  input.focus();
}

// Sends a message (Help! sends one too); while the Code Lab is open, the program and the last output go with it. An answer with a program (the AI's set_program) goes into the editor. False when it couldn't be sent.
async function ask(text, help) {
  if (state.busy) return false;
  state.busy = true; $("sendBtn").disabled = true; $("helpBtn").disabled = true;
  const waiting = el("div", { class: "msg assistant thinking" }, el("span", { class: "dots", "aria-label": "Thinking" }, el("span"), el("span"), el("span")));
  const pending = [el("div", { class: "msg " + (help ? "help" : "user"), text }), waiting];
  drawMessages(pending);
  // A picture takes a while: say so, so nobody gives up.
  const slow = setTimeout(() => waiting.append(el("div", { class: "small", text: "Still thinking… pictures can take a minute." })), 8000);
  const body = { text, lab: help || labOpen() ? labContext(help) : undefined };
  try {
    flushSave();
    const chat = state.current
      ? await call("POST", "chats/" + encodeURIComponent(state.current.id) + "/messages", body)
      : await call("POST", "chats", body);
    state.current = chat;
    await loadList();
    drawMessages();
    const last = chat.messages[chat.messages.length - 1];
    if (last && last.code) applyAiProgram(last.code);
    return true;
  } catch (e) {
    if (e.status === 404 && e.bare) { start(); return true; }   // the server's gate: the sign-in ran out
    drawMessages([pending[0], el("div", { class: "msg error", text: e.message })]);
    return false;
  } finally {
    clearTimeout(slow);
    state.busy = false; $("sendBtn").disabled = false; $("helpBtn").disabled = false;
  }
}

// As tall as its text (scrollHeight leaves the border out), up to the CSS max-height.
function grow() { const t = $("text"); t.style.height = "auto"; t.style.height = t.scrollHeight + t.offsetHeight - t.clientHeight + "px"; }

// ---- talking instead of typing ------------------------------------------------------------------------------------
// Firefox's own speech recognition, on this PC only (Firefox 160 and later, once it has the language pack), else a
// recording that the server writes down (OpenRouter's Whisper). The words land in the message box; Send sends them.
const LANG = navigator.language || "en-US";
const MAX_SECONDS = 120;
const voice = { mode: null, recognition: null, recorder: null, sendAfter: false, started: 0, timer: 0, base: "", local: true };
const canListen = typeof (window.SpeechRecognition && window.SpeechRecognition.available) === "function";
const canRecord = !!(navigator.mediaDevices && navigator.mediaDevices.getUserMedia && window.MediaRecorder);

// Whether Firefox can listen on this PC now. Never its cloud service: the child's voice stays on the PC this way.
// The first time, Firefox starts getting the language pack, and this message is recorded instead.
async function listensLocally() {
  if (!canListen || !voice.local) return false;
  try {
    const opts = { langs: [LANG], processLocally: true };
    const status = await SpeechRecognition.available(opts);
    if (status === "downloadable") SpeechRecognition.install(opts).catch(() => {});
    return status === "available";
  } catch { return false; }
}

// mode: null (not talking), "busy" (getting ready, or writing the recording down), "listening".
function voiceUi(mode, words) {
  const on = !!mode;
  $("micBtn").classList.toggle("hidden", on || !(canListen || canRecord));
  $("stopBtn").classList.toggle("hidden", !on);
  $("stopBtn").disabled = mode === "busy";
  $("sendBtn").disabled = mode === "busy" || (!on && state.busy);
  $("text").readOnly = on;
  $("text").placeholder = on ? "Talk now…" : "Ask me anything, or ask for a picture…";
  $("voiceBar").className = "voice-bar" + (on ? "" : " hidden") + (mode === "busy" ? " writing" : "");
  if (words) $("voiceState").textContent = words;
}

function micProblem(e) {
  const why = e && (e.name || e);
  if (why === "NotAllowedError" || why === "not-allowed") return "AI-Chat isn't allowed to use the microphone. Click the microphone in Firefox's address bar, allow it, and try again.";
  if (why === "NotFoundError" || why === "audio-capture") return "No microphone was found. Plug one in and try again.";
  return "The microphone didn't work" + (e && e.message ? ": " + e.message : ".");
}

// The message box: what was typed before, then the words heard so far.
function heard(words) { $("text").value = [voice.base, words.trim()].filter(Boolean).join(" "); grow(); }

async function startVoice() {
  if (voice.mode) return;
  Object.assign(voice, { mode: "busy", sendAfter: false, base: $("text").value.trim() });
  voiceUi("busy", "Getting ready…");
  try {
    if (await listensLocally()) listen(); else await record();
  } catch (e) { return endVoice(micProblem(e)); }
  voice.started = Date.now();
  tick();
  voice.timer = setInterval(tick, 500);
}

function tick() {
  const s = Math.floor((Date.now() - voice.started) / 1000);
  if (voice.mode !== "listening") return;
  if (s >= MAX_SECONDS) return stopVoice(false);
  $("voiceState").textContent = "Listening… " + Math.floor(s / 60) + ":" + String(s % 60).padStart(2, "0") + ". Press Send when you are done.";
}

function listen() {
  const r = new SpeechRecognition();
  Object.assign(r, { lang: LANG, processLocally: true, continuous: true, interimResults: true });
  let words = "", failed = null;
  r.onresult = (e) => {
    const parts = [];
    for (let i = 0; i < e.results.length; i++) parts.push(e.results[i][0].transcript.trim());
    words = parts.filter(Boolean).join(" ");
    heard(words);
  };
  r.onerror = (e) => { failed = e.error; };
  // After Stop, or when Firefox stops by itself (a long silence).
  r.onend = () => {
    if (voice.recognition !== r) return;
    voice.recognition = null;
    if (failed === "not-allowed" || failed === "audio-capture") return endVoice(micProblem(failed));
    if (failed && failed !== "no-speech" && failed !== "aborted" && !words) {
      // Firefox couldn't listen after all: record instead, now and from now on.
      voice.local = false;
      voice.mode = "busy";
      voiceUi("busy", "Getting ready…");
      return record().catch((e) => endVoice(micProblem(e)));
    }
    endVoice();
  };
  voice.recognition = r;
  r.start();
  voice.mode = "listening";
  voiceUi("listening");
}

async function record() {
  const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
  const type = ["audio/webm;codecs=opus", "audio/ogg;codecs=opus"].find((t) => MediaRecorder.isTypeSupported(t));
  const rec = new MediaRecorder(stream, type ? { mimeType: type } : {});
  const chunks = [];
  rec.ondataavailable = (e) => { if (e.data.size) chunks.push(e.data); };
  rec.onstop = async () => {
    stream.getTracks().forEach((t) => t.stop());
    voice.recorder = null;
    voiceUi("busy", "Writing down what you said…");
    try {
      const r = await call("POST", "transcribe", new Blob(chunks, { type: rec.mimeType }));
      if (!r.text) return endVoice("Sorry, I didn't catch that. Try again and talk a little louder.");
      heard(r.text);
      endVoice();
    } catch (e) { endVoice(e.message); }
  };
  rec.start();
  voice.recorder = rec;
  voice.mode = "listening";
  voiceUi("listening");
}

// Stop: the words stay in the box. Send (send = true): they are sent at once.
function stopVoice(send) {
  if (voice.mode !== "listening") return;
  voice.sendAfter = send;
  clearInterval(voice.timer);
  if (voice.recognition) voice.recognition.stop();
  else if (voice.recorder) voice.recorder.stop();
}

function endVoice(problem) {
  clearInterval(voice.timer);
  const send = voice.sendAfter && !problem;
  Object.assign(voice, { mode: null, recognition: null, recorder: null, sendAfter: false });
  voiceUi(null);
  if (problem) {
    $("voiceBar").className = "voice-bar problem";
    $("voiceState").textContent = problem;
  }
  if (send && $("text").value.trim()) $("composer").requestSubmit();
  else $("text").focus();
}

// ---- the Code Lab -------------------------------------------------------------------------------------------------
// A Python editor next to the chat (CodeMirror 6, codemirror.js; the logic without a page is in lab.js). Try it! puts
// the AI's code in it; Run sends it to the server, which runs it in a gVisor sandbox on the Code Lab server like a terminal; Help! asks
// the AI about the last Run. The chat's program is saved as the child types.
const lab = { output: "", run: null, saveTimer: 0, pendingSave: null };
const cardViews = [];

// One look for the editor and the code in answers, in both themes (the colors are chat.css's tokens).
const kidsHighlight = CM.HighlightStyle.define([
  { tag: CM.tags.keyword, color: "var(--kw)", fontWeight: "600" },
  { tag: [CM.tags.string, CM.tags.special(CM.tags.string)], color: "var(--str)" },
  { tag: [CM.tags.number, CM.tags.bool, CM.tags.null], color: "var(--num)" },
  { tag: CM.tags.comment, color: "var(--com)", fontStyle: "italic" },
  { tag: CM.tags.function(CM.tags.variableName), color: "var(--fn)" },
  { tag: CM.tags.definition(CM.tags.variableName), color: "var(--def)" },
  { tag: [CM.tags.operator, CM.tags.compareOperator, CM.tags.arithmeticOperator], color: "var(--op)" },
]);
const codeTheme = CM.EditorView.theme({
  "&": { color: "var(--ink)", backgroundColor: "var(--editor-bg)", fontSize: "15px" },
  ".cm-content": { fontFamily: "var(--mono)", caretColor: "var(--accent)" },
  ".cm-scroller": { fontFamily: "var(--mono)", lineHeight: "1.6" },
  ".cm-gutters": { backgroundColor: "var(--gutter)", color: "var(--gutter-ink)", border: "none" },
  ".cm-activeLine": { backgroundColor: "var(--active)" },
  ".cm-activeLineGutter": { backgroundColor: "var(--active)", color: "var(--ink)" },
  ".cm-cursor, .cm-dropCursor": { borderLeftColor: "var(--accent)", borderLeftWidth: "2px" },
  "&.cm-focused .cm-selectionBackground, .cm-selectionBackground, .cm-content ::selection": { backgroundColor: "var(--sel) !important" },
  "&.cm-focused": { outline: "none" },
  ".cm-tooltip": { backgroundColor: "var(--panel)", color: "var(--ink)", border: "1px solid var(--line)" },
  ".cm-tooltip-autocomplete ul li[aria-selected]": { backgroundColor: "var(--pick)", color: "var(--ink)" },
  ".cm-ai-added": { backgroundColor: "var(--added)", boxShadow: "inset 3px 0 var(--added-bar)" },
  ".cm-err-line": { backgroundColor: "var(--err-line)", boxShadow: "inset 3px 0 var(--danger)" },
});
const fillHeight = CM.EditorView.theme({ "&": { height: "100%" } });
const cardHeight = CM.EditorView.theme({ "&": { maxHeight: "260px" } });

// An editor's place. CodeMirror adds its styles as a <style> element in a page, which the server's CSP (style-src
// 'self') refuses; in a shadow root it uses a constructed style sheet, which CSP allows. chat.css's color tokens are
// inherited, so they still reach it.
const shadow = (host) => host.attachShadow({ mode: "open" });

// Marked lines: the AI's new ones (green) and the one where Python stopped (red), replaced as a set.
const setMarks = CM.StateEffect.define();
const marks = CM.StateField.define({
  create: () => CM.Decoration.none,
  update(deco, tr) {
    deco = deco.map(tr.changes);
    for (const e of tr.effects) if (e.is(setMarks)) deco = e.value;
    return deco;
  },
  provide: (f) => CM.EditorView.decorations.from(f),
});
function mark(lines, cls) {
  const doc = editor.state.doc;
  const ranges = lines.filter((n) => n >= 1 && n <= doc.lines).map((n) => CM.Decoration.line({ class: cls }).range(doc.line(n).from));
  editor.dispatch({ effects: setMarks.of(CM.Decoration.set(ranges, true)) });
}

const editorState = (doc) => CM.EditorState.create({ doc, extensions: [
  CM.basicSetup, CM.python(), CM.syntaxHighlighting(kidsHighlight), codeTheme, fillHeight, marks,
  CM.EditorView.contentAttributes.of({ "aria-label": "Your Python program" }),
  CM.EditorView.updateListener.of((u) => { if (u.docChanged) scheduleSave(); }),
] });
const editor = new CM.EditorView({ parent: shadow($("editor")), state: editorState("") });
const program = () => editor.state.doc.toString();
const labOpen = () => document.body.classList.contains("lab-open");

// The AI's code in an answer: the same editor, read-only, with line numbers so the AI can say "line 4".
function codeCard(code, python) {
  const body = el("div");
  cardViews.push(new CM.EditorView({ parent: shadow(body), state: CM.EditorState.create({ doc: code, extensions: [
    CM.lineNumbers(), python ? CM.python() : [], CM.syntaxHighlighting(kidsHighlight), codeTheme, cardHeight,
    CM.EditorState.readOnly.of(true), CM.EditorView.editable.of(false),
    CM.EditorView.contentAttributes.of({ "aria-label": "Code from the AI" }),
  ] }) }));
  const copy = el("button", { class: "ghost-btn", type: "button", onclick: () =>
    navigator.clipboard.writeText(code).then(() => { copy.textContent = "Copied"; }, () => { copy.textContent = "Select the code to copy it"; }) }, "Copy");
  return el("div", { class: "code-card" },
    el("div", { class: "code-card-head" }, el("span", { class: "lang", text: python ? "Python" : "Code" }), copy,
      python ? el("button", { class: "try-btn", type: "button", onclick: () => tryIt(code) }, "Try it!") : null),
    body);
}

function setView(v) {
  $("layout").dataset.view = v;
  for (const b of $("tabs").querySelectorAll("button")) b.setAttribute("aria-pressed", String(b.dataset.view === v));
}

function openLab(on) {
  document.body.classList.toggle("lab-open", on);
  $("labBtn").setAttribute("aria-pressed", String(on));
  if (on) { setView("code"); editor.requestMeasure(); } else flushSave();
}

// The banner over the editor: what just changed it, with Undo (one step in the editor's own history). Null hides it.
function banner(text) {
  $("labBanner").classList.toggle("hidden", !text);
  if (text) $("bannerText").textContent = text;
}

// Replaces the program in one step, so Undo or Ctrl+Z brings the earlier one back.
function replaceProgram(code) {
  const old = program();
  editor.dispatch({ changes: { from: 0, to: old.length, insert: code }, effects: setMarks.of(CM.Decoration.none) });
  return old;
}

// A new program in the editor: the last Run's output belongs to the old one, so it goes.
function tryIt(code) {
  openLab(true);
  if (program() === code) return;
  const old = replaceProgram(code);
  clearOutput();
  banner(old.trim() ? "The program from the chat is in the editor. Undo brings back your earlier program." : null);
}

function applyAiProgram(code) {
  openLab(true);
  if (program() === code) return;
  const old = replaceProgram(code);
  clearOutput();
  const changed = changedLines(old, code);
  mark(changed, "cm-ai-added");
  banner(changed.length ? "The AI changed " + changed.length + (changed.length === 1 ? " line" : " lines") + ". The new lines are green." : "The AI changed your program.");
}

// A chat's program in the editor (switching chats; null: a new chat).
function loadProgram(chat) {
  editor.setState(editorState((chat && chat.program) || ""));
  clearOutput();
  banner(null);
  $("saved").textContent = "";
}

// Also ends a Run that is still going: its output belongs to the old program.
function clearOutput() {
  if (lab.run) { lab.run.stopped = true; endRun(lab.run, null, null); }
  $("outText").replaceChildren();
  lab.output = "";
  runState("Not run yet");
  $("helpBtn").classList.remove("ready");
}

function runState(text, cls) { $("runState").textContent = text; $("runState").className = "run-state" + (cls ? " " + cls : ""); }

// Saved 1.5 s after the last change, and at once before a Run, a message or another chat. A new chat keeps its program
// with its first message.
function scheduleSave() {
  clearTimeout(lab.saveTimer);
  $("saved").textContent = "";
  if (!state.current) return;
  const id = state.current.id;
  lab.pendingSave = id;
  lab.saveTimer = setTimeout(() => saveProgram(id), 1500);
}
function flushSave() { if (lab.pendingSave) { clearTimeout(lab.saveTimer); saveProgram(lab.pendingSave); } }
async function saveProgram(id) {
  lab.pendingSave = null;
  const body = { program: program() };
  try {
    await call("PUT", "chats/" + encodeURIComponent(id) + "/program", body);
    if (state.current && state.current.id === id) { Object.assign(state.current, body); $("saved").textContent = "Saved"; }
  } catch (e) { $("saved").textContent = "Not saved: " + e.message; }
}

// What the AI gets with a message while the Code Lab is open.
const labContext = (help) => ({ program: program(), output: lab.output, help });

// Run: a WebSocket to the server, which runs the program in a gVisor sandbox on the Code Lab server and relays it like a terminal. The
// output shows as it comes. When input() waits (the runner prints \x05), the child types at the end of the output and
// presses Enter, and the line goes to the program.
function run() {
  if (lab.run) return;
  if (!program().trim()) { runState("Write a program first", "err"); return; }
  flushSave();
  editor.dispatch({ effects: setMarks.of(CM.Decoration.none) });
  banner(null);
  clearOutput();
  const r = { ws: new WebSocket("wss://" + location.host + API + "run"), output: "", errors: "", started: Date.now(), waiting: false, stopped: false };
  lab.run = r;
  running(true);
  const tick = () => { if (!r.waiting) runState("Running… " + Math.floor((Date.now() - r.started) / 1000) + " s", "run"); };
  tick();
  r.timer = setInterval(tick, 500);
  r.ws.onopen = () => r.ws.send(JSON.stringify({ program: program() }));
  r.ws.onmessage = (e) => {
    const m = JSON.parse(e.data);
    if (typeof m.out === "string") printed(m.out, false);
    else if (typeof m.err === "string") printed(m.err, true);
    else if (m.end) endRun(r, m.end, null);
    else if (m.error) endRun(r, null, m.error);
  };
  r.ws.onclose = () => endRun(r, null, "The connection to the server ended. Press Run to try again.");
}

// The program's output or errors, added at the end like in a terminal.
function printed(text, error) {
  const r = lab.run;
  if (!r) return;
  if (error) { r.errors += text; addOut([{ text, cls: "err" }]); return; }
  if (text.includes("\x05")) { text = text.replaceAll("\x05", ""); asking(true); }
  r.output += text;
  addOut(outputParts(text));
}

function addOut(parts) {
  $("outText").append(...parts.map((p) => (p.cls ? el("span", { class: p.cls, text: p.text }) : document.createTextNode(p.text))));
  fitStdin();
  $("out").scrollTop = $("out").scrollHeight;
}

// KidsCtrl's own line at the end of the output, on a line of its own.
function addNote(text, cls) {
  const tail = $("outText").textContent;
  addOut([{ text: (tail && !tail.endsWith("\n") ? "\n" : "") + text, cls }]);
}

function endRun(r, end, error) {
  if (lab.run !== r) return;
  lab.run = null;
  clearInterval(r.timer);
  if (r.ws.readyState <= WebSocket.OPEN) r.ws.close();
  running(false);
  if (end) {
    if (!r.output && !r.errors) addNote("Your program printed nothing.", "note");
    const s = runStatus({ ...end, errors: r.errors });
    runState(s.text, s.cls);
    if (s.line) mark([s.line], "cm-err-line");
    $("helpBtn").classList.toggle("ready", s.cls === "err");
  } else if (r.stopped) { runState("Stopped"); addNote("You stopped the program.", "note"); }
  else { runState("Did not run", "err"); addNote(error, "err"); }
  lab.output = plainOutput(r);
}

// While a Run lasts: Stop instead of Run, the typing line at the end of the output, and no Clear.
function running(on) {
  $("runBtn").classList.toggle("hidden", on);
  $("haltBtn").classList.toggle("hidden", !on);
  $("clearBtn").disabled = on;
  $("stdin").classList.toggle("hidden", !on);
  $("stdin").value = "";
  asking(false);
}

// input() waits for the child: the typing line says so and gets the focus.
function asking(on) {
  const box = $("stdin");
  if (lab.run) lab.run.waiting = on;
  box.classList.toggle("ask", on);
  box.placeholder = on ? "type here, then press Enter" : "";
  if (on) { runState("Waiting for you to type", "run"); box.focus({ preventScroll: true }); }
  fitStdin();
}

// Enter sends the line to the program and leaves it in the output, like a terminal does.
function typed(e) {
  const r = lab.run;
  if (e.key !== "Enter" || e.isComposing || !r || r.ws.readyState !== WebSocket.OPEN) return;
  e.preventDefault();
  const line = e.target.value.replace(/[\x00-\x1f\x7f]/g, "");
  e.target.value = "";
  r.ws.send(JSON.stringify({ input: line }));
  asking(false);
  printed("\x02" + line + "\x03\n", false);
}

// The typing line takes the rest of the output's last line, or a line of its own when little is left.
function fitStdin() {
  const box = $("stdin"), out = $("out");
  if (box.classList.contains("hidden")) return;
  const style = getComputedStyle(out), pad = parseFloat(style.paddingLeft);
  const line = out.clientWidth - pad - parseFloat(style.paddingRight);
  box.style.width = "1px";
  const free = line - (box.offsetLeft - pad);
  // A few pixels spare: letters have fractional widths, and an exact fit can wrap.
  box.style.width = (free >= 120 ? Math.floor(free) - 4 : line) + "px";
}

function help() {
  if (state.busy) return;
  const stuck = $("runState").classList.contains("err");
  setView("chat");
  ask(stuck ? "Help! My program stopped with an error." : "Help! I am stuck with my program.", true);
}

function closeMenu() { $("side").classList.remove("open"); $("menuBtn").setAttribute("aria-expanded", "false"); }

async function start() {
  let s;
  try { s = await call("GET", "session"); }
  catch (e) { return block(e.status === 404 ? "Open AI-Chat again from its icon on the desktop or the taskbar." : e.message); }
  if (!s.on) return block(s.off || "AI-Chat is turned off. Ask a parent if you would like to use it.");
  $("blocked").classList.add("hidden");
  $("hello").textContent = s.name ? "Hi, " + s.name + "!" : "";
  await loadList();
  drawMessages();
  $("text").focus();
}

$("composer").addEventListener("submit", send);
$("newBtn").addEventListener("click", newChat);
$("micBtn").addEventListener("click", startVoice);
$("stopBtn").addEventListener("click", () => stopVoice(false));
$("micBtn").classList.toggle("hidden", !(canListen || canRecord));
$("text").addEventListener("input", grow);
// Enter sends; Shift+Enter starts a new line.
$("text").addEventListener("keydown", (e) => { if (e.key === "Enter" && !e.shiftKey && !e.isComposing) { e.preventDefault(); $("composer").requestSubmit(); } });
$("menuBtn").addEventListener("click", () => {
  const open = $("side").classList.toggle("open");
  $("menuBtn").setAttribute("aria-expanded", String(open));
});
$("labBtn").addEventListener("click", () => openLab(!labOpen()));
$("closeLab").addEventListener("click", () => openLab(false));
for (const b of $("tabs").querySelectorAll("button")) b.addEventListener("click", () => setView(b.dataset.view));
$("runBtn").addEventListener("click", run);
$("haltBtn").addEventListener("click", () => { if (lab.run) { lab.run.stopped = true; endRun(lab.run, null, null); } });
$("stdin").addEventListener("keydown", typed);
new ResizeObserver(fitStdin).observe($("out"));
$("helpBtn").addEventListener("click", help);
$("clearBtn").addEventListener("click", clearOutput);
$("undoBtn").addEventListener("click", () => {
  CM.undo(editor);
  editor.dispatch({ effects: setMarks.of(CM.Decoration.none) });
  banner(null);
});
start();
