// Runs before first paint (blocking, in <head>) so the page never flashes the wrong theme.
(function () {
  var themes = ["campbell", "campbell-light", "campbell-powershell", "monokai", "one-half-dark"];
  var t = null;
  try { t = localStorage.getItem("stoat-theme"); } catch (e) {}
  if (themes.indexOf(t) < 0) {
    t = window.matchMedia && window.matchMedia("(prefers-color-scheme: light)").matches ? "campbell-light" : "campbell";
  }
  document.documentElement.setAttribute("data-theme", t);
})();
