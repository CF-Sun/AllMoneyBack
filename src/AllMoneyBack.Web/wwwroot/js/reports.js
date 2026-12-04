// 報表：範圍（我自己／指定某人／全部人合計）、統計卡片、子分類統計、主分類圓餅圖、趨勢長條圖、CSV、列印。只能看，不提供任何編輯入口。
(function () {
  "use strict";
  const { api, esc, money, pad, today, toast, accountLabel, chartColors: PIE_COLORS } = window.AMB;
  const $ = (id) => document.getElementById(id);
  const TYPE_LABEL = { expense: "支出", income: "收入" };

  // [調整] BUG-14：快捷區間以後端回傳的台北日期（AMB.today()）為基準，用 UTC 計算日期，不受瀏覽器時區影響
  function ymd(y, m, d) {
    const t = new Date(Date.UTC(y, m - 1, d));
    return `${t.getUTCFullYear()}-${pad(t.getUTCMonth() + 1)}-${pad(t.getUTCDate())}`;
  }

  function quickRange(key) {
    const [y, m, d] = today().split("-").map(Number);
    const todayStr = ymd(y, m, d);
    switch (key) {
      case "lastMonth":
        return { from: ymd(y, m - 1, 1), to: ymd(y, m, 0) };
      case "7d":
        return { from: ymd(y, m, d - 6), to: todayStr };
      case "30d":
        return { from: ymd(y, m, d - 29), to: todayStr };
      case "year":
        return { from: `${y}-01-01`, to: todayStr };
      default:
        return { from: ymd(y, m, 1), to: ymd(y, m + 1, 0) };
    }
  }

  const QUICK = [
    ["thisMonth", "本月"],
    ["lastMonth", "上月"],
    ["7d", "近 7 天"],
    ["30d", "近 30 天"],
    ["year", "今年"],
  ];

  const init = quickRange("thisMonth");
  const state = { scope: "me", userId: "", accountId: "", from: init.from, to: init.to, active: "thisMonth" };
  let pieChart = null;
  let trendChart = null;

  function renderQuick() {
    $("quick").innerHTML = QUICK.map(
      ([k, label]) =>
        `<button type="button" data-k="${k}" aria-pressed="${state.active === k}" class="h-10 shrink-0 whitespace-nowrap rounded-full px-4 text-sm font-medium shadow-sm transition-colors ${
          state.active === k ? "bg-green-600 text-white" : "bg-surface text-gray-600 hover:bg-gray-50"
        }">${label}</button>`
    ).join("");
  }

  function params() {
    const p = new URLSearchParams({ scope: state.scope, from: state.from, to: state.to });
    if (state.scope === "user") p.set("userId", state.userId);
    if (state.scope === "me" && state.accountId) p.set("accountId", state.accountId);
    return p;
  }

  async function load() {
    $("from").value = state.from;
    $("to").value = state.to;
    renderQuick();
    document.querySelectorAll("#export, [data-export]").forEach((a) => (a.href = `/api/reports/export?${params()}`));
    if (state.scope === "user" && !state.userId) return;
    try {
      render(await api("GET", `/api/reports?${params()}`));
    } catch (err) {
      $("report-body").innerHTML = `<div class="py-16 text-center text-red-500">${esc(err.message)}</div>`;
      $("report-charts").classList.add("hidden");
    }
  }

  function card(label, value, accent, sub) {
    return `<div class="rounded-2xl bg-surface p-4 shadow-sm"><div class="text-xs text-gray-500">${label}</div>
      <div class="mt-1 text-xl font-bold ${accent}">${value}</div>${sub ? `<div class="mt-0.5 text-xs text-gray-500">${sub}</div>` : ""}</div>`;
  }

  function scopeLabel(r) {
    if (r.scope === "all") return "全部人合計";
    if (r.scope === "user") {
      const opt = $("scope-user").selectedOptions[0];
      return opt ? esc(opt.textContent) : "指定某人";
    }
    return r.account ? `我自己・${accountLabel(r.account)}` : "我自己";
  }

  let last = null;
  // 圖表顏色依目前主題（深色時文字、格線改淺）
  function chartTheme() {
    const css = getComputedStyle(document.documentElement);
    const v = (n) => css.getPropertyValue(n).trim();
    if (window.Chart) {
      window.Chart.defaults.color = v("--color-gray-500") || "#6b7280";
      window.Chart.defaults.borderColor = v("--color-gray-200") || "#e5e7eb";
    }
    return { surface: v("--color-surface") || "#fff" };
  }

  function render(r) {
    last = r;
    const theme = chartTheme();
    const change = r.previous.changePct === null ? "上期無資料" : `較上期 ${r.previous.changePct >= 0 ? "▲" : "▼"} ${Math.abs(r.previous.changePct)}%`;
    const net = r.net;
    $("report-body").innerHTML = `<div class="space-y-4">
      <p class="px-1 text-xs text-gray-500 md:text-sm">範圍：${scopeLabel(r)}　統計期間：${esc(r.from)} ~ ${esc(r.to)}</p>
      <div class="grid grid-cols-2 gap-3 sm:grid-cols-5">
        ${card("總支出", money(r.totalExpense), "text-red-500", change)}
        ${card("總收入", money(r.totalIncome), "text-green-600")}
        ${card("淨額", `${net >= 0 ? "+" : "-"}${money(Math.abs(net))}`, net >= 0 ? "text-green-600" : "text-red-500")}
        ${card("日均支出", money(r.dailyAvgExpense), "text-gray-800")}
        ${card("總筆數", `${r.count} 筆`, "text-gray-800")}
      </div>
      <section class="rounded-2xl bg-surface p-4 shadow-sm">
        <h3 class="mb-3 font-semibold text-gray-700">子分類統計</h3>
        ${
          r.bySubCategory.length === 0
            ? '<p class="py-6 text-center text-sm text-gray-400">期間內無資料</p>'
            : `<div class="overflow-x-auto"><table class="w-full text-sm">
          <thead><tr class="border-b border-gray-200 text-left text-xs text-gray-500">
            <th class="py-2 pr-2 font-medium">形式</th><th class="py-2 pr-2 font-medium">主分類</th><th class="py-2 pr-2 font-medium">子分類</th>
            <th class="py-2 pr-2 text-right font-medium">筆數</th><th class="py-2 text-right font-medium">金額</th></tr></thead>
          <tbody class="divide-y divide-gray-100">${r.bySubCategory
            .map(
              (c) => `<tr>
              <td class="py-2 pr-2 whitespace-nowrap">${TYPE_LABEL[c.type]}</td>
              <td class="py-2 pr-2">${esc(c.mainName)}</td>
              <td class="py-2 pr-2 ${c.subCategoryId === null ? "text-gray-400" : ""}">${esc(c.subName)}${c.isActive ? "" : "（已停用）"}</td>
              <td class="py-2 pr-2 text-right text-gray-500">${c.count}</td>
              <td class="py-2 text-right font-semibold ${c.type === "income" ? "text-green-600" : "text-red-500"}">${money(c.amount)}</td></tr>`
            )
            .join("")}</tbody></table></div>`
        }
      </section>
    </div>`;

    $("report-charts").classList.remove("hidden");
    $("trend-title").textContent = `支出趨勢（${r.trendUnit === "day" ? "按日" : "按月"}）`;

    const pieData = r.byMainCategory.filter((m) => m.amount > 0);
    $("pie-empty").classList.toggle("hidden", pieData.length > 0);
    $("pie").parentElement.classList.toggle("hidden", pieData.length === 0);
    if (pieChart) pieChart.destroy();
    if (pieData.length > 0 && window.Chart) {
      pieChart = new window.Chart($("pie"), {
        type: "pie",
        data: {
          labels: pieData.map((m) => `${m.name}${m.isActive ? "" : "（已停用）"} ${Math.round((m.amount / r.totalExpense) * 100)}%`),
          datasets: [{ data: pieData.map((m) => m.amount), backgroundColor: pieData.map((_, i) => PIE_COLORS[i % PIE_COLORS.length]), borderColor: theme.surface, borderWidth: 2 }],
        },
        options: {
          maintainAspectRatio: false,
          plugins: { legend: { position: "bottom", labels: { boxWidth: 12, padding: 12 } }, tooltip: { callbacks: { label: (c) => money(c.raw) } } },
        },
      });
    }

    const hasTrend = r.trend.length > 0;
    $("trend-empty").classList.toggle("hidden", hasTrend);
    $("trend").parentElement.classList.toggle("hidden", !hasTrend);
    if (trendChart) trendChart.destroy();
    if (hasTrend && window.Chart) {
      trendChart = new window.Chart($("trend"), {
        type: "bar",
        data: {
          labels: r.trend.map((t) => t.label),
          datasets: [{ label: "支出", data: r.trend.map((t) => t.expense), backgroundColor: "#ef4444", borderRadius: 4, maxBarThickness: 28 }],
        },
        options: {
          maintainAspectRatio: false,
          scales: { x: { grid: { display: false }, ticks: { autoSkip: true, maxRotation: 0 } }, y: { ticks: { callback: (v) => money(v) } } },
          plugins: { tooltip: { callbacks: { label: (c) => money(c.raw) } } },
        },
      });
    }
  }

  async function init_() {
    try {
      const users = await api("GET", "/api/users/options");
      $("scope-user").innerHTML =
        '<option value="">請選擇…</option>' + users.map((u) => `<option value="${u.id}">${esc(u.name)}${u.isActive ? "" : "（已停用）"}</option>`).join("");
      // 帳戶選單含停用帳戶（C2）
      const accounts = await api("GET", "/api/accounts");
      $("scope-account").innerHTML = '<option value="">全部帳戶</option>' + accounts.map((a) => `<option value="${a.id}">${accountLabel(a)}</option>`).join("");
    } catch (err) {
      toast(err.message);
    }
    await load();
  }

  $("scope").addEventListener("change", (e) => {
    state.scope = e.target.value;
    $("scope-user").classList.toggle("hidden", state.scope !== "user");
    // 切到別人或全部人：帳戶重設為「全部帳戶」並隱藏（C3）
    $("scope-account").classList.toggle("hidden", state.scope !== "me");
    if (state.scope !== "me") {
      state.accountId = "";
      $("scope-account").value = "";
    }
    if (state.scope === "user" && !state.userId) {
      $("report-body").innerHTML = '<div class="py-16 text-center text-gray-400">請選擇要查看的人</div>';
      $("report-charts").classList.add("hidden");
    }
    void load();
  });
  $("scope-account").addEventListener("change", (e) => {
    state.accountId = e.target.value;
    void load();
  });
  $("scope-user").addEventListener("change", (e) => {
    state.userId = e.target.value;
    void load();
  });
  $("quick").addEventListener("click", (e) => {
    const b = e.target.closest("button[data-k]");
    if (!b) return;
    const r = quickRange(b.dataset.k);
    Object.assign(state, r, { active: b.dataset.k });
    void load();
  });
  $("apply").addEventListener("click", () => {
    if (!$("from").value || !$("to").value) return;
    Object.assign(state, { from: $("from").value, to: $("to").value, active: "" });
    void load();
  });
  document.querySelectorAll("[data-print]").forEach((b) => b.addEventListener("click", () => window.print()));
  window.addEventListener("amb:theme", () => last && render(last));

  void init_();
})();
