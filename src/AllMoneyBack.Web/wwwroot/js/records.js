// 帳務紀錄：列表／月曆、篩選（含記錄人）、新增／編輯／刪除（只限自己的紀錄）
(function () {
  "use strict";
  const { api, esc, money, pad, today, uuid, toast, ownerLabel, lookupLabel, accountLabel, transferLabel, me } = window.AMB;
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
    transfers: [], // [新增] V006：自己的轉帳（只在 showTransfers() 時載入）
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

  // [新增] V006 轉帳顯示條件集中在這裡（SA 帳戶餘額與轉帳 2.5、P3、Q1）：
  // 記錄人是自己或全部人（只顯示自己的轉帳，別人的永遠不顯示），而且沒有選主分類或子分類（轉帳沒有分類）
  function showTransfers() {
    return (state.owner === "" || state.owner === String(me)) && !state.main && !state.sub;
  }

  async function loadTransfers() {
    if (!showTransfers()) return [];
    const { from, to } = range();
    const p = new URLSearchParams({ from, to });
    if (state.account && state.owner === String(me)) p.set("accountId", state.account);
    return (await api("GET", `/api/transfers?${p}`)).items;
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
      const [data, transfers] = await Promise.all([api("GET", `/api/records?${p}`), loadTransfers()]);
      state.records = data.items;
      state.transfers = transfers;
    } catch (err) {
      toast(err.message);
    }
    state.loading = false;
    render();
  }

  // [新增] V007：來源副標；固定收支加 arrow-path 圖示（L1）
  function sourceLabel(source) {
    if (source === "line") return " · LINE";
    if (source === "web_chat") return " · 對話";
    if (source === "recurring") return ` · <span class="inline-flex items-center gap-0.5 align-middle">${AMBIcon("arrow-path", "h-3 w-3")}固定</span>`;
    // [新增] V008：LINE 照片（US-64，D116）
    if (source === "line_photo") return ` · <span class="inline-flex items-center gap-0.5 align-middle">${AMBIcon("camera", "h-3 w-3")}LINE 照片</span>`;
    return "";
  }

  // [新增] V008：詳情的照片來源與發票號碼（發票號碼只有本人的紀錄才有值，D117）
  function photoNoteHtml(item) {
    if (!item || item.source !== "line_photo") return "";
    const inv = item.invoiceNumber ? `<span class="block">發票號碼 ${esc(item.invoiceNumber)}</span>` : "";
    return `<p class="mt-2 flex items-start gap-1.5 text-sm text-gray-500">${AMBIcon("camera", "mt-0.5 h-4 w-4 shrink-0 text-gray-400")}<span><span class="block">LINE 照片記帳</span>${inv}</span></p>`;
  }

  // [新增] V007：本人詳情的固定收支說明（L2、Q3）；別人的紀錄不顯示（L3）
  function recurringNoteHtml(item) {
    if (!item || item.source !== "recurring") return "";
    const body = item.recurring
      ? `固定收支自動記帳：${esc(item.recurring.name)}<a href="/settings#recurring-${encodeURIComponent(item.recurring.id)}" class="ml-1 font-medium text-green-700 underline underline-offset-2">前往設定</a>`
      : "固定收支自動記帳（設定已刪除）";
    return `<p class="mb-4 flex items-center gap-1.5 rounded-xl bg-gray-50 p-3 text-sm text-gray-600">${AMBIcon("arrow-path", "h-4 w-4 shrink-0 text-gray-400")}<span>${body}</span></p>`;
  }

  function rowHtml(r) {
    const income = r.type === "income";
    const src = sourceLabel(r.source); // [調整] V007：固定收支 → 「· 固定」（L1）
    const badge = (r.subCategory ? r.subCategory.name : r.mainCategory ? r.mainCategory.name : "").trim().charAt(0) || (income ? "收" : "支");
    return `<div class="record-row flex cursor-pointer items-center gap-3 py-2.5 pl-4 pr-2 transition-colors hover:bg-gray-50 active:bg-gray-100" data-id="${r.id}" role="button" tabindex="0" aria-label="${esc(r.date)} ${esc(r.note || "無備註")} ${TYPE_LABEL[r.type]} ${money(r.amount)}">
      <span class="flex h-10 w-10 shrink-0 items-center justify-center rounded-full text-sm font-semibold ${income ? "bg-green-50 text-green-700" : "bg-red-50 text-red-600"}" aria-hidden="true">${esc(badge)}</span>
      <div class="min-w-0 flex-1">
        <div class="truncate text-[15px] font-medium text-gray-900">${esc(r.note || "（無備註）")}</div>
        <div class="truncate text-xs text-gray-500">${r.transferId ? "轉帳手續費 · " : ""}${lookupLabel(r.mainCategory)}${r.subCategory ? `／${lookupLabel(r.subCategory)}` : ""} · ${accountLabel(r.account)}${src} · ${ownerLabel(r.owner)}</div>
      </div>
      <div class="shrink-0 text-right text-[15px] font-semibold ${income ? "text-green-600" : "text-gray-900"}">${income ? "+" : "-"}${money(r.amount)}</div>
      ${
        r.canEdit && !r.transferId
          ? `<button type="button" class="delete-btn flex h-11 w-11 shrink-0 items-center justify-center rounded-full text-gray-400 transition-colors hover:bg-red-50 hover:text-red-500" aria-label="刪除" data-id="${r.id}">${AMBIcon("trash", "h-[18px] w-[18px]")}</button>`
          : '<span class="w-11 shrink-0"></span>'
      }
    </div>`;
  }

  // [新增] V006 轉帳列（P1）：⇄ 圖示、中性灰色、標題「郵局 → 現金」、金額不加正負號；選了帳戶時標「轉出／轉入」
  function transferRowHtml(t) {
    const dir = t.direction === "in" ? " · 轉入" : t.direction === "out" ? " · 轉出" : "";
    const src = sourceLabel(t.source); // [調整] V007（L1）
    const fee = t.fee ? ` · 手續費 ${money(t.fee.amount)}` : "";
    return `<div class="transfer-row flex cursor-pointer items-center gap-3 py-2.5 pl-4 pr-2 transition-colors hover:bg-gray-50 active:bg-gray-100" data-tid="${t.id}" role="button" tabindex="0" aria-label="${esc(t.date)} 轉帳 ${esc(t.fromAccount.name)} 到 ${esc(t.toAccount.name)} ${money(t.amount)}">
      <span class="flex h-10 w-10 shrink-0 items-center justify-center rounded-full bg-gray-100 text-gray-500" aria-hidden="true">${AMBIcon("arrows-right-left", "h-[18px] w-[18px]")}</span>
      <div class="min-w-0 flex-1">
        <div class="truncate text-[15px] font-medium text-gray-900">${transferLabel(t)}</div>
        <div class="truncate text-xs text-gray-500">轉帳${dir}${fee}${t.note ? ` · ${esc(t.note)}` : ""}${src}</div>
      </div>
      <div class="shrink-0 text-right text-[15px] font-semibold text-gray-500">${money(t.amount)}</div>
      <button type="button" class="transfer-delete-btn flex h-11 w-11 shrink-0 items-center justify-center rounded-full text-gray-400 transition-colors hover:bg-red-50 hover:text-red-500" aria-label="刪除轉帳" data-tid="${t.id}">${AMBIcon("trash", "h-[18px] w-[18px]")}</button>
    </div>`;
  }

  // 收支紀錄與轉帳合併顯示：同一天依建立時間新到舊
  function rowsCard(rows, transfers = []) {
    const items = [...rows.map((r) => ({ k: "r", t: r.createdAt, v: r })), ...transfers.map((t) => ({ k: "t", t: t.createdAt, v: t }))].sort((a, b) =>
      a.t > b.t ? -1 : a.t < b.t ? 1 : 0
    );
    return `<div class="divide-y divide-gray-100 overflow-hidden rounded-2xl bg-surface shadow-sm">${items
      .map((i) => (i.k === "r" ? rowHtml(i.v) : transferRowHtml(i.v)))
      .join("")}</div>`;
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
    if (state.records.length === 0 && state.transfers.length === 0)
      return `<div class="flex flex-col items-center px-6 py-16 text-center text-gray-500">
        <span class="mb-3 flex h-14 w-14 items-center justify-center rounded-full bg-gray-100 text-gray-400">${AMBIcon("inbox", "h-7 w-7")}</span>
        <p class="font-medium text-gray-700">本月尚無紀錄</p>
        <p class="mt-1 text-sm">點右下角「+」新增，或用對話記帳說「今天午餐120」</p></div>`;
    const groups = new Map();
    const group = (d) => {
      if (!groups.has(d)) groups.set(d, { rows: [], transfers: [] });
      return groups.get(d);
    };
    for (const r of state.records) group(r.date).rows.push(r);
    for (const t of state.transfers) group(t.date).transfers.push(t);
    return (
      '<div class="space-y-4">' +
      [...groups.entries()]
        .sort((a, b) => (a[0] > b[0] ? -1 : 1))
        .map(([date, { rows, transfers }]) => {
          // 轉帳不算進當日小計（P1）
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
            ${rowsCard(rows, transfers)}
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
    const transfersByDay = new Map();
    for (const t of state.transfers) transfersByDay.set(t.date, (transfersByDay.get(t.date) || 0) + 1);
    let cells = "";
    for (let i = 0; i < first; i++) cells += "<div></div>";
    for (let d = 1; d <= days; d++) {
      const date = `${state.year}-${pad(state.month)}-${pad(d)}`;
      const info = byDay.get(date);
      const tn = transfersByDay.get(date) || 0;
      const sel = state.selectedDay === date;
      cells += `<button type="button" class="cal-day flex min-h-16 flex-col items-center rounded-xl border p-1 text-xs transition-colors sm:min-h-20 ${
        sel ? "border-green-600 bg-green-50" : info || tn ? "border-gray-200 bg-surface hover:border-green-300" : "border-transparent bg-surface/60 hover:border-gray-200"
      }" data-date="${date}" aria-pressed="${sel}">
        <span class="font-medium ${sel ? "text-green-700" : "text-gray-600"}">${d}</span>
        ${
          info
            ? `${info.expense > 0 ? `<span class="mt-0.5 w-full truncate text-[10px] font-semibold text-red-500 sm:text-xs">-${money(info.expense)}</span>` : ""}
               ${info.income > 0 ? `<span class="w-full truncate text-[10px] font-semibold text-green-600 sm:text-xs">+${money(info.income)}</span>` : ""}
               <span class="text-[10px] text-gray-400">${info.count} 筆</span>`
            : ""
        }${tn ? `<span class="text-[10px] text-gray-400">轉帳 ${tn}</span>` : ""}
      </button>`;
    }
    let detail = "";
    if (state.selectedDay) {
      const rows = state.records.filter((r) => r.date === state.selectedDay);
      const trs = state.transfers.filter((t) => t.date === state.selectedDay);
      detail = `<section>
        <h3 class="mb-1.5 px-2 text-[13px] font-semibold text-gray-500">${state.selectedDay} 明細</h3>
        ${rows.length + trs.length === 0 ? '<p class="rounded-2xl bg-surface p-4 text-sm text-gray-500 shadow-sm">這天沒有紀錄</p>' : rowsCard(rows, trs)}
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

  function openForm(rec, initType) {
    const readOnly = rec && !rec.canEdit;
    const feeLocked = !!(rec && rec.transferId && rec.canEdit); // [新增] V006 手續費紀錄：金額、日期、形式、帳戶唯讀（P4、D70）
    const idemKey = rec ? null : uuid(); // 開表單時產生，儲存失敗重試沿用同一個 key
    const f = {
      date: rec ? rec.date : today(),
      amount: rec ? String(rec.amount) : "",
      type: rec ? rec.type : initType || "expense",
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
    const lock = readOnly || feeLocked ? "disabled" : "";
    // 新增時表單上方切換「支出／收入／轉帳」（5.7）；轉帳會換成轉帳表單
    const typeChoices = rec ? ["expense", "income"] : ["expense", "income", "transfer"];
    modalRoot.innerHTML = `<div class="modal scrim-in fixed inset-0 z-50 flex items-end justify-center bg-black/50 sm:items-center sm:px-4">
      <form class="sheet-in sheet-pad max-h-[92dvh] w-full max-w-md overflow-y-auto rounded-t-3xl bg-surface px-5 pt-3 shadow-xl sm:rounded-2xl sm:p-6" role="dialog" aria-modal="true" aria-labelledby="form-title" novalidate>
        <div class="mx-auto mb-3 h-1.5 w-10 rounded-full bg-gray-300 sm:hidden" aria-hidden="true"></div>
        <h2 id="form-title" class="mb-1 text-lg font-bold">${readOnly ? "紀錄明細" : rec ? "編輯紀錄" : "新增紀錄"}</h2>
        ${rec ? `<p class="mb-4 text-xs text-gray-400">記錄人：${ownerLabel(rec.owner)}${readOnly ? "（只能檢視，不能修改別人的紀錄）" : ""}</p>` : '<div class="mb-4"></div>'}
        ${rec && !readOnly ? recurringNoteHtml(rec) : ""}
        ${feeLocked ? '<p class="mb-4 rounded-xl bg-gray-50 p-3 text-sm text-gray-600">這筆是轉帳手續費：金額、日期、帳戶請到轉帳修改。<button type="button" class="goto-transfer ml-1 font-medium text-green-700 underline underline-offset-2">到轉帳修改</button></p>' : ""}
        <div class="space-y-4">
          <div class="grid grid-cols-2 gap-3">
            <div><label class="mb-1 block text-sm font-medium text-gray-600">日期</label>
              <input type="date" name="date" value="${esc(f.date)}" required ${lock} class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none" /></div>
            <div><label class="mb-1 block text-sm font-medium text-gray-600">金額（元）</label>
              <input type="number" name="amount" inputmode="numeric" min="1" max="99999999" step="1" value="${esc(f.amount)}" placeholder="0" required ${lock}
                class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-right text-lg font-semibold focus:border-green-500 focus:outline-none" /></div>
          </div>
          <div><label class="mb-1 block text-sm font-medium text-gray-600">形式</label>
            <div class="flex gap-1 rounded-xl bg-gray-100 p-1" role="group" aria-label="形式">
              ${typeChoices
                .map(
                  (t) =>
                    `<button type="button" data-type="${t}" ${lock} aria-pressed="${f.type === t}" class="type-btn h-10 flex-1 rounded-lg text-sm font-semibold transition-colors ${
                      f.type === t ? (t === "expense" ? "bg-red-500 text-white" : "bg-green-600 text-white") : "text-gray-600"
                    }">${t === "transfer" ? "轉帳" : TYPE_LABEL[t]}</button>`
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
            <select name="accountId" ${lock} class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none">${accountOptions()}</select></div>
          <div><label class="mb-1 block text-sm font-medium text-gray-600">備註</label>
            <input type="text" name="note" maxlength="200" value="${esc(f.note)}" placeholder="如：午餐、電費" ${dis}
              class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none" />
            ${photoNoteHtml(rec)}</div>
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

    form.querySelector(".goto-transfer")?.addEventListener("click", () => void openTransferById(rec.transferId, rec.date));

    form.querySelectorAll(".type-btn").forEach((b) =>
      b.addEventListener("click", () => {
        if (b.dataset.type === "transfer") return openTransferForm(null);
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

  // ===== [新增] V006 轉帳表單（SA 帳戶餘額與轉帳 T1～T4、T8）=====
  async function openTransferById(id, date) {
    let t = state.transfers.find((x) => x.id === id);
    if (!t) {
      try {
        const p = new URLSearchParams({ from: date, to: date });
        t = (await api("GET", `/api/transfers?${p}`)).items.find((x) => x.id === id);
      } catch (err) {
        toast(err.message);
        return;
      }
    }
    if (t) openTransferForm(t);
    else toast("找不到該筆轉帳");
  }

  function openTransferForm(tr) {
    const idemKey = tr ? null : uuid();
    const orig = tr ? { from: tr.fromAccount, to: tr.toAccount } : { from: null, to: null };
    const defaultAccount = (state.accounts.find((a) => a.isDefault) || state.accounts.find((a) => a.isActive))?.id ?? null;
    const f = {
      fromId: tr ? tr.fromAccount.id : defaultAccount, // 轉出預帶預設帳戶、轉入空白（T8）
      toId: tr ? tr.toAccount.id : null,
    };

    // 每一邊：啟用中的帳戶＋同一邊原本的停用帳戶（T3）；排除另一邊已選的帳戶（互斥，X1）
    function options(side) {
      const keep = orig[side];
      const other = side === "from" ? f.toId : f.fromId;
      const list = state.accounts.filter((a) => a.isActive).sort((a, b) => a.sortOrder - b.sortOrder || a.id - b.id);
      const all = keep && !list.some((a) => a.id === keep.id) ? [keep, ...list] : list;
      const cur = side === "from" ? f.fromId : f.toId;
      return (
        `<option value="" ${cur == null ? "selected" : ""}>請選擇</option>` +
        all
          .filter((a) => a.id !== other)
          .map((a) => `<option value="${a.id}" ${a.id === cur ? "selected" : ""}>${accountLabel(a)}</option>`)
          .join("")
      );
    }

    const input = "w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none";
    modalRoot.innerHTML = `<div class="modal scrim-in fixed inset-0 z-50 flex items-end justify-center bg-black/50 sm:items-center sm:px-4">
      <form class="sheet-in sheet-pad max-h-[92dvh] w-full max-w-md overflow-y-auto rounded-t-3xl bg-surface px-5 pt-3 shadow-xl sm:rounded-2xl sm:p-6" role="dialog" aria-modal="true" aria-labelledby="tform-title" novalidate>
        <div class="mx-auto mb-3 h-1.5 w-10 rounded-full bg-gray-300 sm:hidden" aria-hidden="true"></div>
        <h2 id="tform-title" class="mb-4 text-lg font-bold">${tr ? "編輯轉帳" : "新增轉帳"}</h2>
        ${recurringNoteHtml(tr)}
        <div class="space-y-4">
          ${
            tr
              ? ""
              : `<div class="flex gap-1 rounded-xl bg-gray-100 p-1" role="group" aria-label="形式">
              <button type="button" data-type="expense" class="switch-btn h-10 flex-1 rounded-lg text-sm font-semibold text-gray-600">支出</button>
              <button type="button" data-type="income" class="switch-btn h-10 flex-1 rounded-lg text-sm font-semibold text-gray-600">收入</button>
              <button type="button" aria-pressed="true" class="h-10 flex-1 rounded-lg bg-gray-600 text-sm font-semibold text-white">轉帳</button>
            </div>`
          }
          <div class="grid grid-cols-2 gap-3">
            <div><label class="mb-1 block text-sm font-medium text-gray-600" for="t-date">日期</label>
              <input id="t-date" type="date" name="date" value="${esc(tr ? tr.date : today())}" required class="${input}" /></div>
            <div><label class="mb-1 block text-sm font-medium text-gray-600" for="t-amount">金額（元）</label>
              <input id="t-amount" type="number" name="amount" inputmode="numeric" min="1" max="99999999" step="1" value="${tr ? tr.amount : ""}" placeholder="0" required
                class="${input} text-right text-lg font-semibold" /></div>
          </div>
          <div class="grid grid-cols-2 gap-3">
            <div><label class="mb-1 block text-sm font-medium text-gray-600" for="t-from">轉出帳戶</label>
              <select id="t-from" name="fromAccountId" class="${input}">${options("from")}</select></div>
            <div><label class="mb-1 block text-sm font-medium text-gray-600" for="t-to">轉入帳戶</label>
              <select id="t-to" name="toAccountId" class="${input}">${options("to")}</select></div>
          </div>
          <div><label class="mb-1 block text-sm font-medium text-gray-600" for="t-fee">手續費（選填）</label>
            <input id="t-fee" type="number" name="fee" inputmode="numeric" min="0" max="99999999" step="1" value="${tr && tr.fee ? tr.fee.amount : ""}" placeholder="0"
              class="${input} text-right" />
            <p class="mt-1 text-xs text-gray-400">有填時會另記一筆支出（主分類「其他」），從轉出帳戶扣</p></div>
          <div><label class="mb-1 block text-sm font-medium text-gray-600" for="t-note">備註</label>
            <input id="t-note" type="text" name="note" maxlength="200" value="${esc(tr ? tr.note || "" : "")}" placeholder="如：提款、繳信用卡" class="${input}" /></div>
        </div>
        <p class="form-error mt-3 hidden text-sm text-red-600"></p>
        <div class="mt-6 flex gap-3">
          <button type="button" class="cancel-btn h-12 flex-1 rounded-xl bg-gray-100 font-medium text-gray-700 hover:bg-gray-200">取消</button>
          <button type="submit" class="save-btn pressable h-12 flex-1 rounded-xl bg-green-600 font-semibold text-white hover:bg-green-700 disabled:opacity-50">儲存</button>
        </div>
        ${tr ? '<button type="button" class="tdel-btn mt-3 h-11 w-full rounded-xl text-sm font-medium text-red-600 hover:bg-red-50">刪除這筆轉帳</button>' : ""}
      </form></div>`;

    const modal = modalRoot.querySelector(".modal");
    const form = modal.querySelector("form");
    const close = () => (modalRoot.innerHTML = "");
    modal.addEventListener("click", (e) => e.target === modal && close());
    form.querySelector(".cancel-btn").addEventListener("click", close);
    form.querySelectorAll(".switch-btn").forEach((b) => b.addEventListener("click", () => openForm(null, b.dataset.type)));
    form.querySelector(".tdel-btn")?.addEventListener("click", () => confirmDeleteTransfer(tr));
    if (!tr) form.amount.focus();

    const refresh = () => {
      form.fromAccountId.innerHTML = options("from");
      form.toAccountId.innerHTML = options("to");
    };
    form.fromAccountId.addEventListener("change", () => ((f.fromId = Number(form.fromAccountId.value) || null), refresh()));
    form.toAccountId.addEventListener("change", () => ((f.toId = Number(form.toAccountId.value) || null), refresh()));

    form.addEventListener("submit", async (e) => {
      e.preventDefault();
      const errEl = form.querySelector(".form-error");
      const fail = (msg) => {
        errEl.textContent = msg;
        errEl.classList.remove("hidden");
      };
      const amount = parseInt(form.amount.value, 10);
      const fee = form.fee.value.trim() === "" ? 0 : parseInt(form.fee.value, 10);
      if (!Number.isInteger(amount) || amount <= 0) return fail("請輸入正整數金額");
      if (!Number.isInteger(fee) || fee < 0) return fail("手續費需為 0 以上的整數");
      if (!f.fromId) return fail("請選擇轉出帳戶");
      if (!f.toId) return fail("請選擇轉入帳戶");
      if (f.fromId === f.toId) return fail("轉出與轉入帳戶不能相同");
      const payload = { date: form.date.value, amount, fromAccountId: f.fromId, toAccountId: f.toId, fee, note: form.note.value.trim() || null };
      const btn = form.querySelector(".save-btn");
      btn.disabled = true;
      btn.textContent = "儲存中…";
      try {
        if (tr) await api("PUT", `/api/transfers/${tr.id}`, { ...payload, version: tr.version });
        else await api("POST", "/api/transfers", payload, { "Idempotency-Key": idemKey });
        close();
        toast("已儲存 ✓");
        void load();
      } catch (err) {
        fail(err.message);
        if (err.code === "ACCOUNT_INACTIVE" || err.code === "ACCOUNT_INVALID") {
          await loadAccounts().catch(() => {});
          refresh();
        }
        btn.disabled = false;
        btn.textContent = "儲存";
      }
    });
  }

  function confirmDeleteTransfer(t) {
    modalRoot.innerHTML = `<div class="modal scrim-in fixed inset-0 z-50 flex items-end justify-center bg-black/50 sm:items-center sm:px-4">
      <div class="sheet-in sheet-pad w-full max-w-sm rounded-t-3xl bg-surface px-6 pt-6 shadow-xl sm:rounded-2xl" role="alertdialog" aria-modal="true" aria-labelledby="tdel-title">
        <h2 id="tdel-title" class="text-lg font-bold">確認刪除轉帳？</h2>
        <p class="mt-2 text-sm text-gray-600">${esc(t.date)} ${transferLabel(t)} ${money(t.amount)}${t.fee ? `，手續費 ${money(t.fee.amount)} 會一起刪除` : ""}<br />刪除後 30 天內可於「垃圾桶」復原。</p>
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
        await api("DELETE", `/api/transfers/${t.id}`);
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
    const tdel = e.target.closest(".transfer-delete-btn");
    if (tdel) {
      e.stopPropagation();
      const t = state.transfers.find((x) => x.id === tdel.dataset.tid);
      if (t) confirmDeleteTransfer(t);
      return;
    }
    const trow = e.target.closest(".transfer-row");
    if (trow) {
      const t = state.transfers.find((x) => x.id === trow.dataset.tid);
      if (t) openTransferForm(t);
      return;
    }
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
    if ((e.key === "Enter" || e.key === " ") && (e.target.classList?.contains("record-row") || e.target.classList?.contains("transfer-row"))) {
      e.preventDefault();
      e.target.click();
    }
  });
  window.addEventListener("amb:chat-done", () => void load());

  // [新增] V006：從帳戶明細點進來（/records?month=YYYY-MM&transfer=<id> 或 &record=<id>）時開啟對應表單
  const qs = new URLSearchParams(location.search);
  if (/^\d{4}-\d{2}$/.test(qs.get("month") || "")) {
    const [y, m] = qs.get("month").split("-").map(Number);
    state.year = y;
    state.month = m;
  }

  loadMeta()
    .catch((err) => toast(err.message))
    .finally(async () => {
      await load();
      const tid = qs.get("transfer");
      const rid = qs.get("record");
      if (tid) {
        const t = state.transfers.find((x) => x.id === tid);
        if (t) openTransferForm(t);
      } else if (rid) {
        const r = state.records.find((x) => x.id === rid);
        if (r) openForm(r);
      }
    });
})();
