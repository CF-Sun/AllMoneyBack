// 外觀主題：跟隨系統／淺色／深色。放在 <head> 同步載入，避免頁面先亮後暗閃一下。
(function () {
  "use strict";
  const KEY = "amb.theme";
  const media = window.matchMedia ? window.matchMedia("(prefers-color-scheme: dark)") : null;

  function pref() {
    try {
      const v = localStorage.getItem(KEY);
      return v === "light" || v === "dark" ? v : "system";
    } catch {
      return "system";
    }
  }

  function apply() {
    const p = pref();
    const dark = p === "dark" || (p === "system" && !!media && media.matches);
    const root = document.documentElement;
    root.dataset.theme = dark ? "dark" : "light";
    const meta = document.querySelector('meta[name="theme-color"]');
    if (meta) meta.content = dark ? "#151e2e" : "#ffffff";
    window.dispatchEvent(new CustomEvent("amb:theme", { detail: { dark } }));
  }

  function set(value) {
    try {
      if (value === "light" || value === "dark") localStorage.setItem(KEY, value);
      else localStorage.removeItem(KEY);
    } catch {
      /* 無痕模式等情況：只套用到這次瀏覽 */
    }
    apply();
  }

  if (media) {
    const onChange = () => pref() === "system" && apply();
    if (media.addEventListener) media.addEventListener("change", onChange);
    else if (media.addListener) media.addListener(onChange);
  }

  window.AMBTheme = { get: pref, set, apply };
  apply();
  // theme-color meta 在本檔之後才出現時，DOM 完成後再套一次
  document.addEventListener("DOMContentLoaded", apply);
})();
