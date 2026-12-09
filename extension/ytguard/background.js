/* KidsCtrl YouTube Guard - background page (Firefox, MV2).
 *
 * Browsing YouTube is free. Channel rules are applied when a video starts to play (content.js asks
 * "checkVideo"); a blocked video stays paused behind an "ask your parents" image. That includes YouTube
 * players embedded in other websites (e.g. Google's search-result video popup), because content.js runs
 * inside those player frames too. Shorts, and YouTube or YouTube Music turned off, are enforced on navigation.
 *
 * Asking a parent: the "ask your parents" image opens the ask window (approve.html). The child's ask goes through
 * the KidsCtrl agent (native messaging) to the parents, who allow the video, the whole channel, or say no; an approval
 * comes back as new settings (the video or channel on the lists), so the video plays by itself. A parent at the PC can
 * allow it there with the family's unlock password (checked by the KidsCtrl service). Without KidsCtrl on the PC there
 * is nobody to ask, and the window says so.
 *
 * Website categories: when the PC has a category filter (the parent chose categories, and the family's server set them
 * up at Cloudflare), a site the parent's own lists don't decide is checked with the KidsCtrl agent before its page or
 * frame opens; the agent asks Cloudflare once a day per site and keeps the answer.
 *
 * Web activity (only in the PC's children's Firefox, as the agent says): the sites opened (pages, blocked tries, about
 * how long each one's tab was in front while the child used Firefox, and when they were last there) and the searches on the major search engines
 * and YouTube go to the agent every minute, and from there to the parents. Only a site's name and the words searched
 * for are kept, never whole addresses. So do the YouTube videos and YouTube Music songs that played (watch.js), with
 * their titles, channels, artists and albums and how long they played.
 *
 * AI chatbots (when the parents choose so, only in a child's Firefox): their pages, and the chat modes of the search
 * engines, open the AI-Chat page (aichat.html), which says why and then opens the family's own AI chat. With the family's
 * Cloudflare set up, so can every site Cloudflare lists as Artificial Intelligence (the agent asks the server).
 *
 * YouTube's Restricted Mode, when the parents turn it on, is the YouTube-Restrict header on every request to YouTube.
 * With videos turned off on YouTube Music, music.js plays everything there as sound only.
 */
"use strict";

let config = KC.normalizeConfig({});
let configSource = "default";
const EMPTY_SET = () => ({ ids: new Set(), handles: new Set(), unresolvedIds: new Set() });
let channelSet = EMPTY_SET();   // configured channels (also decides how thorough an owner lookup must be)
let ready = null;
const resolver = createResolver(KC, (url, opts) => fetch(url, opts));

// ---------------------------------------------------------------- configuration
// Priority: the KidsCtrl agent, live over native messaging (a parent's change arrives at once)
//        -> enterprise policy (storage.managed, written by the agent in the registry; Firefox reads it only at start)
//        -> local settings (options page, for testing) -> defaults.
let nativeConfig = null;   // the agent's latest settings, once it has sent them
async function loadConfig() {
  let raw = null;
  if (nativeConfig) { raw = nativeConfig; configSource = "agent"; }
  else try {
    const managed = await browser.storage.managed.get("config");
    if (managed && managed.config) {
      raw = typeof managed.config === "string" ? JSON.parse(managed.config) : managed.config;
      configSource = "policy";
    }
  } catch (_) { /* no managed storage for this extension */ }
  if (!raw) {
    const local = await browser.storage.local.get(["config"]);
    if (local && local.config) { raw = local.config; configSource = "local"; }
    else configSource = "default";
  }
  config = KC.normalizeConfig(raw);
  channelSet = await resolver.buildChannelSet(config.channels);
  console.log("[ytguard] config from", configSource, config);
}

function reload() { ready = loadConfig(); return ready; }
reload();

