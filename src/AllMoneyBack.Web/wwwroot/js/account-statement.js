// [新增] V006 單一帳戶明細（US-46、D79、S1～S5）：期初、區間開始餘額、逐筆進出與累計餘額、區間結束餘額、今天的目前餘額
(function () {
  "use strict";
  const { api, esc, money, signedMoney, balanceClass, lookupLabel, accountLabel, today, toast } = window.AMB;
  const $ = (id) => document.getElementById(id);
  const root = $("statement");
  if (!root) return;
  const accountId = Number(root.dataset.accountId);
  const body = $("st-body");
  const q = new URLSearchParams(location.search);
  const thisMonth = today().slice(0, 7);
  const valid = (m) => /^\d{4}-\d{2}$/.test(m || "");
  $("st-from").value = valid(q.get("from")) ? q.get("from") : thisMonth;
  $("st-to").value = valid(q.get("to")) ? q.get("to") : $("st-from").value;

  const KIND = { income: "收入", expense: "支出", transfer_in: "轉入", transfer_out: "轉出" };

  function summary(label, v, strong) {
    return `<div class="rounded-xl bg-gray-50 px-3 py-2.5"><div class="text-xs text-gray-500">${label}</div><div class="mt-0.5 ${strong ? "text-xl font-bold" : "text-base font-semibold"} ${balanceClass(v)}">${signedMoney(v)}</div></div>`;
  }

  function rowHtml(r) {
    const title =
      r.kind === "transfer_in"
        ? `從 ${accountLabel(r.counterAccount)} 轉入`
        : r.kind === "transfer_out"
          ? `轉到 ${accountLabel(r.counterAccount)}`
          : `${lookupLabel(r.mainCategory)}${r.subCategory ? `／${lookupLabel(r.subCategory)}` : ""}`;
    const sub = [KIND[r.kind], r.isTransferFee ? "轉帳手續費" : "", r.note ? esc(r.note) : ""].filter(Boolean).join(" · ");
    const color = r.kind === "income" || r.kind === "transfer_in" ? "text-green-600" : r.kind === "expense" ? "text-gray-900" : "text-gray-500";
    const href = `/records?month=${r.date.slice(0, 7)}&${r.transferId ? `transfer=${r.transferId}` : `record=${r.recordId}`}`;
    return `<a href="${href}" class="flex items-center gap-3 py-2.5 pl-4 pr-3 hover:bg-gray-50 ${r.isFuture ? "opacity-60" : ""}">
      <div class="w-20 shrink-0 text-xs text-gray-500">${esc(r.date)}${r.isFuture ? '<br /><span class="rounded bg-amber-50 px-1 text-amber-700">未來</span>' : ""}</div>
      <div class="min-w-0 flex-1"><div class="truncate text-[15px] font-medium text-gray-900">${title}</div><div class="truncate text-xs text-gray-500">${sub}</div></div>
      <div class="shrink-0 text-right"><div class="text-[15px] font-semibold ${color}">${r.delta >= 0 ? "+" : "-"}${money(Math.abs(r.delta))}</div>
        <div class="text-xs ${balanceClass(r.balance)}">餘額 ${signedMoney(r.balance)}</div></div>
    </a>`;
  }

  async function load() {
    const p = new URLSearchParams({ from: $("st-from").value, to: $("st-to").value });
    history.replaceState(null, "", `?${p}`);
    body.innerHTML = '<div class="py-16 text-center text-gray-400">載入中…</div>';
    try {
      const d = await api("GET", `/api/accounts/${accountId}/statement?${p}`);
      $("st-title").innerHTML = `${esc(d.account.name)}${d.account.isActive ? "" : '<span class="ml-1 text-sm font-normal text-gray-400">（已停用）</span>'} 明細`;
      body.innerHTML = `<div class="mb-3 grid grid-cols-2 gap-2">${summary("期初餘額", d.openingBalance)}${summary(`區間開始（${esc(d.from)}）`, d.startBalance)}</div>
        <div class="divide-y divide-gray-100 overflow-hidden rounded-2xl bg-surface shadow-sm">${
          d.rows.length === 0 ? '<p class="p-6 text-center text-sm text-gray-500">這段期間沒有進出</p>' : d.rows.map(rowHtml).join("")
        }</div>
        <div class="mt-3 grid grid-cols-2 gap-2">${summary(`區間結束（${esc(d.to)}）`, d.endBalance)}${summary(`目前餘額（今天 ${esc(d.asOf)}）`, d.currentBalance, true)}</div>
        <p class="mt-2 px-1 text-xs text-gray-500">區間內：收入 ${money(d.totals.income)}、支出 ${money(d.totals.expense)}、轉入 ${money(d.totals.transferIn)}、轉出 ${money(d.totals.transferOut)}</p>`;
    } catch (err) {
      body.innerHTML = `<div class="py-16 text-center text-gray-500">${esc(err.status === 404 ? "找不到該帳戶" : err.message)}</div>`;
      if (err.status !== 404) toast(err.message);
    }
  }

  $("st-apply").addEventListener("click", () => void load());
  void load();
})();
