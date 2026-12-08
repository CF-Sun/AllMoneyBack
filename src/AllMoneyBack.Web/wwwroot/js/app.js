// 共用工具：API 呼叫（帶 Antiforgery Token）、金額格式、HTML 跳脫
(function () {
  "use strict";

  const token = document.querySelector('meta[name="csrf-token"]')?.content ?? "";

  async function api(method, url, body, headers) {
    const opts = { method, headers: { Accept: "application/json", ...(headers || {}) }, credentials: "same-origin" };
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
    // [調整] BUG-14：優先用後端回傳的台北日期（版面 body data-today），沒有才用瀏覽器以 Asia/Taipei 換算
    return document.body.dataset.today || new Intl.DateTimeFormat("en-CA", { timeZone: "Asia/Taipei" }).format(new Date());
  }

  // [新增] 冪等鍵（Idempotency-Key）：開表單時產生、重試沿用
  function uuid() {
    if (window.crypto?.randomUUID) return window.crypto.randomUUID();
    const b = window.crypto.getRandomValues(new Uint8Array(16));
    b[6] = (b[6] & 0x0f) | 0x40;
    b[8] = (b[8] & 0x3f) | 0x80;
    const h = Array.from(b, (x) => x.toString(16).padStart(2, "0")).join("");
    return `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20)}`;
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

  // [新增] 帳戶：停用加「（已停用）」（SA 子帳戶 8.1）
  function accountLabel(a) {
    return a ? esc(a.name) + (a.isActive ? "" : "（已停用）") : "";
  }

  // [新增] V006：轉帳標題「郵局 → 現金」（停用帳戶加註記）、負數餘額紅字
  function transferLabel(t) {
    return `${accountLabel(t.fromAccount)} → ${accountLabel(t.toAccount)}`;
  }

  function balanceClass(n) {
    return Number(n) < 0 ? "text-red-600" : "text-gray-900";
  }

  // 餘額可為負：「-$1,234」
  function signedMoney(n) {
    const v = Number(n || 0);
    return (v < 0 ? "-" : "") + money(Math.abs(v));
  }

  // 圖表配色：8 色＋「其他」灰色，報表與儀表板共用
  const chartColors = ["#22c55e", "#3b82f6", "#f59e0b", "#a855f7", "#ef4444", "#14b8a6", "#ec4899", "#0ea5e9"];
  const othersColor = "#94a3b8";

  window.AMB = {
    api,
    esc,
    money,
    pad,
    fmtDate,
    today,
    uuid,
    toast,
    ownerLabel,
    lookupLabel,
    accountLabel,
    transferLabel,
    balanceClass,
    signedMoney,
    me: Number(document.body.dataset.me || 0),
    role: document.body.dataset.role || "user", // owner／manager／user
    chartColors,
    othersColor,
  };
})();
