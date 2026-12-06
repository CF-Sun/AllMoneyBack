#!/usr/bin/env bash
# 煙霧測試：用法 smoke.sh <基底網址>
# 檢查 /health 回 200 且含 "ok"（代表容器起來、資料庫連得上），以及 /auth/login 回 200。
# 注意是 /health 不是 /healthz（Cloud Run 前端會攔 /healthz）。
set -euo pipefail
base="${1:?用法：smoke.sh <基底網址>}"; base="${base%/}"
attempts="${SMOKE_ATTEMPTS:-12}"; wait_s="${SMOKE_WAIT_SECONDS:-5}"

check() { # check <路徑> <必含字串，可為空>
  local path="$1" must="$2" body code
  for ((i = 1; i <= attempts; i++)); do
    body="$(mktemp)"
    code="$(curl -sS -o "$body" -w '%{http_code}' --max-time 20 "${base}${path}" 2>/dev/null || echo 000)"
    if [[ "$code" == 200 ]] && { [[ -z "$must" ]] || grep -q "$must" "$body"; }; then
      echo "✅ ${path} → 200（第 ${i} 次）"; rm -f "$body"; return 0
    fi
    echo "… ${path} → ${code}（第 ${i}/${attempts} 次），${wait_s} 秒後重試" >&2
    rm -f "$body"; sleep "$wait_s"
  done
  echo "❌ ${path} 煙霧測試失敗" >&2; return 1
}

check /health '"ok"'
check /auth/login ''
echo "✅ 煙霧測試通過：${base}"
