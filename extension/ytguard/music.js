/* KidsCtrl YouTube Guard - YouTube Music as sound only, while the parents have videos there turned off.
 *
 * Everything still plays; only the picture is gone. music.css (declared in the manifest) hides every video element on
 * the page while it carries data-kidsctrl-music-videos="off", and says so where the picture would be: on the player
 * page (Song or Video), in fullscreen and in the mini player. A hidden video gets neither Firefox's picture-in-picture
 * toggle nor its address-bar button, and can't be right-clicked. Firefox's picture-in-picture shortcut (Ctrl+Shift+])
 * is cancelled while the page has the keyboard. Pressed while Firefox's toolbar has it, the shortcut still opens the
 * video in a picture-in-picture window, which the page can't see directly; but Firefox gives the page a user
 * activation when it does that, and one that outlasts the person's own last click or key press here gives it away.
 * The video is then taken out of the page for a moment (Firefox closes picture-in-picture for a video that left its
 * page) and plays on.
 */
"use strict";

(() => {
  const MARK = "data-kidsctrl-music-videos";
  /** How long a click or key press counts as a user activation in Firefox (dom.user_activation.transient.timeout). */
  const ACTIVATION_MS = 5000;
  /** How long the video stays out of the page to close a picture-in-picture window (Firefox checks on the next frame). */
  const OUT_MS = 250;
  const root = document.documentElement;
  const marked = new WeakSet();   // videos we gave disablepictureinpicture
  let off = true;                 // no picture until the settings say otherwise
  let lastInput = 0;              // the last click or key press in this page
  let lastClose = 0;              // the last time a picture-in-picture window was closed here

  function setOff(value) {
    off = value;
    if (off) root.setAttribute(MARK, "off");
    else root.removeAttribute(MARK);
    sweep();
  }

  function settings() {
    browser.runtime.sendMessage({ type: "getConfig" })
      .then((state) => setOff(!!state && !!state.config && state.config.allowYouTubeMusicVideos === false))
      .catch(() => setTimeout(settings, 1000));   // the background page isn't ready yet
  }

  settings();
  browser.runtime.onMessage.addListener((msg) => {
    if (msg && msg.type === "approvalsChanged") settings();   // the settings changed
  });

  for (const t of ["keydown", "keyup", "mousedown", "mouseup", "pointerdown", "pointerup", "touchstart", "touchend", "click"])
    window.addEventListener(t, (e) => { if (e.isTrusted) lastInput = Date.now(); }, true);
  // Firefox's picture-in-picture shortcut: Ctrl+Shift+] (Cmd+Option+Shift+] on a Mac). Firefox leaves it to the page
  // when the page cancels the key.
  window.addEventListener("keydown", (e) => {
    if (off && e.shiftKey && (e.ctrlKey || e.metaKey) && (e.key === "]" || e.key === "}" || e.code === "BracketRight")) {
      e.preventDefault();
      e.stopImmediatePropagation();
    }
  }, true);

  function sweep() {
    for (const v of document.querySelectorAll("video")) {
      if (off && !v.hasAttribute("disablepictureinpicture")) { v.setAttribute("disablepictureinpicture", ""); marked.add(v); }
      else if (!off && marked.has(v)) { v.removeAttribute("disablepictureinpicture"); marked.delete(v); }
    }
    if (off) closePictureInPicture();
  }

  /** A picture-in-picture window showing one of this page's videos is closed. */
  function closePictureInPicture() {
    // The page's own picture-in-picture (the web API), should YouTube Music ever use it.
    if (document.pictureInPictureElement) document.exitPictureInPicture().catch(() => {});
    // Firefox's: a user activation the person's own input here doesn't explain. Only a visible page can do anything
    // about it (Firefox waits for its next frame, which a background tab doesn't draw).
    const ua = navigator.userActivation;
    const now = Date.now();
    if (!ua || !ua.isActive || document.visibilityState !== "visible" || now - Math.max(lastInput, lastClose) < ACTIVATION_MS + 300) return;
    lastClose = now;
    for (const v of document.querySelectorAll("video")) if (v.readyState > 0) takeOut(v);
  }

  function takeOut(video) {
    const parent = video.parentNode, next = video.nextSibling;
    if (!parent) return;
    const playing = !video.paused;
    parent.removeChild(video);
    setTimeout(() => {
      if (!video.isConnected) parent.insertBefore(video, next && next.parentNode === parent ? next : null);
      if (playing) play(video);
    }, OUT_MS);
  }

  /** Through the player's own API, so its controls show it playing (Firefox: wrappedJSObject), else the element. */
  function play(video) {
    try {
      const player = video.closest(".html5-video-player");
      const api = player && player.wrappedJSObject;
      if (api && typeof api.playVideo === "function") { api.playVideo(); return; }
    } catch (_) { /* fall back to the element */ }
    video.play().catch(() => {});
  }

  setOff(true);
  setInterval(sweep, 500);
})();
