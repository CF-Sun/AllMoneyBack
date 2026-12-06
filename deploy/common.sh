#!/usr/bin/env bash
# 共用設定與函式。由其他腳本 source，不單獨執行。
# 所有值都來自環境變數（GitHub Actions 的 Variables），腳本內不放任何機密。
set -euo pipefail

: "${GCP_PROJECT_ID:?請設定 GCP_PROJECT_ID}"
GCP_REGION="${GCP_REGION:-asia-east1}"
CLOUD_RUN_SERVICE="${CLOUD_RUN_SERVICE:-allmoneyback}"
SQL_INSTANCE="${SQL_INSTANCE:-amb-pg}"
AR_REPO="${AR_REPO:-amb}"
BACKUP_BUCKET="${BACKUP_BUCKET:-${GCP_PROJECT_ID}-backups}"
SQL_DATABASE="${SQL_DATABASE:-allmoneyback}"
PUBLIC_URL="${PUBLIC_URL:-https://allmoneyback.howhan.com.tw}"
IMAGE_BASE="${GCP_REGION}-docker.pkg.dev/${GCP_PROJECT_ID}/${AR_REPO}/web"

log() { printf '[%s] %s\n' "$(date -u +%H:%M:%S)" "$*" >&2; }
die() { log "❌ $*"; exit 1; }

# 目前實際接 100% 流量的修訂版本名稱
serving_revision() {
  gcloud run services describe "$CLOUD_RUN_SERVICE" --region="$GCP_REGION" --project="$GCP_PROJECT_ID" \
    --format='value(status.traffic[0].revisionName)'
}

# 寫到 GitHub Actions 的步驟輸出與摘要（本機執行時略過）
gh_output() { [[ -n "${GITHUB_OUTPUT:-}" ]] && echo "$1=$2" >> "$GITHUB_OUTPUT" || true; }
gh_summary() { [[ -n "${GITHUB_STEP_SUMMARY:-}" ]] && echo "$*" >> "$GITHUB_STEP_SUMMARY" || true; }