// The KidsCtrl agent's native-messaging host (kidsctrl-agent.exe, registered for this extension by the agent's install)
// sends the settings now and after every change on the parent page. Without KidsCtrl on this PC the connection just
// fails, and it is tried again now and then.
let nativeRetryMs = 5000;
let nativePort = null;        // the connection to the KidsCtrl agent's host, while there is one
let agentConnected = false;   // the host reaches the KidsCtrl service
let asks = new Map();         // videoId -> this user's latest ask for it, as the service reports it
const waiting = new Map();    // ref -> resolve, for the host's answers
let nextRef = 1;
function connectNative() {
  if (!browser.runtime.connectNative) return;
  let port;
  try { port = browser.runtime.connectNative("kidsctrl.ytguard"); }
  catch (e) { return retryNative(); }
  nativePort = port;
  port.onMessage.addListener((msg) => {
    if (!msg) return;
    if (msg.type === "config" && msg.config) {
      nativeRetryMs = 5000;
      nativeConfig = msg.config;
      console.log("[ytguard] settings from the KidsCtrl agent, revision", msg.config.revision);
      reload().then(broadcastChange).then(closeLimitedTabs);
    } else if (msg.type === "status") {
      agentConnected = !!msg.connected;
    } else if (msg.type === "asks" && Array.isArray(msg.asks)) {
      agentConnected = true;
      asks = new Map();
      for (const a of msg.asks) if (!asks.has(a.videoId)) asks.set(a.videoId, a);   // newest first
      broadcast({ type: "asksChanged" });
    } else if (msg.type === "result" && waiting.has(msg.ref)) {
      waiting.get(msg.ref)({ ok: !!msg.ok, message: msg.message || "", url: msg.url || null });
      waiting.delete(msg.ref);
    } else if (msg.type === "aiSite" && waiting.has(msg.ref)) {
      waiting.get(msg.ref)({ ai: msg.ai });
      waiting.delete(msg.ref);
    } else if (msg.type === "siteVerdict" && waiting.has(msg.ref)) {
      waiting.get(msg.ref)({ blocked: msg.blocked });
      waiting.delete(msg.ref);
    } else if (msg.type === "siteInfo" && waiting.has(msg.ref)) {
      waiting.get(msg.ref)({ info: msg.info || null });
      waiting.delete(msg.ref);
    }
  });
  port.onDisconnect.addListener((p) => {
    console.log("[ytguard] KidsCtrl agent connection closed", (p && p.error && p.error.message) || "");
    if (nativePort === port) { nativePort = null; agentConnected = false; }
    for (const [ref, resolve] of waiting) resolve({ ok: false, message: "Error, KidsCtrl isn't running right now. Try again in a moment." });
    waiting.clear();
    retryNative();
  });
}

/** Sends a message to the KidsCtrl agent and waits for its answer ({ok, message}). */
function askAgent(msg) {
  if (!nativePort) return Promise.resolve({ ok: false, message: "Error, KidsCtrl isn't running right now. Try again in a moment." });
  const ref = String(nextRef++);
  return new Promise((resolve) => {
    waiting.set(ref, resolve);
    setTimeout(() => { if (waiting.has(ref)) { waiting.delete(ref); resolve({ ok: false, message: "Error, KidsCtrl didn't respond. Try again." }); } }, 30000);
    try { nativePort.postMessage(Object.assign({ ref }, msg)); }
    catch (e) { waiting.delete(ref); resolve({ ok: false, message: "Error, KidsCtrl isn't running right now. Try again in a moment." }); }
  });
}
/**
 * A problem for the PC's debugging log, through the KidsCtrl agent (fire and forget; dropped without the agent). The
 * agent decides, from the PC's log settings, whether it reaches the parents' server.
 */
function reportToAgent(level, message) {
  if (!nativePort) return;
  try { nativePort.postMessage({ type: "log", level, message: String(message).slice(0, 1000) }); } catch (_) { /* the agent went away */ }
}

function retryNative() {
  setTimeout(connectNative, nativeRetryMs);
  nativeRetryMs = Math.min(nativeRetryMs * 2, 300000);
}
connectNative();

// Settings saved on the options page: reload and tell every open page.
browser.storage.onChanged.addListener((_changes, area) => {
  if (area !== "local") return;
  reload().then(broadcastChange);
});

function broadcastChange() { return broadcast({ type: "approvalsChanged" }); }

async function broadcast(msg) {
  for (const tab of await browser.tabs.query({})) {
    browser.tabs.sendMessage(tab.id, msg).catch(() => {});   // content scripts
  }
  browser.runtime.sendMessage(msg).catch(() => {});          // extension pages (the ask window, block page in frames)
}

