// Page behaviour. Kept out of index.html so the CSP can be script-src 'self'.
// Never writes HTML: only textContent, attributes and existing nodes (the CSP enforces Trusted Types).
(function () {
  "use strict";

  // Theme picker
  var themeNames = Object.assign(Object.create(null), { "campbell": "Campbell", "campbell-light": "Campbell Light", "campbell-powershell": "Campbell PowerShell", "monokai": "Monokai", "one-half-dark": "One Half Dark" });
  var root = document.documentElement;
  var themeButtons = document.querySelectorAll(".themes button");
  function syncTheme() {
    var t = root.getAttribute("data-theme");
    themeButtons.forEach(function (b) { b.setAttribute("aria-pressed", String(b.getAttribute("data-t") === t)); });
    document.querySelectorAll(".theme-name").forEach(function (n) { n.textContent = Object.hasOwn(themeNames, t) ? themeNames[t] : ""; });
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
  function formatLocalDate(raw) {
    if (typeof raw !== "string" || !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,9})?(?:Z|[+-]\d{2}:\d{2})$/.test(raw)) return null;
    var dt = new Date(raw);
    if (isNaN(dt.getTime())) return null;
    var y = String(dt.getFullYear());
    var m = String(dt.getMonth() + 1).padStart(2, "0");
    var d = String(dt.getDate()).padStart(2, "0");
    return y + "-" + m + "-" + d;
  }
  function showRelease(tag, publishedAt) {
    if (typeof tag !== "string" || !/^v\d+\.\d+\.\d+$/.test(tag)) return;
    var v = document.getElementById("latest-version");
    if (v) v.textContent = tag;
    var dl = document.getElementById("dl-btn");
    if (dl) dl.href = "https://github.com/michaelsanford/Stoat/releases/tag/" + encodeURIComponent(tag);
    document.querySelectorAll(".ver").forEach(function (n) { n.textContent = tag; });
    var d = formatLocalDate(publishedAt);
    var dateEl = document.getElementById("latest-date");
    var dateWrap = document.getElementById("latest-date-wrap");
    if (d && dateEl && dateWrap) {
      dateEl.textContent = d;
      dateEl.setAttribute("datetime", d);
      dateWrap.hidden = false;
    }
  }
  var cached = null;
  try { cached = JSON.parse(sessionStorage.getItem(RELEASE_KEY) || "null"); } catch (e) {}
  var age = cached && typeof cached.at === "number" && Object.hasOwn(cached, "publishedAt") ? Date.now() - cached.at : -1;
  if (age >= 0 && age < RELEASE_TTL) {
    showRelease(cached.tag, cached.publishedAt);
  } else if (window.fetch) {
    fetch("https://api.github.com/repos/michaelsanford/Stoat/releases/latest", { headers: { "Accept": "application/vnd.github+json" } })
      .then(function (r) {
        if (r.ok) {
          return r.json().then(function (rel) {
            var rawDate = rel && (rel.published_at || rel.created_at);
            return {
              cacheable: true,
              tag: rel && rel.tag_name,
              publishedAt: typeof rawDate === "string" ? rawDate : null
            };
          });
        }
        if (r.status === 404) return { cacheable: true, tag: null, publishedAt: null };
        return null;
      })
      .then(function (res) {
        if (!res) return;
        if (res.cacheable) {
          try {
            sessionStorage.setItem(RELEASE_KEY, JSON.stringify({
              tag: typeof res.tag === "string" ? res.tag : null,
              publishedAt: typeof res.publishedAt === "string" ? res.publishedAt : null,
              at: Date.now()
            }));
          } catch (e) {}
        }
        showRelease(res.tag, res.publishedAt);
      })
      .catch(function () {});
  }

  // Translations. English is the page itself; i18n/<file>.json maps each data-i18n key to a string in which
  // {0}, {1}... stand for the element's child elements in source order. The children are moved back in,
  // never recreated, so code samples stay identical and nested keys still work. No HTML is ever parsed.
  var LANGS = Object.assign(Object.create(null), { en: { tag: "en-CA" }, fr: { tag: "fr-CA", file: "fr-CA.json" }, de: { tag: "de", file: "de.json" }, sv: { tag: "sv", file: "sv.json" } });
  var entries = [].map.call(document.querySelectorAll("[data-i18n]"), function (el) {
    var kids = [], tpl = "";
    el.childNodes.forEach(function (n) {
      if (n.nodeType === 1) { tpl += "{" + kids.length + "}"; kids.push(n); }
      else if (n.nodeType === 3) tpl += n.nodeValue;
    });
    return { el: el, key: el.getAttribute("data-i18n"), kids: kids, en: tpl };
  });
  var attrs = [];
  document.querySelectorAll("[data-i18n-attr]").forEach(function (el) {
    el.getAttribute("data-i18n-attr").split(";").forEach(function (spec) {
      var p = spec.split(":");
      attrs.push({ el: el, name: p[0], key: p[1], en: el.getAttribute(p[0]) });
    });
  });
  var cache = Object.assign(Object.create(null), { en: Object.create(null) });
  var langReq = 0;

  function fill(e, s) {
    while (e.el.firstChild) e.el.removeChild(e.el.firstChild);
    s.split(/(\{\d+\})/).forEach(function (part) {
      var m = /^\{(\d+)\}$/.exec(part);
      var kid = m && e.kids[+m[1]];
      if (kid) e.el.appendChild(kid);
      else if (part) e.el.appendChild(document.createTextNode(part));
    });
  }

  function apply(lang, dict) {
    entries.forEach(function (e) {
      var s = dict && Object.hasOwn(dict, e.key) && typeof dict[e.key] === "string" ? dict[e.key] : e.en;
      fill(e, s);
    });
    attrs.forEach(function (a) {
      a.el.setAttribute(a.name, dict && Object.hasOwn(dict, a.key) && typeof dict[a.key] === "string" ? dict[a.key] : a.en);
    });
    root.setAttribute("lang", LANGS[lang].tag);
    root.setAttribute("data-lang", lang);
    document.querySelectorAll(".langs a").forEach(function (a) {
      if (a.getAttribute("data-lang") === lang) a.setAttribute("aria-current", "true");
      else a.removeAttribute("aria-current");
    });
  }

  function load(lang) {
    if (Object.hasOwn(cache, lang)) return Promise.resolve(cache[lang]);
    return fetch("i18n/" + LANGS[lang].file)
      .then(function (r) { if (!r.ok) throw new Error(String(r.status)); return r.json(); })
      .then(function (d) { cache[lang] = d; return d; });
  }

  function setLanguage(lang) {
    if (!Object.hasOwn(LANGS, lang)) lang = "en";
    var seq = ++langReq;
    return load(lang)
      .then(
        function (d) { if (seq === langReq) apply(lang, d); },
        function () { if (seq === langReq) apply("en", {}); }
      )
      .then(function () { if (seq === langReq) root.classList.remove("i18n-wait"); });
  }

  document.querySelectorAll(".langs a").forEach(function (a) {
    a.addEventListener("click", function (ev) {
      if (ev.button !== 0 || ev.metaKey || ev.ctrlKey || ev.shiftKey || ev.altKey) return;
      var lang = a.getAttribute("data-lang");
      if (!Object.hasOwn(LANGS, lang)) return;
      ev.preventDefault();
      try { localStorage.setItem("stoat-lang", lang); } catch (e) {}
      try {
        var u = new URL(location.href);
        if (lang === "en") u.searchParams.delete("lang"); else u.searchParams.set("lang", lang);
        history.replaceState(null, "", u.pathname + u.search + u.hash);
      } catch (e) {}
      setLanguage(lang);
    });
  });
  setLanguage(root.getAttribute("data-lang"));
})();
