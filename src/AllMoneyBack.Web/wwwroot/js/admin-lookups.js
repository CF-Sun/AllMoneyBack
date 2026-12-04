// 方式與分類維護（主管理員）：新增、改名、停用／啟用、上下排序、刪除（US-09、US-10）
(function () {
  "use strict";
  const { api, esc, toast } = window.AMB;
  let kind = "methods";
  const label = () => (kind === "methods" ? "方式" : "分類");

  function renderList(section, items) {
    const ul = section.querySelector(".lookup-list");
    if (items.length === 0) {
      ul.innerHTML = `<li class="py-4 text-center text-sm text-gray-400">尚無${label()}</li>`;
      return;
    }
    ul.innerHTML = items
      .map(
        (x, i) => `<li class="flex items-center gap-1 rounded-xl border border-gray-100 py-1 pl-1 pr-1 ${x.isActive ? "bg-surface" : "bg-gray-50"}" data-id="${x.id}">
        <div class="flex flex-col">
          <button type="button" class="move-btn flex h-6 w-9 items-center justify-center rounded text-gray-400 hover:bg-gray-100 hover:text-gray-700 disabled:opacity-20" data-dir="-1" ${i === 0 ? "disabled" : ""} aria-label="上移">${AMBIcon("chevron-up", "h-4 w-4")}</button>
          <button type="button" class="move-btn flex h-6 w-9 items-center justify-center rounded text-gray-400 hover:bg-gray-100 hover:text-gray-700 disabled:opacity-20" data-dir="1" ${i === items.length - 1 ? "disabled" : ""} aria-label="下移">${AMBIcon("chevron-down", "h-4 w-4")}</button>
        </div>
        <input class="name-input h-10 min-w-0 flex-1 rounded-lg border border-transparent bg-transparent px-2 text-base md:text-sm hover:border-gray-200 focus:border-green-500 focus:outline-none ${
          x.isActive ? "" : "text-gray-400 line-through"
        }" value="${esc(x.name)}" maxlength="30" data-original="${esc(x.name)}" />
        <button type="button" class="active-btn h-8 shrink-0 rounded-full px-2.5 text-xs font-semibold ${x.isActive ? "bg-green-50 text-green-700" : "bg-gray-200 text-gray-500"}">${x.isActive ? "啟用中" : "已停用"}</button>
        <button type="button" class="del-btn flex h-10 w-10 shrink-0 items-center justify-center rounded-full text-gray-400 hover:bg-red-50 hover:text-red-500" aria-label="刪除">${AMBIcon("trash", "h-[18px] w-[18px]")}</button>
      </li>`
      )
      .join("");
  }

  async function load() {
    document.querySelectorAll(".kind-btn").forEach((b) => {
      b.className = `kind-btn h-9 flex-1 rounded-full px-4 text-sm font-medium transition-colors ${b.dataset.kind === kind ? "bg-surface text-gray-900 shadow-sm dark:bg-gray-300" : "text-gray-500 hover:text-gray-700"}`;
      b.setAttribute("aria-pressed", String(b.dataset.kind === kind));
    });
    try {
      const items = await api("GET", `/api/admin/${kind}`);
      for (const section of document.querySelectorAll("section[data-type]")) {
        const list = items.filter((x) => x.type === section.dataset.type);
        section._items = list;
        renderList(section, list);
      }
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

  document.querySelectorAll(".kind-btn").forEach((b) =>
    b.addEventListener("click", () => {
      kind = b.dataset.kind;
      void load();
    })
  );

  for (const section of document.querySelectorAll("section[data-type]")) {
    const type = section.dataset.type;
    section.querySelector(".add-form").addEventListener("submit", (e) => {
      e.preventDefault();
      const input = e.target.name;
      const name = input.value.trim();
      if (!name) return;
      void run(async () => {
        await api("POST", `/api/admin/${kind}`, { type, name });
        input.value = "";
      }, "已新增 ✓");
    });

    const ul = section.querySelector(".lookup-list");
    ul.addEventListener("click", (e) => {
      const li = e.target.closest("li[data-id]");
      if (!li) return;
      const id = Number(li.dataset.id);
      const item = section._items.find((x) => x.id === id);
      if (e.target.closest(".active-btn")) {
        void run(() => api("PATCH", `/api/admin/${kind}/${id}/active`, { isActive: !item.isActive }), item.isActive ? "已停用" : "已啟用");
      } else if (e.target.closest(".del-btn")) {
        if (!window.confirm(`確定刪除「${item.name}」？`)) return;
        void run(() => api("DELETE", `/api/admin/${kind}/${id}`), "已刪除");
      } else if (e.target.closest(".move-btn")) {
        const dir = Number(e.target.closest(".move-btn").dataset.dir);
        const ids = section._items.map((x) => x.id);
        const i = ids.indexOf(id);
        const j = i + dir;
        if (j < 0 || j >= ids.length) return;
        [ids[i], ids[j]] = [ids[j], ids[i]];
        void run(() => api("PUT", `/api/admin/${kind}/order?type=${type}`, { ids }));
      }
    });

    ul.addEventListener(
      "blur",
      (e) => {
        const input = e.target.closest(".name-input");
        if (!input) return;
        const name = input.value.trim();
        if (!name || name === input.dataset.original) {
          input.value = input.dataset.original;
          return;
        }
        const id = Number(input.closest("li").dataset.id);
        void run(() => api("PUT", `/api/admin/${kind}/${id}`, { name }), "已改名 ✓");
      },
      true
    );
    ul.addEventListener("keydown", (e) => {
      if (e.key === "Enter" && e.target.closest(".name-input")) {
        e.preventDefault();
        e.target.blur();
      }
    });
  }

  void load();
})();
