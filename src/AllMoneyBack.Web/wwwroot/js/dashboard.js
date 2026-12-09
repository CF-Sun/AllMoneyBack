// 首頁儀表板（US-16～US-18）：數字卡、預算使用率、主分類圓餅（支出／收入）、近 6 個月趨勢。只能看。
(function () {
  "use strict";
  const { api, esc, money, today, toast, accountLabel, chartColors, othersColor, signedMoney, balanceClass } = window.AMB;
  const $ = (id) => document.getElementById(id);

  // 月份、檢視對象放在網址參數，重新整理與上一頁都保留（D29）
  const q = new URLSearchParams(location.search);
  const [ty, tm] = today().split("-").map(Number);
  const defaults = () => ({ month: `${ty}-${String(tm).padStart(2, "0")}`, scope: "me", userId: "", accountId: "" });
  const state = {
    month: /^\d{4}-(0[1-9]|1[0-2])$/.test(q.get("month") || "") ? q.get("month") : defaults().month,
    scope: ["me", "user", "all"].includes(q.get("scope")) ? q.get("scope") : "me",
    userId: q.get("userId") || "",
    accountId: /^\d+$/.test(q.get("accountId") || "") ? q.get("accountId") : "",
    pie: "expense",
  };
  let data = null;
  let pieChart = null;
  let trendChart = null;

  function syncUrl() {
    const p = new URLSearchParams();
    if (state.month !== defaults().month) p.set("month", state.month);
    if (state.scope !== "me") p.set("scope", state.scope);
    if (state.scope === "user" && state.userId) p.set("userId", state.userId);
    if (state.scope === "me" && state.accountId) p.set("accountId", state.accountId);
    const qs = p.toString();
    history.replaceState(null, "", qs ? `/?${qs}` : "/");
  }

  function monthLabel(m) {
    const [y, mm] = m.split("-").map(Number);
    return `${y} 年 ${mm} 月`;
  }

  function shift(m, delta) {
    const [y, mm] = m.split("-").map(Number);
    const d = new Date(Date.UTC(y, mm - 1 + delta, 1));
    return `${d.getUTCFullYear()}-${String(d.getUTCMonth() + 1).padStart(2, "0")}`;
  }

  async function load(retried) {
    $("month-label").textContent = monthLabel(state.month);
    $("scope").value = state.scope;
    $("scope-user").classList.toggle("hidden", state.scope !== "user");
    // 切到別人或全部人：帳戶重設為「全部帳戶」並隱藏（C3）
    if (state.scope !== "me") state.accountId = "";
    $("scope-account").classList.toggle("hidden", state.scope !== "me");
    $("scope-account").value = state.accountId;
    syncUrl();
    if (state.scope === "user" && !state.userId) {
      $("cards").innerHTML = '<div class="col-span-2 py-10 text-center text-gray-400 md:col-span-4">請選擇要查看的人</div>';
      return;
    }
    const p = new URLSearchParams({ month: state.month, scope: state.scope });
    if (state.scope === "user") p.set("userId", state.userId);
    if (state.scope === "me" && state.accountId) p.set("accountId", state.accountId);
    try {
      data = await api("GET", `/api/dashboard?${p}`);
      $("dash-error").classList.add("hidden");
      $("dash-body").classList.remove("hidden");
      render();
    } catch (err) {
      if (err.status === 400 && !retried) {
        // 參數不合法（例如網址被改過）：回到預設值重查一次
        Object.assign(state, defaults());
        return load(true);
      }
      // 失敗時不顯示舊數字（SA 2.1）
      data = null;
      $("dash-body").classList.add("hidden");
      $("dash-error").classList.remove("hidden");
      if (err.status !== 500) toast(err.message);
    }
  }

  function card(label, value, accent, sub) {
    return `<div class="rounded-2xl bg-surface p-4 shadow-sm"><div class="text-xs text-gray-500">${label}</div>
      <div class="mt-1 text-xl font-bold ${accent}">${value}</div>${sub ? `<div class="mt-0.5 text-xs text-gray-500">${sub}</div>` : ""}</div>`;
  }

  // 預算卡（B5）：未設定顯示連結；≥ 80% 橘色、≥ 100% 紅色；小字「依目前預算」（Q2）
  // [調整] D43：預算一律以全部帳戶支出計算；選了單一帳戶時小字改「依全部帳戶」
  function budgetCard(b) {
    if (!b.isSet)
      return `<div class="rounded-2xl bg-surface p-4 shadow-sm"><div class="text-xs text-gray-500">預算使用率</div>
        <div class="mt-1 text-base font-semibold text-gray-500">未設定預算</div>
        <a href="/settings" class="mt-0.5 inline-block text-xs font-medium text-green-600 hover:underline">去設定</a></div>`;
    const pct = b.usedPct;
    const color = pct >= 100 ? "text-red-500" : pct >= 80 ? "text-amber-700" : "text-gray-800";
    const bar = pct >= 100 ? "bg-red-500" : pct >= 80 ? "bg-amber-500" : "bg-green-600";
    const remain = b.remaining >= 0 ? `剩餘 ${money(b.remaining)}` : `超出 ${money(-b.remaining)}`;
    return `<div class="rounded-2xl bg-surface p-4 shadow-sm"><div class="text-xs text-gray-500">預算使用率</div>
      <div class="mt-1 text-xl font-bold ${color}">${pct}%</div>
      <div class="mt-1.5 h-2 overflow-hidden rounded-full bg-gray-100" role="progressbar" aria-valuemin="0" aria-valuemax="100" aria-valuenow="${Math.min(100, pct)}">
        <div class="budget-bar h-full rounded-full ${bar}" data-w="${Math.min(100, pct)}"></div></div>
      <div class="mt-1 text-xs text-gray-500">${remain}・${data && data.accountId ? "依全部帳戶" : "依目前預算"}</div></div>`;
  }

  function chartTheme() {
    const css = getComputedStyle(document.documentElement);
    const v = (n) => css.getPropertyValue(n).trim();
    if (window.Chart) {
      window.Chart.defaults.color = v("--color-gray-500") || "#6b7280";
      window.Chart.defaults.borderColor = v("--color-gray-200") || "#e5e7eb";
    }
    return { surface: v("--color-surface") || "#fff" };
  }

  function sliceName(s) {
    if (s.isOthers) return `其他（${s.mergedCount} 項）`;
    return s.name + (s.isActive ? "" : "（已停用）");
  }

  function render() {
    if (!data) return;
    const t = data.totals;
    const net = t.net;
    $("cards").innerHTML =
      card("支出", money(t.expense), "text-red-500", `${t.count} 筆`) +
      card("收入", money(t.income), "text-green-600") +
      card("結餘", `${net < 0 ? "−" : ""}${money(Math.abs(net))}`, net < 0 ? "text-red-500" : "text-gray-800") +
      (data.budget ? budgetCard(data.budget) : "");
    // CSP 不允許 inline style 屬性，寬度與顏色以 CSSOM 設定
    document.querySelectorAll(".budget-bar").forEach((el) => (el.style.width = `${el.dataset.w}%`));
    $("no-records").classList.toggle("hidden", t.count > 0);
    renderBalances();
    renderRecurring(); // [新增] V007
    renderPie();
    renderTrend();
  }

  // [新增] V006「我的帳戶」卡：啟用帳戶＋合計；停用帳戶合計不為 0 時另列一行，讓列出的數字加起來等於合計（D78）
  function renderBalances() {
    const el = $("balances");
    const b = data.balances;
    el.classList.toggle("hidden", !b);
    if (!b) return (el.innerHTML = "");
    const line = (name, v, extra = "") =>
      `<li class="flex items-center justify-between gap-3 py-2"><span class="min-w-0 truncate text-gray-700">${name}${extra}</span><span class="shrink-0 font-semibold ${balanceClass(v)}">${signedMoney(v)}</span></li>`;
    const rows =
      b.accounts.map((a) => line(`<a href="/accounts/${a.id}" class="hover:underline">${esc(a.name)}</a>`, a.balance, a.isDefault ? ' <span class="text-xs text-gray-400">預設</span>' : "")).join("") +
      (b.inactive.total !== 0 ? line(`已停用帳戶（${b.inactive.count} 個）`, b.inactive.total) : "");
    el.innerHTML = `<div class="mb-1 flex items-baseline justify-between">
        <h2 id="balances-title" class="font-semibold text-gray-700">我的帳戶 <span class="text-xs font-normal text-gray-400">截至今天</span></h2>
        <a href="/settings" class="text-xs text-gray-500 hover:underline">管理</a></div>
      <ul class="divide-y divide-gray-100 text-sm">${rows}</ul>
      <div class="mt-1 flex items-center justify-between border-t border-gray-200 pt-2 text-sm"><span class="font-semibold text-gray-700">合計</span><span class="text-base font-bold ${balanceClass(b.total)}">${signedMoney(b.total)}</span></div>`;
  }

  // [新增] V007「近期固定收支」卡（H1～H5）：API 只在 scope=me 時給 recurring
  const WEEK = ["日", "一", "二", "三", "四", "五", "六"];
  function renderRecurring() {
    const el = $("recurring-card");
    const r = data.recurring;
    el.classList.toggle("hidden", !r);
    if (!r) return (el.innerHTML = "");
    const md = (d) => {
      const [, m, day] = d.split("-").map(Number);
      return `${m}/${day}（${WEEK[new Date(d + "T00:00:00").getDay()]}）`;
    };
    const amount = (i) =>
      i.type === "expense"
        ? `<span class="font-semibold text-gray-900">−${money(i.amount)}</span>`
        : i.type === "income"
          ? `<span class="font-semibold text-green-600">+${money(i.amount)}</span>`
          : `<span class="font-semibold text-gray-500">${money(i.amount)}</span>`;
    const sub = (i) => (i.type === "transfer" && i.toAccount ? `${esc(i.account.name)} → ${esc(i.toAccount.name)}` : esc(i.account.name));
    const paused =
      r.systemPausedCount > 0
        ? `<a href="/settings#recurring" class="mb-2 block rounded-xl bg-amber-50 px-3 py-2 text-sm font-medium text-amber-700 hover:underline">有 ${r.systemPausedCount} 筆固定收支已自動暫停，請到設定查看</a>`
        : "";
    let body;
    if (!r.hasAny) {
      body = `<p class="py-4 text-center text-sm text-gray-500">還沒有固定收支<a href="/settings#recurring" class="ml-2 font-medium text-green-700 underline underline-offset-2">前往設定</a></p>`;
    } else if (r.items.length === 0) {
      body = '<p class="py-4 text-center text-sm text-gray-500">接下來 30 天沒有要自動記帳的項目</p>';
    } else {
      const more = (r.upcomingCount ?? r.items.length) - r.items.length;
      body =
        `<ul class="divide-y divide-gray-100 text-sm">${r.items
          .map(
            (i) => `<li class="flex items-center justify-between gap-3 py-2">
              <span class="w-20 shrink-0 text-gray-500">${md(i.date)}</span>
              <span class="min-w-0 flex-1"><a href="/settings#recurring-${encodeURIComponent(i.recurringId)}" class="block truncate text-gray-700 hover:underline">${esc(i.name)}</a><span class="block truncate text-xs text-gray-400">${sub(i)}</span></span>
              <span class="shrink-0">${amount(i)}</span></li>`
          )
          .join("")}</ul>` +
        (more > 0 ? `<a href="/settings#recurring" class="mt-1 block py-1 text-center text-xs text-gray-500 hover:underline">還有 ${more} 筆，查看全部</a>` : "");
    }
    const totals = r.hasAny
      ? `<div class="mt-1 border-t border-gray-200 pt-2 text-sm text-gray-600">本月尚未記帳的固定支出 <span class="font-semibold text-gray-900">${money(r.monthRemaining.expense)}</span> ／ 固定收入 <span class="font-semibold text-green-600">${money(r.monthRemaining.income)}</span></div>`
      : "";
    el.innerHTML = `<div class="mb-1 flex items-baseline justify-between">
        <h2 id="recurring-card-title" class="font-semibold text-gray-700">近期固定收支（接下來 30 天）</h2>
        <a href="/settings#recurring" class="text-xs text-gray-500 hover:underline">管理</a></div>
      ${paused}${body}${totals}`;
  }

  function renderPie() {
    const theme = chartTheme();
    document.querySelectorAll(".pie-btn").forEach((b) => {
      const on = b.dataset.pie === state.pie;
      b.className = `pie-btn h-8 rounded-full px-3 text-sm font-medium transition-colors ${on ? "bg-surface text-gray-900 shadow-sm dark:bg-gray-300" : "text-gray-500 hover:text-gray-700"}`;
      b.setAttribute("aria-pressed", String(on));
    });
    const group = data.pie[state.pie];
    const slices = group.slices;
    const colors = slices.map((s, i) => (s.isOthers ? othersColor : chartColors[i % chartColors.length]));
    const empty = slices.length === 0;
    $("pie-empty").textContent = `本月尚無${state.pie === "expense" ? "支出" : "收入"}紀錄`;
    $("pie-empty").classList.toggle("hidden", !empty);
    $("pie-wrap").classList.toggle("hidden", empty);
    // 圖例逐列：色點、主分類名稱、金額、百分比（B7）
    $("pie-legend").innerHTML = slices
      .map(
        (s, i) => `<li class="flex items-center gap-2 py-1.5">
        <span class="legend-dot h-2.5 w-2.5 shrink-0 rounded-full" data-color="${colors[i]}" aria-hidden="true"></span>
        <span class="min-w-0 flex-1 truncate ${s.isActive ? "text-gray-700" : "text-gray-400"}">${esc(sliceName(s))}</span>
        <span class="font-semibold text-gray-800">${money(s.amount)}</span>
        <span class="w-14 text-right text-gray-500">${s.pct}%</span></li>`
      )
      .join("");
    document.querySelectorAll(".legend-dot").forEach((el) => (el.style.background = el.dataset.color));
    if (pieChart) pieChart.destroy();
    pieChart = null;
    if (empty || !window.Chart) return;
    pieChart = new window.Chart($("pie"), {
      type: "doughnut",
      data: {
        labels: slices.map(sliceName),
        datasets: [{ data: slices.map((s) => s.amount), backgroundColor: colors, borderColor: theme.surface, borderWidth: 2 }],
      },
      options: {
        maintainAspectRatio: false,
        cutout: "55%",
        plugins: {
          legend: { display: false },
          tooltip: { callbacks: { label: (c) => `${money(c.raw)}（${slices[c.dataIndex].pct}%）` } },
        },
      },
    });
  }

  // X 軸「7月」…「12月」，跨年時顯示「2027/1」（B9）
  function trendLabels(points) {
    return points.map((p, i) => {
      const [y, m] = p.month.split("-").map(Number);
      const prevYear = i > 0 ? Number(points[i - 1].month.slice(0, 4)) : y;
      return y !== prevYear ? `${y}/${m}` : `${m}月`;
    });
  }

  function renderTrend() {
    chartTheme();
    const pts = data.trend;
    const allZero = pts.every((p) => p.expense === 0 && p.income === 0);
    $("trend-empty").classList.toggle("hidden", !allZero);
    if (trendChart) trendChart.destroy();
    trendChart = null;
    if (!window.Chart) return;
    const css = getComputedStyle(document.documentElement);
    const red = css.getPropertyValue("--color-red-500").trim() || "#ef4444";
    const green = css.getPropertyValue("--color-green-600").trim() || "#16a34a";
    trendChart = new window.Chart($("trend"), {
      type: "line",
      data: {
        labels: trendLabels(pts),
        datasets: [
          { label: "支出", data: pts.map((p) => p.expense), borderColor: red, backgroundColor: red, tension: 0.25, pointRadius: 3 },
          { label: "收入", data: pts.map((p) => p.income), borderColor: green, backgroundColor: green, tension: 0.25, pointRadius: 3 },
        ],
      },
      options: {
        maintainAspectRatio: false,
        interaction: { mode: "index", intersect: false },
        scales: { x: { grid: { display: false } }, y: { beginAtZero: true, ticks: { callback: (v) => money(v) } } },
        plugins: {
          legend: { position: "bottom", labels: { boxWidth: 12, padding: 12 } },
          tooltip: { callbacks: { label: (c) => `${c.dataset.label} ${money(c.raw)}` } },
        },
      },
    });
  }

  async function init() {
    try {
      const users = await api("GET", "/api/users/options");
      $("scope-user").innerHTML =
        '<option value="">請選擇…</option>' + users.map((u) => `<option value="${u.id}">${esc(u.name)}${u.isActive ? "" : "（已停用）"}</option>`).join("");
      $("scope-user").value = state.userId;
      // 帳戶選單含停用帳戶（C2）
      const accounts = await api("GET", "/api/accounts");
      $("scope-account").innerHTML = '<option value="">全部帳戶</option>' + accounts.map((a) => `<option value="${a.id}">${accountLabel(a)}</option>`).join("");
    } catch (err) {
      toast(err.message);
    }
    await load();
  }

  $("prev-month").addEventListener("click", () => ((state.month = shift(state.month, -1)), load()));
  $("next-month").addEventListener("click", () => ((state.month = shift(state.month, 1)), load()));
  $("scope").addEventListener("change", (e) => {
    state.scope = e.target.value;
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
  document.querySelectorAll(".pie-btn").forEach((b) =>
    b.addEventListener("click", () => {
      state.pie = b.dataset.pie; // 切換不重新呼叫 API（B6）
      if (data) renderPie();
    })
  );
  $("retry").addEventListener("click", () => void load());
  window.addEventListener("amb:theme", () => data && render());
  window.addEventListener("amb:chat-done", () => void load());

  void init();
})();
