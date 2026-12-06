# CI/CD 自動部署（GitHub Actions → Cloud Run）

部署一律走這套流程，不再手動 `gcloud builds submit`＋點 Console。實作選擇「Bash 腳本＋GitHub Actions」而非另寫小程式：流程本質是依序呼叫 `gcloud`／`curl`，腳本最直接、可在 Cloud Shell 單獨重跑，也不必多維護一個要建置的專案。

## 流程

```
push main ─▶ test（NUnit＋PostgreSQL）─▶ build（docker build、推 Artifact Registry）
          ─▶ [等 production 核准] ─▶ backup.sh（Cloud SQL 備份）
          ─▶ deploy.sh：建新修訂版本（不接流量，啟動時自動套 EF Migration，如 V004_Accounts）
                        ─▶ 候選網址 /health 煙霧測試 ─▶ 切全流量 ─▶ 正式網域再測
                        ─▶ 任何一步失敗：流量退回舊修訂版本
```

| 檔案 | 用途 |
|---|---|
| `.github/workflows/ci.yml` | PR／main 的 build＋測試，也被 deploy 重用 |
| `.github/workflows/deploy.yml` | 部署與手動退版（Actions → Deploy → Run workflow → rollback） |
| `deploy/backup.sh` | 先試 Cloud SQL 隨選備份；不支援（免費試用版）就匯出 SQL 到 `gs://<BUCKET>/predeploy/`；都失敗就中止 |
| `deploy/deploy.sh <標籤>` | 無流量部署＋煙霧測試＋切流量＋失敗退回 |
| `deploy/smoke.sh <網址>` | `/health`（200 且含 ok）與 `/auth/login`（200 或 302，LINE 登入已設定時會導向 LINE），會重試 |
| `deploy/rollback.sh [修訂版本]` | 只切流量退版 |

**關於 Migrator**：`tools/AllMoneyBack.Migrator` 是舊 SQLite 一次性匯入工具，與 V004 無關；V004 等資料轉換由網站啟動時的 EF Migration 執行（同一交易、核對失敗整批回滾），所以例行部署不跑 Migrator。Migration 失敗時新容器起不來，流量留在舊版，等於自動中止。

**資料庫退版**：流量退版不會退資料庫結構。V004 之後舊版（V003）程式無法寫入紀錄，真要退版請依 `docs/dev/README.md` 的 V004 回退步驟（先退程式、再 `dotnet ef database update V003_CategoryTree`），並以部署前備份為最後保障。

## 需要 CfSun 在 GCP／GitHub 做的一次性設定

以下在 **Cloud Shell** 貼上（把 `<專案 ID>` 換成實際值；`PROJECT_NUMBER` 用指令取得）。

### 1. 建部署用服務帳戶 `amb-deployer`

```bash
PROJECT_ID=<專案 ID>
PROJECT_NUMBER=$(gcloud projects describe $PROJECT_ID --format='value(projectNumber)')
gcloud iam service-accounts create amb-deployer --display-name="AllMoneyBack CI/CD deployer" --project=$PROJECT_ID
SA=amb-deployer@$PROJECT_ID.iam.gserviceaccount.com

# 部署 Cloud Run
gcloud projects add-iam-policy-binding $PROJECT_ID --member=serviceAccount:$SA --role=roles/run.admin
# 推映像到 Artifact Registry
gcloud artifacts repositories add-iam-policy-binding amb --location=asia-east1 --project=$PROJECT_ID \
  --member=serviceAccount:$SA --role=roles/artifactregistry.writer
# 讓 deployer 可以「以 amb-run 身分」部署服務
gcloud iam service-accounts add-iam-policy-binding amb-run@$PROJECT_ID.iam.gserviceaccount.com \
  --member=serviceAccount:$SA --role=roles/iam.serviceAccountUser --project=$PROJECT_ID
# 部署前備份（隨選備份／匯出）
gcloud projects add-iam-policy-binding $PROJECT_ID --member=serviceAccount:$SA --role=roles/cloudsql.editor
```

