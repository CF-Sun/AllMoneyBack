// [新增] 帳戶維護（設定頁，US-27、US-28）：新增、行內改名、設為預設、停用／啟用、上下排序、刪除。只動自己的帳戶
(function () {
  "use strict";
  const { api, esc, toast } = window.AMB;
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
           a.recordCount === 0
             ? `<button type="button" class="del-btn flex h-9 w-9 shrink-0 items-center justify-center rounded-full text-gray-400 hover:bg-red-50 hover:text-red-500" aria-label="刪除「${esc(a.name)}」">${AMBIcon("trash", "h-[18px] w-[18px]")}</button>`
             : ""
         }`;
    return `<li class="flex items-center gap-1 py-1.5" data-id="${a.id}">
      ${moveBtns(i, accounts.length)}
      <input class="name-input h-10 min-w-0 flex-1 rounded-lg border border-transparent bg-transparent px-2 text-base md:text-sm hover:border-gray-200 focus:border-green-500 focus:outline-none ${
        a.isActive ? "" : "text-gray-400"
      }" value="${esc(a.name)}" maxlength="30" data-original="${esc(a.name)}" aria-label="帳戶名稱" />
      ${tags}
      <span class="hidden shrink-0 text-xs text-gray-400 sm:inline">${a.recordCount} 筆</span>
      ${actions}
    </li>`;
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
    const name = input.value.trim();
    if (!name) return;
    void run(async () => {
      await api("POST", "/api/accounts", { name });
      input.value = "";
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
      void run(() => api("PATCH", `/api/accounts/${id}/active`, { isActive: !a.isActive }), a.isActive ? "已停用" : "已啟用");
    } else if (e.target.closest(".del-btn")) {
      if (!window.confirm(`確定刪除帳戶「${a.name}」？`)) return;
      void run(() => api("DELETE", `/api/accounts/${id}`), "已刪除");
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

  void load();
})();
