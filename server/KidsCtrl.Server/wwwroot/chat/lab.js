// The Code Lab's logic that needs no page (chat.js draws the Code Lab; tests/web/codelab.test.js checks this file).
"use strict";

// The AI's answer in parts: text, and code blocks (```python ... ```). An unclosed block runs to the end.
const FENCE = /```([\w+-]*)[^\n]*\n([\s\S]*?)(?:\n?```|$)/g;
function splitFences(text) {
  const parts = [];
  let at = 0;
  for (const m of text.matchAll(FENCE)) {
    if (m.index > at) parts.push({ text: text.slice(at, m.index) });
    const lang = m[1].toLowerCase();
    parts.push({ code: m[2].replace(/\n+$/, ""), python: ["", "python", "python3", "py"].includes(lang) });
    at = m.index + m[0].length;
  }
  if (at < text.length) parts.push({ text: text.slice(at) });
  // The text around a block loses the blank lines next to it.
  return parts.map((p) => (p.text === undefined ? p : { text: p.text.replace(/^\n+|\n+$/g, "") })).filter((p) => p.text !== "");
}

// The line numbers (from 1) in `after` that are new or changed against `before`: the lines outside their longest common
// run of lines. None for programs too long to compare quickly.
function changedLines(before, after) {
  const a = before.split("\n"), b = after.split("\n"), n = a.length, m = b.length;
  if (n * m > 1e6) return [];
  const L = Array.from({ length: n + 1 }, () => new Uint32Array(m + 1));
  for (let i = n - 1; i >= 0; i--) for (let j = m - 1; j >= 0; j--) L[i][j] = a[i] === b[j] ? L[i + 1][j + 1] + 1 : Math.max(L[i + 1][j], L[i][j + 1]);
  const out = [];
  for (let i = 0, j = 0; j < m;) {
    if (i < n && a[i] === b[j]) { i++; j++; }
    else if (i < n && L[i + 1][j] >= L[i][j + 1]) i++;
    else out.push(++j);
  }
  return out;
}

// A Run's output in parts for the page: KidsCtrl's own lines (the runner starts them with \x1e) are "note", what the
// child typed for input() (the page puts it between \x02 and \x03) is "in", the program's own output has no class.
function outputParts(stdout) {
  const parts = [];
  for (const line of stdout.split(/(?<=\n)/)) {
    if (line.startsWith("\x1e")) { parts.push({ text: line.slice(1), cls: "note" }); continue; }
    for (const piece of line.split(/(\x02[^\x03]*\x03)/)) {
      if (piece.startsWith("\x02")) parts.push({ text: piece.slice(1, -1), cls: "in" });
      else if (piece) parts.push({ text: piece, cls: null });
    }
  }
  return parts;
}

// A Run as plain text, the way the AI gets it with the next message: the output, then the errors.
function plainOutput(run) {
  const out = outputParts(run.output).map((p) => p.text).join("");
  return [out.replace(/\n+$/, ""), run.errors.replace(/\n+$/, "")].filter(Boolean).join("\n");
}

// What a Run's end means for the child: the status text, its look (ok, err or none), and the line where Python stopped.
// Exit code 4 is the runner's own (kc-run.py); 128 and up: the sandbox stopped the program (the output says why).
function runStatus(run) {
  const lines = [...run.errors.matchAll(/File "main\.py", line (\d+)/g)];
  const line = lines.length ? Number(lines[lines.length - 1][1]) : null;
  if (run.timedOut) return { text: "Stopped: it took too long", cls: "err", line: null };
  if (run.exit === 0) return { text: "Finished in " + Math.round(run.seconds) + " s", cls: "ok", line: null };
  if (run.exit === 4) return { text: "Stopped after 10 seconds", cls: "err", line: null };
  if (run.exit >= 128) return { text: "Stopped", cls: "err", line: null };
  if (line) return { text: "Stopped with an error on line " + line, cls: "err", line };
  return { text: run.exit === 1 && /Error/.test(run.errors) ? "Stopped with an error" : "Did not run", cls: "err", line: null };
}
