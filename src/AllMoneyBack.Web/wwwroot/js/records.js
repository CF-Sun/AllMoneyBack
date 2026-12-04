// 帳務紀錄：列表／月曆、篩選（含記錄人）、新增／編輯／刪除（只限自己的紀錄）
(function () {
  "use strict";
  const { api, esc, money, pad, today, uuid, toast, ownerLabel, lookupLabel, accountLabel, me } = window.AMB;
  const WEEK = ["日", "一", "二", "三", "四", "五", "六"];
  const TYPE_LABEL = { expense: "支出", income: "收入" };

  const [ty, tm] = today().split("-").map(Number);
  const state = {
    year: ty,
    month: tm,
    view: "list",
    owner: "",
    main: "",
    sub: "",
    account: "", // 帳戶篩選（只在記錄人＝自己時有效，C2）
    accounts: [], // 自己的帳戶（含停用）：[{ id, name, sortOrder, isActive, isDefault }]
    records: [],
    tree: [], // 主／子分類樹（含停用）：[{ id, type, name, sortOrder, isActive, subs: [...] }]
    users: [],
    selectedDay: null,
    loading: true,
  };

  try {
    const saved = localStorage.getItem("amb.view");
    if (saved === "list" || saved === "calendar") state.view = saved;
  } catch {
    /* 無痕模式等情況忽略 */
  }

  const $ = (id) => document.getElementById(id);
  const body = $("records-body");
  const modalRoot = $("modal-root");

  function range() {
    const last = new Date(state.year, state.month, 0).getDate();
    return { from: `${state.year}-${pad(state.month)}-01`, to: `${state.year}-${pad(state.month)}-${pad(last)}` };
  }

  async function loadTree() {
    state.tree = await api("GET", "/api/categories?includeInactive=true");
  }

  async function loadAccounts() {
    state.accounts = await api("GET", "/api/accounts");
  }

  async function loadMeta() {
    const [, users] = await Promise.all([loadTree(), api("GET", "/api/users/options"), loadAccounts()]);
    state.users = users;
    $("f-owner").innerHTML =
      '<option value="">全部人</option>' + users.map((u) => `<option value="${u.id}">${esc(u.name)}${u.isActive ? "" : "（已停用）"}</option>`).join("");
    $("f-main").innerHTML =
      '<option value="">全部主分類</option>' +
      state.tree.map((m) => `<option value="${m.id}">${TYPE_LABEL[m.type]}・${lookupLabel(m)}</option>`).join("");
    renderSubFilter();
    renderAccountFilter();
  }

  // 帳戶篩選：只在記錄人選自己時顯示；切到別人或全部人時重設為「全部帳戶」並隱藏（C2、C3）
  function renderAccountFilter() {
    const el = $("f-account");
    const self = state.owner === String(me);
    if (!self) state.account = "";
    el.classList.toggle("hidden", !self);
    el.innerHTML = '<option value="">全部帳戶</option>' + state.accounts.map((a) => `<option value="${a.id}">${accountLabel(a)}</option>`).join("");
    el.value = state.account;
  }

  // 子分類篩選依主分類連動：選了主分類只列它底下的子分類＋「未選子分類」；沒選主分類列全部（不能選「未選子分類」）
  function renderSubFilter() {
    const main = state.tree.find((m) => String(m.id) === state.main);
    const subs = main
      ? main.subs.map((x) => `<option value="${x.id}">${lookupLabel(x)}</option>`).join("") + '<option value="none">未選子分類</option>'
      : state.tree
          .flatMap((m) => m.subs.map((x) => `<option value="${x.id}">${TYPE_LABEL[m.type]}・${esc(m.name)}／${lookupLabel(x)}</option>`))
          .join("");
    $("f-sub").innerHTML = '<option value="">全部子分類</option>' + subs;
    $("f-sub").value = state.sub;
  }

  async function load() {
    state.loading = true;
    render();
    const { from, to } = range();
    const p = new URLSearchParams({ from, to });
    if (state.owner) p.set("ownerId", state.owner);
    if (state.main) p.set("mainCategoryId", state.main);
    if (state.sub) p.set("subCategoryId", state.sub);
    if (state.account && state.owner === String(me)) p.set("accountId", state.account);
    try {
      const data = await api("GET", `/api/records?${p}`);
      state.records = data.items;
    } catch (err) {
      toast(err.message);
    }
    state.loading = false;
    render();
  }

  function rowHtml(r) {
    const income = r.type === "income";
    const src = r.source === "line" ? " · LINE" : r.source === "web_chat" ? " · 對話" : "";
    const badge = (r.subCategory ? r.subCategory.name : r.mainCategory ? r.mainCategory.name : "").trim().charAt(0) || (income ? "收" : "支");
    return `<div class="record-row flex cursor-pointer items-center gap-3 py-2.5 pl-4 pr-2 transition-colors hover:bg-gray-50 active:bg-gray-100" data-id="${r.id}" role="button" tabindex="0" aria-label="${esc(r.date)} ${esc(r.note || "無備註")} ${TYPE_LABEL[r.type]} ${money(r.amount)}">
      <span class="flex h-10 w-10 shrink-0 items-center justify-center rounded-full text-sm font-semibold ${income ? "bg-green-50 text-green-700" : "bg-red-50 text-red-600"}" aria-hidden="true">${esc(badge)}</span>
      <div class="min-w-0 flex-1">
        <div class="truncate text-[15px] font-medium text-gray-900">${esc(r.note || "（無備註）")}</div>
        <div class="truncate text-xs text-gray-500">${lookupLabel(r.mainCategory)}${r.subCategory ? `／${lookupLabel(r.subCategory)}` : ""} · ${accountLabel(r.account)}${src} · ${ownerLabel(r.owner)}</div>
      </div>
      <div class="shrink-0 text-right text-[15px] font-semibold ${income ? "text-green-600" : "text-gray-900"}">${income ? "+" : "-"}${money(r.amount)}</div>
      ${
        r.canEdit
          ? `<button type="button" class="delete-btn flex h-11 w-11 shrink-0 items-center justify-center rounded-full text-gray-400 transition-colors hover:bg-red-50 hover:text-red-500" aria-label="刪除" data-id="${r.id}">${AMBIcon("trash", "h-[18px] w-[18px]")}</button>`
          : '<span class="w-11 shrink-0"></span>'
      }
    </div>`;
  }

  function rowsCard(rows) {
    return `<div class="divide-y divide-gray-100 overflow-hidden rounded-2xl bg-surface shadow-sm">${rows.map(rowHtml).join("")}</div>`;
  }

  function sum(rows, type) {
    return rows.filter((r) => r.type === type).reduce((s, r) => s + r.amount, 0);
  }

  function render() {
    $("month-label").textContent = `${state.year} 年 ${state.month} 月`;
    document.querySelectorAll(".view-btn").forEach((b) => {
      const on = b.dataset.view === state.view;
      b.className = `view-btn h-9 whitespace-nowrap rounded-full px-3.5 text-sm font-medium transition-colors ${on ? "bg-surface text-gray-900 shadow-sm dark:bg-gray-300" : "text-gray-500 hover:text-gray-700"}`;
      b.setAttribute("aria-pressed", String(on));
    });
    const expense = sum(state.records, "expense");
    const income = sum(state.records, "income");
    $("month-total").innerHTML =
      `<div class="rounded-xl bg-red-50 px-3 py-2.5"><div class="text-xs text-gray-600">本月支出</div><div class="mt-0.5 text-xl font-bold text-red-600">${money(expense)}</div></div>` +
      `<div class="rounded-xl bg-green-50 px-3 py-2.5"><div class="text-xs text-gray-600">本月收入</div><div class="mt-0.5 text-xl font-bold text-green-700">${money(income)}</div></div>`;

    if (state.loading) {
      body.innerHTML = '<div class="py-16 text-center text-gray-400">載入中…</div>';
      return;
    }
    body.innerHTML = state.view === "list" ? listHtml() : calendarHtml();
  }

  function listHtml() {
    if (state.records.length === 0)
      return `<div class="flex flex-col items-center px-6 py-16 text-center text-gray-500">
        <span class="mb-3 flex h-14 w-14 items-center justify-center rounded-full bg-gray-100 text-gray-400">${AMBIcon("inbox", "h-7 w-7")}</span>
        <p class="font-medium text-gray-700">本月尚無紀錄</p>
        <p class="mt-1 text-sm">點右下角「+」新增，或用對話記帳說「今天午餐120」</p></div>`;
    const groups = new Map();
    for (const r of state.records) {
      if (!groups.has(r.date)) groups.set(r.date, []);
      groups.get(r.date).push(r);
    }
    return (
      '<div class="space-y-4">' +
      [...groups.entries()]
        .sort((a, b) => (a[0] > b[0] ? -1 : 1))
        .map(([date, rows]) => {
          const e = sum(rows, "expense");
          const i = sum(rows, "income");
          const wd = WEEK[new Date(date + "T00:00:00").getDay()];
          return `<section>
            <div class="mb-1.5 flex items-baseline justify-between px-2">
              <h3 class="text-[13px] font-semibold text-gray-500">${date}（${wd}）</h3>
              <span class="text-xs text-gray-400">小計 <span class="font-semibold text-red-500">-${money(e)}</span>${
                i > 0 ? ` <span class="ml-1 font-semibold text-green-600">+${money(i)}</span>` : ""
              }</span>
            </div>
            ${rowsCard(rows)}
          </section>`;
        })
        .join("") +
      "</div>"
    );
  }

  function calendarHtml() {
    const days = new Date(state.year, state.month, 0).getDate();
    const first = new Date(state.year, state.month - 1, 1).getDay();
    const byDay = new Map();
    for (const r of state.records) {
      const d = byDay.get(r.date) || { expense: 0, income: 0, count: 0 };
      d.count++;
      if (r.type === "income") d.income += r.amount;
      else d.expense += r.amount;
      byDay.set(r.date, d);
    }
    let cells = "";
    for (let i = 0; i < first; i++) cells += "<div></div>";
    for (let d = 1; d <= days; d++) {
      const date = `${state.year}-${pad(state.month)}-${pad(d)}`;
      const info = byDay.get(date);
      const sel = state.selectedDay === date;
      cells += `<button type="button" class="cal-day flex min-h-16 flex-col items-center rounded-xl border p-1 text-xs transition-colors sm:min-h-20 ${
        sel ? "border-green-600 bg-green-50" : info ? "border-gray-200 bg-surface hover:border-green-300" : "border-transparent bg-surface/60 hover:border-gray-200"
      }" data-date="${date}" aria-pressed="${sel}">
        <span class="font-medium ${sel ? "text-green-700" : "text-gray-600"}">${d}</span>
        ${
          info
            ? `${info.expense > 0 ? `<span class="mt-0.5 w-full truncate text-[10px] font-semibold text-red-500 sm:text-xs">-${money(info.expense)}</span>` : ""}
               ${info.income > 0 ? `<span class="w-full truncate text-[10px] font-semibold text-green-600 sm:text-xs">+${money(info.income)}</span>` : ""}
               <span class="text-[10px] text-gray-400">${info.count} 筆</span>`
            : ""
        }
      </button>`;
    }
    let detail = "";
    if (state.selectedDay) {
      const rows = state.records.filter((r) => r.date === state.selectedDay);
      detail = `<section>
        <h3 class="mb-1.5 px-2 text-[13px] font-semibold text-gray-500">${state.selectedDay} 明細</h3>
        ${rows.length === 0 ? '<p class="rounded-2xl bg-surface p-4 text-sm text-gray-500 shadow-sm">這天沒有紀錄</p>' : rowsCard(rows)}
      </section>`;
    }
    return `<div class="space-y-4"><div>
      <div class="grid grid-cols-7 gap-1 text-center text-xs font-medium text-gray-400">${WEEK.map((w) => `<div class="py-1">${w}</div>`).join("")}</div>
      <div class="grid grid-cols-7 gap-1">${cells}</div>
    </div>${detail}</div>`;
  }

  // ===== 表單 =====
  function mainsOf(type, keepId) {
    // 只列該形式啟用中的主分類；編輯舊紀錄時，原值已停用仍以「名稱（已停用）」顯示並保持選取（D21、X9）
    return state.tree
      .filter((m) => m.type === type && (m.isActive || m.id === keepId))
      .sort((a, b) => a.sortOrder - b.sortOrder || a.id - b.id);
  }

  function openForm(rec) {
    const readOnly = rec && !rec.canEdit;
    const idemKey = rec ? null : uuid(); // 開表單時產生，儲存失敗重試沿用同一個 key
    const f = {
      date: rec ? rec.date : today(),
      amount: rec ? String(rec.amount) : "",
      type: rec ? rec.type : "expense",
      mainId: rec ? rec.mainCategory.id : null,
      subId: rec && rec.subCategory ? rec.subCategory.id : null,
      note: rec ? rec.note || "" : "",
      // 新增預帶預設帳戶（B1）；編輯帶原帳戶
      accountId: rec ? rec.account.id : (state.accounts.find((a) => a.isDefault) || state.accounts.find((a) => a.isActive))?.id ?? null,
    };
    const originalAccount = rec ? rec.account : null;
    const original = { type: f.type, mainId: f.mainId, sub: rec ? rec.subCategory : null };
    if (!rec) f.mainId = mainsOf(f.type, null)[0]?.id ?? null;

    function mainOptions() {
      const keep = f.type === original.type ? original.mainId : null;
      return mainsOf(f.type, keep)
        .map((m) => `<option value="${m.id}" ${m.id === f.mainId ? "selected" : ""}>${lookupLabel(m)}</option>`)
        .join("");
    }

    // 子分類：只列「本身啟用且主分類啟用」的；原值（同一主分類）即使停用也保留（X10）；沒有可選項目時停用欄位並顯示「無子分類」（X11）
    function subChoices() {
      const main = state.tree.find((m) => m.id === f.mainId);
      const list = main && main.isActive ? main.subs.filter((x) => x.isActive).sort((a, b) => a.sortOrder - b.sortOrder || a.id - b.id) : [];
      const keep = original.sub && f.mainId === original.mainId && !list.some((x) => x.id === original.sub.id) ? original.sub : null;
      return keep ? [keep, ...list] : list;
    }

    function subOptions() {
      const list = subChoices();
      if (list.length === 0) return '<option value="">無子分類</option>';
      return (
        `<option value="" ${f.subId == null ? "selected" : ""}>不選</option>` +
        list.map((x) => `<option value="${x.id}" ${x.id === f.subId ? "selected" : ""}>${lookupLabel(x)}</option>`).join("")
      );
    }

    // 帳戶：只列自己啟用中的，依排序；編輯時原帳戶已停用仍以「名稱（已停用）」顯示並保持選取（B2）
    function accountOptions() {
      const list = state.accounts.filter((a) => a.isActive).sort((a, b) => a.sortOrder - b.sortOrder || a.id - b.id);
      const keep = originalAccount && !list.some((a) => a.id === originalAccount.id) ? [originalAccount] : [];
      const all = [...keep, ...list];
      if (all.length === 0) return '<option value="">（沒有可用的帳戶）</option>';
      return all.map((a) => `<option value="${a.id}" ${a.id === f.accountId ? "selected" : ""}>${accountLabel(a)}</option>`).join("");
    }

    function refreshSelects() {
      form.mainCategoryId.innerHTML = mainOptions();
      form.subCategoryId.innerHTML = subOptions();
      form.subCategoryId.disabled = subChoices().length === 0;
    }

    const dis = readOnly ? "disabled" : "";
    modalRoot.innerHTML = `<div class="modal scrim-in fixed inset-0 z-50 flex items-end justify-center bg-black/50 sm:items-center sm:px-4">
      <form class="sheet-in sheet-pad max-h-[92dvh] w-full max-w-md overflow-y-auto rounded-t-3xl bg-surface px-5 pt-3 shadow-xl sm:rounded-2xl sm:p-6" role="dialog" aria-modal="true" aria-labelledby="form-title" novalidate>
        <div class="mx-auto mb-3 h-1.5 w-10 rounded-full bg-gray-300 sm:hidden" aria-hidden="true"></div>
        <h2 id="form-title" class="mb-1 text-lg font-bold">${readOnly ? "紀錄明細" : rec ? "編輯紀錄" : "新增紀錄"}</h2>
        ${rec ? `<p class="mb-4 text-xs text-gray-400">記錄人：${ownerLabel(rec.owner)}${readOnly ? "（只能檢視，不能修改別人的紀錄）" : ""}</p>` : '<div class="mb-4"></div>'}
        <div class="space-y-4">
          <div class="grid grid-cols-2 gap-3">
            <div><label class="mb-1 block text-sm font-medium text-gray-600">日期</label>
              <input type="date" name="date" value="${esc(f.date)}" required ${dis} class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none" /></div>
            <div><label class="mb-1 block text-sm font-medium text-gray-600">金額（元）</label>
              <input type="number" name="amount" inputmode="numeric" min="1" max="99999999" step="1" value="${esc(f.amount)}" placeholder="0" required ${dis}
                class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-right text-lg font-semibold focus:border-green-500 focus:outline-none" /></div>
          </div>
          <div><label class="mb-1 block text-sm font-medium text-gray-600">形式</label>
            <div class="flex gap-1 rounded-xl bg-gray-100 p-1" role="group" aria-label="形式">
              ${["expense", "income"]
                .map(
                  (t) =>
                    `<button type="button" data-type="${t}" ${dis} aria-pressed="${f.type === t}" class="type-btn h-10 flex-1 rounded-lg text-sm font-semibold transition-colors ${
                      f.type === t ? (t === "expense" ? "bg-red-500 text-white" : "bg-green-600 text-white") : "text-gray-600"
                    }">${TYPE_LABEL[t]}</button>`
                )
                .join("")}
            </div></div>
          <div class="grid grid-cols-2 gap-3">
            <div><label class="mb-1 block text-sm font-medium text-gray-600">主分類</label>
              <select name="mainCategoryId" ${dis} class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none">${mainOptions()}</select></div>
            <div><label class="mb-1 block text-sm font-medium text-gray-600">子分類</label>
              <select name="subCategoryId" ${dis || (subChoices().length === 0 ? "disabled" : "")} class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none disabled:text-gray-400">${subOptions()}</select></div>
          </div>
          <div><label class="mb-1 block text-sm font-medium text-gray-600">帳戶</label>
            <select name="accountId" ${dis} class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none">${accountOptions()}</select></div>
          <div><label class="mb-1 block text-sm font-medium text-gray-600">備註</label>
            <input type="text" name="note" maxlength="200" value="${esc(f.note)}" placeholder="如：午餐、電費" ${dis}
              class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none" /></div>
        </div>
        <p class="form-error mt-3 hidden text-sm text-red-600"></p>
        <div class="mt-6 flex gap-3">
          <button type="button" class="cancel-btn h-12 flex-1 rounded-xl bg-gray-100 font-medium text-gray-700 hover:bg-gray-200">${readOnly ? "關閉" : "取消"}</button>
          ${readOnly ? "" : '<button type="submit" class="save-btn pressable h-12 flex-1 rounded-xl bg-green-600 font-semibold text-white hover:bg-green-700 disabled:opacity-50">儲存</button>'}
        </div>
      </form></div>`;

    const modal = modalRoot.querySelector(".modal");
    const form = modal.querySelector("form");
    const close = () => (modalRoot.innerHTML = "");
    modal.addEventListener("click", (e) => e.target === modal && close());
    form.querySelector(".cancel-btn").addEventListener("click", close);
    if (!readOnly && !rec) form.amount.focus();
    if (readOnly) return;

    form.querySelectorAll(".type-btn").forEach((b) =>
      b.addEventListener("click", () => {
        if (f.type === b.dataset.type) return;
        f.type = b.dataset.type;
        // 換形式時主分類與子分類都清空，並帶入該形式的第一個主分類（C5）
        f.mainId = mainsOf(f.type, null)[0]?.id ?? null;
        f.subId = null;
        form.querySelectorAll(".type-btn").forEach((x) => {
          const on = x.dataset.type === f.type;
          x.className = `type-btn h-10 flex-1 rounded-lg text-sm font-semibold transition-colors ${
            on ? (x.dataset.type === "expense" ? "bg-red-500 text-white" : "bg-green-600 text-white") : "text-gray-600"
          }`;
          x.setAttribute("aria-pressed", String(on));
        });
        refreshSelects();
      })
    );

    // 換主分類時子分類清空（C5）
    form.mainCategoryId.addEventListener("change", () => {
      f.mainId = Number(form.mainCategoryId.value) || null;
      f.subId = null;
      form.subCategoryId.innerHTML = subOptions();
      form.subCategoryId.disabled = subChoices().length === 0;
    });
    form.subCategoryId.addEventListener("change", () => (f.subId = Number(form.subCategoryId.value) || null));
    form.accountId.addEventListener("change", () => (f.accountId = Number(form.accountId.value) || null));

    form.addEventListener("submit", async (e) => {
      e.preventDefault();
      const errEl = form.querySelector(".form-error");
      const amount = parseInt(form.amount.value, 10);
      if (!Number.isInteger(amount) || amount <= 0) {
        errEl.textContent = "請輸入正整數金額";
        errEl.classList.remove("hidden");
        return;
      }
      if (!form.mainCategoryId.value) {
        errEl.textContent = "請選擇主分類（若清單是空的，請管理員先到「分類維護」新增）";
        errEl.classList.remove("hidden");
        return;
      }
      if (!form.accountId.value) {
        errEl.textContent = "請選擇帳戶";
        errEl.classList.remove("hidden");
        return;
      }
      const payload = {
        date: form.date.value,
        amount,
        type: f.type,
        mainCategoryId: Number(form.mainCategoryId.value),
        subCategoryId: form.subCategoryId.value ? Number(form.subCategoryId.value) : null,
        accountId: Number(form.accountId.value),
        note: form.note.value.trim() || null,
      };
      const btn = form.querySelector(".save-btn");
      btn.disabled = true;
      btn.textContent = "儲存中…";
      try {
        if (rec) await api("PUT", `/api/records/${rec.id}`, { ...payload, version: rec.version });
        else await api("POST", "/api/records", payload, { "Idempotency-Key": idemKey });
        close();
        toast("已儲存 ✓");
        void load();
      } catch (err) {
        errEl.textContent = err.message;
        if (err.code === "LOOKUP_INACTIVE_OR_TYPE_MISMATCH" || err.code === "SUBCATEGORY_MISMATCH") {
          // 表單開著時分類被停用或改動（X12）：重新載入分類樹讓使用者重選
          errEl.textContent = "主分類或子分類已停用或已變更，請重新選擇";
          await loadTree().catch(() => {});
          if (!state.tree.some((m) => m.id === f.mainId)) f.mainId = mainsOf(f.type, null)[0]?.id ?? null;
          if (!subChoices().some((x) => x.id === f.subId)) f.subId = null;
          refreshSelects();
        }
        if (err.code === "ACCOUNT_INACTIVE" || err.code === "ACCOUNT_INVALID") {
          // 表單開著時帳戶被停用或刪除（X8）：重新載入帳戶清單讓使用者重選
          await loadAccounts().catch(() => {});
          if (!state.accounts.some((a) => a.id === f.accountId && (a.isActive || a.id === originalAccount?.id)))
            f.accountId = (state.accounts.find((a) => a.isDefault) || {}).id ?? null;
          form.accountId.innerHTML = accountOptions();
        }
        errEl.classList.remove("hidden");
        btn.disabled = false;
        btn.textContent = "儲存";
      }
    });
  }

  function confirmDelete(rec) {
    modalRoot.innerHTML = `<div class="modal scrim-in fixed inset-0 z-50 flex items-end justify-center bg-black/50 sm:items-center sm:px-4">
      <div class="sheet-in sheet-pad w-full max-w-sm rounded-t-3xl bg-surface px-6 pt-6 shadow-xl sm:rounded-2xl" role="alertdialog" aria-modal="true" aria-labelledby="del-title">
        <h2 id="del-title" class="text-lg font-bold">確認刪除？</h2>
        <p class="mt-2 text-sm text-gray-600">${esc(rec.date)} ${esc(rec.note || "（無備註）")} ${money(rec.amount)}<br />刪除後 30 天內可於「垃圾桶」復原。</p>
        <div class="mt-5 flex gap-3">
          <button type="button" class="cancel-btn h-12 flex-1 rounded-xl bg-gray-100 font-medium text-gray-700 hover:bg-gray-200">取消</button>
          <button type="button" class="ok-btn pressable h-12 flex-1 rounded-xl bg-red-500 font-semibold text-white hover:bg-red-600">刪除</button>
        </div>
      </div></div>`;
    const modal = modalRoot.querySelector(".modal");
    const close = () => (modalRoot.innerHTML = "");
    modal.addEventListener("click", (e) => e.target === modal && close());
    modal.querySelector(".cancel-btn").addEventListener("click", close);
    modal.querySelector(".ok-btn").addEventListener("click", async () => {
      try {
        await api("DELETE", `/api/records/${rec.id}`);
        toast("已移到垃圾桶");
      } catch (err) {
        toast(err.message);
      }
      close();
      void load();
    });
  }

  // ===== 事件 =====
  function shiftMonth(delta) {
    const d = new Date(state.year, state.month - 1 + delta, 1);
    state.year = d.getFullYear();
    state.month = d.getMonth() + 1;
    state.selectedDay = null;
    void load();
  }

  $("prev-month").addEventListener("click", () => shiftMonth(-1));
  $("next-month").addEventListener("click", () => shiftMonth(1));
  document.querySelectorAll(".view-btn").forEach((b) =>
    b.addEventListener("click", () => {
      state.view = b.dataset.view;
      try {
        localStorage.setItem("amb.view", state.view);
      } catch {
        /* ignore */
      }
      render();
    })
  );
  $("f-owner").addEventListener("change", (e) => {
    state.owner = e.target.value;
    renderAccountFilter();
    void load();
  });
  $("f-account").addEventListener("change", (e) => ((state.account = e.target.value), load()));
  $("f-main").addEventListener("change", (e) => {
    state.main = e.target.value;
    state.sub = "";
    renderSubFilter();
    void load();
  });
  $("f-sub").addEventListener("change", (e) => ((state.sub = e.target.value), load()));
  $("add-btn").addEventListener("click", () => openForm(null));

  body.addEventListener("click", (e) => {
    const del = e.target.closest(".delete-btn");
    if (del) {
      e.stopPropagation();
      const rec = state.records.find((r) => r.id === del.dataset.id);
      if (rec && rec.canEdit) confirmDelete(rec);
      return;
    }
    const row = e.target.closest(".record-row");
    if (row) {
      const rec = state.records.find((r) => r.id === row.dataset.id);
      if (rec) openForm(rec);
      return;
    }
    const day = e.target.closest(".cal-day");
    if (day) {
      state.selectedDay = state.selectedDay === day.dataset.date ? null : day.dataset.date;
      render();
    }
  });

  document.addEventListener("keydown", (e) => e.key === "Escape" && (modalRoot.innerHTML = ""));
  body.addEventListener("keydown", (e) => {
    if ((e.key === "Enter" || e.key === " ") && e.target.classList?.contains("record-row")) {
      e.preventDefault();
      e.target.click();
    }
  });
  window.addEventListener("amb:chat-done", () => void load());

  loadMeta()
    .catch((err) => toast(err.message))
    .finally(() => void load());
})();
