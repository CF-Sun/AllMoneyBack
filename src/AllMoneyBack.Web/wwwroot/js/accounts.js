// [新增] 帳戶維護（設定頁，US-27、US-28）：新增、行內改名、設為預設、停用／啟用、上下排序、刪除。只動自己的帳戶
(function () {
  "use strict";
  const { api, esc, toast, money, signedMoney, balanceClass } = window.AMB;
  const listEl = document.getElementById("account-list");
  if (!listEl) return;
  let accounts = [];

  const moveBtns = (i, n) => `<div class="flex flex-col">
      <button type="button" class="move-btn flex h-6 w-9 items-center justify-center rounded text-gray-400 hover:bg-gray-100 hover:text-gray-700 disabled:opacity-20" data-dir="-1" ${i === 0 ? "disabled" : ""} aria-label="上移">${AMBIcon("chevron-up", "h-4 w-4")}</button>
      <button type="button" class="move-btn flex h-6 w-9 items-center justify-center rounded text-gray-400 hover:bg-gray-100 hover:text-gray-700 disabled:opacity-20" data-dir="1" ${i === n - 1 ? "disabled" : ""} aria-label="下移">${AMBIcon("chevron-down", "h-4 w-4")}</button>
    </div>`;

  function row(a, i) {
    // 預設帳戶不能停用、不能刪除；被紀錄用過（含垃圾桶）只能停用（A4、A6）
    const tags =
      (a.isDefault ? '<span class="shrink-0 rounded-full bg-green-50 px-2 py-0.5 text-xs font-semibold text-green-700">預設</span>' : "") +
      (a.isActive ? "" : '<span class="shrink-0 rounded-full bg-gray-200 px-2 py-0.5 text-xs font-semibold text-gray-500">已停用</span>');
    const actions = a.isDefault
      ? ""
      : `${a.isActive ? '<button type="button" class="default-btn h-8 shrink-0 rounded-full px-2.5 text-xs font-semibold text-green-700 hover:bg-green-50">設為預設</button>' : ""}
         <button type="button" class="active-btn h-8 shrink-0 rounded-full px-2.5 text-xs font-semibold text-gray-600 hover:bg-gray-100">${a.isActive ? "停用" : "啟用"}</button>
         ${
           a.recordCount === 0 && (a.transferCount || 0) === 0 && (a.recurringCount || 0) === 0 // [調整] V007：被固定收支用到也不能刪
             ? `<button type="button" class="del-btn flex h-9 w-9 shrink-0 items-center justify-center rounded-full text-gray-400 hover:bg-red-50 hover:text-red-500" aria-label="刪除「${esc(a.name)}」">${AMBIcon("trash", "h-[18px] w-[18px]")}</button>`
             : ""
         }`;
    // [新增] V006：期初、目前餘額（負數紅字）與「明細」「對帳」「期初餘額」（5.7）
    const balance = `<div class="flex flex-wrap items-center gap-x-1 gap-y-1 pb-1.5 pl-10 pr-1 text-xs">
      <span class="mr-auto text-gray-500">期初 <span class="${balanceClass(a.openingBalance)}">${signedMoney(a.openingBalance)}</span> · 目前 <strong class="${balanceClass(a.balance)}">${signedMoney(a.balance)}</strong></span>
      <a href="/accounts/${a.id}" class="flex h-8 items-center rounded-full px-2.5 whitespace-nowrap font-semibold text-gray-600 hover:bg-gray-100">明細</a>
      ${a.isActive ? '<button type="button" class="reconcile-btn h-8 rounded-full px-2.5 whitespace-nowrap font-semibold text-gray-600 hover:bg-gray-100">對帳</button>' : ""}
      <button type="button" class="opening-btn h-8 rounded-full px-2.5 whitespace-nowrap font-semibold text-gray-600 hover:bg-gray-100">期初餘額</button>
    </div>`;
    return `<li class="py-0.5" data-id="${a.id}"><div class="flex items-center gap-1 py-1.5">
      ${moveBtns(i, accounts.length)}
      <input class="name-input h-10 min-w-0 flex-1 rounded-lg border border-transparent bg-transparent px-2 text-base md:text-sm hover:border-gray-200 focus:border-green-500 focus:outline-none ${
        a.isActive ? "" : "text-gray-400"
      }" value="${esc(a.name)}" maxlength="30" data-original="${esc(a.name)}" aria-label="帳戶名稱" />
      ${tags}
      <span class="hidden shrink-0 text-xs text-gray-400 sm:inline">${a.recordCount} 筆</span>
      ${actions}
    </div>${balance}</li>`;
  }

  function render() {
    listEl.innerHTML = accounts.length === 0 ? '<li class="py-6 text-center text-sm text-gray-400">尚無帳戶</li>' : accounts.map(row).join("");
  }

  async function load() {
    try {
      accounts = await api("GET", "/api/accounts");
      render();
    } catch (err) {
      toast(err.message);
    }
  }

  async function run(fn, ok) {
    try {
      await fn();
      if (ok) toast(ok);
    } catch (err) {
      toast(err.message);
    }
    await load();
  }

  document.getElementById("add-account").addEventListener("submit", (e) => {
    e.preventDefault();
    const input = e.target.name;
    const opening = e.target.opening;
    const name = input.value.trim();
    if (!name) return;
    const ob = opening && opening.value.trim() !== "" ? Number(opening.value) : null;
    if (ob !== null && !Number.isInteger(ob)) return toast("期初餘額需為整數");
    void run(async () => {
      await api("POST", "/api/accounts", ob === null ? { name } : { name, openingBalance: ob });
      input.value = "";
      if (opening) opening.value = "";
    }, "已新增 ✓");
  });

  listEl.addEventListener("click", (e) => {
    const li = e.target.closest("li[data-id]");
    if (!li) return;
    const id = Number(li.dataset.id);
    const a = accounts.find((x) => x.id === id);
    if (!a) return;
    if (e.target.closest(".default-btn")) {
      void run(() => api("PUT", `/api/accounts/${id}/default`), `已把「${a.name}」設為預設`);
    } else if (e.target.closest(".active-btn")) {
      // [新增] V007：停用被固定收支用到的帳戶前提醒（SA 4.8）
      if (a.isActive && (a.recurringCount || 0) > 0 && !window.confirm(`確定停用帳戶「${a.name}」？\n有 ${a.recurringCount} 筆固定收支使用此帳戶，停用後到期時會自動暫停並通知你。`)) return;
      void run(() => api("PATCH", `/api/accounts/${id}/active`, { isActive: !a.isActive }), a.isActive ? "已停用" : "已啟用");
    } else if (e.target.closest(".del-btn")) {
      if (!window.confirm(`確定刪除帳戶「${a.name}」？`)) return;
      void run(() => api("DELETE", `/api/accounts/${id}`), "已刪除");
    } else if (e.target.closest(".opening-btn")) {
      openOpening(a);
    } else if (e.target.closest(".reconcile-btn")) {
      void openReconcile(id);
    } else if (e.target.closest(".move-btn")) {
      const dir = Number(e.target.closest(".move-btn").dataset.dir);
      const ids = accounts.map((x) => x.id);
      const i = ids.indexOf(id);
      const j = i + dir;
      if (j < 0 || j >= ids.length) return;
      [ids[i], ids[j]] = [ids[j], ids[i]];
      void run(() => api("PUT", "/api/accounts/order", { ids }));
    }
  });

  listEl.addEventListener(
    "blur",
    (e) => {
      const input = e.target.closest(".name-input");
      if (!input) return;
      const name = input.value.trim();
      if (!name || name === input.dataset.original) {
        input.value = input.dataset.original;
        return;
      }
      const id = input.closest("li[data-id]").dataset.id;
      void run(() => api("PUT", `/api/accounts/${id}`, { name }), "已改名 ✓");
    },
    true
  );
  listEl.addEventListener("keydown", (e) => {
    if (e.key === "Enter" && e.target.closest(".name-input")) {
      e.preventDefault();
      e.target.blur();
    }
  });

  // ===== [新增] V006 期初餘額、對帳視窗 =====
  function modal(html) {
    let root = document.getElementById("account-modal-root");
    if (!root) {
      root = document.createElement("div");
      root.id = "account-modal-root";
      document.body.appendChild(root);
    }
    root.innerHTML = `<div class="modal scrim-in fixed inset-0 z-50 flex items-end justify-center bg-black/50 sm:items-center sm:px-4">
      <form class="sheet-in sheet-pad w-full max-w-sm rounded-t-3xl bg-surface px-6 pt-6 shadow-xl sm:rounded-2xl" role="dialog" aria-modal="true" novalidate>${html}
        <p class="form-error mt-3 hidden text-sm text-red-600"></p>
        <div class="mt-5 flex gap-3">
          <button type="button" class="cancel-btn h-12 flex-1 rounded-xl bg-gray-100 font-medium text-gray-700 hover:bg-gray-200">取消</button>
          <button type="submit" class="ok-btn pressable h-12 flex-1 rounded-xl bg-green-600 font-semibold text-white hover:bg-green-700 disabled:opacity-50">確認</button>
        </div></form></div>`;
    const m = root.querySelector(".modal");
    const form = m.querySelector("form");
    const close = () => (root.innerHTML = "");
    m.addEventListener("click", (e) => e.target === m && close());
    form.querySelector(".cancel-btn").addEventListener("click", close);
    const fail = (msg) => {
      const el = form.querySelector(".form-error");
      el.textContent = msg;
      el.classList.remove("hidden");
    };
    return { form, close, fail };
  }

  const inputCls = "w-full h-12 rounded-xl border border-gray-300 bg-surface px-3 text-right text-lg font-semibold focus:border-green-500 focus:outline-none";

  // 期初餘額：整數，可為 0 或負數（信用卡欠款），停用帳戶也可以改（B1、B2）
  function openOpening(a) {
    const { form, close, fail } = modal(`<h2 class="text-lg font-bold">「${esc(a.name)}」期初餘額</h2>
      <p class="mt-1 text-sm text-gray-500">開始記帳前帳戶裡原本有多少錢；信用卡欠款請填負數。不算收入。</p>
      <input name="opening" type="number" inputmode="numeric" step="1" value="${a.openingBalance}" class="mt-4 ${inputCls}" aria-label="期初餘額" />`);
    form.opening.focus();
    form.addEventListener("submit", async (e) => {
      e.preventDefault();
      const v = Number(form.opening.value);
      if (form.opening.value.trim() === "" || !Number.isInteger(v)) return fail("期初餘額需為整數");
      try {
        await api("PATCH", `/api/accounts/${a.id}/opening-balance`, { openingBalance: v });
        close();
        toast("已更新期初餘額 ✓");
        await load();
      } catch (err) {
        fail(err.message);
      }
    });
  }

  // 對帳（2.8、R1～R5）：打開時重新讀取餘額；輸入實際餘額後顯示差額；送出時帶畫面上的 expectedBalance
  async function openReconcile(id) {
    await load();
    const a = accounts.find((x) => x.id === id);
    if (!a || !a.isActive) return;
    let expected = a.balance;
    const { form, close, fail } = modal(`<h2 class="text-lg font-bold">「${esc(a.name)}」對帳</h2>
      <p class="mt-3 text-sm text-gray-600">目前餘額 <strong class="expected ${balanceClass(expected)}">${signedMoney(expected)}</strong></p>
      <label class="mt-3 block text-sm font-medium text-gray-600" for="actual-balance">實際餘額</label>
      <input id="actual-balance" name="actual" type="number" inputmode="numeric" step="1" class="mt-1 ${inputCls}" />
      <p class="diff mt-2 min-h-5 text-sm text-gray-600"></p>`);
    const diffEl = form.querySelector(".diff");
    const showDiff = () => {
      const raw = form.actual.value.trim();
      const v = Number(raw);
      if (raw === "" || !Number.isInteger(v)) return (diffEl.textContent = "");
      const d = v - expected;
      diffEl.textContent =
        d === 0
          ? "餘額相符，不需要調整"
          : `差額 ${d > 0 ? "+" : "-"}${money(Math.abs(d))}（會新增一筆${d > 0 ? "收入" : "支出"}「餘額調整」，算進本月${d > 0 ? "收入" : "支出"}）`;
    };
    form.actual.addEventListener("input", showDiff);
    form.actual.focus();
    form.addEventListener("submit", async (e) => {
      e.preventDefault();
      const v = Number(form.actual.value);
      if (form.actual.value.trim() === "" || !Number.isInteger(v)) return fail("實際餘額需為整數");
      try {
        const res = await api("POST", `/api/accounts/${id}/reconcile`, { actualBalance: v, expectedBalance: expected });
        close();
        toast(res.created ? "已新增餘額調整 ✓" : "餘額相符，不需要調整");
        await load();
      } catch (err) {
        fail(err.message);
        if (err.code === "BALANCE_CHANGED") {
          // 餘額已變動（R5）：重新讀取，請使用者再確認
          await load();
          const now = accounts.find((x) => x.id === id);
          if (now) {
            expected = now.balance;
            const el = form.querySelector(".expected");
            el.textContent = signedMoney(expected);
            el.className = `expected ${balanceClass(expected)}`;
            showDiff();
          }
        }
      }
    });
  }

  void load();
})();