// ---------------------------------------------------------------- decisions

/** May this video play? Returns {allowed, reason, owner, title}. */
async function checkVideo(videoId) {
  await ready;
  if (config.channelMode === "off") return { allowed: true, reason: "channel rules off" };
  if (config.allowedVideos.includes(videoId))
    return { allowed: true, reason: "this video is allowed" };

  const owner = await resolver.videoOwner(videoId, channelSet);
  const known = owner && (owner.id || owner.handle);
  const who = known ? (owner.name || owner.handle || owner.id) : "an unknown channel";
  const info = { owner: owner || {}, title: owner && owner.title };

  const matched = known ? KC.ownerMatches(owner, channelSet) : null;
  if (KC.verdictForOwner(config.channelMode, matched) === "allow")
    return { allowed: true, reason: `channel ${who} allowed`, ...info };
  return {
    allowed: false,
    reason: config.channelMode === "allowlist"
      ? `${who} is not on the allowed channel list.`
      : `${who} is on the blocked channel list.`,
    ...info,
  };
}

// ---------------------------------------------------------------- website categories

/** How long a page waits for the agent's answer about its site (the agent itself gives Cloudflare 4 seconds). */
const SITE_CHECK_MS = 5000;
const checking = new Map();   // host -> the agent's answer while it is on its way (not a cache: the agent keeps answers)

/**
 * The category filter's answer for a site: true (its category is blocked here), false, or null (no answer: KidsCtrl
 * isn't running, Cloudflare can't be reached, or the site is a home-network name).
 */
function checkSite(host) {
  if (!nativePort) return Promise.resolve(null);
  if (checking.has(host)) return checking.get(host);
  const ref = String(nextRef++);
  const answer = new Promise((resolve) => {
    waiting.set(ref, (r) => resolve(r && r.blocked === true ? true : r && r.blocked === false ? false : null));
    setTimeout(() => { if (waiting.has(ref)) { waiting.delete(ref); resolve(null); } }, SITE_CHECK_MS);
    try { nativePort.postMessage({ type: "checkSite", ref, host }); }
    catch (e) { waiting.delete(ref); resolve(null); }
  }).finally(() => checking.delete(host));
  checking.set(host, answer);
  return answer;
}

/** Is the site in Cloudflare's Artificial Intelligence category? true, false, or null (unknown yet, or no answer in time). */
const askingAi = new Map();   // host -> the agent's answer while it is on its way (the agent keeps the answers)
function aiSite(host) {
  if (!nativePort) return Promise.resolve(null);
  if (askingAi.has(host)) return askingAi.get(host);
  const ref = String(nextRef++);
  const answer = new Promise((resolve) => {
    waiting.set(ref, (r) => resolve(r && typeof r.ai === "boolean" ? r.ai : null));
    setTimeout(() => { if (waiting.has(ref)) { waiting.delete(ref); resolve(null); } }, SITE_CHECK_MS);
    try { nativePort.postMessage({ type: "aiSite", ref, host }); }
    catch (e) { waiting.delete(ref); resolve(null); }
  }).finally(() => askingAi.delete(host));
  askingAi.set(host, answer);
  return answer;
}

const BLOCKED_SITE = "This website is blocked.";

/**
 * What the family's server knows about a site (its Cloudflare categories, and which of them this PC blocks), for the
 * block page: { host, state: known|looking|none|off, categories: [{name, parent, blocked, alwaysBlocked}], notAllowed },
 * or null when KidsCtrl can't say (not running, offline, an older server).
 */
function siteInfo(host) {
  if (!nativePort || !host) return Promise.resolve(null);
  const ref = String(nextRef++);
  return new Promise((resolve) => {
    waiting.set(ref, (r) => resolve((r && r.info) || null));
    setTimeout(() => { if (waiting.has(ref)) { waiting.delete(ref); resolve(null); } }, 15000);
    try { nativePort.postMessage({ type: "siteInfo", ref, host }); }
    catch (e) { waiting.delete(ref); resolve(null); }
  });
}

