// Page behaviour. Kept out of index.html so the CSP can be script-src 'self'.
// Never writes HTML: only textContent, attributes and existing nodes (the CSP enforces Trusted Types).
(function () {
  "use strict";

  // Theme picker
  var themeNames = { "campbell": "Campbell", "campbell-light": "Campbell Light", "campbell-powershell": "Campbell PowerShell", "monokai": "Monokai", "one-half-dark": "One Half Dark" };
  var root = document.documentElement;
  var themeButtons = document.querySelectorAll(".themes button");
  function syncTheme() {
    var t = root.getAttribute("data-theme");
    themeButtons.forEach(function (b) { b.setAttribute("aria-pressed", String(b.getAttribute("data-t") === t)); });
    document.querySelectorAll(".theme-name").forEach(function (n) { n.textContent = themeNames[t] || ""; });
  }
  themeButtons.forEach(function (b) {
    b.addEventListener("click", function () {
      var t = b.getAttribute("data-t");
      root.setAttribute("data-theme", t);
      try { localStorage.setItem("stoat-theme", t); } catch (e) {}
      syncTheme();
    });
  });
  syncTheme();

  // Export format tabs
  var tabs = [].slice.call(document.querySelectorAll('.exp-tabs [role="tab"]'));
  function selectTab(t) {
    tabs.forEach(function (x) {
      var on = x === t;
      x.setAttribute("aria-selected", String(on));
      x.tabIndex = on ? 0 : -1;
      document.getElementById(x.getAttribute("aria-controls")).hidden = !on;
    });
  }
  tabs.forEach(function (t, i) {
    t.addEventListener("click", function () { selectTab(t); });
    t.addEventListener("keydown", function (e) {
      var n = e.key === "ArrowRight" ? tabs[(i + 1) % tabs.length]
        : e.key === "ArrowLeft" ? tabs[(i - 1 + tabs.length) % tabs.length]
        : e.key === "Home" ? tabs[0]
        : e.key === "End" ? tabs[tabs.length - 1]
        : null;
      if (!n) return;
      selectTab(n); n.focus(); e.preventDefault();
    });
  });

  // Latest release: fills the Download button and the Verify example from the GitHub API.
  // /releases/latest skips drafts and pre-releases. The tag is API data: it must match vX.Y.Z and is only
  // written through textContent and encodeURIComponent. Cached for an hour per session, because the
  // unauthenticated API allows 60 requests an hour per IP. Any failure (no release yet, rate limit,
  // offline) leaves the page's defaults.
  var RELEASE_KEY = "stoat-release";
  var RELEASE_TTL = 3600000;
  function showRelease(tag) {
    if (typeof tag !== "string" || !/^v\d+\.\d+\.\d+$/.test(tag)) return;
    var v = document.getElementById("latest-version");
    if (v) v.textContent = tag;
    var dl = document.getElementById("dl-btn");
    if (dl) dl.href = "https://github.com/michaelsanford/Stoat/releases/tag/" + encodeURIComponent(tag);
    document.querySelectorAll(".ver").forEach(function (n) { n.textContent = tag; });
  }
  var cached = null;
  try { cached = JSON.parse(sessionStorage.getItem(RELEASE_KEY) || "null"); } catch (e) {}
  if (cached && typeof cached.at === "number" && Date.now() - cached.at < RELEASE_TTL) {
    showRelease(cached.tag);
  } else if (window.fetch) {
    fetch("https://api.github.com/repos/michaelsanford/Stoat/releases/latest", { headers: { "Accept": "application/vnd.github+json" } })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (rel) {
        var tag = rel && rel.tag_name;
        try { sessionStorage.setItem(RELEASE_KEY, JSON.stringify({ tag: typeof tag === "string" ? tag : null, at: Date.now() })); } catch (e) {}
        showRelease(tag);
      })
      .catch(function () {});
  }
})();
