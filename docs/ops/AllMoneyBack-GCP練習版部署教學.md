# AllMoneyBack GCP 練習版部署教學（從零開始）

- 版本：v1.0（2026-12-01）
- 對象：第一次使用 GCP 的 CfSun，照著一步一步做
- 依據：[`docs/sa/AllMoneyBack-改版SA規格書.md`](../sa/AllMoneyBack-改版SA規格書.md) 第 3、7、9.4、14 節；[`docs/dev/README.md`](../dev/README.md)（環境變數）；CfSun 提供的「練習版」規格表
- 區域：`asia-east1`（台灣彰化）；網域：`allmoneyback.howhan.com.tw`

> 本文件只提供步驟與指令，不會代你建立任何雲端資源。所有 `<…>` 請換成你自己的值；**密碼、金鑰一律不要貼到 repo、聊天或截圖裡**。

---

## 0. 先看全貌

### 0.1 練習版規格（照 CfSun 附圖）

| 項目 | 練習版設定 | 本文章節 |
|---|---|---|
| Cloud Run | 1 vCPU / 512 MiB，最少 0、最多 2 個執行個體 | 第 10 節 |
| Cloud SQL | PostgreSQL 16、Enterprise 版、Sandbox 等級（`db-f1-micro`）、10 GB、不開高可用、**只用私有 IP** | 第 4、5 節 |
| 負載平衡 | 外部應用程式負載平衡器（ALB）+ Google 代管憑證 + IPv4/IPv6（無法再縮） | 第 11、12 節 |
| Cloud Armor | 1 個政策 + 1 條速率限制規則 | 第 13 節 |
| Cloud Storage + CDN | Standard 等級、1 個 bucket、開版本控管；CDN 掛在 ALB 後端 | 第 6、11 節 |
| Secret Manager / KMS | 各用一套（機密放 Secret Manager；1 把 KMS 金鑰加密備份 bucket） | 第 6、8 節 |
| Logging / Monitoring | 預設值 + 1 個 uptime check | 第 16 節 |
| VPC / Cloud NAT | Direct VPC egress（**必要**，連私有 IP 資料庫）；Cloud NAT + 1 個固定 IP（**最後再做，可選**） | 第 4、18 節 |

> 注意：因為資料庫「只用私有 IP」，**VPC 與 Direct VPC egress 一定要先做**（第 4 節），否則 Cloud Run 連不到資料庫。附圖說「最後再做、可選」的是 **Cloud NAT + 固定 IP**，那只在對方要求白名單固定來源 IP 時才需要。

### 0.2 架構圖

```mermaid
flowchart LR
  U[瀏覽器 / LINE App] -- HTTPS --> LB
  subgraph GCP[GCP 專案 asia-east1]
    LB[外部 ALB<br/>IPv4 + IPv6<br/>代管憑證 + Cloud CDN] --> ARMOR{Cloud Armor<br/>速率限制}
    ARMOR --> CR[Cloud Run<br/>allmoneyback]
    CR -- Direct VPC egress --> VPC[(VPC amb-vpc)]
    VPC -- 私有 IP --> SQL[(Cloud SQL<br/>PostgreSQL 16)]
    CR --> SM[Secret Manager]
    CS[Cloud Scheduler] -- OIDC --> LB
    SQL -- 每日匯出 --> GCS[(Cloud Storage<br/>備份 bucket<br/>版本控管 + KMS)]
    MON[Monitoring<br/>uptime check] --> LB
    NAT[Cloud NAT + 固定 IP<br/>可選] -.-> VPC
  end
  CR --> LINE[LINE API]
  CR --> CL[Claude API]
```

### 0.3 預估月費（練習版，2026-12 參考價）

