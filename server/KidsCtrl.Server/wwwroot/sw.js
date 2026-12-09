"use strict";
// KidsCtrl's service worker: shows the notifications the server pushes (Web Push) while no KidsCtrl tab is open, with
// their buttons (Allow, Say no, ...) where the browser supports them, and records that they were shown and read. A
// button acts at once through the parent page's API (with the parent's sign-in); when that can't be done from here
// (signed out, or a choice is needed), the page opens at the notification instead.
const API = "/api/v1/admin/";
const post = (path, body) => fetch(API + path, {
  method: "POST", credentials: "same-origin", headers: { "X-KidsCtrl": "1", "Content-Type": "application/json" }, body: JSON.stringify(body),
});

self.addEventListener("install", () => self.skipWaiting());
self.addEventListener("activate", (event) => event.waitUntil(self.clients.claim()));

self.addEventListener("push", (event) => {
  let d = {};
  try { d = event.data ? event.data.json() : {}; } catch { d = { title: "KidsCtrl", body: event.data ? event.data.text() : "" }; }
  event.waitUntil((async () => {
    await self.registration.showNotification(d.title || "KidsCtrl", {
      body: d.body || "", tag: d.tag || d.id, renotify: true, requireInteraction: !!d.requireInteraction, icon: "/icon-192.png",
      data: { id: d.id, url: d.url || "/" }, actions: Array.isArray(d.actions) ? d.actions : [],
    });
    if (d.id) try { await post("notifications/" + d.id + "/delivered", { via: "push" }); } catch { /* offline: the page shows it anyway */ }
  })());
});

self.addEventListener("notificationclick", (event) => {
  const n = event.notification;
  const d = n.data || {};
  n.close();
  event.waitUntil((async () => {
    if (event.action && d.id) {
      try {
        const r = await post("notifications/" + d.id + "/act", { action: event.action, via: "push" });
        const res = r.ok ? await r.json() : null;
        if (res && res.ok) {
          await self.registration.showNotification("KidsCtrl", { body: res.message, tag: d.id + "-done", icon: "/icon-192.png" });
          return;
        }
      } catch { /* open the page instead */ }
    } else if (d.id) {
      try { await post("notifications/read", { ids: [d.id], via: "push" }); } catch { /* the page marks it read */ }
    }
    // Open KidsCtrl at the notification: an open tab if there is one, else a new one.
    const tabs = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
    for (const tab of tabs) {
      if (new URL(tab.url).origin !== self.location.origin) continue;
      await tab.focus();
      tab.postMessage({ type: "openNotification", id: d.id });
      return;
    }
    await self.clients.openWindow(d.url || "/");
  })());
});

// The browser renewed this subscription: tell the server the new one (the old one stops working).
self.addEventListener("pushsubscriptionchange", (event) => {
  event.waitUntil((async () => {
    const opts = event.oldSubscription && event.oldSubscription.options;
    const sub = event.newSubscription || (opts ? await self.registration.pushManager.subscribe(opts) : null);
    if (sub) await post("push/subscriptions", Object.assign(sub.toJSON(), { userAgent: navigator.userAgent }));
  })());
});