/**
 * Navigation decisions: the AI chatbots, the parent's website lists, the categories, the YouTube and YouTube Music
 * switches and Shorts, then the time limits (a site whose category's time is used up today). Returns {block, reason}; a
 * block by one of the switches says in "go" which of the two is still open ("music", "youtube" or ""), for the block
 * page's link; a time limit's says which category in "limit"; an AI chatbot's names it in "ai" (AI-Chat takes its place).
 * `frame`: the request's type; only a page (main_frame) costs a question about Cloudflare's AI category.
 */
async function decide(url, frame = "main_frame") {
  const d = await decideRules(url, frame);
  if (d.block) return d;
  const limit = KC.limitFor(url, config);
  return limit ? { block: true, limit: limit.id, reason: "Time limit reached for " + limit.name + " today." } : d;
}

async function decideRules(url, frame) {
  await ready;
  // The AI chatbots first, whatever the lists say: the parents chose all of them or none.
  const ai = KC.aiSiteFor(url, config);
  if (ai) return { block: true, ai: ai.name, reason: ai.name + " isn't used on this PC." };
  // The website lists apply to every site, so a parent's new block works without restarting Firefox (Firefox's own
  // website policy, which the agent writes too, only applies from its next start).
  const listed = KC.listVerdict(url, config);
  if (listed === "block") return { block: true, site: true, reason: BLOCKED_SITE };
  // Cloudflare's AI category: not for a site the parents allowed (and the KidsCtrl server, which is always allowed).
  if (listed !== "allow" && frame === "main_frame" && config.aiRedirect && config.aiRedirect.category) {
    const host = new URL(url).hostname.toLowerCase();
    if (await aiSite(host) === true) return { block: true, ai: host.replace(/^www\./, ""), category: true, reason: "This is an AI website." };
  }
  if (listed !== "allow" && config.categoryCheck) {
    // The lists don't decide (or only "every site" is blocked): the category filter does. Allow-all mode: a site that
    // can't be checked opens; block-all mode: it stays blocked, as without categories.
    const blocked = await checkSite(new URL(url).hostname.toLowerCase());
    if (blocked === true) return { block: true, site: true, category: true, reason: "This kind of website is blocked." };
    if (blocked === null && listed === "all") return { block: true, site: true, reason: BLOCKED_SITE };
  } else if (listed === "all") return { block: true, site: true, reason: BLOCKED_SITE };
  const c = KC.classifyUrl(url);
  if (c.kind === "music") {
    if (config.enableYouTubeMusic) return { block: false, reason: "YouTube Music is on" };
    return { block: true, go: config.enableYouTube ? "youtube" : "", reason: "YouTube Music is blocked." };
  }
  if (c.kind === "other") return { block: false, reason: "not managed" };

  // YouTube itself: its pages, youtu.be links and its players embedded in other sites. Signing in to YouTube Music passes
  // through www.youtube.com/signin, which stays open for it.
  if (!config.enableYouTube && !(config.enableYouTubeMusic && KC.musicSignIn(url)))
    return config.enableYouTubeMusic
      ? { block: true, go: "music", reason: "YouTube is blocked. YouTube Music is still available." }
      : { block: true, go: "", reason: "YouTube is blocked." };
  if (config.blockShorts && c.shorts)
    return { block: true, reason: "YouTube Shorts are blocked." };

  // Everything else loads, including players embedded in other sites. A player may receive its video later
  // through YouTube's player API, so the only reliable check is when a video actually starts to play (content.js).
  return { block: false, reason: "browsing is allowed; videos are checked when they play" };
}

const BLOCK_PAGE = browser.runtime.getURL("blocked.html");
const AI_CHAT_PAGE = browser.runtime.getURL("aichat.html");

function aiChatUrl(url, d) {
  return AI_CHAT_PAGE + "?" + new URLSearchParams({ url, name: d.ai, category: d.category ? "1" : "0" });
}

// Chatbots and search engines change pages without loading one (history.pushState): Google's AI Mode tab, Ask Brave.
browser.webNavigation.onHistoryStateUpdated.addListener(async (details) => {
  if (details.frameId !== 0) return;
  await ready;
  const ai = KC.aiSiteFor(details.url, config);
  if (ai) browser.tabs.update(details.tabId, { url: aiChatUrl(details.url, { ai: ai.name }) }).catch(() => {});
});

