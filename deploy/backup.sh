#!/usr/bin/env bash
# 部署前備份 Cloud SQL。先試「隨選備份」；若執行個體不支援（例如免費試用版），
# 退而求其次匯出 SQL 到備份 bucket（gs://<BUCKET>/predeploy/）。任一成功即可，兩者都失敗就中止部署。
set -euo pipefail
source "$(dirname "$0")/common.sh"

label="${1:-predeploy-$(date -u +%Y%m%d-%H%M%S)}"

log "嘗試 Cloud SQL 隨選備份（${SQL_INSTANCE}）"
if gcloud sql backups create --instance="$SQL_INSTANCE" --project="$GCP_PROJECT_ID" \
     --description="$label" >&2; then
  log "✅ 隨選備份完成"
  gh_output backup "sql-backup:${label}"; gh_summary "- 備份：Cloud SQL 隨選備份 \`${label}\`"
  exit 0
fi

log "隨選備份失敗，改匯出 SQL 到 gs://${BACKUP_BUCKET}/predeploy/"
uri="gs://${BACKUP_BUCKET}/predeploy/${label}.sql.gz"
if gcloud sql export sql "$SQL_INSTANCE" "$uri" --database="$SQL_DATABASE" \
     --project="$GCP_PROJECT_ID" >&2; then
  log "✅ 匯出完成：${uri}"
  gh_output backup "$uri"; gh_summary "- 備份：匯出 \`${uri}\`"
  exit 0
fi

die "兩種備份都失敗，為避免無法復原，中止部署"
