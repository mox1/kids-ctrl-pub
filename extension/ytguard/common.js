/* Shared, side-effect-free logic. Loaded by the background page, and by Node for tests. */
"use strict";

const KC = (() => {
  const DEFAULT_CONFIG = Object.freeze({
    enableYouTube: true,       // www/m.youtube.com, youtu.be links and YouTube players in other sites (false: blocked)
    enableYouTubeMusic: true,  // music.youtube.com (false: blocked)
    allowYouTubeMusicVideos: true,   // false: YouTube Music plays the sound and hides the picture (music.js)
    channelMode: "off",        // off | allowlist | blocklist  (decided when a video starts playing)
    channels: [],              // "UC..." channel IDs and/or "@handle"s
    allowedVideos: [],         // single video IDs that may always play, e.g. approved by a parent
    blockShorts: false,
    restrictedMode: "off",     // off | moderate | strict: YouTube's Restricted Mode, by the YouTube-Restrict header
    blockedSites: [],          // websites blocked in this browser ("example.com" covers its subdomains; "*" is every site)
    allowedSites: [],          // exceptions that win over blockedSites, as in the browsers' own policies
    categoryCheck: false,      // the PC has a category filter: sites the lists don't decide are checked with the agent
    activity: false,           // this user is one of the PC's children: count the sites and searches for the parents
    limits: [],                // the child's time-limit categories with websites: {id, name, sites, reached, ask, askMessage}
    aiRedirect: null,          // AI chatbots go to AI-Chat: {sites: [{name, host, path, query}], category} (null: off)
  });

  const MAIN_HOSTS = new Set(["www.youtube.com", "youtube.com", "m.youtube.com"]);
  const EMBED_HOSTS = new Set(["www.youtube-nocookie.com", "youtube-nocookie.com"]);
  const MUSIC_HOST = "music.youtube.com";

  function normalizeConfig(raw) {
    const c = Object.assign({}, DEFAULT_CONFIG, raw || {});
    // An agent older than 0.17 sends "blockMainSite" (block YouTube, keep YouTube Music) instead of the switches.
    if (raw && typeof raw.enableYouTube !== "boolean" && raw.blockMainSite === true) c.enableYouTube = false;
    delete c.blockMainSite;
    for (const k of ["enableYouTube", "enableYouTubeMusic", "allowYouTubeMusicVideos"]) c[k] = c[k] !== false;
    if (!["off", "allowlist", "blocklist"].includes(c.channelMode)) c.channelMode = "off";
    if (!["off", "moderate", "strict"].includes(c.restrictedMode)) c.restrictedMode = "off";
    c.channels = Array.isArray(c.channels) ? c.channels : [];
    c.allowedVideos = Array.isArray(c.allowedVideos) ? c.allowedVideos.filter((v) => /^[\w-]{11}$/.test(v)) : [];
    c.blockedSites = sites(c.blockedSites);
    c.allowedSites = sites(c.allowedSites);
    c.categoryCheck = c.categoryCheck === true;
    c.activity = c.activity === true;
    c.limits = Array.isArray(c.limits) ? c.limits.filter((l) => l && l.id).map((l) => ({
      id: String(l.id), name: String(l.name || ""), sites: sites(l.sites), reached: l.reached === true,
      ask: typeof l.ask === "string" ? l.ask : null, askMessage: typeof l.askMessage === "string" ? l.askMessage : null,
    })) : [];
    const ai = c.aiRedirect;
    c.aiRedirect = ai && typeof ai === "object" ? {
      sites: (Array.isArray(ai.sites) ? ai.sites : []).filter((s) => s && typeof s.host === "string" && s.host).map((s) => ({
        name: String(s.name || s.host), host: s.host.toLowerCase(), path: typeof s.path === "string" ? s.path : null,
        query: typeof s.query === "string" && s.query.includes("=") ? s.query : null,
      })),
      category: ai.category === true,
    } : null;
    return c;
  }

  /**
   * The AI chatbot an address belongs to (one of aiRedirect.sites), or null. A site's host covers its subdomains, and
   * "google.*" Google's every country domain; a path must start the address's path, a query value ("udm=50") must be in it.
   */
  function aiSiteFor(url, c) {
    if (!c.aiRedirect || !c.aiRedirect.sites.length) return null;
    let u;
    try { u = new URL(url); } catch (_) { return null; }
    if (u.protocol !== "http:" && u.protocol !== "https:") return null;
    const host = u.hostname.toLowerCase().replace(/\.$/, "");
    const hostMatches = (h) => {
      if (!h.endsWith(".*")) return host === h || host.endsWith("." + h);
      const base = h.slice(0, -2).replace(/[.]/g, "\\.");
      return new RegExp("(^|\\.)" + base + "\\.[a-z]{2,3}(\\.[a-z]{2})?$").test(host);
    };
    return c.aiRedirect.sites.find((s) => {
      if (!hostMatches(s.host)) return false;
      if (s.path && !(u.pathname === s.path || u.pathname.startsWith(s.path.endsWith("/") ? s.path : s.path + "/"))) return false;
      if (s.query) { const [k, v] = s.query.split("="); if (u.searchParams.get(k) !== v) return false; }
      return true;
    }) || null;
  }

  /** Whether a time-limit category's site covers a host (both without "www."): the site itself or a subdomain. */
  function coversHost(site, host) {
    return !!host && (host === site || host.endsWith("." + site));
  }

  /**
   * The used-up time-limit category that blocks this address, or null. A site counts in the categories with its most
   * specific entry: music.youtube.com in "Music" overrides youtube.com in "Videos". Same rule as LimitRules.CategoriesOfHost.
   */
  function limitFor(url, c) {
    const host = activityHost(url);
    if (!host) return null;
    let best = -1, owners = [];
    for (const l of c.limits || []) {
      const length = Math.max(-1, ...l.sites.filter((s) => coversHost(s, host)).map((s) => s.length));
      if (length < 0 || length < best) continue;
      if (length > best) { best = length; owners = []; }
      owners.push(l);
    }
    return owners.find((l) => l.reached) || null;
  }

  function sites(list) {
    return Array.isArray(list) ? list.map((s) => String(s).trim().toLowerCase().replace(/^\*\./, "")).filter(Boolean) : [];
  }

  /**
   * The parent's website lists for one address: "block" (a blocked site), "all" (blocked only because every site is:
   * "Block all websites, except the ones I allow", where an allowed category can still let it through), "allow" (an
   * exception, or an allowed site) or null (not listed). Only web pages count (http/https), and an exception wins over
   * a block, as in Firefox's and Chromium's own website policies.
   */
  function listVerdict(url, c) {
    let host;
    try {
      const u = new URL(url);
      if (u.protocol !== "http:" && u.protocol !== "https:") return null;
      host = u.hostname.toLowerCase().replace(/\.$/, "");
    } catch (_) { return null; }
    const hit = (d) => host === d || host.endsWith("." + d);
    if ((c.allowedSites || []).some(hit)) return "allow";
    const blocked = c.blockedSites || [];
    if (blocked.some(hit)) return "block";
    if (blocked.includes("*")) return "all";
    return null;
  }

  /** The lists alone: "block" (a blocked site, or every site), "allow" (an exception) or null. */
  function siteVerdict(url, c) {
    const v = listVerdict(url, c);
    return v === "all" ? "block" : v;
  }

  /** A web page's site as the web activity keeps it: its host, lower case, without "www." (null for other pages). */
  function activityHost(url) {
    try {
      const u = new URL(url);
      if (u.protocol !== "http:" && u.protocol !== "https:") return null;
      const h = u.hostname.toLowerCase().replace(/\.$/, "");
      return h.startsWith("www.") && h.indexOf(".", 4) > 0 ? h.slice(4) : h || null;
    } catch (_) { return null; }
  }

  /**
   * A search on one of the major search engines, or YouTube's search: { engine, query } from its address, or null.
   * Only the words searched for are kept (at most 300 characters).
   */
  function searchOf(url) {
    let u;
    try { u = new URL(url); } catch (_) { return null; }
    if (u.protocol !== "http:" && u.protocol !== "https:") return null;
    const host = u.hostname.toLowerCase().replace(/^www\./, "");
    const p = u.pathname.replace(/\/$/, "") || "/";
    const q = (k) => u.searchParams.get(k);
    let engine = null, query = null;
    if (/^google\.[a-z]{2,3}(\.[a-z]{2})?$/.test(host) && p === "/search") { engine = "google"; query = q("q"); }
    else if (host === "bing.com" && /^\/((images|videos|news|shop)\/)?search$/.test(p)) { engine = "bing"; query = q("q"); }
    else if (/^((html|lite)\.)?duckduckgo\.com$/.test(host) && ["/", "/html", "/lite"].includes(p)) { engine = "duckduckgo"; query = q("q"); }
    else if (/^([a-z]{2}\.)?search\.yahoo\.com$/.test(host) && p.startsWith("/search")) { engine = "yahoo"; query = q("p"); }
    else if (host === "ecosia.org" && p === "/search") { engine = "ecosia"; query = q("q"); }
    else if (host === "search.brave.com" && /^\/(search|images|videos|news)$/.test(p)) { engine = "brave"; query = q("q"); }
    else if (host === "startpage.com" && ["/do/search", "/sp/search", "/search"].includes(p)) { engine = "startpage"; query = q("query") || q("q"); }
    else if (/^yandex\.[a-z]{2,3}$/.test(host) && /^\/(search|images\/search)$/.test(p)) { engine = "yandex"; query = q("text"); }
    else if ((host === "youtube.com" || host === "m.youtube.com") && p === "/results") { engine = "youtube"; query = q("search_query") || q("q"); }
    query = (query || "").replace(/\s+/g, " ").trim();
    if (!engine || !query) return null;
    return { engine, query: query.slice(0, 300) };
  }

  /**
   * What makes an in-page address change (history.pushState) a new page for the web activity: a new path, or a new
   * video or search. Sites that rewrite their address all the time (maps, feeds) don't count a page for each change.
   */
  function pageKey(url, inPage) {
    try {
      const u = new URL(url);
      if (!inPage) return u.origin + u.pathname + u.search;
      const extra = ["v", "q", "p", "text", "query", "search_query"].map((k) => u.searchParams.get(k) || "").join("|");
      return u.origin + u.pathname + "?" + extra;
    } catch (_) { return url; }
  }

  /** Turn "UC...", "@Handle", or a channel URL into {id} or {handle}. Handles are case-insensitive. */
  function parseChannelEntry(entry) {
    if (typeof entry !== "string") return null;
    let s = entry.trim();
    if (!s) return null;
    try {
      if (/^https?:\/\//i.test(s)) {
        const p = new URL(s).pathname;
        const m = p.match(/^\/(@[^/]+)/) || p.match(/^\/channel\/(UC[\w-]{22})/);
        if (!m) return null;
        s = decodeURIComponent(m[1]);
      }
    } catch (_) { return null; }
    if (/^UC[\w-]{22}$/.test(s)) return { id: s };
    if (s.startsWith("@")) return { handle: s.toLowerCase() };
    return { handle: "@" + s.toLowerCase() };
  }

  /** Classify a URL: what does it point at on YouTube? */
  function classifyUrl(url) {
    let u;
    try { u = new URL(url); } catch (_) { return { kind: "other" }; }
    const host = u.hostname.toLowerCase();
    const path = u.pathname;
    if (host === MUSIC_HOST) return { kind: "music", host };
    if (host === "youtu.be") {
      const id = path.slice(1).split("/")[0];
      return /^[\w-]{11}$/.test(id) ? { kind: "video", host, videoId: id, main: true } : { kind: "other", host };
    }
    const main = MAIN_HOSTS.has(host);
    const embed = EMBED_HOSTS.has(host);
    if (!main && !embed) return { kind: "other", host };

    let m;
    if (path === "/watch") {
      const v = u.searchParams.get("v");
      if (v && /^[\w-]{11}$/.test(v)) return { kind: "video", host, videoId: v, main };
    }
    if ((m = path.match(/^\/(shorts|live|embed|v)\/([\w-]{11})/))) {
      return { kind: "video", host, videoId: m[2], main, shorts: m[1] === "shorts", embed: m[1] === "embed" || embed };
    }
    if ((m = path.match(/^\/(@[^/]+)/))) return { kind: "channel", host, handle: safeDecode(m[1]).toLowerCase(), main };
    if ((m = path.match(/^\/channel\/(UC[\w-]{22})/))) return { kind: "channel", host, id: m[1], main };
    if ((m = path.match(/^\/(c|user)\/([^/]+)/))) return { kind: "channel", host, legacy: path.split("/").slice(0, 3).join("/"), main };
    return { kind: "page", host, main, path };
  }

  function safeDecode(s) { try { return decodeURIComponent(s); } catch (_) { return s; } }

  /**
   * YouTube's hand-over after signing in or out on YouTube Music: Google's sign-in page continues to
   * www.youtube.com/signin?action_handle_signin=true&next=https://music.youtube.com/, which sets the cookies and goes on
   * to "next". It shows nothing of YouTube itself, so it opens while YouTube is off and YouTube Music on.
   */
  function musicSignIn(url) {
    try {
      const u = new URL(url);
      if (!MAIN_HOSTS.has(u.hostname.toLowerCase()) || !["/signin", "/logout"].includes(u.pathname)) return false;
      const next = u.searchParams.get("next") || u.searchParams.get("continue");
      return !!next && new URL(next).hostname.toLowerCase() === MUSIC_HOST;
    } catch (_) { return false; }
  }

  /** From a watch/shorts page's HTML: the owning channel's ID and handle. */
  function parseVideoHtml(html) {
    const out = {};
    const vd = html.indexOf('"videoDetails":{');
    if (vd >= 0) {
      const m = html.slice(vd, vd + 200000).match(/"channelId":"(UC[\w-]{22})"/);
      if (m) out.id = m[1];
    }
    if (!out.id) {
      const m = html.match(/"externalChannelId":"(UC[\w-]{22})"/);
      if (m) out.id = m[1];
    }
    const h = html.match(/"ownerProfileUrl":"https?:\/\/www\.youtube\.com\/(@[^"\/?]+)"/);
    if (h) out.handle = safeDecode(h[1]).toLowerCase();
    return out;
  }

  /** From a channel page's HTML: canonical channel ID and handle. */
  function parseChannelHtml(html) {
    const out = {};
    let m = html.match(/<link rel="canonical" href="https:\/\/www\.youtube\.com\/channel\/(UC[\w-]{22})"/);
    if (!m) m = html.match(/"externalId":"(UC[\w-]{22})"/);
    if (m) out.id = m[1];
    const h = html.match(/"vanityChannelUrl":"https?:\/\/www\.youtube\.com\/(@[^"\/?]+)"/);
    if (h) out.handle = safeDecode(h[1]).toLowerCase();
    return out;
  }

  /** From an oEmbed JSON response: the handle (oEmbed does not include the channel ID). */
  function parseOembed(json) {
    const out = {};
    const m = json && typeof json.author_url === "string" && json.author_url.match(/youtube\.com\/(@[^\/?]+)/);
    if (m) out.handle = safeDecode(m[1]).toLowerCase();
    if (json && json.author_name) out.name = json.author_name;
    if (json && json.title) out.title = json.title;
    return out;
  }

  /** Does an owner {id?, handle?} match the configured channel set {ids:Set, handles:Set}? */
  function ownerMatches(owner, set) {
    if (!owner) return false;
    if (owner.id && set.ids.has(owner.id)) return true;
    if (owner.handle && set.handles.has(owner.handle.toLowerCase())) return true;
    return false;
  }

  /** Final allow/block for an owner given the mode. matched may be true/false/null(unknown). */
  function verdictForOwner(mode, matched) {
    if (mode === "allowlist") return matched === true ? "allow" : "block";
    if (mode === "blocklist") return matched === true ? "block" : "allow";
    return "allow";
  }

  return {
    DEFAULT_CONFIG, MAIN_HOSTS, EMBED_HOSTS, MUSIC_HOST,
    normalizeConfig, siteVerdict, listVerdict, aiSiteFor, activityHost, coversHost, limitFor, searchOf, pageKey, parseChannelEntry, classifyUrl, musicSignIn, parseVideoHtml, parseChannelHtml, parseOembed,
    ownerMatches, verdictForOwner,
  };
})();

if (typeof module !== "undefined") module.exports = KC;
