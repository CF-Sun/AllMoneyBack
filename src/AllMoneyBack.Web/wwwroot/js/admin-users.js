// 帳號管理（主管理員）：待開通／已開通／已停用／已拒絕（US-04）、指派或取消管理員（US-25）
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
      b.className = `tab-btn h-9 flex-1 whitespace-nowrap rounded-full px-2 text-sm font-medium transition-colors ${b.dataset.status === status ? "bg-surface text-gray-900 shadow-sm dark:bg-gray-300" : "text-gray-500 hover:text-gray-700"}`;
      b.setAttribute("aria-pressed", String(b.dataset.status === status));
    });
    if (users.length === 0) {
      body.innerHTML = '<div class="py-16 text-center text-gray-400">沒有資料</div>';
      return;
    }
    body.innerHTML =
      '<div class="divide-y divide-gray-100 overflow-hidden rounded-2xl bg-surface shadow-sm">' +
      users
        .map((u) => {
          const self = u.id === me;
          const owner = u.role === "owner";
          // 已開通者可設為／取消管理員（只能指派給已開通的人，R2）
          const roleBtn =
            status === "active" && !owner
              ? u.role === "manager"
                ? `<button type="button" data-id="${u.id}" data-role="user" class="role-btn pressable h-10 rounded-full bg-gray-100 px-4 text-sm font-semibold text-gray-600 hover:bg-gray-200">取消管理員</button>`
                : `<button type="button" data-id="${u.id}" data-role="manager" class="role-btn pressable h-10 rounded-full bg-indigo-50 px-4 text-sm font-semibold text-indigo-700 hover:bg-indigo-100">設為管理員</button>`
              : "";
          const btns =
            self || owner
              ? ""
              : roleBtn +
                (ACTIONS[status] || [])
                  .map(([a, label, cls]) => `<button type="button" data-id="${u.id}" data-action="${a}" class="act-btn pressable h-10 rounded-full px-4 text-sm font-semibold ${cls}">${label}</button>`)
                  .join("");
          const badge =
            u.role === "user"
              ? ""
              : `<span class="ml-1.5 rounded-full px-2 py-0.5 text-[11px] font-semibold ${owner ? "bg-amber-100 text-amber-700" : "bg-indigo-50 text-indigo-700"}">${esc(u.roleLabel)}</span>`;
          const avatar = u.pictureUrl
            ? `<img src="${esc(u.pictureUrl)}" alt="" class="h-10 w-10 rounded-full object-cover" referrerpolicy="no-referrer" />`
            : `<div class="flex h-10 w-10 items-center justify-center rounded-full bg-gray-100 text-gray-400">${AMBIcon("user", "h-5 w-5")}</div>`;
          return `<div class="flex flex-wrap items-center gap-3 px-4 py-3">
            ${avatar}
            <div class="min-w-0 flex-1">
              <div class="truncate text-sm font-medium text-gray-800">${esc(u.name)}${self ? "（你）" : ""}${badge}</div>
              <div class="text-xs text-gray-500">首次登入 ${fmt(u.createdAt)} · 最近登入 ${fmt(u.lastLoginAt)}</div>
            </div>
            <div class="ml-auto flex gap-2">${btns}</div>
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
    const b = e.target.closest(".act-btn, .role-btn");
    if (!b) return;
    b.disabled = true;
    try {
      if (b.classList.contains("role-btn")) await api("PUT", `/api/admin/users/${b.dataset.id}/role`, { role: b.dataset.role });
      else await api("POST", `/api/admin/users/${b.dataset.id}/${b.dataset.action}`);
      toast("已更新 ✓");
    } catch (err) {
      toast(err.message);
    }
    void load();
  });

  void load();
})();
