// Runs before first paint (blocking, in <head>) so the page never flashes the wrong theme or language.
(function () {
  var root = document.documentElement;

  var themes = ["campbell", "campbell-light", "campbell-powershell", "monokai", "one-half-dark"];
  var t = null;
  try { t = localStorage.getItem("stoat-theme"); } catch (e) {}
  if (themes.indexOf(t) < 0) {
    t = window.matchMedia && window.matchMedia("(prefers-color-scheme: light)").matches ? "campbell-light" : "campbell";
  }
  root.setAttribute("data-theme", t);

  // Language: ?lang= first, then the stored choice, then the browser's languages, then English.
  // site.js loads the strings; until then the page is hidden (site.css reveals it after 1.5 s regardless).
  var langs = Object.assign(Object.create(null), { en: "en-CA", fr: "fr-CA", de: "de", sv: "sv" });
  var l = null;
  try { l = new URLSearchParams(location.search).get("lang"); } catch (e) {}
  if (!Object.hasOwn(langs, l)) { try { l = localStorage.getItem("stoat-lang"); } catch (e) {} }
  if (!Object.hasOwn(langs, l)) {
    l = "en";
    var prefs = navigator.languages || [navigator.language || ""];
    for (var i = 0; i < prefs.length; i++) {
      var p = String(prefs[i]).toLowerCase().split("-")[0];
      if (Object.hasOwn(langs, p)) { l = p; break; }
    }
  }
  root.setAttribute("data-lang", l);
  if (l !== "en") {
    root.setAttribute("lang", langs[l]);
    root.classList.add("i18n-wait");
  }
})();