function blockUrl(url, d) {
  return BLOCK_PAGE + "?" + new URLSearchParams({ url, reason: d.reason, go: d.go || "", site: d.site ? "1" : "0", limit: d.limit || "" });
}

/**
 * A category's time ran out while its sites were open: their tabs go to the limit page (new pages are blocked as they
 * load). Runs on every new configuration from the agent.
 */
async function closeLimitedTabs() {
  if (!config.limits.some((l) => l.reached)) return;
  for (const tab of await browser.tabs.query({})) {
    const limit = tab.url && KC.limitFor(tab.url, config);
    if (limit) browser.tabs.update(tab.id, { url: blockUrl(tab.url, { limit: limit.id, reason: "Time limit reached for " + limit.name + " today." }) }).catch(() => {});
  }
}

// Full page loads and frames on every site (the website lists), and YouTube's or YouTube Music's while they are off.
browser.webRequest.onBeforeRequest.addListener(
  async (details) => {
    try {
      const d = await decide(details.url, details.type);
      if (d.block) {
        console.log("[ytguard] block", details.type, details.url, d.reason);
        if (details.type === "main_frame") countBlocked(details.url);
        // An AI chatbot: the page says why and then opens AI-Chat; in a frame it just doesn't load.
        if (d.ai) return details.type === "main_frame" ? { redirectUrl: aiChatUrl(details.url, d) } : { cancel: true };
        return { redirectUrl: blockUrl(details.url, d) };
      }
    } catch (e) {
      console.warn("[ytguard] decide failed", details.url, e);
      reportToAgent("error", "Checking a page against the website and YouTube rules failed: " + (e && e.message || e) + " (" + new URL(details.url).host + ")");
    }
    return {};
  },
  {
    urls: ["<all_urls>"],
    types: ["main_frame", "sub_frame"],
  },
  ["blocking"]
);

// YouTube's Restricted Mode: the YouTube-Restrict header on every request to YouTube's sites and APIs, the way Google
// documents it for networks (https://support.google.com/a/answer/6214622). YouTube then hides what its filters mark as
// mature, and comments, and its own Restricted Mode switch can't be turned off.
const RESTRICT_URLS = ["*://www.youtube.com/*", "*://m.youtube.com/*", "*://youtube.com/*", "*://youtubei.googleapis.com/*",
  "*://youtube.googleapis.com/*", "*://www.youtube-nocookie.com/*"];
browser.webRequest.onBeforeSendHeaders.addListener(
  async (details) => {
    await ready;   // the settings first: Firefox starting with a YouTube tab open must not slip one request through
    const level = config.restrictedMode === "strict" ? "Strict" : config.restrictedMode === "moderate" ? "Moderate" : null;
    if (!level) return {};
    const headers = (details.requestHeaders || []).filter((h) => h.name.toLowerCase() !== "youtube-restrict");
    headers.push({ name: "YouTube-Restrict", value: level });
    return { requestHeaders: headers };
  },
  { urls: RESTRICT_URLS },
  ["blocking", "requestHeaders"]
);

// YouTube is a single-page app: moving to a Short changes the URL with history.pushState, no page load.
browser.webNavigation.onHistoryStateUpdated.addListener(async (details) => {
  if (details.frameId !== 0) return;
  const d = await decide(details.url);
  if (d.block) {
    console.log("[ytguard] block (in-page navigation)", details.url, d.reason);
    browser.tabs.update(details.tabId, { url: blockUrl(details.url, d) });
  }
}, { url: [{ hostSuffix: "youtube.com" }] });

// ---------------------------------------------------------------- web activity (the PC's children only)

const TICK_SECONDS = 15;          // WebActivityRules.TickInterval
const SEND_MS = 60000;            // WebActivityRules.SendInterval
const IDLE_SECONDS = 300;         // the child counts as away after 5 minutes without input (screen time's rule)
const MAX_SITES = 500, MAX_SEARCHES = 200, MAX_VIDEOS = 200;   // kept while the agent can't be reached; the rest is dropped
let sites = new Map();            // host -> {host, pages, seconds, blocked, last} since the last send
let searches = [];                // {time, engine, query} since the last send
let videos = new Map();           // "kind:videoId" -> {videoId, kind, title, channel, artist, album, seconds, last} since the last send
const lastPage = new Map();       // tabId -> the address last counted as a page there
const lastSearch = new Map();     // tabId -> the last search counted there

