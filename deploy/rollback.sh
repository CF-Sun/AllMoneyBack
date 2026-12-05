#!/usr/bin/env bash
# 手動退版：用法 rollback.sh [修訂版本名稱]；省略則退到「前一個」可用修訂版本。
# 只切流量，不動資料庫結構（資料庫退版見 deploy/README.md）。
set -euo pipefail
source "$(dirname "$0")/common.sh"

target="${1:-}"
cur="$(serving_revision)"
if [[ -z "$target" ]]; then
  target="$(gcloud run revisions list --service="$CLOUD_RUN_SERVICE" --region="$GCP_REGION" \
    --project="$GCP_PROJECT_ID" --sort-by='~metadata.creationTimestamp' --format='value(metadata.name)' \
    | grep -vx "$cur" | head -1)"
fi
[[ -n "$target" ]] || die "找不到可退回的修訂版本"
log "流量 ${cur} → ${target}"
gcloud run services update-traffic "$CLOUD_RUN_SERVICE" --region="$GCP_REGION" \
  --project="$GCP_PROJECT_ID" --to-revisions="${target}=100" >&2
"$(dirname "$0")/smoke.sh" "$PUBLIC_URL"
gh_summary "- ↩️ 已退版：\`${cur}\` → \`${target}\`"
log "✅ 退版完成"
