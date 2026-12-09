// [新增] 固定收支（設定頁，US-49～US-55，SA 固定收支 5.1、5.4、5.8）：清單、新增／編輯底部面板、暫停／恢復、刪除。只動自己的設定
(function () {
  "use strict";
  const { api, esc, toast, money, today, uuid, accountLabel, lookupLabel } = window.AMB;
  const listEl = document.getElementById("recurring-list");
  if (!listEl) return;

  const TYPE_LABEL = { expense: "支出", income: "收入", transfer: "轉帳" };
  const state = { items: [], limit: 50, tree: [], accounts: [] };
  let modalRoot = document.getElementById("recurring-modal-root");
  if (!modalRoot) {
    modalRoot = document.createElement("div");
    modalRoot.id = "recurring-modal-root";
    document.body.appendChild(modalRoot);
  }

  // 「1/5」
  function md(s) {
    if (!s) return "";
    const [, m, d] = s.split("-");
    return `${Number(m)}/${Number(d)}`;
  }

  function addYear(s) {
    const [y, m, d] = s.split("-").map(Number);
    const dt = new Date(Date.UTC(y + 1, m - 1, d));
    return dt.toISOString().slice(0, 10);
  }

  // M3：啟用（無標籤）、已暫停、已自動暫停：原因（橘）、已結束（灰）
  function statusTag(r) {
    if (r.status === "ended") return '<span class="shrink-0 rounded-full bg-gray-200 px-2 py-0.5 text-xs font-semibold text-gray-500">已結束</span>';
    if (r.status === "paused" && r.pausedBy === "system")
      return `<span class="rounded-full bg-amber-100 px-2 py-0.5 text-xs font-semibold text-amber-700">已自動暫停：${esc(r.pauseReason)}</span>`;
    if (r.status === "paused") return '<span class="shrink-0 rounded-full bg-gray-100 px-2 py-0.5 text-xs font-semibold text-gray-600">已暫停</span>';
    return "";
  }

  function row(r) {
    const transfer = r.type === "transfer";
    const income = r.type === "income";
    const icon = transfer
      ? `<span class="flex h-10 w-10 shrink-0 items-center justify-center rounded-full bg-gray-100 text-gray-500" aria-hidden="true">${AMBIcon("arrows-right-left", "h-[18px] w-[18px]")}</span>`
      : `<span class="flex h-10 w-10 shrink-0 items-center justify-center rounded-full ${income ? "bg-green-50 text-green-700" : "bg-red-50 text-red-600"}" aria-hidden="true">${AMBIcon("arrow-path", "h-[18px] w-[18px]")}</span>`;
    const account = transfer ? `${accountLabel(r.account)} → ${accountLabel(r.toAccount)}` : accountLabel(r.account);
    // 清單副標（5.8）：每月 5 日 · 下次 1/5 · 郵局
    const sub = [esc(r.scheduleLabel), r.nextDueDate ? `下次 ${md(r.nextDueDate)}` : "", account, r.progressLabel ? esc(r.progressLabel) : ""]
      .filter(Boolean)
      .join(" · ");
    const amountCls = transfer ? "text-gray-500" : income ? "text-green-600" : "text-gray-900";
    const sign = transfer ? "" : income ? "+" : "-";
    const toggle =
      r.status === "ended"
        ? ""
        : `<button type="button" class="toggle-btn h-8 shrink-0 rounded-full px-2.5 text-xs font-semibold text-gray-600 hover:bg-gray-100">${r.status === "paused" ? "恢復" : "暫停"}</button>`;
    return `<li id="recurring-${r.id}" data-id="${r.id}" class="scroll-mt-20">
      <div class="flex items-center gap-3 py-2.5 pl-2 pr-1">
        ${icon}
        <button type="button" class="edit-btn min-w-0 flex-1 text-left" aria-label="編輯「${esc(r.name)}」">
          <span class="flex items-center gap-2"><span class="truncate text-[15px] font-medium ${r.status === "active" ? "text-gray-900" : "text-gray-400"}">${esc(r.name)}</span>${statusTag(r)}</span>
          <span class="block truncate text-xs text-gray-500">${sub}</span>
        </button>
        <span class="shrink-0 text-right text-[15px] font-semibold ${amountCls}">${sign}${money(r.amount)}</span>
        ${toggle}
        <button type="button" class="del-btn flex h-9 w-9 shrink-0 items-center justify-center rounded-full text-gray-400 hover:bg-red-50 hover:text-red-500" aria-label="刪除「${esc(r.name)}」">${AMBIcon("trash", "h-[18px] w-[18px]")}</button>
      </div></li>`;
  }

  function render() {
    document.getElementById("recurring-count").textContent = String(state.items.length);
    document.getElementById("add-recurring").disabled = state.items.length >= state.limit;
    listEl.innerHTML =
      state.items.length === 0
        ? '<li class="py-6 text-center text-sm text-gray-400">還沒有固定收支，按「新增固定收支」設定房租、薪水、保費等每月固定的項目</li>'
        : state.items.map(row).join("");
  }

  async function load() {
    try {
      const data = await api("GET", "/api/recurrings");
      state.items = data.items;
      state.limit = data.limit;
      render();
    } catch (err) {
      toast(err.message);
    }
  }

  async function loadRefs() {
    const [tree, accounts] = await Promise.all([api("GET", "/api/categories?includeInactive=true"), api("GET", "/api/accounts")]);
    state.tree = tree;
    state.accounts = accounts;
  }

  // ===== 表單（C1～C8、M4、M8）=====
  const inputCls = "w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none disabled:text-gray-400";

  // [新增] v1.1（D108、5.8）：PUT、pause 前先補記逾期期數的提示。prev＝送出前的設定（判斷是不是這次補記才自動暫停）
  function catchUpText(base, dto, prev) {
    if (dto.status === "paused" && dto.pausedBy === "system" && !(prev && prev.status === "paused" && prev.pausedBy === "system"))
      return `補記時發現${dto.pauseReason}，這筆已自動暫停，請修正後按恢復`;
    return dto.caughtUpCount > 0 ? `${base}，另補記了 ${dto.caughtUpCount} 筆之前漏記的紀錄` : base;
  }

  function savedText(dto) {
    if (dto.generatedToday) return `已儲存，並已記一筆今天的${dto.name} ${money(dto.amount)}`;
    if (dto.nextDueDate) return `已儲存，下次產生日 ${md(dto.nextDueDate)}`;
    return dto.status === "ended" ? "已儲存，這筆固定收支已結束" : "已儲存";
  }

  async function openForm(rec) {
    try {
      await loadRefs();
    } catch (err) {
      return toast(err.message);
    }
    const idemKey = rec ? null : uuid();
    const t = today();
    const defaultAccount = (state.accounts.find((a) => a.isDefault) || state.accounts.find((a) => a.isActive))?.id ?? null;
    const f = rec
      ? {
          type: rec.type,
          amount: String(rec.amount),
          mainId: rec.mainCategory?.id ?? null,
          subId: rec.subCategory?.id ?? null,
          accountId: rec.account.id,
          toAccountId: rec.toAccount?.id ?? null,
          note: rec.note || "",
          frequency: rec.frequency,
          month: rec.monthOfYear ?? Number(rec.startDate.slice(5, 7)),
          day: rec.dayOfMonth,
          startDate: rec.startDate,
          endType: rec.endType,
          endDate: rec.endDate || "",
          totalCount: rec.totalCount ? String(rec.totalCount) : "",
        }
      : {
          // C3 預設值：支出、預設帳戶、每月、每月幾號＝開始日的日、開始日＝今天、不結束
          type: "expense",
          amount: "",
          mainId: null,
          subId: null,
          accountId: defaultAccount,
          toAccountId: null,
          note: "",
          frequency: "monthly",
          month: Number(t.slice(5, 7)),
          day: Number(t.slice(8, 10)),
          startDate: t,
          endType: "never",
          endDate: "",
          totalCount: "",
        };
    const original = rec ? { frequency: rec.frequency, month: rec.monthOfYear, day: rec.dayOfMonth } : null;
    if (!rec || f.type === "transfer") f.mainId = f.mainId ?? activeMains(f.type)[0]?.id ?? null;

    function activeMains(type) {
      return state.tree.filter((m) => m.type === type && m.isActive).sort((a, b) => a.sortOrder - b.sortOrder || a.id - b.id);
    }

    // 存檔時帳戶與分類一律必須啟用中（4.3），所以只列啟用中的；原值已停用時以「（已停用）」顯示，送出會得到 422 提示
    function mainOptions() {
      const list = activeMains(f.type);
      const keep = rec && rec.mainCategory && rec.type === f.type && !list.some((m) => m.id === rec.mainCategory.id) ? [rec.mainCategory] : [];
      return [...keep, ...list].map((m) => `<option value="${m.id}" ${m.id === f.mainId ? "selected" : ""}>${lookupLabel(m)}</option>`).join("");
    }

    function subChoices() {
      const main = state.tree.find((m) => m.id === f.mainId);
      return main && main.isActive ? main.subs.filter((x) => x.isActive).sort((a, b) => a.sortOrder - b.sortOrder || a.id - b.id) : [];
    }

    function subOptions() {
      const list = subChoices();
      if (list.length === 0) return '<option value="">無子分類</option>';
      return `<option value="" ${f.subId == null ? "selected" : ""}>不選</option>` + list.map((x) => `<option value="${x.id}" ${x.id === f.subId ? "selected" : ""}>${esc(x.name)}</option>`).join("");
    }

    // 帳戶：自己啟用中的；轉帳兩邊互斥（C8）
    function accountOptions(side) {
      const cur = side === "to" ? f.toAccountId : f.accountId;
      const other = f.type === "transfer" ? (side === "to" ? f.accountId : f.toAccountId) : null;
      const list = state.accounts.filter((a) => a.isActive && a.id !== other).sort((a, b) => a.sortOrder - b.sortOrder || a.id - b.id);
      const origRef = rec ? (side === "to" ? rec.toAccount : rec.account) : null;
      const keep = origRef && origRef.id === cur && !list.some((a) => a.id === origRef.id) ? [origRef] : [];
      return (
        `<option value="" ${cur == null ? "selected" : ""}>請選擇</option>` +
        [...keep, ...list].map((a) => `<option value="${a.id}" ${a.id === cur ? "selected" : ""}>${accountLabel(a)}</option>`).join("")
      );
    }

    function dayOptions() {
      const max = f.frequency === "yearly" ? (f.month === 2 ? 29 : [4, 6, 9, 11].includes(f.month) ? 30 : 31) : 31;
      if (f.day > max) f.day = max;
      return Array.from({ length: max }, (_, i) => i + 1)
        .map((d) => `<option value="${d}" ${d === f.day ? "selected" : ""}>${d} 日</option>`)
        .join("");
    }

    function dayHint() {
      if (f.frequency === "yearly" && f.month === 2 && f.day === 29) return "平年會記在 2/28";
      if (f.frequency === "monthly" && f.day >= 29) return "沒有這一天的月份會記在月底";
      return "";
    }

    function scheduleChanged() {
      return original && (original.frequency !== f.frequency || original.day !== f.day || (f.frequency === "yearly" && original.month !== f.month));
    }

    const paused = rec && rec.status === "paused";
    const startMin = rec && rec.startDate < t ? rec.startDate : t;
    modalRoot.innerHTML = `<div class="modal scrim-in fixed inset-0 z-50 flex items-end justify-center bg-black/50 sm:items-center sm:px-4">
      <form class="sheet-in sheet-pad max-h-[92dvh] w-full max-w-md overflow-y-auto rounded-t-3xl bg-surface px-5 pt-3 shadow-xl sm:rounded-2xl sm:p-6" role="dialog" aria-modal="true" aria-labelledby="rform-title" novalidate>
        <div class="mx-auto mb-3 h-1.5 w-10 rounded-full bg-gray-300 sm:hidden" aria-hidden="true"></div>
        <h2 id="rform-title" class="mb-1 text-lg font-bold">${rec ? "編輯固定收支" : "新增固定收支"}</h2>
        ${
          rec && rec.status === "paused" && rec.pausedBy === "system"
            ? `<p class="mb-3 rounded-xl bg-amber-50 p-3 text-sm text-amber-800">已自動暫停：${esc(rec.pauseReason)}。修正帳戶或分類後按「儲存並恢復」。</p>`
            : '<div class="mb-3"></div>'
        }
        <div class="space-y-4">
          <div class="flex gap-1 rounded-xl bg-gray-100 p-1" role="group" aria-label="形式">
            ${["expense", "income", "transfer"]
              .map((x) => `<button type="button" data-type="${x}" aria-pressed="${f.type === x}" class="type-btn h-10 flex-1 rounded-lg text-sm font-semibold transition-colors">${TYPE_LABEL[x]}</button>`)
              .join("")}
          </div>
          <div><label class="mb-1 block text-sm font-medium text-gray-600" for="r-amount">每期金額（元）</label>
            <input id="r-amount" type="number" name="amount" inputmode="numeric" min="1" max="99999999" step="1" value="${esc(f.amount)}" placeholder="0"
              class="${inputCls} text-right text-lg font-semibold" /></div>
          <div class="cat-fields grid grid-cols-2 gap-3">
            <div><label class="mb-1 block text-sm font-medium text-gray-600" for="r-main">主分類</label>
              <select id="r-main" name="mainCategoryId" class="${inputCls}"></select></div>
            <div><label class="mb-1 block text-sm font-medium text-gray-600" for="r-sub">子分類</label>
              <select id="r-sub" name="subCategoryId" class="${inputCls}"></select></div>
          </div>
          <div class="grid gap-3 acct-grid">
            <div><label class="acct-label mb-1 block text-sm font-medium text-gray-600" for="r-account">帳戶</label>
              <select id="r-account" name="accountId" class="${inputCls}"></select></div>
            <div class="to-field"><label class="mb-1 block text-sm font-medium text-gray-600" for="r-to">轉入帳戶</label>
              <select id="r-to" name="toAccountId" class="${inputCls}"></select></div>
          </div>
          <div><label class="mb-1 block text-sm font-medium text-gray-600" for="r-note">備註（清單上的名稱）</label>
            <input id="r-note" type="text" name="note" maxlength="200" value="${esc(f.note)}" placeholder="如：房租、薪水、保費" class="${inputCls}" /></div>
          <div><span class="mb-1 block text-sm font-medium text-gray-600">頻率</span>
            <div class="flex items-center gap-2">
              <select name="frequency" aria-label="頻率" class="${inputCls} w-28 shrink-0">
                <option value="monthly" ${f.frequency === "monthly" ? "selected" : ""}>每月</option>
                <option value="yearly" ${f.frequency === "yearly" ? "selected" : ""}>每年</option>
              </select>
              <select name="month" aria-label="月份" class="month-field ${inputCls}">${Array.from({ length: 12 }, (_, i) => i + 1)
                .map((m) => `<option value="${m}" ${m === f.month ? "selected" : ""}>${m} 月</option>`)
                .join("")}</select>
              <select name="day" aria-label="日" class="${inputCls}"></select>
            </div>
            <p class="day-hint mt-1 min-h-4 text-xs text-gray-500"></p></div>
          <div><label class="mb-1 block text-sm font-medium text-gray-600" for="r-start">開始日</label>
            <input id="r-start" type="date" name="startDate" value="${esc(f.startDate)}" min="${esc(startMin)}" max="${esc(addYear(t))}" class="${inputCls}" /></div>
          <div><span class="mb-1 block text-sm font-medium text-gray-600">結束條件</span>
            <div class="space-y-2">
              <label class="flex min-h-10 items-center gap-2 text-[15px]"><input type="radio" name="endType" value="never" ${f.endType === "never" ? "checked" : ""} />不結束</label>
              <label class="flex min-h-10 items-center gap-2 text-[15px]"><input type="radio" name="endType" value="until" ${f.endType === "until" ? "checked" : ""} />到
                <input type="date" name="endDate" value="${esc(f.endDate)}" max="2099-12-31" aria-label="結束日" class="h-10 rounded-xl border border-gray-300 bg-surface px-2 text-base focus:border-green-500 focus:outline-none" />為止（含當天）</label>
              <label class="flex min-h-10 items-center gap-2 text-[15px]"><input type="radio" name="endType" value="count" ${f.endType === "count" ? "checked" : ""} />共
                <input type="number" name="totalCount" inputmode="numeric" min="1" max="360" step="1" value="${esc(f.totalCount)}" aria-label="共幾期" class="h-10 w-20 rounded-xl border border-gray-300 bg-surface px-2 text-right text-base focus:border-green-500 focus:outline-none" />期${
                  rec && rec.totalCount ? `<span class="text-xs text-gray-500">（已產生 ${rec.generatedCount} 期）</span>` : ""
                }</label>
            </div></div>
          <p class="recalc-hint hidden rounded-xl bg-gray-50 p-3 text-sm text-gray-600">下次產生日會重新計算；已記好的紀錄不會改變。</p>
        </div>
        <p class="form-error mt-3 hidden text-sm text-red-600"></p>
        <div class="mt-6 flex gap-3">
          <button type="button" class="cancel-btn h-12 flex-1 rounded-xl bg-gray-100 font-medium text-gray-700 hover:bg-gray-200">取消</button>
          <button type="submit" class="save-btn pressable h-12 flex-1 rounded-xl ${paused ? "bg-gray-700 hover:bg-gray-800" : "bg-green-600 hover:bg-green-700"} font-semibold text-white disabled:opacity-50">儲存</button>
          ${paused ? '<button type="button" class="save-resume-btn pressable h-12 flex-1 rounded-xl bg-green-600 font-semibold text-white hover:bg-green-700 disabled:opacity-50">儲存並恢復</button>' : ""}
        </div>
      </form></div>`;

    const modal = modalRoot.querySelector(".modal");
    const form = modal.querySelector("form");
    const close = () => {
      modalRoot.innerHTML = "";
      if (location.hash.startsWith("#recurring-")) history.replaceState(null, "", "#recurring");
    };
    modal.addEventListener("click", (e) => e.target === modal && close());
    form.querySelector(".cancel-btn").addEventListener("click", close);

    function refresh() {
      const transfer = f.type === "transfer";
      form.querySelectorAll(".type-btn").forEach((b) => {
        const on = b.dataset.type === f.type;
        b.setAttribute("aria-pressed", String(on));
        b.className = `type-btn h-10 flex-1 rounded-lg text-sm font-semibold transition-colors ${
          on ? (b.dataset.type === "expense" ? "bg-red-500 text-white" : b.dataset.type === "income" ? "bg-green-600 text-white" : "bg-gray-700 text-white") : "text-gray-600"
        }`;
      });
      form.querySelector(".cat-fields").classList.toggle("hidden", transfer);
      form.querySelector(".to-field").classList.toggle("hidden", !transfer);
      form.querySelector(".acct-grid").classList.toggle("grid-cols-2", transfer);
      form.querySelector(".acct-label").textContent = transfer ? "轉出帳戶" : "帳戶";
      if (!transfer) {
        form.mainCategoryId.innerHTML = mainOptions();
        form.subCategoryId.innerHTML = subOptions();
        form.subCategoryId.disabled = subChoices().length === 0;
      }
      form.accountId.innerHTML = accountOptions("from");
      form.toAccountId.innerHTML = accountOptions("to");
      form.month.classList.toggle("hidden", f.frequency !== "yearly");
      form.day.innerHTML = dayOptions();
      form.querySelector(".day-hint").textContent = dayHint();
      form.querySelector(".recalc-hint").classList.toggle("hidden", !scheduleChanged());
    }
    refresh();
    if (!rec) form.amount.focus();

    form.querySelectorAll(".type-btn").forEach((b) =>
      b.addEventListener("click", () => {
        if (f.type === b.dataset.type) return;
        f.type = b.dataset.type;
        f.mainId = f.type === "transfer" ? null : activeMains(f.type)[0]?.id ?? null;
        f.subId = null;
        if (f.type !== "transfer") f.toAccountId = null;
        refresh();
      })
    );
    form.mainCategoryId.addEventListener("change", () => {
      f.mainId = Number(form.mainCategoryId.value) || null;
      f.subId = null;
      refresh();
    });
    form.subCategoryId.addEventListener("change", () => (f.subId = Number(form.subCategoryId.value) || null));
    form.accountId.addEventListener("change", () => {
      f.accountId = Number(form.accountId.value) || null;
      refresh();
    });
    form.toAccountId.addEventListener("change", () => {
      f.toAccountId = Number(form.toAccountId.value) || null;
      refresh();
    });
    form.frequency.addEventListener("change", () => {
      f.frequency = form.frequency.value;
      refresh();
    });
    form.month.addEventListener("change", () => {
      f.month = Number(form.month.value);
      refresh();
    });
    form.day.addEventListener("change", () => {
      f.day = Number(form.day.value);
      refresh();
    });
    // 新增時開始日改了，每月幾號跟著帶開始日的日（C3）；使用者自己選過日就不再改
    let dayTouched = !!rec;
    form.day.addEventListener("change", () => (dayTouched = true));
    form.startDate.addEventListener("change", () => {
      if (dayTouched || !form.startDate.value) return;
      f.day = Number(form.startDate.value.slice(8, 10));
      f.month = Number(form.startDate.value.slice(5, 7));
      refresh();
    });
    form.endDate.addEventListener("focus", () => (form.querySelector('input[name="endType"][value="until"]').checked = true));
    form.totalCount.addEventListener("focus", () => (form.querySelector('input[name="endType"][value="count"]').checked = true));

    const fail = (msg) => {
      const el = form.querySelector(".form-error");
      el.textContent = msg;
      el.classList.remove("hidden");
    };

    function payload() {
      const endType = form.querySelector('input[name="endType"]:checked')?.value || "never";
      const transfer = f.type === "transfer";
      const num = (v) => (String(v).trim() === "" ? null : Number(v));
      return {
        type: f.type,
        amount: num(form.amount.value),
        mainCategoryId: transfer ? null : f.mainId,
        subCategoryId: transfer ? null : f.subId,
        accountId: f.accountId,
        toAccountId: transfer ? f.toAccountId : null,
        note: form.note.value,
        frequency: f.frequency,
        monthOfYear: f.frequency === "yearly" ? f.month : null,
        dayOfMonth: f.day,
        startDate: form.startDate.value,
        endType,
        endDate: endType === "until" ? form.endDate.value || null : null,
        totalCount: endType === "count" ? num(form.totalCount.value) : null,
      };
    }

    async function save(resume) {
      const body = payload();
      if (!Number.isInteger(body.amount) || body.amount < 1 || body.amount > 99999999) return fail("金額需為 1～99,999,999 的正整數（單位：元）");
      if (body.endType === "count" && !Number.isInteger(body.totalCount)) return fail("期數需為 1～360");
      form.querySelectorAll("button").forEach((b) => (b.disabled = true));
      try {
        let dto = rec
          ? await api("PUT", `/api/recurrings/${rec.id}`, { ...body, version: rec.version })
          : await api("POST", "/api/recurrings", body, { "Idempotency-Key": idemKey });
        const caught = rec ? catchUpText("", dto, rec) : "";
        if (resume) dto = await api("POST", `/api/recurrings/${rec.id}/resume`);
        close();
        toast(caught && !caught.startsWith("，") ? caught : savedText(dto) + caught);
        await load();
      } catch (err) {
        form.querySelectorAll("button").forEach((b) => (b.disabled = false));
        const first = err.errors ? Object.values(err.errors)[0] : null;
        fail(err.code === "CONCURRENCY_CONFLICT" ? "這筆固定收支剛被更新過（可能是今天已自動記帳），請關閉後重新開啟再修改" : first && err.code === "VALIDATION_FAILED" ? first : err.message);
        if (resume && rec) await load(); // PUT 已成功、恢復失敗：清單要反映修改
      }
    }

    form.addEventListener("submit", (e) => {
      e.preventDefault();
      void save(false);
    });
    form.querySelector(".save-resume-btn")?.addEventListener("click", () => void save(true));
  }

  document.getElementById("add-recurring").addEventListener("click", () => {
    if (state.items.length >= state.limit) return toast("固定收支最多 50 筆（含暫停與已結束），請先刪除不需要的項目");
    void openForm(null);
  });

  listEl.addEventListener("click", async (e) => {
    const li = e.target.closest("li[data-id]");
    if (!li) return;
    const r = state.items.find((x) => x.id === li.dataset.id);
    if (!r) return;
    if (e.target.closest(".edit-btn")) return void openForm(r);
    try {
      if (e.target.closest(".toggle-btn")) {
        const dto = await api("POST", `/api/recurrings/${r.id}/${r.status === "paused" ? "resume" : "pause"}`);
        if (r.status === "paused") toast(savedText(dto).replace("已儲存", "已恢復"));
        else toast(catchUpText(dto.status === "ended" ? "這筆固定收支已結束" : "已暫停，到期時不會自動記帳", dto, r));
      } else if (e.target.closest(".del-btn")) {
        // M6、D110（v1.1）：不顯示筆數
        if (!window.confirm(`刪除「${r.name}」？\n刪除後不會再自動記帳，已經記好的紀錄會保留`)) return;
        await api("DELETE", `/api/recurrings/${r.id}`);
        toast("已刪除");
      } else return;
    } catch (err) {
      toast(err.message);
    }
    await load();
  });

  // 網址 #recurring-{id}：自動開啟該筆的編輯表單（紀錄詳情的「前往設定」，L2）
  async function openFromHash() {
    const m = /^#recurring-([0-9a-f-]{36})$/i.exec(location.hash);
    if (!m) return;
    const r = state.items.find((x) => x.id === m[1]);
    if (r) {
      document.getElementById(`recurring-${r.id}`)?.scrollIntoView({ block: "center" });
      await openForm(r);
    } else toast("找不到該筆固定收支，可能已被刪除");
  }
  window.addEventListener("hashchange", () => void openFromHash());

  void load().then(openFromHash);
})();