以下為美元概估，實際以 [GCP 價格計算機](https://cloud.google.com/products/calculator) 與帳單為準（匯率以 1 USD ≈ 32 NTD 粗估）。

| 項目 | 估計（USD/月） | 說明 |
|---|---|---|
| 外部 ALB | 約 18～19 | 轉送規則前 5 條共用一個費率（每小時約 0.025）；本文用 4 條（IPv4/IPv6 × 443/80） |
| Cloud Armor | 約 6 | 政策 5 + 規則 1，另每百萬請求約 0.75 |
| Cloud SQL `db-f1-micro` | 約 10～13 | 執行個體 + 10 GB SSD + 7 份備份 + PITR 記錄 |
| Cloud Run | 約 0～2 | 最少 0 個執行個體，個人使用量多半在免費額度內 |
| Cloud CDN / Storage | 約 0～1 | 流量與備份檔都很小 |
| Secret Manager | 約 0～0.4 | 6 個有效版本（每個帳單帳戶前 6 個免費） |
| KMS | 約 0.06 | 1 把金鑰 1 個版本 |
| Logging / Monitoring | 0 | 在免費額度內 |
| Cloud Scheduler | 約 0.1 | 4 個工作，前 3 個免費 |
| Artifact Registry | 約 0～0.2 | 映像超過 0.5 GB 才收費 |
| 固定 IP 位址 | 0～數元 | 依 GCP 當時 IP 計價規則 |
| **合計** | **約 37～45**（約 NT$1,200～1,450） | |
| （可選）Cloud NAT + 固定 IP | 另加約 5 | 第 18 節 |

> 最大宗是 **ALB + Cloud Armor（約 25 美元，超過一半）**，這也是附圖說「無法再縮」的部分。不練習時的省錢方式見第 19 節。新帳戶的 **US$300 免費試用金（90 天）** 足以支付練習期間。

### 0.4 預計所需時間

| 階段 | 時間 |
|---|---|
| 第 1～3 節（帳戶、專案、API） | 30 分鐘 |
| 第 4～10 節（網路、資料庫、部署） | 1.5～2 小時（Cloud SQL 建立就要 10～15 分鐘） |
| 第 11～13 節（ALB、DNS、憑證） | 1 小時 + 等憑證（15 分鐘～數小時） |
| 第 14～17 節（LINE、排程、監控、搬遷） | 1～1.5 小時 |

---

## 1. 建立 Google 帳戶與計費

### 1.1 Google 帳戶

1. 用現有 Gmail，或到 <https://accounts.google.com/signup> 建立一個專門管雲端的帳戶。
2. 到 <https://myaccount.google.com/security> **開啟兩步驟驗證**（雲端帳戶被盜會直接被刷卡）。

### 1.2 啟用 GCP 與免費試用

1. 開啟 <https://console.cloud.google.com>，同意服務條款，國家選「台灣」。
2. 點上方「免費試用」／「Start free」，填寫信用卡（只做身分驗證，試用期間不會自動扣款）。
3. 完成後會得到一個**帳單帳戶**（Billing account），名稱通常是「我的帳單帳戶」。

**驗證**：左上選單 → 「帳單」，看得到帳單帳戶與「免費試用額度 US$300」。

> 試用金用完或 90 天到期時，資源會暫停而非直接扣款；之後要繼續用需手動「升級為付費帳戶」。

### 1.3 預算警示（一定要做）

1. 「帳單」→「預算與快訊」→「建立預算」。
2. 名稱 `amb-monthly`，範圍選「所有專案」，金額 **NT$1,500**（或 US$50）。
3. 門檻：50%、90%、100%（實際）以及 100%（預測），勾選「以電子郵件通知帳單管理員」。

**驗證**：預算清單出現 `amb-monthly`。

> 預算警示**只會寄信，不會自動停用服務**。收到 90% 通知時請照第 19 節省錢。

---

## 2. 建立專案與準備 Cloud Shell

### 2.1 決定專案 ID

專案 ID 規則：6～30 個字元、小寫英文開頭、只能用小寫英數字與 `-`、全球唯一、**建立後不能改**。建議：`allmoneyback-practice`；被用走就加尾碼，例如 `allmoneyback-practice-1201`。

### 2.2 開啟 Cloud Shell

在 Console 右上角點「>_」（啟用 Cloud Shell），或開 <https://shell.cloud.google.com>。以下所有指令都在 Cloud Shell 執行，它已內建 `gcloud`、`git`、`docker`。

### 2.3 建立專案並綁定帳單

```bash
export PROJECT_ID=<你的專案 ID>
gcloud projects create $PROJECT_ID --name="AllMoneyBack 練習"
gcloud billing accounts list                        # 記下 ACCOUNT_ID，格式像 01A2B3-C4D5E6-F7G8H9
gcloud billing projects link $PROJECT_ID --billing-account=<ACCOUNT_ID>
gcloud config set project $PROJECT_ID
```

**驗證**：`gcloud billing projects describe $PROJECT_ID` 顯示 `billingEnabled: true`。

### 2.4 共用變數存成檔案（Cloud Shell 斷線後還能用）

Cloud Shell 閒置一段時間會重開，環境變數會消失。把變數寫進檔案，每次開新視窗執行 `source ~/amb-env.sh` 即可。

```bash
cat > ~/amb-env.sh <<'EOF'
export PROJECT_ID=<你的專案 ID>
export REGION=asia-east1
export DOMAIN=allmoneyback.howhan.com.tw
export SQL_INSTANCE=amb-pg
export BUCKET=${PROJECT_ID}-backups
export NETWORK=amb-vpc
export SUBNET=amb-subnet
export AR_REPO=$REGION-docker.pkg.dev/$PROJECT_ID/amb
export RUN_SA=amb-run@$PROJECT_ID.iam.gserviceaccount.com
export SCHED_SA=amb-scheduler@$PROJECT_ID.iam.gserviceaccount.com
gcloud config set project $PROJECT_ID >/dev/null
EOF
nano ~/amb-env.sh                                   # 把第一行的 <你的專案 ID> 改掉，Ctrl+O 存檔、Ctrl+X 離開
echo 'source ~/amb-env.sh' >> ~/.bashrc
source ~/amb-env.sh
```

**驗證**：`echo $PROJECT_ID $RUN_SA` 印出正確值。

### 2.5 取得程式碼

```bash
cd ~ && git clone https://github.com/CF-Sun/AllMoneyBack.git && cd AllMoneyBack
git log --oneline -1                                # 應為 main 最新一筆
```

---

## 3. 啟用需要的 API

```bash
gcloud services enable \
  run.googleapis.com sqladmin.googleapis.com secretmanager.googleapis.com \
  artifactregistry.googleapis.com cloudbuild.googleapis.com cloudscheduler.googleapis.com \
  compute.googleapis.com servicenetworking.googleapis.com cloudkms.googleapis.com \
  monitoring.googleapis.com logging.googleapis.com iamcredentials.googleapis.com
```

約需 1～2 分鐘。**驗證**：`gcloud services list --enabled | wc -l` 至少 12 行以上，且清單內有 `sqladmin`、`compute`、`servicenetworking`。

---

## 4. VPC 網路與私有服務存取（資料庫只用私有 IP 的前提）

```bash
# 自訂 VPC 與子網路（Direct VPC egress 用，/24 足夠）
gcloud compute networks create $NETWORK --subnet-mode=custom
gcloud compute networks subnets create $SUBNET --network=$NETWORK --region=$REGION \
  --range=10.10.0.0/24 --enable-private-ip-google-access

# 保留一段位址給 Google 代管服務（Cloud SQL 私有 IP 會從這裡分配）
gcloud compute addresses create google-managed-services-$NETWORK --global \
  --purpose=VPC_PEERING --prefix-length=20 --network=$NETWORK

# 建立私有服務存取（VPC 對等互連），約 1～3 分鐘
gcloud services vpc-peerings connect --service=servicenetworking.googleapis.com \
  --ranges=google-managed-services-$NETWORK --network=$NETWORK
```

**驗證**：`gcloud services vpc-peerings list --network=$NETWORK` 看到 `servicenetworking-googleapis-com`。

> VPC、子網路、對等互連本身**不收費**。

---

## 5. Cloud SQL（PostgreSQL 16，Enterprise／Sandbox，私有 IP）

### 5.1 建立執行個體（約 10～15 分鐘）

```bash
gcloud sql instances create $SQL_INSTANCE \
  --database-version=POSTGRES_16 --edition=ENTERPRISE --tier=db-f1-micro \
  --region=$REGION --availability-type=ZONAL \
  --storage-type=SSD --storage-size=10GB --storage-auto-increase \
  --network=projects/$PROJECT_ID/global/networks/$NETWORK --no-assign-ip \
  --backup-start-time=19:00 --retained-backups-count=7 \
  --enable-point-in-time-recovery --retained-transaction-log-days=7 \
  --deletion-protection
# 19:00 UTC = 台北 03:00；--no-assign-ip 表示不給公開 IP；--deletion-protection 防止誤刪
```

> 在 Console 建立時，「版本預設」選 **Sandbox** 就是同樣的等級；用指令比較不會漏選「私有 IP」。
> `db-f1-micro` 是共用核心、沒有 SLA，只適合練習或個人使用。最大連線數約 25，同時 2 個 Cloud Run 執行個體在個人使用量下足夠；若 log 出現 `too many clients`，改用 `db-g1-small`（SA 第 14 節原訂規格）。

### 5.2 建立資料庫與帳號

```bash
gcloud sql databases create allmoneyback --instance=$SQL_INSTANCE

DB_PASSWORD=$(openssl rand -base64 24 | tr -d '/+=')   # 產生強密碼，只存在這個視窗
gcloud sql users create amb_app --instance=$SQL_INSTANCE --password="$DB_PASSWORD"
printf '%s' "$DB_PASSWORD" | gcloud secrets create db-password --data-file=-   # 直接存進 Secret Manager（第 8 節）
unset DB_PASSWORD
```

> `db-password` 這一步會用到 Secret Manager API，第 3 節已啟用。密碼從頭到尾不需要你看到或記下來。

### 5.3 記下私有 IP

```bash
export DB_HOST=$(gcloud sql instances describe $SQL_INSTANCE --format='value(ipAddresses[0].ipAddress)')
echo "export DB_HOST=$DB_HOST" >> ~/amb-env.sh
echo $DB_HOST                                        # 應為 10.x.x.x 開頭的私有位址
```

**驗證**：`gcloud sql instances describe $SQL_INSTANCE --format='value(state,settings.tier,settings.ipConfiguration.ipv4Enabled)'` 顯示 `RUNNABLE  db-f1-micro  False`。

---

## 6. KMS 金鑰與 Cloud Storage 備份 bucket

### 6.1 KMS（1 個金鑰環、1 把金鑰）

```bash
gcloud kms keyrings create amb-keyring --location=$REGION
gcloud kms keys create amb-backup-key --keyring=amb-keyring --location=$REGION --purpose=encryption

# 允許 Cloud Storage 服務代理人使用這把金鑰
GCS_AGENT=$(gcloud storage service-agent --project=$PROJECT_ID)
gcloud kms keys add-iam-policy-binding amb-backup-key --keyring=amb-keyring --location=$REGION \
  --member=serviceAccount:$GCS_AGENT --role=roles/cloudkms.cryptoKeyEncrypterDecrypter
```

> ⚠️ **金鑰環與金鑰無法刪除**（只能停用版本）；**停用或銷毀金鑰版本後，用它加密的備份就再也讀不出來**。練習期間不要動它。練習版不設自動輪替，避免版本越來越多。

### 6.2 備份 bucket（Standard、版本控管、CMEK、禁止公開）

```bash
gcloud storage buckets create gs://$BUCKET --location=$REGION --default-storage-class=STANDARD \
  --uniform-bucket-level-access --public-access-prevention \
  --default-encryption-key=projects/$PROJECT_ID/locations/$REGION/keyRings/amb-keyring/cryptoKeys/amb-backup-key
gcloud storage buckets update gs://$BUCKET --versioning

# 版本控管會留下被刪掉的舊版本；30 天後自動清掉，避免費用累積
cat > /tmp/lifecycle.json <<'EOF'
{"rule":[{"action":{"type":"Delete"},"condition":{"isLive":false,"daysSinceNoncurrentTime":30}}]}
EOF
gcloud storage buckets update gs://$BUCKET --lifecycle-file=/tmp/lifecycle.json

# 讓 Cloud SQL 能把匯出檔寫進 bucket（SA 第 7 節每日備份）
SQL_SA=$(gcloud sql instances describe $SQL_INSTANCE --format='value(serviceAccountEmailAddress)')
gcloud storage buckets add-iam-policy-binding gs://$BUCKET --member=serviceAccount:$SQL_SA --role=roles/storage.objectAdmin
```

**驗證**：

```bash
gcloud storage buckets describe gs://$BUCKET --format='yaml(versioning,default_kms_key,public_access_prevention)'
```

應顯示版本控管 `enabled: true`、KMS 金鑰路徑、`public_access_prevention: enforced`。

> 附圖的「Cloud Storage + CDN」：bucket 存的是**個人財務資料的備份，絕對不能公開**，所以 CDN 不接在 bucket 上，而是掛在 ALB 的 Cloud Run 後端（第 11 節），只快取網站回應中標示為公開的靜態檔。

---

## 7. 服務帳號與權限

| 帳號 | 用途 | 權限 |
|---|---|---|
| `amb-run` | Cloud Run 網站與搬遷 Job 的執行身分 | 讀機密、匯出 Cloud SQL、讀寫備份 bucket |
| `amb-scheduler` | Cloud Scheduler 呼叫 `/internal/jobs/*` 時用來簽 OIDC token | 不需要額外角色（程式自行驗證 token 的 audience 與帳號） |

```bash
gcloud iam service-accounts create amb-run --display-name="AllMoneyBack Cloud Run"
gcloud iam service-accounts create amb-scheduler --display-name="AllMoneyBack Scheduler"

# 讀取 Secret Manager
gcloud projects add-iam-policy-binding $PROJECT_ID --member=serviceAccount:$RUN_SA \
  --role=roles/secretmanager.secretAccessor --condition=None

# 自訂角色：只能讀取與匯出 Cloud SQL（每日備份工作用）
gcloud iam roles create ambSqlExport --project=$PROJECT_ID --title="AMB Cloud SQL export" \
  --permissions=cloudsql.instances.get,cloudsql.instances.export
gcloud projects add-iam-policy-binding $PROJECT_ID --member=serviceAccount:$RUN_SA \
  --role=projects/$PROJECT_ID/roles/ambSqlExport --condition=None

# 列出與刪除舊備份、搬遷時讀取 ledger.db
gcloud storage buckets add-iam-policy-binding gs://$BUCKET --member=serviceAccount:$RUN_SA --role=roles/storage.objectAdmin
```

**驗證**：`gcloud projects get-iam-policy $PROJECT_ID --flatten=bindings --filter="bindings.members:$RUN_SA" --format='value(bindings.role)'` 列出 `secretAccessor` 與 `ambSqlExport`。

> 與 SA 14.3 的差異：練習版先不建 `amb-deployer`（GitHub Actions 自動部署），用 Cloud Shell 手動部署。熟悉後再依 SA 14.11 補做。

---

## 8. Secret Manager（機密）

`db-password` 已在 5.2 建立。其餘 5 個用下面方式**一個一個輸入**（`read -s` 不會顯示在螢幕，也不會留在指令歷史）：

```bash
add_secret() {
  read -rsp "輸入 $1 的值（不會顯示）： " VAL; echo
  printf '%s' "$VAL" | gcloud secrets create "$1" --data-file=- ; unset VAL
}
add_secret line-login-channel-id        # LINE Developers → LINE Login channel → Basic settings → Channel ID
add_secret line-login-channel-secret    # 同上 → Channel secret
add_secret line-bot-channel-secret      # 現有 Bot（Messaging API channel）→ Basic settings → Channel secret（同舊 .env）
add_secret line-bot-access-token        # 現有 Bot → Messaging API → Channel access token（同舊 .env）
add_secret anthropic-api-key            # 舊 .env 的 ANTHROPIC_API_KEY
```

> LINE Login channel 必須和現有 Bot **在同一個 Provider** 底下（SA 2.1），否則同一個人的 LINE userId 會不同，Bot 會不認得網站上的帳號。若還沒有 LINE Login channel，先在**同一個 Provider** 新增一個（類型選 LINE Login，App type 勾 Web app）。

要更新某個值時用 `gcloud secrets versions add <名稱> --data-file=-`，Cloud Run 下次部署或重啟會讀到 `latest`。

**驗證**：`gcloud secrets list` 列出 6 個：`db-password`、`line-login-channel-id`、`line-login-channel-secret`、`line-bot-channel-secret`、`line-bot-access-token`、`anthropic-api-key`。

---

## 9. 映像庫與建置映像

```bash
gcloud artifacts repositories create amb --repository-format=docker --location=$REGION
cd ~/AllMoneyBack
TAG=v$(date +%Y%m%d-%H%M)
echo "export TAG=$TAG" >> ~/amb-env.sh

# 網站映像（約 5～8 分鐘）
gcloud builds submit --region=$REGION --tag $AR_REPO/web:$TAG .

# 搬遷工具映像（Dockerfile 在 tools/ 下，需要 cloudbuild 設定檔指定）
cat > /tmp/cb-migrator.yaml <<EOF
steps:
- name: gcr.io/cloud-builders/docker
  args: ["build","-f","tools/AllMoneyBack.Migrator/Dockerfile","-t","$AR_REPO/migrator:$TAG","."]
images: ["$AR_REPO/migrator:$TAG"]
EOF
gcloud builds submit --region=$REGION --config=/tmp/cb-migrator.yaml .
```

**驗證**：`gcloud artifacts docker images list $AR_REPO` 看到 `web` 與 `migrator` 兩個映像。

> 若 `builds submit` 出現權限錯誤（新專案的 Cloud Build 預設帳號權限較少），可改在 Cloud Shell 本機建置：
>
> ```bash
> gcloud auth configure-docker $REGION-docker.pkg.dev
> docker build -t $AR_REPO/web:$TAG . && docker push $AR_REPO/web:$TAG
> ```

**省錢**：映像庫設定只保留最近 5 個版本：

```bash
cat > /tmp/ar-policy.json <<'EOF'
[{"name":"keep-5","action":{"type":"Keep"},"mostRecentVersions":{"keepCount":5}},
 {"name":"delete-old","action":{"type":"Delete"},"condition":{"tagState":"ANY","olderThan":"30d"}}]
EOF
gcloud artifacts repositories set-cleanup-policies amb --location=$REGION --policy=/tmp/ar-policy.json --no-dry-run
```

---

## 10. Cloud Run 部署

### 10.1 第一次部署（先開放直連，方便驗證）

```bash
gcloud run deploy allmoneyback --image=$AR_REPO/web:$TAG --region=$REGION \
  --service-account=$RUN_SA \
  --cpu=1 --memory=512Mi --min-instances=0 --max-instances=2 --timeout=600 \
  --network=$NETWORK --subnet=$SUBNET --vpc-egress=private-ranges-only \
  --allow-unauthenticated --ingress=all \
  --set-env-vars=App__BaseUrl=https://$DOMAIN,App__TimeZone=Asia/Taipei,Db__Instance=$PROJECT_ID:$REGION:$SQL_INSTANCE,Db__Host=$DB_HOST,Db__Name=allmoneyback,Db__User=amb_app,Backup__Bucket=$BUCKET,Anthropic__Model=claude-haiku-4-5,Jobs__Audience=https://$DOMAIN,Jobs__ServiceAccountEmail=$SCHED_SA \
  --set-secrets=Db__Password=db-password:latest,Line__Login__ChannelId=line-login-channel-id:latest,Line__Login__ChannelSecret=line-login-channel-secret:latest,Line__Bot__ChannelSecret=line-bot-channel-secret:latest,Line__Bot__AccessToken=line-bot-access-token:latest,Anthropic__ApiKey=anthropic-api-key:latest
```

重點說明：

- `--network/--subnet/--vpc-egress=private-ranges-only`：**Direct VPC egress**，只有連 10.x 私有位址（資料庫）走 VPC；連 LINE、Claude 等外部網站直接出去，不需要 NAT。
- `Db__Host=$DB_HOST`：用私有 IP 以 TCP 連線（程式 `DbOptions.Host` 有值時優先使用）；`Db__Instance` 仍要設定，因為每日備份要呼叫 Cloud SQL 匯出 API。
- 程式啟動時會自動套用資料庫遷移（`App__MigrateOnStartup` 預設 true）。

**驗證**：

```bash
RUN_URL=$(gcloud run services describe allmoneyback --region=$REGION --format='value(status.url)')
curl -s $RUN_URL/healthz                            # 應回 {"status":"ok"}
```

回 503 或逾時：見附錄 A「連不到資料庫」。

### 10.2 之後更新版本

```bash
cd ~/AllMoneyBack && git pull
TAG=v$(date +%Y%m%d-%H%M) && sed -i "s/^export TAG=.*/export TAG=$TAG/" ~/amb-env.sh
gcloud builds submit --region=$REGION --tag $AR_REPO/web:$TAG .
gcloud run deploy allmoneyback --image=$AR_REPO/web:$TAG --region=$REGION   # 其他設定會沿用
```

退版：`gcloud run services update-traffic allmoneyback --region=$REGION --to-revisions=<舊 revision 名稱>=100`（`gcloud run revisions list --service=allmoneyback --region=$REGION` 查名稱）。

---

## 11. 外部 ALB + 代管憑證 + IPv4/IPv6 + CDN

```bash
# 1) 兩個全域固定 IP
gcloud compute addresses create amb-ipv4 --global --ip-version=IPV4
gcloud compute addresses create amb-ipv6 --global --ip-version=IPV6

# 2) 無伺服器 NEG：讓 ALB 把流量導到 Cloud Run
gcloud compute network-endpoint-groups create amb-neg --region=$REGION \
  --network-endpoint-type=serverless --cloud-run-service=allmoneyback

# 3) 後端服務（開 Cloud CDN，只快取來源標示 public 的回應）
gcloud compute backend-services create amb-backend --global \
  --load-balancing-scheme=EXTERNAL_MANAGED --enable-cdn --cache-mode=USE_ORIGIN_HEADERS
gcloud compute backend-services add-backend amb-backend --global \
  --network-endpoint-group=amb-neg --network-endpoint-group-region=$REGION

# 4) URL 對應、Google 代管憑證、HTTPS proxy
gcloud compute url-maps create amb-urlmap --default-service=amb-backend --global
gcloud compute ssl-certificates create amb-cert --domains=$DOMAIN --global
gcloud compute target-https-proxies create amb-https-proxy --url-map=amb-urlmap --ssl-certificates=amb-cert --global

# 5) 443 轉送規則（IPv4、IPv6 各一條）
for v in ipv4 ipv6; do
  gcloud compute forwarding-rules create amb-https-$v --global --load-balancing-scheme=EXTERNAL_MANAGED \
    --address=amb-$v --target-https-proxy=amb-https-proxy --ports=443
done

# 6) HTTP 80 → HTTPS 301 轉址（同樣 IPv4、IPv6 各一條）
gcloud compute url-maps import amb-http-redirect --global --quiet --source=/dev/stdin <<'EOF'
name: amb-http-redirect
defaultUrlRedirect:
  httpsRedirect: true
  redirectResponseCode: MOVED_PERMANENTLY_DEFAULT
EOF
gcloud compute target-http-proxies create amb-http-proxy --url-map=amb-http-redirect --global
for v in ipv4 ipv6; do
  gcloud compute forwarding-rules create amb-http-$v --global --load-balancing-scheme=EXTERNAL_MANAGED \
    --address=amb-$v --target-http-proxy=amb-http-proxy --ports=80
done

# 記下兩個 IP，下一節設定 DNS 要用
gcloud compute addresses list --global --format='table(name,address)'
```

> CDN 使用 `USE_ORIGIN_HEADERS`：只有回應帶 `Cache-Control: public` 才會被快取。登入後的個人頁面不會帶這個標頭，所以**不會被 CDN 快取給別人看**。目前程式的靜態檔也沒有設定 public 快取，CDN 等於先就位、命中率低；之後要加速靜態檔再請 dev 調整。

**驗證**：`gcloud compute forwarding-rules list --global` 有 4 條：`amb-https-ipv4`、`amb-https-ipv6`、`amb-http-ipv4`、`amb-http-ipv6`。

---

## 12. DNS 與憑證生效，然後鎖住 Cloud Run 直連

### 12.1 設定 DNS

到 `howhan.com.tw` 的 DNS 管理處（網域註冊商或 DNS 代管）新增：

| 類型 | 主機名稱 | 值 | TTL |
|---|---|---|---|
| A | `allmoneyback` | 第 11 節的 `amb-ipv4` | 300 |
| AAAA | `allmoneyback` | 第 11 節的 `amb-ipv6` | 300 |

> A 與 AAAA **都要指向這個 ALB**，若其中一個指到別處，代管憑證會一直卡在 `FAILED_NOT_VISIBLE`。如果 `allmoneyback` 原本有 CNAME 紀錄，要先刪掉。

**驗證 DNS**（Cloud Shell）：

```bash
dig +short $DOMAIN A
dig +short $DOMAIN AAAA
```

### 12.2 等代管憑證變成 ACTIVE（15 分鐘～數小時）

```bash
gcloud compute ssl-certificates describe amb-cert --global --format='value(managed.status,managed.domainStatus)'
```

從 `PROVISIONING` 變 `ACTIVE` 後：

```bash
curl -s https://$DOMAIN/healthz                     # {"status":"ok"}
curl -sI http://$DOMAIN/ | head -3                  # 301 並轉到 https
```

### 12.3 鎖住 Cloud Run 直連（只允許經過 ALB）

```bash
gcloud run services update allmoneyback --region=$REGION --ingress=internal-and-cloud-load-balancing
```

**驗證**：`curl -s -o /dev/null -w '%{http_code}\n' $RUN_URL/healthz` 變成 404（直連被擋），而 `https://$DOMAIN/healthz` 仍回 200。這樣 Cloud Armor 才無法被繞過。

---

## 13. Cloud Armor（1 個政策 + 1 條速率限制）

```bash
gcloud compute security-policies create amb-armor --description="AllMoneyBack 速率限制"

# 同一個 IP 每分鐘超過 120 個請求就回 429（LINE webhook 與一般使用都遠低於此）
gcloud compute security-policies rules create 1000 --security-policy=amb-armor \
  --src-ip-ranges="*" --action=throttle \
  --rate-limit-threshold-count=120 --rate-limit-threshold-interval-sec=60 \
  --conform-action=allow --exceed-action=deny-429 --enforce-on-key=IP

gcloud compute backend-services update amb-backend --global --security-policy=amb-armor
```

**驗證**：

```bash
for i in $(seq 1 130); do curl -s -o /dev/null -w '%{http_code}\n' https://$DOMAIN/healthz; done | sort | uniq -c
```

應看到大部分 200、最後幾個 429。套用政策需要 1～5 分鐘生效；測完等 1 分鐘就恢復。

> 預設規則（優先順序 2147483647）是「允許」，所以只有超量的 IP 會被擋。

---

## 14. LINE Developers 設定

| Channel | 欄位 | 值 | 何時改 |
|---|---|---|---|
| LINE Login（與 Bot 同 Provider） | Callback URL | `https://allmoneyback.howhan.com.tw/auth/line/callback` | 現在 |
| LINE Login | Linked LINE Official Account | 現有 Bot | 現在 |
| LINE Login | 發布狀態 | **Published**（Developing 狀態只有開發者本人能登入） | 正式開放前 |
| Messaging API（現有 Bot） | Webhook URL | `https://allmoneyback.howhan.com.tw/webhooks/line` | **切換當天**（第 17 節步驟 6） |

> 練習期間若舊系統還在服務，**不要先改 Bot 的 Webhook URL**，否則舊系統會收不到 LINE 訊息。

**驗證**：開 `https://allmoneyback.howhan.com.tw`，點 LINE 登入能回到網站；第一位登入者會成為主管理員，`/admin/users` 可以進入。

---

## 15. Cloud Scheduler（4 個排程）

```bash
URL=https://$DOMAIN/internal/jobs
for job in "backup|0 3 * * *" "purge-trash|0 4 * * *" "push-daily|0 22 * * *" "push-monthly|0 9 1 * *"; do
  name=${job%%|*}; cron=${job#*|}
  gcloud scheduler jobs create http amb-$name --location=$REGION --schedule="$cron" \
    --time-zone=Asia/Taipei --http-method=POST --uri=$URL/$name \
    --oidc-service-account-email=$SCHED_SA --oidc-token-audience=https://$DOMAIN \
    --attempt-deadline=630s --max-retry-attempts=5 \
    --min-backoff=60s --max-backoff=600s --max-doublings=4
done
```

> 排程經由網域（ALB）呼叫，所以必須在第 12 節憑證 ACTIVE 之後才會成功。程式會驗證 OIDC token 的 audience（`Jobs__Audience`）與簽發帳號（`Jobs__ServiceAccountEmail`），外人無法直接呼叫。

**驗證**：每個工作手動執行一次：

```bash
for n in backup purge-trash push-daily push-monthly; do gcloud scheduler jobs run amb-$n --location=$REGION; done
sleep 60
gcloud scheduler jobs list --location=$REGION --format='table(name.basename(),schedule,lastAttemptTime,status.code)'
gcloud storage ls gs://$BUCKET/backups/                         # 出現當日 allmoneyback_YYYYMMDD.sql.gz
```

`status.code` 空白或 0 表示成功。`push-daily`／`push-monthly` 若當天已推播過，程式會因 `job_run` 去重而略過，屬正常。

---

## 16. Logging / Monitoring（預設值 + 1 個 uptime check）

### 16.1 uptime check

```bash
gcloud monitoring uptime create amb-healthz \
  --resource-type=uptime-url --resource-labels=host=$DOMAIN,project_id=$PROJECT_ID \
  --protocol=https --path=/healthz --period=15 --timeout=10 \
  --regions=asia-pacific,usa-oregon,europe
```

> 間隔設 15 分鐘、3 個檢查地區，避免一直把縮到 0 的 Cloud Run 叫醒而增加費用。

### 16.2 告警通知（Console 操作較簡單）

1. Console →「Monitoring」→「快訊」→「編輯通知管道」→ 新增 Email（你的信箱）。
2. 「Monitoring」→「Uptime checks」→ 點 `amb-healthz` →「建立快訊政策」→ 通知管道選剛剛的 Email → 儲存。

### 16.3 看 log

- Console →「Cloud Run」→ `allmoneyback` →「記錄」分頁。
- 指令：`gcloud run services logs read allmoneyback --region=$REGION --limit=50`

**驗證**：uptime check 頁面顯示各地區皆綠燈（建立後約 15 分鐘）。

> Logging 免費額度每月 50 GiB，個人使用遠低於此，保持預設即可。程式不會寫入 token、API Key、Cookie（SA 第 8 節）。

---

## 17. 舊資料搬遷與正式切換

正式切換請照 [SA 9.4 Runbook](../sa/AllMoneyBack-改版SA規格書.md) 的順序。這裡補上練習版的實際指令。

> **練習時**：用 `ledger.db` 的**複本**，只跑到 dry-run 即可；舊系統與 Bot Webhook 不要動。

### 17.1 上傳 ledger.db（含個人財務資料，用完要刪）

1. 從舊主機複製 `prisma/ledger.db`（正式切換時先 `pm2 stop allmoneyback`，並在 Windows 用 `certutil -hashfile ledger.db SHA256` 記下雜湊值）。
2. Cloud Shell 右上「⋮」→「上傳」→ 選 `ledger.db`，檔案會到 `~/ledger.db`。
3. 上傳到備份 bucket（有 KMS 加密）：

```bash
sha256sum ~/ledger.db                               # 與 Windows 算的雜湊一致
gcloud storage cp ~/ledger.db gs://$BUCKET/migration/ledger.db && rm ~/ledger.db
```

### 17.2 建立搬遷 Job 並 dry-run

前置條件：**主管理員已在新網站用 LINE 登入過**（第 14 節驗證），且新資料庫還沒有帳目。

```bash
gcloud run jobs deploy amb-migrator --image=$AR_REPO/migrator:$TAG --region=$REGION \
  --service-account=$RUN_SA --network=$NETWORK --subnet=$SUBNET --vpc-egress=private-ranges-only \
  --memory=512Mi --max-retries=0 --task-timeout=10m \
  --set-env-vars=Db__Host=$DB_HOST,Db__Name=allmoneyback,Db__User=amb_app \
  --set-secrets=Db__Password=db-password:latest \
  --args=--sqlite,gs://$BUCKET/migration/ledger.db,--dry-run
gcloud run jobs execute amb-migrator --region=$REGION --wait
```

**驗證**：執行結果成功（結束碼 0），log 報告筆數、金額全部相等（目前資料：23 筆、收入 48,700 元）：

```bash
gcloud logging read 'resource.type="cloud_run_job" AND resource.labels.job_name="amb-migrator"' --limit=50 --format='value(textPayload)'
```

結束碼：`1` 前置檢查失敗（多半是主管理員還沒登入）、`2` 比對不一致（已 ROLLBACK）、`3` 例外。

### 17.3 正式執行（切換當天，dry-run 通過後）

```bash
gcloud run jobs update amb-migrator --region=$REGION --args=--sqlite,gs://$BUCKET/migration/ledger.db
gcloud run jobs execute amb-migrator --region=$REGION --wait
```

> **只能執行一次**（新資料庫有帳目後程式會拒絕重跑）。

切換其餘步驟（舊網址 301 轉址、改 Bot Webhook URL、煙霧測試、通知使用者）照 SA 9.4 步驟 5～11；回復計畫見 SA 第 10 節（舊系統保留 14 天不刪不改）。

### 17.4 搬遷後清理

```bash
gcloud storage rm gs://$BUCKET/migration/ledger.db   # 版本控管會保留 30 天的舊版本後自動刪除
```

---

## 18. （可選，最後再做）Cloud NAT + 1 個固定對外 IP

**什麼時候需要**：只有當某個外部服務要求「把你的來源 IP 加入白名單」時才需要。LINE 與 Claude API 都**不需要**。不做可以省約 US$5／月。

```bash
gcloud compute routers create amb-router --network=$NETWORK --region=$REGION
gcloud compute addresses create amb-nat-ip --region=$REGION
gcloud compute routers nats create amb-nat --router=amb-router --region=$REGION \
  --nat-custom-subnet-ip-ranges=$SUBNET --nat-external-ip-pool=amb-nat-ip

# 讓 Cloud Run 所有對外流量都走 VPC → NAT
gcloud run services update allmoneyback --region=$REGION --vpc-egress=all-traffic
gcloud compute addresses describe amb-nat-ip --region=$REGION --format='value(address)'   # 這就是固定對外 IP
```

**驗證**（用一個臨時 Job 查自己的對外 IP）：

```bash
gcloud run jobs create ipcheck --image=curlimages/curl --region=$REGION \
  --network=$NETWORK --subnet=$SUBNET --vpc-egress=all-traffic --args=-s,https://ifconfig.me
gcloud run jobs execute ipcheck --region=$REGION --wait
gcloud logging read 'resource.labels.job_name="ipcheck"' --limit=5 --format='value(textPayload)'   # 應等於 amb-nat-ip
gcloud run jobs delete ipcheck --region=$REGION --quiet
```

**取消 NAT**：先 `gcloud run services update allmoneyback --region=$REGION --vpc-egress=private-ranges-only`，再刪 NAT、router、IP（見第 19.3 節）。

---

## 19. 省錢：暫停、恢復、整個刪除

### 19.1 幾天不練習（保留設定，省大部分費用）

| 動作 | 指令 | 每月約省 |
|---|---|---|
| 停止資料庫（磁碟與備份仍計費） | `gcloud sql instances patch $SQL_INSTANCE --activation-policy=NEVER` | 約 US$8 |
| 刪除 4 條轉送規則（IP 保留，DNS 不用改） | `for r in amb-https-ipv4 amb-https-ipv6 amb-http-ipv4 amb-http-ipv6; do gcloud compute forwarding-rules delete $r --global --quiet; done` | 約 US$18 |
| 暫停排程 | `for n in backup purge-trash push-daily push-monthly; do gcloud scheduler jobs pause amb-$n --location=$REGION; done` | 少量 |

> 未使用中的保留 IP 會按時計費（每個每小時約 0.01 美元），但比轉送規則便宜，而且保留 IP 才不用改 DNS 和重發憑證。Cloud Armor 政策仍會收月費。

### 19.2 恢復

```bash
gcloud sql instances patch $SQL_INSTANCE --activation-policy=ALWAYS
for v in ipv4 ipv6; do
  gcloud compute forwarding-rules create amb-https-$v --global --load-balancing-scheme=EXTERNAL_MANAGED --address=amb-$v --target-https-proxy=amb-https-proxy --ports=443
  gcloud compute forwarding-rules create amb-http-$v --global --load-balancing-scheme=EXTERNAL_MANAGED --address=amb-$v --target-http-proxy=amb-http-proxy --ports=80
done
for n in backup purge-trash push-daily push-monthly; do gcloud scheduler jobs resume amb-$n --location=$REGION; done
```

**驗證**：`curl -s https://$DOMAIN/healthz` 回 200。

### 19.3 練習結束，全部刪除

最乾淨的方式是**刪除整個專案**（30 天內可在「IAM 與管理 → 管理資源」復原，之後永久刪除，所有資料與備份一併消失）：

```bash
gcloud sql instances patch $SQL_INSTANCE --no-deletion-protection   # 先解除刪除保護
gcloud projects delete $PROJECT_ID
```

> 刪除前若要保留資料，先手動執行一次 `amb-backup` 排程，把 `gs://$BUCKET/backups/` 下載回本機。刪除後記得到 DNS 管理處移除 A／AAAA 紀錄，並把 LINE Login 的 Callback URL 改回或刪除。

---

## 20. 上線檢查表

**基礎建設**

- [ ] 帳單預算警示 `amb-monthly` 已建立（第 1.3 節）
- [ ] Cloud SQL：`db-f1-micro`、Enterprise、ZONAL、**無公開 IP**、自動備份 7 份、PITR 7 天、刪除保護開啟
- [ ] Cloud Run：1 vCPU／512 MiB、最少 0／最多 2、Direct VPC egress、ingress 為 `internal-and-cloud-load-balancing`
- [ ] 直連 Cloud Run 網址回 404；`https://allmoneyback.howhan.com.tw/healthz` 回 200
- [ ] 代管憑證 `amb-cert` 為 ACTIVE；`http://` 會 301 轉到 `https://`
- [ ] DNS A、AAAA 都指向 ALB（`dig` 驗證）
- [ ] Cloud Armor `amb-armor` 已掛在 `amb-backend`，壓測出現 429
- [ ] 備份 bucket：版本控管開啟、KMS 加密、禁止公開存取、30 天舊版本清除規則
- [ ] Secret Manager 6 個機密都在；repo、聊天紀錄、截圖中沒有任何密碼或金鑰
- [ ] uptime check `amb-healthz` 綠燈，告警 Email 已設定

**應用程式**

- [ ] LINE Login Callback URL 已設定，channel 已 Published，與 Bot 同一個 Provider
- [ ] 主管理員第一個登入成功，`/admin/users` 可進入
- [ ] 主管理員對 Bot 傳「查這個月」，Bot 認得同一人（SA 9.4 步驟 8；需 Webhook 已切換）
- [ ] 4 個排程手動執行皆成功；`gs://…-backups/backups/` 出現當日備份檔

**正式切換（SA 9.4）**

- [ ] Migrator dry-run 結束碼 0、筆數與金額相等（23 筆／48,700 元）
- [ ] 正式搬遷結束碼 0；`migration/ledger.db` 已刪除
- [ ] Bot Webhook URL 已改為 `https://allmoneyback.howhan.com.tw/webhooks/line`，LINE 後台「Verify」成功
- [ ] 舊網址 `allmoneyback.newsafety.hk` 301 轉到新網址
- [ ] 煙霧測試：列表筆數、報表金額、網站對話新增一筆、LINE 新增一筆、垃圾桶，與舊系統一致
- [ ] 舊系統保留原狀 14 天（回復計畫，SA 第 10 節）

---

## 附錄 A：常見問題排除

| 症狀 | 可能原因 | 處理 |
|---|---|---|
| `/healthz` 回 503 或部署時容器啟動失敗 | Cloud Run 沒有 VPC 設定或 `Db__Host` 錯誤 | `gcloud run services describe allmoneyback --region=$REGION --format=yaml \| grep -A3 vpc` 確認 network／subnet；`echo $DB_HOST` 確認為 10.x |
| log 出現 `password authentication failed` | `db-password` 與資料庫帳號密碼不一致 | 重設：產生新密碼後 `gcloud sql users set-password amb_app --instance=$SQL_INSTANCE --password=…` 並 `gcloud secrets versions add db-password`，再重新部署 |
| log 出現 `Permission denied on secret` | `amb-run` 缺 `secretAccessor` | 重做第 7 節第一個 binding |
| 憑證一直 `PROVISIONING` 或 `FAILED_NOT_VISIBLE` | DNS 還沒生效，或 A／AAAA 有一個指錯 | `dig` 確認兩筆都指向 ALB；舊的 CNAME 要刪除；等 DNS TTL 過期 |
| 網域回 404 或 `no healthy upstream` | NEG 指到的服務名稱不對 | `gcloud compute network-endpoint-groups describe amb-neg --region=$REGION` 確認 `cloudRun.service: allmoneyback` |
| LINE 登入後 `redirect_uri` 不符 | Callback URL 與 `App__BaseUrl` 不同 | 兩邊都設 `https://allmoneyback.howhan.com.tw/auth/line/callback` |
| 排程回 401／403 | `Jobs__Audience` 或 `Jobs__ServiceAccountEmail` 與排程設定不同 | 確認排程 `--oidc-token-audience` 等於 `https://$DOMAIN`、帳號是 `amb-scheduler` |
| 備份工作失敗、主管理員收到 LINE 通知 | Cloud SQL 服務帳號無法寫 bucket，或 `amb-run` 缺匯出權限 | 重做第 6.2 節最後一行與第 7 節自訂角色 |
| Migrator 結束碼 1 | 主管理員還沒登入，或資料庫已有帳目 | 先登入；若是重跑，需由 dev 判斷 |
| `too many clients already` | `db-f1-micro` 連線數上限 | 升級：`gcloud sql instances patch $SQL_INSTANCE --tier=db-g1-small`（會重啟數分鐘） |

## 附錄 B：與 SA 第 14 節的差異

| 項目 | SA 第 14 節 | 本練習版 | 原因 |
|---|---|---|---|
| Cloud SQL 等級 | `db-g1-small` | `db-f1-micro`（Sandbox） | 照附圖練習版，較省錢 |
| 資料庫連線 | 公開 IP + Cloud SQL 連接器（Unix socket） | **只用私有 IP**，Direct VPC egress + `Db__Host` | 照附圖；資料庫不暴露在網際網路 |
| 網域 | Cloud Run 網域對應 + CNAME | 外部 ALB + 代管憑證 + A／AAAA | 照附圖；可掛 Cloud Armor、CDN、IPv6 |
| Cloud Run 規格 | 未指定 CPU／記憶體 | 1 vCPU／512 MiB，ingress 只允許 ALB | 照附圖 |
| 備份 bucket | 一般 bucket | 加版本控管、KMS 加密、禁止公開 | 照附圖 |
| 排程權限 | 加 `run.invoker` | 不加（服務允許未驗證存取，由程式驗證 OIDC） | `--allow-unauthenticated` 下 `run.invoker` 沒有作用 |
| 預算警示 | 每月 NT$500 | 每月 NT$1,500 | ALB + Cloud Armor 固定約 US$25／月，NT$500 會一開始就超過 |
| CI/CD | GitHub Actions + Workload Identity | 先手動部署，熟悉後再做 | 練習版先降低複雜度 |
