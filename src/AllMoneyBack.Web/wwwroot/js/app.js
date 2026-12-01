// 共用工具：API 呼叫（帶 Antiforgery Token）、金額格式、HTML 跳脫
(function () {
  "use strict";

  const token = document.querySelector('meta[name="csrf-token"]')?.content ?? "";

  async function api(method, url, body) {
    const opts = { method, headers: { Accept: "application/json" }, credentials: "same-origin" };
    if (method !== "GET") opts.headers["RequestVerificationToken"] = token;
    if (body !== undefined) {
      opts.headers["Content-Type"] = "application/json";
      opts.body = JSON.stringify(body);
    }
    const res = await fetch(url, opts);
    if (res.status === 401) {
      location.href = "/auth/login";
      throw new Error("請先登入");
    }
    if (res.status === 204) return null;
    const data = await res.json().catch(() => ({}));
    if (!res.ok) {
      if (data.code === "ACCOUNT_NOT_ACTIVE") location.href = "/pending";
      const err = new Error(data.message || "發生錯誤，請稍後再試");
      err.code = data.code;
      err.status = res.status;
      err.errors = data.errors;
      throw err;
    }
    return data;
  }

  function esc(s) {
    return String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
  }

  function money(n) {
    return "$" + Number(n || 0).toLocaleString("zh-TW");
  }

  function pad(n) {
    return String(n).padStart(2, "0");
  }

  function fmtDate(d) {
    return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}`;
  }

  function today() {
    // 以台北時間計算今天
    return new Intl.DateTimeFormat("en-CA", { timeZone: "Asia/Taipei" }).format(new Date());
  }

  let toastTimer;
  function toast(text) {
    const el = document.getElementById("toast");
    if (!el) return;
    el.textContent = text;
    el.classList.remove("hidden");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.classList.add("hidden"), 1800);
  }

  function ownerLabel(owner) {
    return esc(owner.name) + (owner.isActive ? "" : "（已停用）");
  }

  function lookupLabel(l) {
    return l ? esc(l.name) + (l.isActive ? "" : "（已停用）") : "";
  }

  window.AMB = {
    api,
    esc,
    money,
    pad,
    fmtDate,
    today,
    toast,
    ownerLabel,
    lookupLabel,
    me: Number(document.body.dataset.me || 0),
    isAdmin: document.body.dataset.admin === "1",
  };
})();
