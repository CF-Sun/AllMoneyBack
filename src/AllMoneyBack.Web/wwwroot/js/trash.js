// 垃圾桶：只看得到、也只能還原自己刪掉的紀錄（US-07）
// [調整] BUG-14：「刪除於」用後端回傳的台北日期 deletedDate，不再切 UTC 字串
(function () {
  "use strict";
  const { api, esc, money, toast, lookupLabel, accountLabel } = window.AMB;
  const body = document.getElementById("trash-body");
  let items = [];

  function daysLeft(deletedAt) {
    const passed = Math.floor((Date.now() - new Date(deletedAt).getTime()) / 86400000);
    return Math.max(0, 30 - passed);
  }

  function render() {
    if (items.length === 0) {
      body.innerHTML = `<div class="flex flex-col items-center py-16 text-center text-gray-500">
        <span class="mb-3 flex h-14 w-14 items-center justify-center rounded-full bg-gray-100 text-gray-400">${AMBIcon("trash", "h-7 w-7")}</span>
        <p class="font-medium text-gray-700">垃圾桶是空的</p></div>`;
      return;
    }
    body.innerHTML =
      '<div class="divide-y divide-gray-100 overflow-hidden rounded-2xl bg-surface shadow-sm">' +
      items
        .map(
          (r) => `<div class="flex items-center gap-3 py-3 pl-4 pr-3">
        <div class="min-w-0 flex-1">
          <div class="truncate text-[15px] font-medium text-gray-800">${esc(r.date)} ${esc(r.note || "（無備註）")}</div>
          <div class="text-xs text-gray-500">${lookupLabel(r.mainCategory)}${r.subCategory ? "／" + lookupLabel(r.subCategory) : ""} · ${accountLabel(r.account)} · 刪除於 ${esc(r.deletedDate || "")} · 剩 ${daysLeft(r.deletedAt)} 天</div>
        </div>
        <div class="font-semibold ${r.type === "income" ? "text-green-600" : "text-gray-500"}">${r.type === "income" ? "+" : "-"}${money(r.amount)}</div>
        <button type="button" data-id="${r.id}" class="restore-btn pressable h-10 shrink-0 rounded-full bg-green-50 px-4 text-sm font-semibold text-green-700 hover:bg-green-100">復原</button>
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
