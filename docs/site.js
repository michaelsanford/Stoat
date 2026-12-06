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
      var d = e.key === "ArrowRight" ? 1 : e.key === "ArrowLeft" ? -1 : 0;
      if (!d) return;
      var n = tabs[(i + d + tabs.length) % tabs.length];
      selectTab(n); n.focus(); e.preventDefault();
    });
  });
})();
