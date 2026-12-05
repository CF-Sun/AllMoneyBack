#!/usr/bin/env bash
# 部署新映像到 Cloud Run：用法 deploy.sh <映像標籤>
# 流程：記下現行修訂版本 → 以「不接流量」方式建新修訂版本（啟動時會自動套用 EF Migration）
#       → 對候選網址跑煙霧測試 → 全流量切過去 → 對正式網域再測一次。
# 任何一步失敗：流量留在（或退回）舊修訂版本，並以非 0 結束。
# 注意：新修訂版本啟動時才會跑資料庫 Migration；若 Migration 失敗（交易整批回滾），容器起不來，
#       流量始終在舊版，不需退版。若 Migration 已成功但之後才失敗，退版後仍需人工決定是否退資料庫結構
#       （見 docs/dev/README.md 與 deploy/README.md）。
set -euo pipefail
source "$(dirname "$0")/common.sh"

tag="${1:?用法：deploy.sh <映像標籤>}"
image="${IMAGE_BASE}:${tag}"
prev="$(serving_revision)"
[[ -n "$prev" ]] || die "找不到現行修訂版本"
log "現行修訂版本：${prev}；要部署：${image}"
gh_output previous_revision "$prev"

rollback() {
  log "⚠️ 部署失敗，流量退回 ${prev}"
  gcloud run services update-traffic "$CLOUD_RUN_SERVICE" --region="$GCP_REGION" \
    --project="$GCP_PROJECT_ID" --to-revisions="${prev}=100" >&2 || true
  gcloud run services update-traffic "$CLOUD_RUN_SERVICE" --region="$GCP_REGION" \
    --project="$GCP_PROJECT_ID" --remove-tags=candidate >&2 || true
  gh_summary "- ❌ 部署失敗，已退回 \`${prev}\`（若 Migration 已套用，請看 deploy/README.md 的資料庫退版）"
}

# 1) 建新修訂版本但不接流量；環境變數、密鑰、VPC 等設定沿用現有服務
if ! gcloud run deploy "$CLOUD_RUN_SERVICE" --image="$image" --region="$GCP_REGION" \
      --project="$GCP_PROJECT_ID" --no-traffic --tag=candidate --quiet >&2; then
  rollback; die "新修訂版本建立失敗（多半是啟動時 Migration 或設定錯誤，請看 Cloud Run 記錄）"
fi

candidate_url="$(gcloud run services describe "$CLOUD_RUN_SERVICE" --region="$GCP_REGION" \
  --project="$GCP_PROJECT_ID" --format='json' \
  | python3 -c 'import json,sys; d=json.load(sys.stdin); print(next(t["url"] for t in d["status"]["traffic"] if t.get("tag")=="candidate"))')"
new_rev="$(gcloud run services describe "$CLOUD_RUN_SERVICE" --region="$GCP_REGION" \
  --project="$GCP_PROJECT_ID" --format='json' \
  | python3 -c 'import json,sys; d=json.load(sys.stdin); print(next(t["revisionName"] for t in d["status"]["traffic"] if t.get("tag")=="candidate"))')"
gh_output new_revision "$new_rev"

# 2) 候選網址煙霧測試
if ! "$(dirname "$0")/smoke.sh" "$candidate_url"; then rollback; die "候選修訂版本煙霧測試失敗"; fi

# 3) 切全流量
gcloud run services update-traffic "$CLOUD_RUN_SERVICE" --region="$GCP_REGION" \
  --project="$GCP_PROJECT_ID" --to-revisions="${new_rev}=100" >&2

# 4) 正式網域再測一次
if ! "$(dirname "$0")/smoke.sh" "$PUBLIC_URL"; then rollback; die "正式網域煙霧測試失敗"; fi

gcloud run services update-traffic "$CLOUD_RUN_SERVICE" --region="$GCP_REGION" \
  --project="$GCP_PROJECT_ID" --remove-tags=candidate >&2 || true
log "✅ 部署完成：${prev} → ${new_rev}"
gh_summary "- ✅ 部署完成：\`${prev}\` → \`${new_rev}\`（映像 \`${tag}\`）"
