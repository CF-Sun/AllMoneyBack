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
        (x, i) => `<li class="flex items-center gap-2 rounded-lg border border-gray-100 px-3 py-2 ${x.isActive ? "bg-white" : "bg-gray-50"}" data-id="${x.id}">
        <div class="flex flex-col">
          <button type="button" class="move-btn text-xs leading-none text-gray-400 hover:text-gray-700 disabled:opacity-20" data-dir="-1" ${i === 0 ? "disabled" : ""} title="上移">▲</button>
          <button type="button" class="move-btn text-xs leading-none text-gray-400 hover:text-gray-700 disabled:opacity-20" data-dir="1" ${i === items.length - 1 ? "disabled" : ""} title="下移">▼</button>
        </div>
        <input class="name-input min-w-0 flex-1 rounded border border-transparent px-2 py-1 text-sm hover:border-gray-200 focus:border-green-500 focus:outline-none ${
          x.isActive ? "" : "text-gray-400 line-through"
        }" value="${esc(x.name)}" maxlength="30" data-original="${esc(x.name)}" />
        <button type="button" class="active-btn rounded px-2 py-1 text-xs font-medium ${x.isActive ? "bg-green-50 text-green-700" : "bg-gray-200 text-gray-500"}">${x.isActive ? "啟用中" : "已停用"}</button>
        <button type="button" class="del-btn rounded p-1 text-gray-300 hover:bg-red-50 hover:text-red-500" title="刪除">🗑</button>
      </li>`
      )
      .join("");
  }

  async function load() {
    document.querySelectorAll(".kind-btn").forEach((b) => {
      b.className = `kind-btn flex-1 px-4 py-2 text-sm font-medium ${b.dataset.kind === kind ? "bg-green-600 text-white" : "text-gray-600 hover:bg-gray-50"}`;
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