function siteEntry(host) {
  let s = sites.get(host);
  if (!s) {
    if (sites.size >= MAX_SITES) return null;
    sites.set(host, s = { host, pages: 0, seconds: 0, blocked: 0, last: null });
  }
  s.last = new Date().toISOString();
  return s;
}

/** A page opened in a tab (a page load, or an in-page change to a new page): one page for its site, and maybe a search. */
function countPage(tabId, url, inPage) {
  if (!config.activity) return;
  const host = KC.activityHost(url);
  if (!host) return;
  const prev = lastPage.get(tabId);
  if (prev && KC.pageKey(prev, inPage) === KC.pageKey(url, inPage)) return;
  lastPage.set(tabId, url);
  const s = siteEntry(host);
  if (s) s.pages++;
  const found = KC.searchOf(url);
  if (found) {
    const k = found.engine + "|" + found.query;
    if (lastSearch.get(tabId) !== k && searches.length < MAX_SEARCHES) {
      lastSearch.set(tabId, k);
      searches.push({ time: new Date().toISOString(), engine: found.engine, query: found.query });
    }
  }
}

function countBlocked(url) {
  if (!config.activity) return;
  const host = KC.activityHost(url);
  const s = host && siteEntry(host);
  if (s) s.blocked++;
}

/** watch.js says a video (or song) played for some seconds: add them, and keep its latest title and names. */
function countVideo(msg) {
  if (!config.activity || !/^[\w-]{11}$/.test(msg.videoId || "")) return;
  const kind = msg.kind === "music" ? "music" : "video";
  const key = kind + ":" + msg.videoId;
  let v = videos.get(key);
  if (!v) {
    if (videos.size >= MAX_VIDEOS) return;
    videos.set(key, v = { videoId: msg.videoId, kind, seconds: 0 });
  }
  for (const [field, max] of [["title", 300], ["channel", 200], ["artist", 200], ["album", 200]])
    if (typeof msg[field] === "string" && msg[field].trim()) v[field] = msg[field].trim().slice(0, max);
  v.seconds += Math.max(0, Math.min(60, Math.round(Number(msg.seconds) || 0)));
  v.last = new Date().toISOString();
}

/** Every 15 s: the tab in front of a focused Firefox window gets the time, while the child is there (or it plays sound). */
async function tick() {
  if (!config.activity || !browser.windows.getLastFocused) return;
  const win = await browser.windows.getLastFocused({ populate: false });
  if (!win || !win.focused) return;
  const [tab] = await browser.tabs.query({ active: true, windowId: win.id });
  const host = tab && tab.url && KC.activityHost(tab.url);
  if (!host) return;
  const state = browser.idle ? await browser.idle.queryState(IDLE_SECONDS) : "active";
  if (state !== "active" && !tab.audible) return;
  const s = siteEntry(host);
  if (s) s.seconds += TICK_SECONDS;
}

/** Every minute: what was counted goes to the agent (kept here while it can't be reached). */
function sendActivity() {
  if (!config.activity) { sites.clear(); searches = []; videos.clear(); return; }
  if (!nativePort || (!sites.size && !searches.length && !videos.size)) return;
  try {
    nativePort.postMessage({ type: "activity", sites: [...sites.values()], searches, videos: [...videos.values()] });
    sites = new Map();
    searches = [];
    videos = new Map();
  } catch (_) { /* the agent went away: try again next minute */ }
}

function every(ms, f) {
  setTimeout(async () => {
    try { await f(); } catch (e) { console.warn("[ytguard] activity", e); }
    every(ms, f);
  }, ms);
}
every(TICK_SECONDS * 1000, tick);
every(SEND_MS, sendActivity);

if (browser.webNavigation.onCommitted)
  browser.webNavigation.onCommitted.addListener((d) => { if (d.frameId === 0) countPage(d.tabId, d.url, false); });
