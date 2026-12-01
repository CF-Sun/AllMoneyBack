// 帳號管理（主管理員）：待開通／已開通／已停用／已拒絕（US-04）
(function () {
  "use strict";
  const { api, esc, toast, me } = window.AMB;
  const body = document.getElementById("users-body");
  let status = "pending";

  const ACTIONS = {
    pending: [["approve", "開通", "bg-green-600 text-white hover:bg-green-700"], ["reject", "拒絕", "bg-gray-100 text-gray-600 hover:bg-gray-200"]],
    active: [["disable", "停用", "bg-red-50 text-red-600 hover:bg-red-100"]],
    disabled: [["enable", "重新啟用", "bg-green-50 text-green-700 hover:bg-green-100"]],
    rejected: [["approve", "改為開通", "bg-green-50 text-green-700 hover:bg-green-100"]],
  };

  function fmt(t) {
    return t ? new Date(t).toLocaleString("zh-TW", { timeZone: "Asia/Taipei", hour12: false }) : "-";
  }

  function render(users) {
    document.querySelectorAll(".tab-btn").forEach((b) => {
      b.className = `tab-btn flex-1 px-4 py-2 text-sm font-medium ${b.dataset.status === status ? "bg-green-600 text-white" : "text-gray-600 hover:bg-gray-50"}`;
    });
    if (users.length === 0) {
      body.innerHTML = '<div class="py-16 text-center text-gray-400">沒有資料</div>';
      return;
    }
    body.innerHTML =
      '<div class="space-y-1.5">' +
      users
        .map((u) => {
          const self = u.id === me;
          const admin = u.role === "admin";
          const btns = self || admin ? `<span class="text-xs text-gray-400">${admin ? "主管理員" : ""}</span>` : (ACTIONS[status] || [])
            .map(([a, label, cls]) => `<button type="button" data-id="${u.id}" data-action="${a}" class="act-btn rounded-lg px-3 py-1.5 text-sm font-medium ${cls}">${label}</button>`)
            .join("");
          const avatar = u.pictureUrl
            ? `<img src="${esc(u.pictureUrl)}" alt="" class="h-10 w-10 rounded-full object-cover" referrerpolicy="no-referrer" />`
            : '<div class="flex h-10 w-10 items-center justify-center rounded-full bg-gray-200">👤</div>';
          return `<div class="flex items-center gap-3 rounded-lg bg-white px-4 py-3 shadow-sm">
            ${avatar}
            <div class="min-w-0 flex-1">
              <div class="truncate text-sm font-medium text-gray-800">${esc(u.name)}${self ? "（你）" : ""}</div>
              <div class="text-xs text-gray-400">首次登入 ${fmt(u.createdAt)} · 最近登入 ${fmt(u.lastLoginAt)}</div>
            </div>
            <div class="flex gap-2">${btns}</div>
          </div>`;
        })
        .join("") +
      "</div>";
  }

  async function load() {
    try {
      render(await api("GET", `/api/admin/users?status=${status}`));
    } catch (err) {
      body.innerHTML = `<div class="py-16 text-center text-red-500">${esc(err.message)}</div>`;
    }
  }

  document.getElementById("tabs").addEventListener("click", (e) => {
    const b = e.target.closest(".tab-btn");
    if (!b) return;
    status = b.dataset.status;
    void load();
  });

  body.addEventListener("click", async (e) => {
    const b = e.target.closest(".act-btn");
    if (!b) return;
    b.disabled = true;
    try {
      await api("POST", `/api/admin/users/${b.dataset.id}/${b.dataset.action}`);
      toast("已更新 ✓");
    } catch (err) {
      toast(err.message);
    }
    void load();
  });

  void load();
})();
