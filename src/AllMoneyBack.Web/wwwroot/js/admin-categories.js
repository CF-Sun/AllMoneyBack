// 分類維護（主管理員、管理員）：主分類與子分類的新增、改名、停用／啟用、上下排序、刪除（US-22、US-26）
(function () {
  "use strict";
  const { api, esc, toast } = window.AMB;
  const treeEl = document.getElementById("tree");
  let type = "expense";
  let mains = [];

  const moveBtns = (i, n) => `<div class="flex flex-col">
      <button type="button" class="move-btn flex h-6 w-9 items-center justify-center rounded text-gray-400 hover:bg-gray-100 hover:text-gray-700 disabled:opacity-20" data-dir="-1" ${i === 0 ? "disabled" : ""} aria-label="上移">${AMBIcon("chevron-up", "h-4 w-4")}</button>
      <button type="button" class="move-btn flex h-6 w-9 items-center justify-center rounded text-gray-400 hover:bg-gray-100 hover:text-gray-700 disabled:opacity-20" data-dir="1" ${i === n - 1 ? "disabled" : ""} aria-label="下移">${AMBIcon("chevron-down", "h-4 w-4")}</button>
    </div>`;

  // 有紀錄使用（含垃圾桶）只能停用；沒被用到才顯示刪除
  function rowControls(x) {
    return `<input class="name-input h-10 min-w-0 flex-1 rounded-lg border border-transparent bg-transparent px-2 text-base md:text-sm hover:border-gray-200 focus:border-green-500 focus:outline-none ${
      x.isActive ? "" : "text-gray-400 line-through"
    }" value="${esc(x.name)}" maxlength="30" data-original="${esc(x.name)}" aria-label="名稱" />
      <span class="hidden shrink-0 text-xs text-gray-400 sm:inline">${x.recordCount} 筆</span>
      <button type="button" class="active-btn h-8 shrink-0 rounded-full px-2.5 text-xs font-semibold ${x.isActive ? "bg-green-50 text-green-700" : "bg-gray-200 text-gray-500"}">${x.isActive ? "啟用中" : "已停用"}</button>
      ${
        x.recordCount === 0 && (x.recurringCount || 0) === 0 // [調整] V007：被固定收支用到也不能刪
          ? `<button type="button" class="del-btn flex h-10 w-10 shrink-0 items-center justify-center rounded-full text-gray-400 hover:bg-red-50 hover:text-red-500" aria-label="刪除">${AMBIcon("trash", "h-[18px] w-[18px]")}</button>`
          : '<span class="w-10 shrink-0"></span>'
      }`;
  }

  function render() {
    document.querySelectorAll(".type-tab").forEach((b) => {
      const on = b.dataset.type === type;
      b.className = `type-tab h-9 flex-1 rounded-full px-4 text-sm font-medium transition-colors ${on ? "bg-surface text-gray-900 shadow-sm dark:bg-gray-300" : "text-gray-500 hover:text-gray-700"}`;
      b.setAttribute("aria-pressed", String(on));
    });
    if (mains.length === 0) {
      treeEl.innerHTML = '<div class="rounded-2xl bg-surface py-10 text-center text-sm text-gray-400 shadow-sm">尚無主分類</div>';
      return;
    }
    treeEl.innerHTML = mains
      .map(
        (m, i) => `<section class="main-card rounded-2xl bg-surface p-3 shadow-sm ${m.isActive ? "" : "opacity-80"}" data-main="${m.id}">
        <div class="main-row flex items-center gap-1" data-kind="main" data-id="${m.id}">
          ${moveBtns(i, mains.length)}
          ${rowControls(m)}
        </div>
        ${m.isActive ? "" : '<p class="ml-10 text-xs text-gray-400">主分類停用中：底下的子分類不會出現在新增表單</p>'}
        <ul class="ml-6 mt-2 space-y-1.5 border-l border-gray-200 pl-3">
          ${m.subs
            .map(
              (s, j) => `<li class="flex items-center gap-1 rounded-xl border border-gray-100 p-1 ${s.isActive ? "bg-surface" : "bg-gray-50"}" data-kind="sub" data-id="${s.id}">
              ${moveBtns(j, m.subs.length)}
              ${rowControls(s)}
            </li>`
            )
            .join("")}
          <li><form class="add-sub flex gap-2" data-main="${m.id}">
            <input name="name" maxlength="30" placeholder="新增子分類" aria-label="新增「${esc(m.name)}」的子分類" class="h-10 min-w-0 flex-1 rounded-xl border border-gray-300 bg-surface px-3 text-base focus:border-green-500 focus:outline-none md:text-sm" />
            <button type="submit" class="pressable h-10 rounded-xl bg-gray-100 px-3 text-sm font-semibold text-gray-700 hover:bg-gray-200">新增</button>
          </form></li>
        </ul>
      </section>`
      )
      .join("");
  }

  // 權限被取消（D30、X17）：提示後導回首頁
  function handleError(err) {
    if (err.status === 403 && err.code === "FORBIDDEN") {
      toast("你已沒有分類維護權限");
      setTimeout(() => (location.href = "/"), 1200);
      return;
    }
    toast(err.message);
  }

  async function load() {
    try {
      mains = await api("GET", `/api/admin/categories?type=${type}`);
      render();
    } catch (err) {
      handleError(err);
    }
  }

  async function run(fn, ok) {
    try {
      await fn();
      if (ok) toast(ok);
    } catch (err) {
      handleError(err);
    }
    await load();
  }

  function find(kind, id) {
    if (kind === "main") return { item: mains.find((m) => m.id === id), list: mains };
    const main = mains.find((m) => m.subs.some((s) => s.id === id));
    return { item: main?.subs.find((s) => s.id === id), list: main?.subs || [], main };
  }

  const path = (kind) => (kind === "main" ? "main-categories" : "sub-categories");

  document.querySelectorAll(".type-tab").forEach((b) =>
    b.addEventListener("click", () => {
      type = b.dataset.type;
      void load();
    })
  );

  document.getElementById("add-main").addEventListener("submit", (e) => {
    e.preventDefault();
    const input = e.target.name;
    const name = input.value.trim();
    if (!name) return;
    void run(async () => {
      await api("POST", "/api/admin/main-categories", { type, name });
      input.value = "";
    }, "已新增 ✓");
  });

  treeEl.addEventListener("submit", (e) => {
    const form = e.target.closest(".add-sub");
    if (!form) return;
    e.preventDefault();
    const name = form.name.value.trim();
    if (!name) return;
    void run(() => api("POST", "/api/admin/sub-categories", { mainCategoryId: Number(form.dataset.main), name }), "已新增 ✓");
  });

  treeEl.addEventListener("click", (e) => {
    const row = e.target.closest("[data-kind][data-id]");
    if (!row) return;
    const kind = row.dataset.kind;
    const id = Number(row.dataset.id);
    const { item, list, main } = find(kind, id);
    if (!item) return;
    if (e.target.closest(".active-btn")) {
      // [新增] V007：停用被固定收支用到的分類前提醒（SA 4.8）
      if (item.isActive && (item.recurringCount || 0) > 0 && !window.confirm(`確定停用「${item.name}」？\n有 ${item.recurringCount} 筆固定收支使用此分類，停用後這些固定收支到期時會自動暫停並通知使用者。`)) return;
      void run(() => api("PATCH", `/api/admin/${path(kind)}/${id}/active`, { isActive: !item.isActive }), item.isActive ? "已停用" : "已啟用");
    } else if (e.target.closest(".del-btn")) {
      // 刪除主分類會連同底下子分類一起刪（D20）
      const extra = kind === "main" && item.subs.length > 0 ? `\n底下 ${item.subs.length} 個子分類會一起刪除。` : "";
      if (!window.confirm(`確定刪除「${item.name}」？${extra}`)) return;
      void run(() => api("DELETE", `/api/admin/${path(kind)}/${id}`), "已刪除");
    } else if (e.target.closest(".move-btn")) {
      const dir = Number(e.target.closest(".move-btn").dataset.dir);
      const ids = list.map((x) => x.id);
      const i = ids.indexOf(id);
      const j = i + dir;
      if (j < 0 || j >= ids.length) return;
      [ids[i], ids[j]] = [ids[j], ids[i]];
      const url = kind === "main" ? `/api/admin/main-categories/order?type=${type}` : `/api/admin/sub-categories/order?mainCategoryId=${main.id}`;
      void run(() => api("PUT", url, { ids }));
    }
  });

  treeEl.addEventListener(
    "blur",
    (e) => {
      const input = e.target.closest(".name-input");
      if (!input) return;
      const name = input.value.trim();
      if (!name || name === input.dataset.original) {
        input.value = input.dataset.original;
        return;
      }
      const row = input.closest("[data-kind][data-id]");
      void run(() => api("PUT", `/api/admin/${path(row.dataset.kind)}/${row.dataset.id}`, { name }), "已改名 ✓");
    },
    true
  );
  treeEl.addEventListener("keydown", (e) => {
    if (e.key === "Enter" && e.target.closest(".name-input")) {
      e.preventDefault();
      e.target.blur();
    }
  });

  void load();
})();
