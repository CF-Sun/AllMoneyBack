// 帳務紀錄：列表／月曆、篩選（含記錄人）、新增／編輯／刪除（只限自己的紀錄）
(function () {
  "use strict";
  const { api, esc, money, pad, today, uuid, toast, ownerLabel, lookupLabel } = window.AMB;
  const WEEK = ["日", "一", "二", "三", "四", "五", "六"];
  const TYPE_LABEL = { expense: "支出", income: "收入" };

  const [ty, tm] = today().split("-").map(Number);
  const state = {
    year: ty,
    month: tm,
    view: "list",
    owner: "",
    method: "",
    category: "",
    records: [],
    lookups: { methods: [], categories: [] },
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

  async function loadMeta() {
    const [lookups, users] = await Promise.all([api("GET", "/api/lookups?includeInactive=true"), api("GET", "/api/users/options")]);
    state.lookups = lookups;
    state.users = users;
    $("f-owner").innerHTML =
      '<option value="">全部人</option>' + users.map((u) => `<option value="${u.id}">${esc(u.name)}${u.isActive ? "" : "（已停用）"}</option>`).join("");
    $("f-method").innerHTML =
      '<option value="">全部方式</option>' +
      lookups.methods.map((m) => `<option value="${m.id}">${TYPE_LABEL[m.type]}・${lookupLabel(m)}</option>`).join("");
    $("f-category").innerHTML =
      '<option value="">全部分類</option>' +
      lookups.categories.map((c) => `<option value="${c.id}">${TYPE_LABEL[c.type]}・${lookupLabel(c)}</option>`).join("") +
      '<option value="none">未分類</option>';
  }

  async function load() {
    state.loading = true;
    render();
    const { from, to } = range();
    const p = new URLSearchParams({ from, to });
    if (state.owner) p.set("ownerId", state.owner);
    if (state.method) p.set("methodId", state.method);
    if (state.category) p.set("categoryId", state.category);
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
    const badge = (r.category ? r.category.name : r.method ? r.method.name : "").trim().charAt(0) || (income ? "收" : "支");
    return `<div class="record-row flex cursor-pointer items-center gap-3 py-2.5 pl-4 pr-2 transition-colors hover:bg-gray-50 active:bg-gray-100" data-id="${r.id}" role="button" tabindex="0" aria-label="${esc(r.date)} ${esc(r.note || "無備註")} ${TYPE_LABEL[r.type]} ${money(r.amount)}">
      <span class="flex h-10 w-10 shrink-0 items-center justify-center rounded-full text-sm font-semibold ${income ? "bg-green-50 text-green-700" : "bg-red-50 text-red-600"}" aria-hidden="true">${esc(badge)}</span>
      <div class="min-w-0 flex-1">
        <div class="truncate text-[15px] font-medium text-gray-900">${esc(r.note || "（無備註）")}</div>
        <div class="truncate text-xs text-gray-500">${r.category ? `${lookupLabel(r.category)} · ` : ""}${lookupLabel(r.method)}${src} · ${ownerLabel(r.owner)}</div>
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
        <p class="mt-1 text-sm">點右下角「+」新增，或用對話記帳說「今天午餐現金120」</p></div>`;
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
  function options(list, type, currentId) {
    // 只列該類型啟用中的項目；編輯舊紀錄時，若原值已停用，仍以「名稱（已停用）」顯示並保持選取
    return list
      .filter((x) => x.type === type && (x.isActive || x.id === currentId))
      .sort((a, b) => a.sortOrder - b.sortOrder || a.id - b.id);
  }

  function openForm(rec) {
    const readOnly = rec && !rec.canEdit;
    const idemKey = rec ? null : uuid(); // [新增] 開表單時產生，儲存失敗重試沿用同一個 key
    const f = {
      date: rec ? rec.date : today(),
      amount: rec ? String(rec.amount) : "",
      type: rec ? rec.type : "expense",
      methodId: rec ? rec.method.id : null,
      categoryId: rec && rec.category ? rec.category.id : null,
      note: rec ? rec.note || "" : "",
    };
    const original = { type: f.type, methodId: f.methodId, categoryId: f.categoryId };
    if (!rec) f.methodId = options(state.lookups.methods, f.type, null)[0]?.id ?? null;

    function methodOptions() {
      const keep = f.type === original.type ? original.methodId : null;
      return options(state.lookups.methods, f.type, keep)
        .map((m) => `<option value="${m.id}" ${m.id === f.methodId ? "selected" : ""}>${lookupLabel(m)}</option>`)
        .join("");
    }

    function categoryOptions() {
      const keep = f.type === original.type ? original.categoryId : null;
      return (
        `<option value="" ${f.categoryId == null ? "selected" : ""}>未分類</option>` +
        options(state.lookups.categories, f.type, keep)
          .map((c) => `<option value="${c.id}" ${c.id === f.categoryId ? "selected" : ""}>${lookupLabel(c)}</option>`)
          .join("")
      );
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
          <div><label class="mb-1 block text-sm font-medium text-gray-600">類型</label>
            <div class="flex gap-1 rounded-xl bg-gray-100 p-1" role="group" aria-label="類型">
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
            <div><label class="mb-1 block text-sm font-medium text-gray-600">方式</label>
              <select name="methodId" ${dis} class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none">${methodOptions()}</select></div>
            <div><label class="mb-1 block text-sm font-medium text-gray-600">分類</label>
              <select name="categoryId" ${dis} class="w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none">${categoryOptions()}</select></div>
          </div>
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
        // 切換類型時清空方式與分類，並帶入該類型的第一個方式
        f.methodId = options(state.lookups.methods, f.type, null)[0]?.id ?? null;
        f.categoryId = null;
        form.querySelectorAll(".type-btn").forEach((x) => {
          const on = x.dataset.type === f.type;
          x.className = `type-btn h-10 flex-1 rounded-lg text-sm font-semibold transition-colors ${
            on ? (x.dataset.type === "expense" ? "bg-red-500 text-white" : "bg-green-600 text-white") : "text-gray-600"
          }`;
          x.setAttribute("aria-pressed", String(on));
        });
        form.methodId.innerHTML = methodOptions();
        form.categoryId.innerHTML = categoryOptions();
      })
    );

    form.addEventListener("submit", async (e) => {
      e.preventDefault();
      const errEl = form.querySelector(".form-error");
      const amount = parseInt(form.amount.value, 10);
      if (!Number.isInteger(amount) || amount <= 0) {
        errEl.textContent = "請輸入正整數金額";
        errEl.classList.remove("hidden");
        return;
      }
      if (!form.methodId.value) {
        errEl.textContent = "請選擇方式（若清單是空的，請主管理員先到「方式與分類」新增）";
        errEl.classList.remove("hidden");
        return;
      }
      const payload = {
        date: form.date.value,
        amount,
        type: f.type,
        methodId: Number(form.methodId.value),
        categoryId: form.categoryId.value ? Number(form.categoryId.value) : null,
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
  $("f-owner").addEventListener("change", (e) => ((state.owner = e.target.value), load()));
  $("f-method").addEventListener("change", (e) => ((state.method = e.target.value), load()));
  $("f-category").addEventListener("change", (e) => ((state.category = e.target.value), load()));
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