browser.webNavigation.onHistoryStateUpdated.addListener((d) => { if (d.frameId === 0) countPage(d.tabId, d.url, true); });
if (browser.tabs.onRemoved)
  browser.tabs.onRemoved.addListener((tabId) => { lastPage.delete(tabId); lastSearch.delete(tabId); });

// ---------------------------------------------------------------- asking a parent

/**
 * What the ask window shows: the video's title and channel (looked up; the window opens at once and fills them in),
 * this user's ask for it if there is one, and whether a parent at the PC can allow it with the unlock password.
 */
async function askInfo(videoId) {
  const v = await checkVideo(videoId);
  const o = v.owner || {};
  let channelId = o.id || "";
  if (!channelId && o.handle) channelId = (await resolver.channelOwner(o.handle)).id || "";
  return {
    title: v.title || "", channel: o.name || o.handle || o.id || "", channelId, channelHandle: o.handle || "",
    allowed: v.allowed, ask: asks.get(videoId) || null, connected: !!nativePort && agentConnected,
    passwordSet: !!(nativeConfig && nativeConfig.unlockPasswordSet), channelMode: config.channelMode,
  };
}

// The window opens at once and fills in the title and channel when they're known: looking them up can take several
// seconds, and a click that seems to do nothing gets clicked again (or given up on).
async function openApproval(videoId) {
  await browser.windows.create({
    url: browser.runtime.getURL("approve.html") + "?" + new URLSearchParams({ videoId }),
    type: "popup",
    width: 520,
    height: 720, // room for a two-line title, the note and the parent's section without scrolling
  });
}

/** The video as the agent gets it. */
function askOf(msg) {
  return {
    videoId: msg.videoId, title: msg.title || null, channelId: msg.channelId || null, channelHandle: msg.channelHandle || null,
    channelName: msg.channelName || null, scope: msg.scope === "channel" ? "channel" : "video",
  };
}

// ---------------------------------------------------------------- messages
browser.runtime.onMessage.addListener(async (msg) => {
  await ready;
  switch (msg && msg.type) {
    case "getConfig":
      return { config, source: configSource };
    case "check":
      return decide(msg.url);
    case "openAiChat":
      // The AI-Chat page: a sign-in address for this user from the KidsCtrl service ({ok, url} or {ok: false, message}).
      return askAgent({ type: "chatLink" });
    case "siteInfo":
      return siteInfo(msg.host);
    case "checkVideo":
      return checkVideo(msg.videoId);
    case "openApproval":
      await openApproval(msg.videoId);
      return { ok: true };
    case "askInfo":
      return askInfo(msg.videoId);
    case "askState":
      return asks.get(msg.videoId) || null;
    case "ask":
      // The child's ask: the agent queues it for the parents (also offline) and sends back the updated list.
      if (!/^[\w-]{11}$/.test(msg.videoId || "")) return { ok: false, message: "That isn't a YouTube video." };
      return askAgent({ type: "ask", ask: askOf(msg), note: (msg.note || "").slice(0, 500) || null });
    case "approveWithPassword":
      // A parent at the PC: the service checks the unlock password, allows it at once and tells the parent page.
      if (!/^[\w-]{11}$/.test(msg.videoId || "")) return { ok: false, message: "That isn't a YouTube video." };
      return askAgent({ type: "approve", ask: askOf(msg), scope: msg.scope === "channel" ? "channel" : "video", password: msg.password || "" });
    case "watched":
      countVideo(msg);
      return { ok: true };
    case "limitInfo": {
      // The limit page: where the category stands, the child's ask for more time, and whether a parent can add time here.
      const l = config.limits.find((x) => x.id === msg.id);
      return l ? Object.assign({}, l, { connected: !!nativePort, passwordSet: !!(nativeConfig && nativeConfig.unlockPasswordSet) }) : null;
    }
    case "askTime":
      return askAgent({ type: "askTime", category: String(msg.id || "") });
    case "addTime":
      // A parent at the PC: the service checks the unlock password and adds the time for today.
      return askAgent({ type: "addTime", category: String(msg.id || ""), minutes: Number(msg.minutes) || 0, password: msg.password || "" });
    case "reload":
      await reload();
      return { ok: true, source: configSource };
  }
});
