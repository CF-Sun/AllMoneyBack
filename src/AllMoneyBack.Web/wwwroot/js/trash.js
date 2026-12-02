// 垃圾桶：只看得到、也只能還原自己刪掉的紀錄（US-07）
// [調整] BUG-14：「刪除於」用後端回傳的台北日期 deletedDate，不再切 UTC 字串
(function () {
  "use strict";
  const { api, esc, money, toast, lookupLabel } = window.AMB;
  const body = document.getElementById("trash-body");
  let items = [];

  function daysLeft(deletedAt) {
    const passed = Math.floor((Date.now() - new Date(deletedAt).getTime()) / 86400000);
    return Math.max(0, 30 - passed);
  }

  function render() {
    if (items.length === 0) {
      body.innerHTML = '<div class="py-16 text-center text-gray-400">垃圾桶是空的 🎉</div>';
      return;
    }
    body.innerHTML =
      '<div class="space-y-1.5">' +
      items
        .map(
          (r) => `<div class="flex items-center gap-3 rounded-lg bg-white px-4 py-3 shadow-sm">
        <div class="min-w-0 flex-1">
          <div class="truncate text-sm font-medium text-gray-700">${esc(r.date)} ${esc(r.note || "（無備註）")}</div>
          <div class="text-xs text-gray-400">${lookupLabel(r.method)}${r.category ? " · " + lookupLabel(r.category) : ""} · 刪除於 ${esc(r.deletedDate || "")} · 剩 ${daysLeft(r.deletedAt)} 天</div>
        </div>
        <div class="font-semibold ${r.type === "income" ? "text-green-600" : "text-gray-500"}">${r.type === "income" ? "+" : "-"}${money(r.amount)}</div>
        <button type="button" data-id="${r.id}" class="restore-btn rounded-lg bg-green-50 px-3 py-1.5 text-sm font-medium text-green-700 hover:bg-green-100">復原</button>
      </div>`
        )
        .join("") +
      "</div>";
  }

  async function load() {
    try {
      items = (await api("GET", "/api/trash")).items;
      render();
    } catch (err) {
      body.innerHTML = `<div class="py-16 text-center text-red-500">${esc(err.message)}</div>`;
    }
  }

  body.addEventListener("click", async (e) => {
    const b = e.target.closest(".restore-btn");
    if (!b) return;
    try {
      await api("POST", `/api/trash/${b.dataset.id}/restore`);
      toast("已復原 ✓");
    } catch (err) {
      toast(err.message);
    }
    void load();
  });

  void load();
})();
