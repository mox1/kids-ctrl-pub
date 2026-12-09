/* KidsCtrl YouTube Guard - content script for YouTube pages AND YouTube player frames embedded in any site.
 *
 * Browsing is free. When any player starts a video (watch page, channel trailer, hover preview, miniplayer,
 * or an embed such as Google's search-result video popup), the video is held paused until the background
 * page says whether its channel may play. A blocked video stays paused, covered by an "ask your parents" image.
 * Embeds are checked here rather than on page load because a player can receive its video later via the
 * YouTube player API, with no video ID in the frame's address.
 */
"use strict";

(() => {
  const OVERLAY = "kidsctrl-ask-overlay";
  // A check that takes longer than this shows "Checking…" on the player, so a slow answer never looks like a frozen video.
  const CHECKING_DELAY_MS = 1500;
  // In an embed frame (e.g. inside Google's video popup) the whole frame is the player. Its controls, title bar
  // and spinner are layered above the video, so the image must cover the entire frame to be on top and clickable.
  const IN_EMBED = /^\/embed(\/|$)/.test(location.pathname);
  const decisions = new Map();        // videoId -> Promise<{allowed, reason, ...}>
  const settled = new Map();          // videoId -> decision, readable synchronously (no pause/resume loops)
  const pausedByUs = new WeakSet();   // videos we paused and may resume
  let cfg = null;

  // Register immediately (document_start) so autoplay can't start before the settings arrive.
  const configReady = browser.runtime.sendMessage({ type: "getConfig" })
    .then((state) => { setConfig(state.config); })
    .catch(() => { setConfig({ channelMode: "off" }); });

  // "Block Shorts" hides them everywhere on the page (shorts.css, declared in the manifest), not just refuses them when
  // opened. The stylesheet only applies while the page carries this mark, so the setting can change without a reload.
  function setConfig(c) {
    cfg = c;
    const root = document.documentElement;
    if (cfg && cfg.blockShorts) root.setAttribute("data-kidsctrl-shorts", "hide");
    else root.removeAttribute("data-kidsctrl-shorts");
  }

  document.addEventListener("play", onPlay, true);     // media events don't bubble, but capture sees them
  document.addEventListener("playing", onPlay, true);
  setInterval(sweep, 1000);                            // safety net for anything the events missed

  browser.runtime.onMessage.addListener((msg) => {
    if (msg && msg.type === "approvalsChanged") onApprovalsChanged();
    if (msg && msg.type === "asksChanged") for (const ov of document.querySelectorAll("." + OVERLAY)) caption(ov);
  });

  function onPlay(e) {
    if (e.target instanceof HTMLVideoElement) gate(e.target);
  }

  function sweep() {
    for (const v of document.querySelectorAll("video")) if (!v.paused) gate(v);
    // A player that moved on to another video must not keep an old overlay.
    for (const ov of document.querySelectorAll("." + OVERLAY)) {
      const id = videoIdOf(ov.kcPlayer || ov.parentElement);
      if (id && id !== ov.dataset.videoId) ov.remove();
    }
  }

  function playerOf(video) {
    return video.closest(".html5-video-player") || video.parentElement;
  }

  /** Which video is this player showing? YouTube's player exposes getVideoData() to the page. */
  function videoIdOf(player) {
    if (!player) return null;
    try {
      const page = player.wrappedJSObject;   // Firefox: reach the page's own player object
      const data = page && typeof page.getVideoData === "function" ? page.getVideoData() : null;
      if (data && /^[\w-]{11}$/.test(String(data.video_id))) return String(data.video_id);
    } catch (_) { /* fall back to the URL */ }
    if (player.id === "movie_player" || player.id === "shorts-player") {
      const m = location.search.match(/[?&]v=([\w-]{11})/) || location.pathname.match(/^\/(?:shorts|live|embed)\/([\w-]{11})/);
      if (m) return m[1];
    }
    return null;
  }

  /** The page's own YouTube player object, if reachable (Firefox: wrappedJSObject). */
  function playerApi(player) {
    try { return player && player.wrappedJSObject ? player.wrappedJSObject : null; } catch (_) { return null; }
  }

  /** Pause through the player's own API so its UI shows "paused" (no endless spinner), then the element itself. */
  function hold(video) {
    if (video.paused) return;
    pausedByUs.add(video);
    const api = playerApi(playerOf(video));
    try { if (api && typeof api.pauseVideo === "function") api.pauseVideo(); } catch (_) {}
    if (!video.paused) video.pause();
  }

  function decisionFor(videoId) {
    if (!decisions.has(videoId)) {
      decisions.set(videoId, browser.runtime.sendMessage({ type: "checkVideo", videoId })
        .catch(() => ({ allowed: cfg && cfg.channelMode !== "allowlist", reason: "check failed" }))
        .then((d) => { settled.set(videoId, d); return d; }));
    }
    return decisions.get(videoId);
  }

  async function gate(video) {
    if (!cfg) { hold(video); await configReady; }
    if (cfg.channelMode === "off") { resume(video); return; }

    const player = playerOf(video);
    const videoId = videoIdOf(player);
    if (!videoId) {
      // Can't tell which video this is. An allowlist fails closed.
      if (cfg.channelMode === "allowlist") { hold(video); showOverlay(player, null); }
      return;
    }

    const known = settled.get(videoId);
    if (known) {
      // Already decided: act without pausing first, so resuming an allowed video can't start a loop.
      if (known.allowed) { removeOverlay(player); resume(video); }
      else { hold(video); showOverlay(player, videoId); }
      return;
    }

    hold(video);                                        // hold while checking
    const slow = setTimeout(() => {
      if (!settled.has(videoId) && videoIdOf(player) === videoId) showOverlay(player, videoId, true);
    }, CHECKING_DELAY_MS);
    const d = await decisionFor(videoId);
    clearTimeout(slow);
    if (videoIdOf(player) !== videoId) return;          // the player moved on; its own play event decides
    if (d.allowed) {
      removeOverlay(player);
      resume(video);
    } else {
      hold(video);
      showOverlay(player, videoId);
    }
  }

  function resume(video) {
    if (!pausedByUs.has(video)) return;
    pausedByUs.delete(video);
    const api = playerApi(playerOf(video));
    try { if (api && typeof api.playVideo === "function") { api.playVideo(); return; } } catch (_) {}
    video.play().catch(() => {});
  }

  /** Where the image goes: the whole frame for embeds, the player itself on YouTube pages. */
  function overlayHost(player) {
    return IN_EMBED ? document.documentElement : player;
  }

  /** A hover preview: the small player YouTube lays over a thumbnail on its home page and in search results. */
  function isPreview(player) {
    if (IN_EMBED || !player) return false;
    return player.id === "inline-preview-player" || !!(player.closest && player.closest("ytd-video-preview"));
  }

  /** Covers the player: the "ask your parents" image, or (checking = true) a "Checking…" note while the answer is slow. */
  function showOverlay(player, videoId, checking = false) {
    // A held hover preview is left as the thumbnail it is. YouTube keeps that player invisible until it plays, so the
    // image would be an unseen layer over the thumbnail that takes the click meant to open the video's page (where the
    // image is shown, and the child can ask).
    if (isPreview(player)) return;
    const host = overlayHost(player);
    if (!host) return;
    let ov = host.querySelector(":scope > ." + OVERLAY);
    if (!ov) {
      ov = document.createElement("div");
      ov.className = OVERLAY;
      ov.setAttribute("role", "button");
      ov.style.cssText = (IN_EMBED ? "position:fixed;" : "position:absolute;") +
        "inset:0;z-index:2147483647;display:flex;flex-direction:column;align-items:center;" +
        "justify-content:center;gap:8px;background:#10131a;cursor:pointer;";
      // Keep clicks and keys away from the player underneath.
      for (const t of ["mousedown", "mouseup", "pointerdown", "pointerup", "dblclick", "contextmenu"])
        ov.addEventListener(t, (e) => { e.stopPropagation(); e.preventDefault(); }, true);
      ov.addEventListener("click", (e) => {
        e.stopPropagation();
        e.preventDefault();
        const id = ov.dataset.videoId;
        if (id && ov.dataset.state === "ask") browser.runtime.sendMessage({ type: "openApproval", videoId: id });
      }, true);
      host.appendChild(ov);
    } else if (host.lastElementChild !== ov) {
      host.appendChild(ov);                            // keep it the last child, above anything added later
    }
    const state = checking ? "checking" : "ask";
    const fresh = ov.dataset.state !== state || ov.dataset.videoId !== (videoId || "");
    if (ov.dataset.state !== state) {
      for (const c of [...ov.children]) c.remove();
      ov.appendChild(checking ? checkingNote() : askImage());
      ov.title = checking ? "Checking this channel…" : "Click to ask your parents to allow this channel";
      ov.style.cursor = checking ? "progress" : "pointer";
      ov.dataset.state = state;
    }
    ov.kcPlayer = player;
    ov.dataset.videoId = videoId || "";
    if (!checking && fresh) caption(ov);
  }

  /** Under the image: where this video's ask stands, once the child asked (waiting, or the parents' no). */
  function caption(ov) {
    const id = ov.dataset.videoId;
    if (ov.dataset.state !== "ask" || !id) return;
    browser.runtime.sendMessage({ type: "askState", videoId: id }).then((ask) => {
      let line = ov.querySelector(":scope > .kidsctrl-ask-state");
      const text = !ask ? ""
        : ask.state === "denied" ? "Your parents said no" + (ask.message ? ": “" + ask.message + "”" : ".")
        : ask.state === "failed" ? "Error, couldn't send the request. Click to try again."
        : ask.state === "approved" ? "Allowed. Starting…"
        : "Waiting for your parents…";
      if (!text) { if (line) line.remove(); return; }
      if (!line) {
        line = document.createElement("div");
        line.className = "kidsctrl-ask-state";
        line.style.cssText = "color:#e6e9f0;font:500 16px system-ui,sans-serif;text-align:center;max-width:90%;pointer-events:none;";
        ov.appendChild(line);
      }
      line.textContent = text;
    }).catch(() => {});
  }

  function askImage() {
    const img = document.createElement("img");
    img.src = browser.runtime.getURL("ask-parent.svg");
    img.alt = "Click to ask your parents to allow this channel";
    img.style.cssText = "max-width:92%;max-height:80%;pointer-events:none;";
    return img;
  }

  function checkingNote() {
    const note = document.createElement("div");
    note.textContent = "Checking this video…";
    note.style.cssText = "color:#cfd6e4;font:500 20px system-ui,sans-serif;pointer-events:none;";
    return note;
  }

  function removeOverlay(player) {
    const host = overlayHost(player);
    const ov = host && host.querySelector(":scope > ." + OVERLAY);
    if (ov) ov.remove();
  }

  /** After an approval: forget cached decisions and re-check every blocked player; approved ones start playing. */
  function onApprovalsChanged() {
    decisions.clear();
    settled.clear();
    browser.runtime.sendMessage({ type: "getConfig" }).then((state) => { setConfig(state.config); }).catch(() => {});
    for (const ov of document.querySelectorAll("." + OVERLAY)) {
      const player = ov.kcPlayer || ov.parentElement;
      const video = player && player.querySelector("video");
      if (video) { pausedByUs.add(video); gate(video); }
    }
  }
})();