> 匯出備份時，寫入 bucket 的是 Cloud SQL 執行個體自己的服務帳戶；教學第 6、7 節的每日備份已授權過，通常不需再設。若 `backup.sh` 匯出報權限不足，把該帳戶（`gcloud sql instances describe amb-pg --format='value(serviceAccountEmailAddress)'`）加到備份 bucket 的「儲存空間物件管理員」。

### 2. 建 Workload Identity Federation（讓 GitHub 免金鑰登入）

```bash
gcloud services enable iamcredentials.googleapis.com sts.googleapis.com --project=$PROJECT_ID
gcloud iam workload-identity-pools create github --location=global --project=$PROJECT_ID --display-name="GitHub"
gcloud iam workload-identity-pools providers create-oidc github-oidc --location=global \
  --workload-identity-pool=github --project=$PROJECT_ID \
  --issuer-uri="https://token.actions.githubusercontent.com" \
  --attribute-mapping="google.subject=assertion.sub,attribute.repository=assertion.repository" \
  --attribute-condition="assertion.repository=='CF-Sun/AllMoneyBack'"
# 只允許這個 repo 冒用 amb-deployer
gcloud iam service-accounts add-iam-policy-binding $SA --project=$PROJECT_ID \
  --role=roles/iam.workloadIdentityUser \
  --member="principalSet://iam.googleapis.com/projects/$PROJECT_NUMBER/locations/global/workloadIdentityPools/github/attribute.repository/CF-Sun/AllMoneyBack"
# 記下這行輸出（填進 GCP_WIF_PROVIDER）
gcloud iam workload-identity-pools providers describe github-oidc --location=global \
  --workload-identity-pool=github --project=$PROJECT_ID --format='value(name)'
```

### 3. GitHub 設定（repo → Settings）

1. **Secrets and variables → Actions → Variables**，新增（皆非機密）：
   - `GCP_PROJECT_ID` = 專案 ID
   - `GCP_WIF_PROVIDER` = 上一步印出的 `projects/…/providers/github-oidc`
   - `GCP_DEPLOY_SA` = `amb-deployer@<專案 ID>.iam.gserviceaccount.com`
   - 選用（有預設值）：`GCP_REGION`（asia-east1）、`AR_REPO`（amb）、`PUBLIC_URL`
2. **Environments → New environment → `production`**，勾「Required reviewers」加上 CF-Sun。之後每次部署會在備份前停下等你按「Approve」。
3. （建議）Branches 對 `main` 設分支保護，要求 PR 與 `CI / test` 通過。

> 輸入欄位只用 `vars`，Actions 不存放任何服務帳戶金鑰或密碼；應用程式的機密仍在 Secret Manager，由 Cloud Run 服務現有設定提供，部署不會改動它們。

## 首次部署 PR #18（V004_Accounts）

1. 完成上面 1～3 步後，合併本 PR。若 deploy 沒因 `paths-ignore` 觸發（本 PR 含 workflow 與 deploy/ 檔案，會觸發），到 Actions → Deploy → Run workflow（action=deploy）。
2. test、build 綠燈後等 `production` 核准，按 Approve。
3. 看 Summary：備份方式、新舊修訂版本、煙霧測試結果。V004 會清空對話上下文（D36），屬預期。
4. **上線後請管理員把主分類「現金」「轉帳」改成真分類。**
5. 失敗時流量自動留在／退回舊版；需要手動退版用 Actions → Deploy → rollback。

## 已知限制

- 候選網址煙霧測試要求 Cloud Run 輸入控制為「全部」（教學目前設定）。若日後鎖成只走負載平衡器，候選測試會失敗，需改為只測正式網域。
- 本機（Cloud Shell）也可單獨跑：`export GCP_PROJECT_ID=…; deploy/backup.sh; deploy/deploy.sh <映像標籤>`。
