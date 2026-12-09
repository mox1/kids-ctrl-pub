/* KidsCtrl YouTube Guard - what plays on YouTube and YouTube Music (and in YouTube players embedded in other sites).
 *
 * Every few seconds, the video that is playing here (not paused, not an ad, not a muted hover preview) is reported to
 * the background page with its title and channel, or on YouTube Music the song, artist and album (from the media
 * session YouTube Music fills in). The background page counts it only in a child's Firefox and sends it on to the
 * KidsCtrl agent with the rest of the web activity.
 */
"use strict";

(() => {
  const TICK_MS = 5000;
  /** A tick that comes late (a background tab's timers are slowed) counts at most this much. */
  const MAX_TICK_MS = 60000;
  const MUSIC = location.hostname === "music.youtube.com";
  let lastTick = Date.now();

  /** The player around a video: YouTube's own, or the video's parent. */
  function playerOf(video) {
    return video.closest(".html5-video-player") || video.parentElement;
  }

  /** A preview YouTube plays (muted) over a thumbnail while the pointer is on it: not watched. */
  function isPreview(player) {
    return !!player && (player.id === "inline-preview-player" || !!(player.closest && player.closest("ytd-video-preview")));
  }

  /** The page's own player object (Firefox: wrappedJSObject), for its getVideoData(). */
  function videoData(player) {
    try {
      const api = player && player.wrappedJSObject;
      const d = api && typeof api.getVideoData === "function" ? api.getVideoData() : null;
      return d ? { id: String(d.video_id || ""), title: d.title ? String(d.title) : "", author: d.author ? String(d.author) : "" } : null;
    } catch (_) { return null; }
  }

  /** The video playing in this page or frame, or null. */
  function playing() {
    for (const v of document.querySelectorAll("video")) {
      if (v.paused || v.ended || v.readyState < 3) continue;
      const player = playerOf(v);
      if (isPreview(player)) continue;
      if (player && player.classList && player.classList.contains("ad-showing")) continue;   // an ad, not the video
      return { video: v, player };
    }
    return null;
  }

  /** What is playing: { videoId, kind, title, channel, artist, album }, or null when it can't be told which video it is. */
  function describe(p) {
    const data = videoData(p.player);
    let id = data && /^[\w-]{11}$/.test(data.id) ? data.id : null;
    if (!id) {
      const m = location.search.match(/[?&]v=([\w-]{11})/) || location.pathname.match(/^\/(?:shorts|live|embed)\/([\w-]{11})/);
      id = m ? m[1] : null;
    }
    if (!id) return null;
    let meta = null;
    try { meta = navigator.mediaSession && navigator.mediaSession.metadata; } catch (_) { meta = null; }
    if (MUSIC) {
      return {
        videoId: id, kind: "music",
        title: (meta && meta.title) || (data && data.title) || "",
        artist: (meta && meta.artist) || (data && data.author) || "",
        album: (meta && meta.album) || "",
      };
    }
    return {
      videoId: id, kind: "video",
      title: (data && data.title) || (meta && meta.title) || document.title.replace(/ - YouTube$/, ""),
      channel: (data && data.author) || (meta && meta.artist) || "",
    };
  }

  function tick() {
    const now = Date.now();
    const elapsed = Math.min(now - lastTick, MAX_TICK_MS);
    lastTick = now;
    const p = playing();
    const what = p && describe(p);
    if (!what || elapsed <= 0) return;
    browser.runtime.sendMessage(Object.assign({ type: "watched", seconds: Math.round(elapsed / 1000) }, what)).catch(() => {});
  }

  setInterval(tick, TICK_MS);
})();
