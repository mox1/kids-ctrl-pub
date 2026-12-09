/* Looks up who owns a video/channel. Pure except for the injected fetch, so Node tests can use it too. */
"use strict";

function createResolver(KC, fetchFn, { timeoutMs = 8000 } = {}) {
  const videoCache = new Map();    // videoId -> Promise<{id?, handle?}>
  const channelCache = new Map();  // "@handle" | "UC..." | "/c/x" -> Promise<{id?, handle?}>
  const TTL_MS = 6 * 60 * 60 * 1000;

  /**
   * A lookup that fails or takes longer than timeoutMs answers {} (owner unknown: an allowlist then keeps the video
   * paused behind the "ask your parents" image) and isn't remembered, so the next play tries again. Without the
   * time limit, one stalled request to YouTube left the video paused with no image for as long as it hung.
   */
  function cached(map, key, loader) {
    const hit = map.get(key);
    if (hit && Date.now() - hit.t < TTL_MS) return hit.p;
    let timer;
    const timeout = new Promise((_, reject) => { timer = setTimeout(() => reject(new Error("timed out")), timeoutMs); });
    const entry = { t: Date.now(), p: null };
    entry.p = Promise.race([loader(), timeout])
      .catch(() => { if (map.get(key) === entry) map.delete(key); return {}; })
      .finally(() => clearTimeout(timer));
    map.set(key, entry);
    return entry.p;
  }

  async function getText(url) {
    const r = await fetchFn(url, { credentials: "include" });
    if (!r.ok) throw new Error("HTTP " + r.status);
    return r.text();
  }

  /** Cheap lookup: oEmbed gives the @handle in a ~1 KB response. */
  function videoOwnerQuick(videoId) {
    return cached(videoCache, "q:" + videoId, async () => {
      const r = await fetchFn("https://www.youtube.com/oembed?format=json&url=" +
        encodeURIComponent("https://www.youtube.com/watch?v=" + videoId), { credentials: "omit" });
      if (!r.ok) return {};
      return KC.parseOembed(await r.json());
    });
  }

  /** Full lookup: the watch page includes the channel ID and handle. */
  function videoOwnerFull(videoId) {
    return cached(videoCache, "f:" + videoId, async () =>
      KC.parseVideoHtml(await getText("https://www.youtube.com/watch?v=" + videoId)));
  }

  function channelOwner(key) {
    // key: "@handle", "UC...", or a legacy path like "/c/name"
    return cached(channelCache, key.toLowerCase(), async () => {
      const path = key.startsWith("UC") ? "/channel/" + key : key.startsWith("@") ? "/" + key : key;
      const info = KC.parseChannelHtml(await getText("https://www.youtube.com" + path));
      if (key.startsWith("UC") && !info.id) info.id = key;
      if (key.startsWith("@") && !info.handle) info.handle = key.toLowerCase();
      return info;
    });
  }

  /**
   * Build the channel set from config and resolve every ID <-> handle once, so a cheap handle-only
   * lookup (oEmbed) can be matched against channels that were configured by ID.
   */
  async function buildChannelSet(channels) {
    const set = { ids: new Set(), handles: new Set(), unresolvedIds: new Set() };
    const entries = channels.map(KC.parseChannelEntry).filter(Boolean);
    for (const e of entries) {
      if (e.id) set.ids.add(e.id);
      if (e.handle) set.handles.add(e.handle);
    }
    await Promise.all(entries.map(async (e) => {
      const info = await channelOwner(e.id || e.handle);
      if (info.id) set.ids.add(info.id);
      if (info.handle) set.handles.add(info.handle);
      if (e.id && !info.handle) set.unresolvedIds.add(e.id);
    }));
    return set;
  }

  /** Owner of a video, escalating to the full page only when the cheap answer can't decide. */
  async function videoOwner(videoId, set) {
    const quick = await videoOwnerQuick(videoId);
    if (quick.handle && KC.ownerMatches(quick, set)) return quick;
    if (quick.handle && set.unresolvedIds.size === 0) return quick;
    const full = await videoOwnerFull(videoId);
    return { id: full.id, handle: full.handle || quick.handle, name: quick.name, title: quick.title };
  }

  return { videoOwnerQuick, videoOwner, channelOwner, buildChannelSet };
}

if (typeof module !== "undefined") module.exports = createResolver;
