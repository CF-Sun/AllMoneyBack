// 個人設定：月預算、推播開關（只改自己的）
(function () {
  "use strict";
  const { api, toast } = window.AMB;
  const $ = (id) => document.getElementById(id);

  function status(el, ok) {
    el.textContent = ok ? "已設定" : "未設定";
    el.className = `rounded-full px-2.5 py-0.5 text-xs font-medium ${ok ? "bg-green-100 text-green-700" : "bg-amber-100 text-amber-700"}`;
  }

  async function save(patch) {
    try {
      const s = await api("PUT", "/api/settings", patch);
      $("budget").value = s.monthlyBudget ? String(s.monthlyBudget) : "";
      $("push-daily").checked = s.pushDaily;
      $("push-monthly").checked = s.pushMonthly;
      toast("已儲存 ✓");
    } catch (err) {
      toast(err.message);
    }
  }

  async function load() {
    const s = await api("GET", "/api/settings");
    $("budget").value = s.monthlyBudget ? String(s.monthlyBudget) : "";
    $("push-daily").checked = s.pushDaily;
    $("push-monthly").checked = s.pushMonthly;
    status($("st-claude"), s.claudeConfigured);
    status($("st-line"), s.lineConfigured);
  }

  $("save-budget").addEventListener("click", () => save({ monthlyBudget: parseInt($("budget").value, 10) || 0 }));
  $("push-daily").addEventListener("change", (e) => save({ pushDaily: e.target.checked }));
  $("push-monthly").addEventListener("change", (e) => save({ pushMonthly: e.target.checked }));
  // 外觀主題（存在這台裝置的瀏覽器，不送到伺服器）
  function paintTheme() {
    const cur = window.AMBTheme ? window.AMBTheme.get() : "system";
    document.querySelectorAll(".theme-btn").forEach((b) => {
      const on = b.dataset.themeValue === cur;
      b.setAttribute("aria-checked", String(on));
      b.className = `theme-btn flex h-11 items-center justify-center gap-1.5 rounded-lg text-sm font-medium transition-colors ${
        on ? "bg-surface text-gray-900 shadow-sm dark:bg-gray-300" : "text-gray-500 hover:text-gray-700"
      }`;
    });
  }
  document.querySelectorAll(".theme-btn").forEach((b) =>
    b.addEventListener("click", () => {
      window.AMBTheme?.set(b.dataset.themeValue);
      paintTheme();
    })
  );
  paintTheme();

  load().catch((err) => toast(err.message));
})();
