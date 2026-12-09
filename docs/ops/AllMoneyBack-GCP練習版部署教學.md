# AllMoneyBack GCP 練習版部署教學（Console 圖形介面版，從零開始）

- 版本：v2.2（2026-12-04）：程式新增 `/health` 健康檢查路徑，驗證與 uptime check 改用它；v2.1（2026-12-03）；v2.0（2026-12-02）改成在 GCP Console 畫面上點擊操作；v1.0 為指令版（2026-12-01）。v2.1 補充：Cloud SQL「免費試用執行個體」不支援自動備份與時間點復原，需先升級（第 5.1 節）
- 對象：第一次使用 GCP 的 CfSun，照著一步一步做
- 依據：[`docs/sa/AllMoneyBack-改版SA規格書.md`](../sa/AllMoneyBack-改版SA規格書.md) 第 3、7、9.4、14 節；[`docs/dev/README.md`](../dev/README.md)（環境變數）；CfSun 提供的「練習版」規格表
- 區域：`asia-east1`（台灣彰化）；網域：`allmoneyback.howhan.com.tw`

> 本文件只提供步驟，不會代你建立任何雲端資源。所有 `<…>` 請換成你自己的值；**密碼、金鑰一律不要貼到 repo、聊天或截圖裡**。

### 本文的讀法

- 操作都在 <https://console.cloud.google.com>（以下簡稱 Console）的畫面上點選、填寫。選單名稱以「**繁中名稱**（English）」並列；若你的 Console 語言是英文，就照括號內的英文找。Console 介面偶爾會調整字眼，找不到時請用最上方的**搜尋列**輸入服務名稱（例如「Cloud SQL」）直接跳過去。
- 選單路徑寫成「**☰ → 〔服務〕 → 〔頁面〕**」。**「☰ → 〔服務〕」這一段請一律改用頂端「搜尋列」找服務**：點最上方搜尋列，輸入服務名稱（下表），在結果的「產品」區點該服務，再照後面的頁面名稱操作。原因是新版 Console 的左側導覽（左上角 ☰）只置頂少數常用產品（帳單、IAM 與管理、Marketplace、API 和服務、Compute Engine、Kubernetes Engine、Cloud Storage、安全性…），**Cloud Run、Artifact Registry、Cloud SQL、Cloud Scheduler 等都不會直接列在上面**；要用 ☰ 的話得按最下方「**查看所有產品**」才找得到，而且 ☰ 裡的「IAM 與管理」子選單包含容易誤點的 Privileged Access Manager（見 7.3）。

  | 要找的服務 | 搜尋列輸入 | 第幾節 |
  |---|---|---|
  | 帳單 | 帳單（Billing） | 1、2 |
  | API 與服務 | API 和服務 | 3 |
  | VPC 網路 | VPC 網路 | 4 |
  | Cloud SQL | SQL 或 Cloud SQL | 5 |
  | KMS 金鑰 | 金鑰管理（Key Management） | 6 |
  | 儲存空間 | Cloud Storage | 6 |
  | 服務帳戶、角色、授權 | IAM 與管理；或直接輸入「服務帳戶」「角色」「IAM」 | 7 |
  | Secret Manager | Secret Manager | 8 |
  | **映像庫** | **Artifact Registry** | **9** |
  | Cloud Run | Cloud Run | 10 |
  | 負載平衡 | 負載平衡（Load balancing） | 11 |
  | Cloud Armor | Cloud Armor | 13 |
  | Cloud Scheduler | Cloud Scheduler | 15 |
  | Uptime check、記錄 | Monitoring、Logging | 16 |
  | Cloud NAT | Cloud NAT | 18 |

  搜尋結果可能同時出現「文件」「頁面」「產品」，請點有圖示的**產品／頁面**那一筆，不要點說明文件。
- **只有兩件事無法用畫面完成，才會用到 Cloud Shell 指令**：
  1. 建置容器映像（第 9 節）
  2. 舊資料搬遷時核對檔案雜湊值（第 17.1 節）
  
  另有一個選用的壓力測試指令（第 13 節）。Cloud Shell 怎麼開、怎麼貼指令，見 2.3。
- 每一節最後的「**驗證**」請務必做完再進下一節。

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
| Cloud SQL `db-f1-micro` | 約 10～13 | 執行個體 + 10 GB SSD + 7 份備份 + PITR 記錄（**必須是一般付費執行個體**；「免費試用執行個體」沒有備份與 PITR，見 5.1） |
| Cloud Run | 約 0～2 | 最少 0 個執行個體，個人使用量多半在免費額度內 |
| Cloud CDN / Storage | 約 0～1 | 流量與備份檔都很小 |
| Secret Manager | 約 0～0.4 | 6 個有效版本（每個帳單帳戶前 6 個免費） |
| KMS | 約 0.06 | 1 把金鑰 1 個版本 |
| Logging / Monitoring | 0 | 在免費額度內 |
| Cloud Scheduler | 約 0.2 | 5 個工作，前 3 個免費（每個約 0.1） |
| Artifact Registry | 約 0～0.2 | 映像超過 0.5 GB 才收費 |
| 固定 IP 位址 | 0～數元 | 依 GCP 當時 IP 計價規則 |
| **合計** | **約 37～45**（約 NT$1,200～1,450） | |
| （可選）Cloud NAT + 固定 IP | 另加約 5 | 第 18 節 |

> 最大宗是 **ALB + Cloud Armor（約 25 美元，超過一半）**，這也是附圖說「無法再縮」的部分。不練習時的省錢方式見第 19 節。新帳戶的 **US$300 免費試用金（90 天）** 足以支付練習期間。

> ⚠️ **Cloud SQL 的「免費試用執行個體」是另一回事**：它是 Cloud SQL 自己的 30 天試用方案（8 vCPU／64 GB、Enterprise Plus），試用期間不收費，但**沒有自動備份與時間點復原**，且規格遠大於本文的 `db-f1-micro`。要設定備份就必須**升級**成付費執行個體，升級後開始依用量計費（扣的是 US$300 試用金，用完才會刷卡），而且**機器大小會維持 8 vCPU／64 GB，不縮小的話月費會遠高於上表**。做法與取捨見 5.1。

### 0.4 預計所需時間

| 階段 | 時間 |
|---|---|
| 第 1～3 節（帳戶、專案、API） | 30 分鐘 |
| 第 4～10 節（網路、資料庫、部署） | 2～2.5 小時（Cloud SQL 建立就要 10～15 分鐘；畫面操作比指令多花一些時間） |
| 第 11～13 節（ALB、DNS、憑證） | 1 小時 + 等憑證（15 分鐘～數小時） |
| 第 14～17 節（LINE、排程、監控、搬遷） | 1～1.5 小時 |

### 0.5 本文用到的名稱一覽（請照填，後面章節會互相引用）

| 名稱 | 用途 |
|---|---|
| `<專案 ID>` | 例如 `allmoneyback-practice`（第 2 節決定） |
| `amb-vpc`／`amb-subnet` | VPC 網路／子網路（`10.10.0.0/24`） |
| `amb-pg`／`allmoneyback`／`amb_app` | Cloud SQL 執行個體／資料庫／應用程式帳號 |
| `<專案 ID>-backups` | 備份 bucket（以下簡稱 `<BUCKET>`） |
| `amb-keyring`／`amb-backup-key` | KMS 金鑰環／金鑰 |
| `amb-run`／`amb-scheduler` | 兩個服務帳號 |
| `amb` | Artifact Registry 映像庫 |
| `allmoneyback` | Cloud Run 服務 |
| `amb-lb`／`amb-backend`／`amb-neg`／`amb-cert`／`amb-ipv4`／`amb-ipv6` | 負載平衡器相關元件 |
| `amb-armor` | Cloud Armor 政策 |

---

## 1. 建立 Google 帳戶與計費

### 1.1 Google 帳戶

1. 用現有 Gmail，或到 <https://accounts.google.com/signup> 建立一個專門管雲端的帳戶。
2. 到 <https://myaccount.google.com/security> **開啟兩步驟驗證**（雲端帳戶被盜會直接被刷卡）。

### 1.2 啟用 GCP 與免費試用

1. 開啟 <https://console.cloud.google.com>，同意服務條款，國家選「台灣」。
2. 點上方「免費試用」／「Start free」，填寫信用卡（只做身分驗證，試用期間不會自動扣款）。
3. 完成後會得到一個**帳單帳戶**（Billing account），名稱通常是「我的帳單帳戶」。

**驗證**：**☰ → 帳單（Billing）**，看得到帳單帳戶與「免費試用額度 US$300」。

> 試用金用完或 90 天到期時，資源會暫停而非直接扣款；之後要繼續用需手動「升級為付費帳戶」。

### 1.3 預算警示（一定要做）

1. **☰ → 帳單（Billing）→ 預算與快訊（Budgets & alerts）→ 建立預算（Create budget）**。
2. 「範圍」步驟：名稱填 `amb-monthly`，時間範圍「每月」，專案選「所有專案」，按「下一步」。
3. 「金額」步驟：預算類型「指定金額」，目標金額填 **1500**（幣別選 TWD；若只有美元就填 **50**），按「下一步」。
4. 「動作」步驟：門檻設為 50%、90%、100%（實際），再按「新增門檻」加一條 100%（**預測**）；通知勾選「以電子郵件通知帳單管理員和使用者」，按「完成」。

**驗證**：預算清單出現 `amb-monthly`。

> 預算警示**只會寄信，不會自動停用服務**。收到 90% 通知時請照第 19 節省錢。

---

## 2. 建立專案與準備 Cloud Shell

### 2.1 決定專案 ID

專案 ID 規則：6～30 個字元、小寫英文開頭、只能用小寫英數字與 `-`、全球唯一、**建立後不能改**。建議：`allmoneyback-practice`；被用走就加尾碼，例如 `allmoneyback-practice-1201`。

### 2.2 建立專案並綁定帳單

1. Console 最上方專案選擇器（顯示目前專案名稱的下拉）→ 右上「**新增專案（New project）**」。
2. 專案名稱填 `AllMoneyBack 練習`；點名稱下方「編輯」，把**專案 ID** 改成 2.1 決定的值；「位置」維持「無機構」；按「建立」。
3. 等右上角通知出現「建立專案完成」，再用專案選擇器**切換到這個新專案**（之後每一節請確認畫面上方顯示的是它）。
4. 綁定帳單：**☰ → 帳單（Billing）**，若出現「這個專案沒有帳單帳戶」，按「連結帳單帳戶」選你的帳單帳戶。

**驗證**：**☰ → 帳單 → 帳戶管理（Account management）**，「這個帳單帳戶底下的專案」清單看得到新專案。

### 2.3 Cloud Shell：怎麼開、怎麼貼

只有第 9、17.1 節（與選用的第 13 節壓力測試）會用到。屆時再回來看這一節即可。

- **開啟**：Console 右上角點「**>_**」（啟用 Cloud Shell／Activate Cloud Shell）；第一次會跳出「授權 Cloud Shell」，按「授權」。畫面下方會展開一個終端機，已內建 `gcloud`、`git`、`docker`。也可以開 <https://shell.cloud.google.com> 用全螢幕。
- **確認在正確專案**：終端機提示字元會顯示 `(<專案 ID>)`。若顯示的不是，執行：

  ```bash
  gcloud config set project <專案 ID>
  ```

- **貼指令**：先把文件裡的指令區塊複製起來，在終端機視窗內按 **Ctrl+Shift+V**（Mac 為 **⌘+V**）貼上，按 Enter 執行。第一次貼上若跳出「授權 gcloud 使用你的憑證」，按「授權」。
- **斷線**：Cloud Shell 閒置一段時間會重開，已建立的雲端資源不受影響，但**終端機內的變數會消失**，所以文件裡的指令都直接帶完整值，不依賴變數。
- **上傳檔案**：終端機右上「⋮」→「上傳」。
- **取得程式碼**（第 9 節會用）在該節說明。

---

## 3. 啟用需要的 API

1. **☰ → API 和服務（APIs & Services）→ 程式庫（Library）**。
2. 在搜尋框依序搜尋下列 API，點進去按「**啟用（Enable）**」。啟用一個後按瀏覽器上一頁回到程式庫繼續下一個：

| API 名稱（搜尋用） | 用途 |
|---|---|
| Cloud Run Admin API | 部署網站與工作 |
| Cloud SQL Admin API | 資料庫 |
| Secret Manager API | 機密 |
| Artifact Registry API | 映像庫 |
| Cloud Build API | 建置映像 |
| Cloud Scheduler API | 排程 |
| Compute Engine API | VPC、負載平衡器、Cloud Armor |
| Service Networking API | 私有服務存取（資料庫私有 IP） |
| Cloud Key Management Service (KMS) API | 加密金鑰 |
| Cloud Monitoring API | 監控（通常已預設啟用） |
| Cloud Logging API | 記錄（通常已預設啟用） |
| IAM Service Account Credentials API | 排程簽 OIDC token |

> 若某個 API 頁面顯示「管理（Manage）」而不是「啟用」，代表已啟用，跳過即可。第一次啟用 Compute Engine API 要 1～2 分鐘。

**驗證**：**☰ → API 和服務 → 已啟用的 API 和服務（Enabled APIs & services）**，清單內有上述 12 項（含 Cloud SQL、Compute Engine、Service Networking）。

---

## 4. VPC 網路與私有服務存取（資料庫只用私有 IP 的前提）

### 4.1 建立自訂 VPC 與子網路

1. **☰ → VPC 網路（VPC network）→ VPC 網路 → 建立 VPC 網路（Create VPC network）**。
2. 名稱 `amb-vpc`；「子網路建立模式」選「**自訂（Custom）**」。
3. 「新增子網路」：
   - 名稱 `amb-subnet`
   - 區域 `asia-east1`
   - IP 堆疊類型：IPv4（單一堆疊）
   - IPv4 範圍 `10.10.0.0/24`
   - 私人 Google 存取權（Private Google Access）：**開啟**
   - 按「完成」
4. 防火牆規則維持預設（不勾任何允許規則），按「建立」。

**驗證**：VPC 網路清單看得到 `amb-vpc`，點進去「子網路」分頁有 `amb-subnet`、`asia-east1`、`10.10.0.0/24`。

### 4.2 設定私有服務存取（讓 Cloud SQL 取得私有 IP）

1. 在 `amb-vpc` 的詳細資料頁，切到「**私人服務連線（Private service connection）**」分頁。
2. 先在「**已分配的 IP 範圍（Allocated IP ranges for services）**」子分頁按「分配 IP 範圍（Allocate IP range）」：
   - 名稱 `google-managed-services-amb-vpc`
   - IP 範圍：選「自動」，前置字元長度 **20**
   - 按「分配」
3. 切到「**私人服務連線（Private connections to services）**」子分頁按「建立連線（Create connection）」：
   - 已指派的服務：`Google Cloud Platform`（`servicenetworking.googleapis.com`）
   - 已分配的 IP 範圍：勾選剛建的 `google-managed-services-amb-vpc`
   - 按「連線」，約 1～3 分鐘。

**驗證**：「私人服務連線」子分頁出現一筆連線，狀態為「有效（Active）」，服務是 `servicenetworking-googleapis-com`。

> VPC、子網路、對等互連本身**不收費**。

---

## 5. Cloud SQL（PostgreSQL 16，Enterprise／Sandbox，私有 IP）

### 5.1 建立執行個體（約 10～15 分鐘）

> ⚠️ **先看這段：免費試用執行個體不能設定備份**
>
> 第一次建立 Cloud SQL 時，Console 可能會推薦「**免費試用執行個體（Free trial instance）**」。它的規格是固定的（Enterprise Plus、8 vCPU／64 GB、100 GB SSD），**試用期間「自動備份」與「時間點復原」都是「不適用」**（升級畫面會顯示：試用功能「不適用」，完整功能「自動備份最多 365 天、時間點復原最多 7 天」）。所以本節 3.「資料保護」的備份設定，在試用執行個體上**做不到**，必須先「升級」。
>
> 你有三種選擇：
>
> | 選擇 | 做法 | 備份 | 費用 |
> |---|---|---|---|
> | **A（建議）** | 不要選免費試用，照下面步驟建立**一般（付費）Sandbox 執行個體** | 建立時就能開自動備份與 PITR | 約 US$10～13／月，直接扣 US$300 試用金 |
> | B | 已經建了試用執行個體 → 依 5.1.1「升級」，再縮小機型並開備份 | 升級後可開 | 升級後依 8 vCPU／64 GB 計費；**縮小機型前每天都在燒錢**，見 5.1.1 |
> | C | 不升級，繼續用試用執行個體（最長 30 天），不做 Cloud SQL 自動備份 | 無（只能靠本系統每日匯出＋手動匯出，見 5.1.2） | 試用期間 Cloud SQL 免費 |
>
> 練習版建議選 **A**：規格與月費都和本文其他章節一致，也不必處理升級。選 A 時，在建立畫面若看到「免費試用」的推薦卡片，**不要選**，改走一般的「建立執行個體」流程。

1. **☰ → SQL → 建立執行個體（Create instance）→ 選「PostgreSQL」**。
2. 在「選擇版本」的設定頁（Console 版本不同，畫面可能是一頁或分成多段）依序填：

| 欄位 | 填什麼 |
|---|---|
| 執行個體 ID | `amb-pg` |
| 密碼（postgres 使用者） | 按「產生」，**不必記下來**（本系統不使用 `postgres` 帳號）；若要求必填，產生後直接下一步即可 |
| 資料庫版本 | **PostgreSQL 16** |
| Cloud SQL 版本（Edition） | **Enterprise** |
| 版本預設（Edition preset） | **Sandbox**（會自動帶出共用核心 `db-f1-micro`） |
| 區域 | `asia-east1`（台灣） |
| 區域可用性（Zonal availability） | **單一可用區（Single zone）**（不要選高可用） |

3. 展開「**顯示設定選項（Show configuration options）**」，逐項檢查：
   - **機器設定（Machine configuration）**：Sandbox 對應「共用核心、1 vCPU、0.6 GB」（即 `db-f1-micro`）。
   - **儲存空間（Storage）**：儲存空間類型 SSD；容量 **10 GB**；勾選「啟用自動增加儲存空間」。
   - **連線（Connections）**（建立後可在左側「連線設定」檢視）：**取消勾選「公開 IP（Public IP）」**，勾選「**私人 IP（Private IP）**」；網路選 `amb-vpc`。若畫面提示「需要設定私人服務存取」，代表第 4.2 節沒成功，先回去補。「已授權網路」維持空白。
   - **資料保護（Data protection）**（**僅一般付費執行個體才有這些選項**；若畫面這裡是灰色或標示「不適用」，代表你建的是免費試用執行個體，請看上方 5.1 的說明與 5.1.1）：
     - 自動備份：開啟；備份時段選在台北凌晨 3 點附近（若畫面用 UTC 顯示，選 **19:00～23:00**）；保留備份數量 **7**
     - 啟用時間點復原（Point-in-time recovery）：**勾選**；記錄保留天數 **7**
     - **啟用刪除保護（Enable deletion protection）：勾選**（防止誤刪）
   - 其餘（維護時段、旗標、查詢洞察）維持預設。
4. 按「**建立執行個體**」，等狀態由轉圈變成綠色勾勾（約 10～15 分鐘）。

> `db-f1-micro` 是共用核心、沒有 SLA，只適合練習或個人使用。最大連線數約 25，同時 2 個 Cloud Run 執行個體在個人使用量下足夠；若 log 出現 `too many clients`，改用 `db-g1-small`（SA 第 14 節原訂規格；附錄 A 有升級畫面操作）。

#### 5.1.1 選擇 B：把免費試用執行個體升級（才能設定備份）

1. **☰ → SQL**，點進試用執行個體名稱（例如 `amb-pg`）。
2. 在「總覽（Overview）」頁最上方「**試用剩餘天數（Days left on trial）**」橫幅，按「**立即升級（Upgrade now）**」。
3. 進入「升級 Cloud SQL 免費執行個體」頁，確認區域是 `asia-east1`，閱讀功能比較表後再按一次「**立即升級（Upgrade now）**」。升級**不中斷、不遺失資料**，執行個體 ID 與連線資訊不變。
4. **從這一刻起開始計費**。Google 文件說明升級後可以更改機型與其他設定，**請立刻**做下一步，避免 8 vCPU／64 GB 的機型持續計費：
   - **SQL → `amb-pg` →「編輯（Edit）」→「機器設定」**：把版本改為 **Enterprise**、機器等級改為 **Sandbox（`db-f1-micro`）**（若畫面不允許直接降版本，改選最小的專用核心機型，並在第 0.3 節預算中改用 Google 價格計算機重估）。
   - 「儲存空間」：10 GB 以上即可（試用的 100 GB 不用留）；若畫面不允許縮小儲存空間（儲存空間通常只能增加、不能減少），就接受現有容量，並把費用重估後再決定要不要走選擇 A（重新建一個小的）。
   - 「資料保護」：開啟自動備份（7 份）、勾選時間點復原（保留 7 天）、勾選刪除保護，按「儲存」。
5. 到 **☰ → 帳單 → 報表（Reports）** 隔天確認 Cloud SQL 每日費用，與預算警示 `amb-monthly`（第 1.3 節）比較。

> **對預算的影響**：試用期間 Cloud SQL 免費；升級後才開始計費。若順利縮到 `db-f1-micro`，月費約 US$10～13，與第 0.3 節相同；若沒縮機型，8 vCPU／64 GB 的月費會是練習版預算的數十倍，**請不要升級後放著不管**。升級後也無法回到免費試用（每個專案只有一次機會）。不確定縮得下去時，改選 A 最單純：刪除試用執行個體（記得先取消刪除保護；若有資料要保留，刪除時勾選「建立最終備份」）後，用一般流程重建。

#### 5.1.2 選擇 C：不升級，沒有 Cloud SQL 自動備份時的做法

- 試用執行個體最長 30 天，之後會停止服務，並保留 90 天寬限期才排程刪除；期間可隨時升級。
- 練習資料不重要時可以不備份；但**只要輸入了真實帳務資料**，就請自己負責備份：
  1. 本系統有「每日匯出」排程（第 15 節 `amb-backup`），會把資料匯出到 `<BUCKET>/backups/`。這是應用程式呼叫 Cloud SQL 匯出 API，**和自動備份是兩套機制**，不依賴自動備份功能；是否能在試用執行個體上執行，請在第 6、15 節做完後用「強制執行」實測，並檢查 `<BUCKET>/backups/` 有沒有檔案。
  2. 也可手動匯出：**SQL → `amb-pg` →「匯出（Export）」**，格式選 SQL，資料庫選 `allmoneyback`，目的地選 `<BUCKET>` 內的 `manual/`，按「匯出」。
- **缺少的保護**：沒有時間點復原（不能回到某一分鐘前），資料誤刪或損毀只能還原最近一次匯出檔。
- 第 20 節檢查表中「自動備份 7 份、PITR 7 天」要打勾的條件改成「已確認每日匯出檔出現在 bucket」。

### 5.2 建立資料庫與帳號

1. 點進 `amb-pg`，左側選單「**資料庫（Databases）→ 建立資料庫（Create database）**」，名稱填 `allmoneyback`，按「建立」。
2. 左側選單「**使用者（Users）→ 新增使用者帳戶（Add user account）**」：
   - 驗證方式：**內建驗證（Built-in authentication）**
   - 使用者名稱 `amb_app`
   - 密碼：按「**產生（Generate）**」，再按旁邊的「複製」圖示，**先放在剪貼簿，不要貼到別處**
   - 按「新增」
3. **立刻**把剛複製的密碼存進 Secret Manager（做法在第 8.1 節，建立密鑰 `db-password`）。做完後把剪貼簿內容覆蓋掉（隨便複製一段別的文字）。

> 若剪貼簿被覆蓋、來不及存，可在「使用者」頁面對 `amb_app` 按「⋮ → 變更密碼」重新產生一個。密碼從頭到尾只會在剪貼簿出現，不要貼進任何文件或聊天。

### 5.3 記下私有 IP 與服務帳戶

> 新版 Cloud SQL 的左側選單是：總覽、對話、Cloud SQL Studio、設定、系統深入分析、查詢洞察、**連線設定**、使用者、資料庫、備份、複本、作業。「總覽」頁已**沒有**「連線到這個執行個體」區塊，私有 IP 改放在「連線設定」。

**記下私有 IP（第 10 節填 `Db__Host`）**

1. 點進 `amb-pg`，左側選單選「**連線設定（Connectivity）**」，停在最前面的「**摘要**」分頁。
2. 在「**網路**」區塊可看到：連線名稱（格式 `<專案 ID>:asia-east1:amb-pg`）、私人 IP 連線「已啟用」、私人服務連線（PSA）Enabled、關聯網路 `amb-vpc`、公開 IP 連線「**已停用**」、預設 TCP 埠 5432。
3. 「**內部 IP 位址**」就是私有 IP，`10.` 開頭，例如 `10.121.128.3`（在「分配的 IP 範圍」下方）。按右側複製圖示，**記在你的筆記**。
   - 不要抄「寫入端點（Write endpoint）」那串 `xxxx.global.sql-psa.goog.` 網址；本文 `Db__Host` 用的是內部 IP 位址。

**記下 Cloud SQL 服務帳戶信箱（第 6.2 節授權寫入備份 bucket 用）**

這組信箱是每個執行個體專屬的，格式像 `p123456789-abcdef@gcp-sa-cloud-sql.iam.gserviceaccount.com`。新版 Console 把它放在哪個頁面，我們**無法從官方文件確認**，建議依序嘗試：

1. 先在「**總覽**」頁往下捲，找「服務帳戶（Service account）」欄位；找到就複製。
2. 找不到時，用 Cloud Shell 查（Cloud Shell 開法見 2.3；`amb-pg` 是第 5.1 節的執行個體 ID）：

```bash
gcloud sql instances describe amb-pg --format="value(serviceAccountEmailAddress)"
```

輸出的那一行就是信箱，複製起來備用。這個指令只是讀取資訊，不會更動任何設定。

**驗證**：「總覽」頁狀態為綠色勾勾、機器類型 `db-f1-micro`／共用核心；「連線設定 → 摘要」顯示私人 IP 連線「已啟用」、公開 IP 連線「**已停用**」，且看得到內部 IP 位址。再到 **SQL → `amb-pg` → 左側「備份」** 頁，確認可看到「自動備份已啟用」與「時間點復原已啟用」（試用執行個體這裡會是不適用）。

---

## 6. KMS 金鑰與 Cloud Storage 備份 bucket

### 6.1 KMS（1 個金鑰環、1 把金鑰）

1. **☰ → 安全性（Security）→ 金鑰管理（Key Management）→ 建立金鑰環（Create key ring）**。
2. 金鑰環名稱 `amb-keyring`；金鑰環位置類型選「**區域（Region）**」→ `asia-east1`；按「建立」。
3. 接著會進入「建立金鑰」頁（若沒有，點進 `amb-keyring` 按「建立金鑰」）：
   - 名稱 `amb-backup-key`
   - 保護層級：**軟體（Software）**
   - 金鑰材料：產生的金鑰
   - 用途：**對稱加密／解密（Symmetric encrypt/decrypt）**
   - **輪替週期（Rotation period）：選「手動（Manual）」**（預設會自動每 90 天輪替，練習版不要）
   - 按「建立」

> ⚠️ **金鑰環與金鑰無法刪除**（只能停用版本）；**停用或銷毀金鑰版本後，用它加密的備份就再也讀不出來**。練習期間不要動它。

**驗證**：`amb-keyring` 底下有 `amb-backup-key`，狀態「已啟用」，輪替顯示「手動」。

### 6.2 備份 bucket（Standard、版本控管、CMEK、禁止公開）

1. **☰ → Cloud Storage → 值區（Buckets）→ 建立（Create）**。
2. 依步驟填寫：
   - **命名**：`<專案 ID>-backups`（需全球唯一）→ 繼續
   - **資料存放位置**：位置類型「**區域（Region）**」→ `asia-east1` → 繼續
   - **儲存空間級別**：**Standard** → 繼續
   - **物件存取控制**：勾選「**強制禁止公開存取（Enforce public access prevention）**」；存取控制選「**統一（Uniform）**」→ 繼續
   - **保護資料**：
     - 勾選「**物件版本管理（Object versioning）**」（版本數上限可留空，由下面的生命週期規則清）
     - **資料加密**：選「**Cloud KMS 金鑰（Cloud KMS key）**」→ 金鑰類型「Cloud KMS」→ 位置 `asia-east1` → 金鑰環 `amb-keyring` → 金鑰 `amb-backup-key`
     - 若畫面出現「**授予 Cloud Storage 服務代理人使用這把金鑰的權限**」的提示，按「**授予（Grant）**」
   - 按「建立」，若跳出「公開存取將被禁止」確認視窗，按「確認」。

> 若沒看到上述「授予」提示、建立時出現 KMS 權限錯誤：**☰ → 安全性 → 金鑰管理 → `amb-keyring` → `amb-backup-key` → 「權限（Permissions）」分頁 → 「授予存取權」**，主體填 `service-<專案編號>@gs-project-accounts.iam.gserviceaccount.com`（專案編號在 Console 首頁「專案資訊」卡片），角色選「**Cloud KMS CryptoKey 加密者／解密者（Cloud KMS CryptoKey Encrypter/Decrypter）**」，儲存後重新建立 bucket。

3. **舊版本 30 天後自動清除**（版本控管會留下被刪掉的舊版本，避免費用累積）：
   1. 進入 bucket →「**生命週期（Lifecycle）**」分頁 →「**新增規則（Add a rule）**」
   2. 動作：**刪除物件（Delete object）** → 繼續
   3. 條件：勾選「**成為非現行版本後的天數（Days since becoming noncurrent）**」填 **30**；勾選「**物件狀態（Object state）**」選「**非現行（Noncurrent）**」→ 繼續
   4. 按「建立」
4. **讓 Cloud SQL 能把匯出檔寫進 bucket**（SA 第 7 節每日備份）：
   1. bucket →「**權限（Permissions）**」分頁 →「**授予存取權（Grant access）**」
   2. 新增主體：貼上 5.3 記下的 Cloud SQL **服務帳戶**信箱
   3. 角色：**Storage 物件管理員（Storage Object Admin）**
   4. 儲存

**驗證**：bucket 的「設定（Configuration）」分頁（或 bucket 清單旁的欄位）顯示：位置 `asia-east1`、儲存空間級別 Standard、**公開存取：不公開（Not public）**、**物件版本管理：啟用**、**加密類型：Cloud KMS 金鑰** 且金鑰路徑為 `amb-backup-key`；「生命週期」分頁有一條 30 天規則；「權限」分頁看得到 Cloud SQL 服務帳戶。

> 附圖的「Cloud Storage + CDN」：bucket 存的是**個人財務資料的備份，絕對不能公開**，所以 CDN 不接在 bucket 上，而是掛在 ALB 的 Cloud Run 後端（第 11 節），只快取網站回應中標示為公開的靜態檔。

---

## 7. 服務帳號與權限

| 帳號 | 用途 | 權限 |
|---|---|---|
| `amb-run` | Cloud Run 網站與搬遷 Job 的執行身分 | 讀機密、匯出 Cloud SQL、讀寫備份 bucket |
| `amb-scheduler` | Cloud Scheduler 呼叫 `/internal/jobs/*` 時用來簽 OIDC token | 不需要額外角色（程式自行驗證 token 的 audience 與帳號） |

### 7.1 建立兩個服務帳號

**☰ → IAM 與管理（IAM & Admin）→ 服務帳戶（Service accounts）→ 建立服務帳戶（Create service account）**，做兩次：

| 服務帳戶名稱 | 服務帳戶 ID | 說明 |
|---|---|---|
| `AllMoneyBack Cloud Run` | `amb-run` | Cloud Run 執行身分 |
| `AllMoneyBack Scheduler` | `amb-scheduler` | Cloud Scheduler OIDC |

兩個都在「授予這個服務帳戶專案的存取權」步驟**直接跳過**（按「繼續」→「完成」），權限在 7.2、7.3 設定。

### 7.2 建立自訂角色（只能讀取與匯出 Cloud SQL）

1. **☰ → IAM 與管理 → 角色（Roles）→ 建立角色（Create role）**。
2. 標題 `AMB Cloud SQL export`；ID `ambSqlExport`；角色發布階段「正式發布（General Availability）」。
3. 按「新增權限（Add permissions）」，在「依據屬性或值篩選」輸入下列權限名稱，勾選後按「新增」：
   - `cloudsql.instances.get`
   - `cloudsql.instances.export`
4. 按「建立」。

### 7.3 把角色授權給 `amb-run`

> ⚠️ **不要使用「Privileged Access Manager（PAM，特殊權限存取管理）」**。左側 IAM 與管理選單裡有一項「Privileged Access Manager」，它是「暫時性授權」功能（要填授權名稱、持續時間上限、要求者與核准者），**不是**本節要的永久角色授權。誤入該頁會看到「建立新的授權」表單，授權名稱欄只接受小寫英文、數字、連字號，貼上 `amb-run@…` 信箱會報錯；請直接關閉，改走下面的路徑。
>
> 正確位置是左側選單的 **「IAM」**（身分與存取權管理頁，不是 Privileged Access Manager），頁面上方的按鈕叫「**授予存取權（Grant access）**」。找不到時，從**搜尋列輸入「IAM」**，選結果裡 IAM 與管理的「IAM」。

**☰ → IAM 與管理 → IAM → 授予存取權（Grant access）**（這是專案層級授權）：

1. 在右側「授予存取權」面板的「**新增主體（New principals）**」欄貼上 `amb-run@<專案 ID>.iam.gserviceaccount.com`（要從下拉建議選取）。
2. 「**指派角色（Assign roles）**」依序加兩個（按「新增其他角色」加第二個）：
   - **Secret Manager 密鑰存取者（Secret Manager Secret Accessor）**（在「選取角色」的篩選框輸入名稱）
   - **AMB Cloud SQL export**（7.2 建立的自訂角色，在篩選框輸入 `AMB`，或在「自訂」分類底下）
3. **不要**按「新增 IAM 條件」，也不用填持續時間；直接按「儲存（Save）」。

> 這兩個角色是授予在「專案」層級，範圍是整個專案；練習版只有 6 個機密與 1 個資料庫，這樣最簡單。若想更嚴格，也可改在資源上授權：Secret Manager 各密鑰 →「權限」分頁，或 SQL 執行個體，但步驟較多，練習版不需要。

再到 **Cloud Storage → 值區 → `<BUCKET>` → 權限 → 授予存取權**：主體 `amb-run@<專案 ID>.iam.gserviceaccount.com`、角色「**Storage 物件管理員**」（列出與刪除舊備份、搬遷時讀取 `ledger.db`）。

**驗證**：**IAM** 頁面（不是 PAM），勾選「包含 Google 提供的角色授權」並搜尋 `amb-run`，該列顯示「Secret Manager 密鑰存取者」與「AMB Cloud SQL export」兩個角色。

> 與 SA 14.3 的差異：練習版先不建 `amb-deployer`（GitHub Actions 自動部署），用 Console 與 Cloud Shell 手動部署。熟悉後再依 SA 14.11 補做。

---

## 8. Secret Manager（機密）

共 6 個機密。每個都用同一套畫面操作：

**☰ → 安全性 → Secret Manager → 建立密鑰（Create secret）**，填「名稱」與「密鑰值（Secret value）」（貼上內容），其餘維持預設，按「建立密鑰」。

> 值是直接貼在畫面上的輸入框，輸入框內容不會被記錄到 Cloud Shell 歷史。貼完不要截圖。

### 8.1 要建的 6 個密鑰

| 密鑰名稱 | 值從哪裡來 |
|---|---|
| `db-password` | 5.2 節在 Cloud SQL 產生並複製的 `amb_app` 密碼（**現在就貼**） |
| `line-login-channel-id` | LINE Developers → LINE Login channel → Basic settings → Channel ID |
| `line-login-channel-secret` | 同上 → Channel secret |
| `line-bot-channel-secret` | 現有 Bot（Messaging API channel）→ Basic settings → Channel secret（同舊 `.env`） |
| `line-bot-access-token` | 現有 Bot → Messaging API → Channel access token（同舊 `.env`） |
| `anthropic-api-key` | 舊 `.env` 的 `ANTHROPIC_API_KEY` |

> LINE Login channel 必須和現有 Bot **在同一個 Provider** 底下（SA 2.1），否則同一個人的 LINE userId 會不同，Bot 會不認得網站上的帳號。若還沒有 LINE Login channel，先在**同一個 Provider** 新增一個（類型選 LINE Login，App type 勾 Web app）。

### 8.2 更新某個值

Secret Manager → 點進該密鑰 →「**新增版本（New version）**」→ 貼上新值 → 儲存。Cloud Run 下次部署或重啟會讀到 `latest`。

**驗證**：Secret Manager 清單共 6 個：`db-password`、`line-login-channel-id`、`line-login-channel-secret`、`line-bot-channel-secret`、`line-bot-access-token`、`anthropic-api-key`，每個都有 1 個啟用中的版本。

---

## 9. 映像庫與建置映像

### 9.1 建立映像庫（畫面操作）

1. 點頂端**搜尋列**，輸入「**Artifact Registry**」，在結果的「產品」區點 **Artifact Registry**（它不在左側 ☰ 的置頂清單，也不在 IAM 與管理底下；用 ☰ 要按「查看所有產品」再找）→ 頁面上方按「**建立存放區（Create repository）**」。若第一次進入出現「啟用 API」，按「啟用」並等約 1 分鐘（第 3 節已啟用則不會出現）。
2. 名稱 `amb`；格式 **Docker**；模式「標準（Standard）」；位置類型「區域」→ `asia-east1`；加密維持「Google 代管的加密金鑰」；按「建立」。
3. **只保留最近的版本（省錢）**：建立畫面的「清理政策（Cleanup policies）」選「**設定政策（Set policies）**」→ 新增兩條：
   - 名稱 `keep-5`：政策類型「**保留（Keep）**」→ 保留最近版本 **5**
   - 名稱 `delete-old`：政策類型「**刪除（Delete）**」→ 標記狀態「任何（Any）」→ 早於 `30d`
   
   （建立後也可進入存放區按「編輯存放區」補設。若有「試跑（Dry run）」選項，請**關閉**，政策才會真的生效。）

**驗證**：Artifact Registry 清單看得到 `amb`、`asia-east1`、格式 Docker。

### 9.2 建置網站與搬遷工具映像（Cloud Shell，無法用畫面完成）

Cloud Build 需要原始碼與 Dockerfile，這一步用 Cloud Shell 最單純。Cloud Shell 開法與貼上方式見 2.3。

在 Cloud Shell 依序貼上（把 `<專案 ID>` 換成你的值，**共三個區塊，一次貼一個**）：

**區塊 1：取得程式碼**

```bash
cd ~ && git clone https://github.com/CF-Sun/AllMoneyBack.git && cd AllMoneyBack
git log --oneline -1
```

**區塊 2：建置網站映像（約 5～8 分鐘）**

```bash
cd ~/AllMoneyBack
TAG=v$(date +%Y%m%d-%H%M)
echo $TAG                                           # 記下這個標籤，第 10 節要選它
gcloud builds submit --region=asia-east1 --tag asia-east1-docker.pkg.dev/<專案 ID>/amb/web:$TAG .
```

**區塊 3：建置搬遷工具映像（Dockerfile 在 `tools/` 下，用暫存設定檔指定）**

```bash
cd ~/AllMoneyBack
cat > /tmp/cb-migrator.yaml <<EOF
steps:
- name: gcr.io/cloud-builders/docker
  args: ["build","-f","tools/AllMoneyBack.Migrator/Dockerfile","-t","asia-east1-docker.pkg.dev/<專案 ID>/amb/migrator:$TAG","."]
images: ["asia-east1-docker.pkg.dev/<專案 ID>/amb/migrator:$TAG"]
EOF
gcloud builds submit --region=asia-east1 --config=/tmp/cb-migrator.yaml .
```

> 區塊 3 要接著區塊 2 在**同一個 Cloud Shell 視窗**貼，才讀得到 `$TAG`。若視窗已重開，先執行 `TAG=<區塊 2 印出的標籤>`。

**驗證（畫面）**：**Artifact Registry → `amb`**，看得到 `web` 與 `migrator` 兩個映像，點進去各有一個 `v2026…` 標籤。也可到 **☰ → Cloud Build → 記錄（History）** 看到兩筆建置為綠色成功。

> 若 `builds submit` 出現權限錯誤（新專案的 Cloud Build 預設帳號權限較少）：到 **IAM** 頁面，勾選「包含 Google 提供的角色授權」，找到 `<專案編號>-compute@developer.gserviceaccount.com`，加上角色「**Cloud Build 服務帳戶（Cloud Build Service Account）**」與「**Artifact Registry 寫入者（Artifact Registry Writer）**」「**Storage 物件管理員**」後重試。或改在 Cloud Shell 本機建置（只有 web）：
>
> ```bash
> gcloud auth configure-docker asia-east1-docker.pkg.dev
> docker build -t asia-east1-docker.pkg.dev/<專案 ID>/amb/web:$TAG . && docker push asia-east1-docker.pkg.dev/<專案 ID>/amb/web:$TAG
> ```

---

## 10. Cloud Run 部署

### 10.1 第一次部署（先開放直連，方便驗證）

> ⚠️ **網站要建「服務（Service）」，不要建「工作（Job）」**。新版 Cloud Run 左側選單有：總覽、**服務**、**工作**、worker 集區、網域對應。「工作」的建立頁（標題「建立工作」，有「工作數量」「延後執行作業」欄位）是跑完就結束的批次作業，**不會產生網址、也不能對外提供網站**；本文只有第 17 節的資料搬遷（`amb-migrator`）才建 Job，**第 10 節要的是「服務」**。工作名稱／服務名稱與區域建立後都無法修改，建錯只能刪掉重建。

1. 點頂端**搜尋列**輸入「**Cloud Run**」，點結果進入。左側選「**服務**」→ 上方按「**部署容器（Deploy container）**」→ 選「**服務（Service）**」（頁面標題應為「建立服務」，沒有「工作數量」欄位）。若左側找不到「服務」，也可直接按總覽頁的「部署容器」再選「服務」。
2. 選「**從現有容器映像檔部署一個修訂版本（Deploy one revision from an existing container image）**」，「容器映像檔網址」按「選取」→ 分頁「Artifact Registry」→ 展開 `amb` → `web` → 選第 9.2 節建好的標籤 → 「選取」。映像檔網址會變成 `asia-east1-docker.pkg.dev/<專案 ID>/amb/web:<標籤>` 或帶 `@sha256:…` 的形式，兩種都可以（選 `web` 底下的映像，不是 `migrator`）。
3. 基本設定：

| 欄位 | 填什麼 |
|---|---|
| 服務名稱 | `allmoneyback` |
| 區域 | `asia-east1` |
| 驗證（Authentication） | **允許未經驗證的叫用（Allow unauthenticated invocations）**（排程與 LINE webhook 由程式自己驗證） |
| 計費 | 「依要求（Request-based）」 |
| 服務調度規模（Service scaling） | 最少執行個體 **0**；最多執行個體 **2** |
| 輸入控制（Ingress） | **全部（All）**（驗證完畢後 12.3 再鎖） |

4. 展開「**容器、網路、安全性**」（英文 Containers, Networking, Security；舊版名稱含「磁碟區」），在「**容器**」分頁：
   - 容器通訊埠 `8080`（預設，維持）
   - 記憶體 **512 MiB**；CPU **1**
   - 要求逾時 **600** 秒；每個執行個體並行要求數維持預設 80
5. 同一頁「**變數與密鑰（Variables & Secrets）**」分頁 →「**環境變數（Environment variables）**」→「新增變數」，**逐一輸入**下列 10 個（名稱與值，區分大小寫，注意是**兩個底線**）：

| 名稱 | 值 |
|---|---|
| `App__BaseUrl` | `https://allmoneyback.howhan.com.tw` |
| `App__TimeZone` | `Asia/Taipei` |
| `Db__Instance` | `<專案 ID>:asia-east1:amb-pg` |
| `Db__Host` | 5.3 節記下的**內部 IP 位址**（`10.x.x.x`，位於「連線設定 → 摘要」） |
| `Db__Name` | `allmoneyback` |
| `Db__User` | `amb_app` |
| `Backup__Bucket` | `<BUCKET>`（即 `<專案 ID>-backups`） |
| `Anthropic__Model` | `claude-haiku-4-5` |
| `Jobs__Audience` | `https://allmoneyback.howhan.com.tw` |
| `Jobs__ServiceAccountEmail` | `amb-scheduler@<專案 ID>.iam.gserviceaccount.com` |

   > 另外 6 個變數由下一步以「密鑰」方式提供，不要在這裡重複輸入。
6. 在「**密鑰（Secrets）**」區塊按「**參照密鑰（Reference a secret）**」，**逐一新增 6 個**（每個：選密鑰 → 「參照方式」選「**公開為環境變數（Exposed as environment variable）**」→ 名稱 → 版本選 `latest` → 完成）：

| 環境變數名稱 | 密鑰 |
|---|---|
| `Db__Password` | `db-password` |
| `Line__Login__ChannelId` | `line-login-channel-id` |
| `Line__Login__ChannelSecret` | `line-login-channel-secret` |
| `Line__Bot__ChannelSecret` | `line-bot-channel-secret` |
| `Line__Bot__AccessToken` | `line-bot-access-token` |
| `Anthropic__ApiKey` | `anthropic-api-key` |

   > 若首次參照密鑰時畫面提示「需要授予存取權」，按「授予」即可（`amb-run` 已在 7.3 授權，通常不會出現）。
7. 切到「**安全性（Security）**」分頁：**服務帳戶**選 `amb-run@<專案 ID>.iam.gserviceaccount.com`。
8. 切到「**網路連線（Networking）**」分頁（新版畫面的分頁名稱是「容器」「網路連線」「安全性」三個）。這頁預設只有四個勾選項：使用 HTTP/2 端對端、工作階段相依性、**連線至虛擬私有雲，以傳出流量**、加入服務網格。**其他三個都不要勾**，只處理第三個：
   1. 勾選「**連線至虛擬私有雲，以傳出流量（Connect to a VPC for outbound traffic）**」，下方會展開選項。
   2. 選「**直接將流量傳送到虛擬私有雲（Send traffic directly to a VPC）**」（即 Direct VPC egress）。**不要選**「使用無伺服器 VPC 存取連接器」，那是另一種舊做法，本文沒有建連接器。
   3. 「**網路（Network）**」選 `amb-vpc`；「**子網路（Subnet）**」選 `amb-subnet`（本文子網路 `10.10.0.0/24`，符合 Direct VPC egress 要求的 /26 以上）。「網路標記（Network tags）」留空。
   4. 「**流量路由（Traffic routing）**」選「**只將要求傳送到私人 IP 範圍的 VPC（Route only requests to private IPs to the VPC）**」，**不要選**「將所有流量傳送到 VPC」。
   > 上面展開後的選項名稱依官方文件（Direct VPC egress 的 Console 步驟）整理，繁中字眼可能略有差異，**以欄位意思為準**：要選的是「直接」進 VPC、網路 `amb-vpc`、子網路 `amb-subnet`、只有私有 IP 走 VPC。若展開後看不到「直接」選項，先確認第 3 節已啟用 Compute Engine API 與 Cloud Run Admin API，且區域是 `asia-east1`。
9. 檢查一次後按「**建立**」，等服務出現綠色勾勾（約 1～2 分鐘）。

> **畫面核對說明**：本節各欄位的中英文名稱是依 Cloud Run 一般「建立服務」表單撰寫，新版畫面可能微調字眼或把設定移到不同分頁（例如「連線」與「網路」、「變數與密鑰」與「容器」的位置）。找不到時請看「**容器、連線、安全性**」區塊下的各分頁（容器、變數與密鑰、連線、安全性）逐一展開，並以欄位意思為準；仍有出入請貼截圖回報，我們再修正。

重點說明：

- **Direct VPC egress**（步驟 8）：只有連 10.x 私有位址（資料庫）走 VPC；連 LINE、Claude 等外部網站直接出去，不需要 NAT。
- `Db__Host`：用私有 IP 以 TCP 連線（程式 `DbOptions.Host` 有值時優先使用）；`Db__Instance` 仍要設定，因為每日備份要呼叫 Cloud SQL 匯出 API。
- 程式啟動時會自動套用資料庫遷移（`App__MigrateOnStartup` 預設 true）。

**驗證**：

1. 服務頁面上方會顯示服務網址（`https://allmoneyback-xxxxx-de.a.run.app`），**複製並記下**（12.3 節用來確認直連被擋）。
2. 在瀏覽器網址列貼上該網址後面加 `/health`（**不要用 `/healthz`**，見下方說明），應看到 `{"status":"ok"}`，代表容器已啟動**而且資料庫連得上**；若顯示 503 代表容器活著但連不到資料庫。也可以開 `/auth/login` 看登入頁（若 LINE 尚未設定，會顯示「尚未設定」之類的文字，也算成功）。直接開網址根目錄 `/` 則會被導向登入頁。
3. **確認資料庫也連得上**：服務頁面 →「**記錄（Logs）**」分頁，看到啟動訊息、沒有 `password authentication failed`／`Connection refused` 等錯誤，就代表啟動時的資料庫遷移成功（程式啟動會自動連資料庫套用遷移）。
4. 若顯示 503 或逾時：同樣看「記錄」分頁的錯誤訊息，並見附錄 A「連不到資料庫」。

> ⚠️ **為什麼不用 `/healthz`**：程式雖然有 `/healthz` 健康檢查端點，但 Cloud Run 的前端（Google Frontend）對 `/healthz` 這類以 `z` 結尾的路徑有保留行為，請求**可能根本到不了容器**，直接回一個 Google 標誌的 404 頁（「The requested URL /healthz was not found on this server. That's all we know.」）。這**不代表**容器壞掉。程式已新增不被保留的 `/health`（同樣檢查資料庫連線），本文的驗證與 uptime check 一律用 `/health`；壓測仍用 `/auth/login`（看得到網站自己的頁面與 429）。`/healthz` 只為相容保留，不要用在 Cloud Run 對外網址。

**怎麼分辨「Google 的 404」和「你的容器真的沒起來」**：

| 看到的畫面 | 代表 | 怎麼確認 |
|---|---|---|
| Google 標誌＋機器人插圖的 404（上面那種） | 請求被 Google 前端擋下，沒進容器（保留路徑，或第 12.3 節鎖直連後的正常現象） | 改開 `/health`；到「記錄」分頁看，**沒有**這次請求的紀錄 |
| 網站自己的頁面（登入頁、`/pending` 等） | 容器正常 | — |
| `503 Service Unavailable`／"The request failed because either the HTTP response was malformed or connection to the instance had an error" | 容器沒起來或沒在 8080 回應 | **Cloud Run → `allmoneyback` →「記錄」分頁**，找 ERROR 等級，看是資料庫連線、密鑰權限或 `Db__Host` 錯誤 |
| 服務清單狀態是紅色驚嘆號、「修訂版本」分頁最新一筆失敗 | 部署當下容器就啟動失敗 | 點該修訂版本 →「記錄」，常見原因：環境變數名稱少打、密鑰沒授權（7.3） |

### 10.2 之後更新版本

1. 在 Cloud Shell 重做 9.2 區塊 1（改成 `cd ~/AllMoneyBack && git pull`）與區塊 2（會產生新標籤）。
2. **Cloud Run → `allmoneyback` →「編輯並部署新修訂版本（Edit & deploy new revision）」**，「容器映像檔 URL」按「選取」換成新標籤，其他設定沿用，按「部署」。

**退版**：**Cloud Run → `allmoneyback` →「修訂版本（Revisions）」**分頁 → 勾選舊修訂版本 →「**管理流量（Manage traffic）**」→ 舊版本 100% → 儲存。

---

## 11. 外部 ALB + 代管憑證 + IPv4/IPv6 + CDN

### 11.0 方案選擇：負載平衡器 vs 較省錢方案（先看這段再決定要不要做 11～13）

**問：用自己的網域一定要用負載平衡器加 Cloud Armor 嗎？ 答：不一定。** 自訂網域有三種做法，官方文件的建議是負載平衡器，但費用最高：

| 方案 | 月費（概估） | 官方狀態 | 能不能用在本練習版 |
|---|---|---|---|
| **A. 外部 ALB（本文第 11～13 節）** | 約 US$24～25（ALB 約 18～19 ＋ Cloud Armor 約 6） | 官方列為「**建議**」做法 | 可以；唯一能用 Cloud Armor、CDN、IPv6、鎖直連的方案 |
| **B. Cloud Run 網域對應（Domain mappings）** | 文件未列額外費用（Cloud Run 本身用量照算） | **預覽版（Preview）**；文件說「不建議用於正式環境」 | 可以；asia-east1 在文件的支援清單內（依官方文件摘要，請以畫面為準） |
| C. Firebase Hosting 轉送到 Cloud Run | 低（文件稱「價格低」） | 文件列為選項 | 需另外裝 Firebase CLI、寫 `firebase.json`，且須 Firebase 專案；**本教學不提供步驟**（未驗證） |
| D. 不用自己的網域，只用 `*.run.app` | 0 | 正式 | 可以；LINE Callback URL 與所有網址都用 run.app 那個 |

**方案 B 的限制**（官方文件）：預覽版、可能「支援有限」；**不能用自己的憑證、也不能用萬用字元憑證**；TLS 1.0/1.1 無法關閉（需要只用 TLS 1.2 要改用 ALB 或 Firebase）；只能把網域對應到根路徑 `/`；官方文件**沒有提到延遲數字**，我們也沒有實測。

**對教學其他部分的影響**：

| 項目 | A. ALB | B. 網域對應 | D. 只用 run.app |
|---|---|---|---|
| 第 11、12.1、12.2、13 節（ALB、DNS A/AAAA、憑證、Cloud Armor） | 照做 | **整段略過**，改做下面 11.0.1 | 略過 |
| 12.3 鎖直連 | 可鎖（輸入控制「內部與 Cloud Load Balancing」） | **不要鎖**：保持輸入控制「**全部**」。網域對應不經過負載平衡器，官方文件未說明與「內部與 Cloud Load Balancing」是否相容，鎖了很可能連網域也打不開（未驗證）。run.app 網址仍可直連，由程式自己驗證 LINE 登入與排程 OIDC | 不鎖 |
| Cloud Armor 限流 | 有 | **沒有**（官方文件只把 Cloud Armor 放在 ALB 方案）；濫用防護只剩 Cloud Run 最多 2 個執行個體的上限（也是花費上限） | 沒有 |
| Cloud Scheduler 網址、目標對象 | 網域 | 網域（目標對象要與 `Jobs__Audience` 相同；兩者都用網域即可） | 用 run.app，`Jobs__Audience` 也改 run.app |
| LINE Callback URL | 網域 | 網域（第 14 節）；run.app 那行可保留或刪 | 只登記 run.app 那行 |
| uptime check | 網域 | 網域，路徑 `/health` | run.app 主機名稱 |
| 月費（0.3 節合計） | 約 37～45 | 約 **12～20**（扣掉 ALB＋Cloud Armor 約 25） | 同 B |

**我的建議**：這個練習版是**個人使用、資料量小**，我建議**先用 B（網域對應）**，省約 US$25／月（約 NT$800），而且 DNS 設定只有一筆；若預覽版出問題或日後要加防護，再改回 A（第 11～13 節都已寫好，且 B 與 A 可以隨時切換）。若你連自己的網域都不需要，D 最省。如果這是長期正式使用、要擋惡意流量，才選 A。**注意 B 是預覽版**，行為與限制可能改變。

#### 11.0.1 方案 B 的畫面步驟（Cloud Run 網域對應）

> 以下依官方文件整理，Console 實際字眼可能不同，**以欄位意思為準**；做不下去時請貼截圖。前提：你擁有 `howhan.com.tw`，且能進 DNS 管理頁面新增記錄。

1. 搜尋列輸入「**Cloud Run**」進入，左側選「**網域對應（Domain mappings）**」→「**新增對應（Add mapping）**」。
2. 「服務」選 `allmoneyback`；對應類型選「**Cloud Run 網域對應（Cloud Run Domain Mappings）**」（不是負載平衡器）；若畫面跳出區域不支援的提示，代表該區域不可用，請改走方案 A 或 D。
3. 網域：選「**驗證新網域（Verify a new domain）**」→ 輸入 `howhan.com.tw`（驗證的是**根網域**，不是 `allmoneyback.howhan.com.tw`）→ 依畫面指示完成 Google 網站所有權驗證（通常是到 DNS 管理頁面新增一筆畫面給你的 **TXT 記錄**，等數分鐘後按「驗證」）。若你的 Google 帳號先前已驗證過該網域，可跳過。
4. 驗證完成後，網域下拉選「`allmoneyback.howhan.com.tw`」（子網域）→「**繼續**」。
5. 畫面會顯示要新增的 **DNS 記錄**（子網域通常是一筆 **CNAME**，值畫面會給；若畫面給的是 A／AAAA，就兩種都新增）。到你的 DNS 管理頁面，在主機名稱 `allmoneyback` 新增該記錄，TTL 300；若原本已有同名 A、AAAA 或 CNAME，要先刪除。用 <https://toolbox.googleapps.com/apps/dig/> 驗證。
   - **刪除記錄只限「同名衝突」**：要刪的只有主機名稱剛好也是 `allmoneyback` 的 A、AAAA、CNAME（且不是你剛新增的那筆）。**其他名稱的記錄一律不要動**，例如 `howhan.com.tw` 與 `www` 的 CNAME、別的子網域（如 `howsalon`）的 A，以及根網域上的 **TXT 驗證記錄**（`google-site-verification=…`）；TXT 要保留，Google 會定期檢查網域所有權，刪了之後網域對應可能失效。
   - **Cloudflare 使用者**（DNS 由 Cloudflare 代管，記錄的雲朵圖示是橘色「通過 Proxy 處理」）：
     1. 發憑證期間，`allmoneyback` 那筆 CNAME（內容 `ghs.googlehosted.com`）要把 Proxy 狀態改為「**僅 DNS（DNS only，灰色雲）**」：點該列「編輯」→ 按橘色雲變灰色 → 儲存。橘色雲會讓 Google 驗證與簽發憑證時看到的是 Cloudflare 而不是 Google，常導致憑證一直卡在佈建中。
     2. 等 Cloud Run 網域對應顯示憑證已佈建（綠色勾勾）、網站用網域能開之後，建議**維持灰雲**，這樣最單純。
     3. 若之後一定要開橘色雲（用 Cloudflare 的防護或快取）：Cloudflare 的「SSL/TLS → 概觀」加密模式必須選「**完整（嚴格）（Full (strict)）**」，**不要選「彈性（Flexible）」**，否則 Cloudflare 以 HTTP 連回 Google，Cloud Run 會一直重新導向 HTTPS，瀏覽器出現「重新導向次數過多」。開 Proxy 後 LINE 登入與排程是否正常、憑證續期是否受影響，我們沒有實測，請開了之後重新做一次 LINE 登入與「強制執行」排程驗證。
6. 回 Cloud Run 網域對應頁，按「完成（Done）」。憑證由 Google 自動簽發，官方文件說**通常約 15 分鐘，最久可到 24 小時**；狀態變成綠色勾勾（憑證已佈建）即完成。
7. 瀏覽器開 `https://allmoneyback.howhan.com.tw/auth/login`，應看到登入頁且有鎖頭。
8. 接著做第 12.4 節的同步項目（**跳過 12.3 鎖直連**）：LINE Callback URL 加入網域那行、Cloud Run 的 `App__BaseUrl`／`Jobs__Audience` 確認是網域、Cloud Scheduler 目標網址與對象是網域。
9. 預算：第 0.3 節合計扣掉 ALB 與 Cloud Armor，約 US$12～20；第 13 節 Cloud Armor、第 20 節檢查表中 ALB／Cloud Armor／鎖直連相關項目略過。

**不確定、需你實際操作確認的事**：Console 的網域對應頁字眼與步驟、asia-east1 是否真的可新增對應、憑證實際等待時間、方案 B 預覽版的實際穩定度與延遲（官方文件沒有給數字）。


整個負載平衡器在同一個精靈裡建立。頂端**搜尋列輸入「負載平衡」（Load balancing）**，點結果「負載平衡」（屬網路服務）→ 上方「**建立負載平衡器（Create load balancer）**」。

> **自訂網域的前提**：你必須已經擁有 `howhan.com.tw`（或要使用的網域），並且能進入它的 **DNS 管理頁面**新增 A、AAAA 記錄（網域註冊商或 DNS 代管服務，如 GoDaddy、Cloudflare、PChome、中華電信 HiNet 等）。本節建好負載平衡器後會得到兩個固定 IP，第 12 節再到 DNS 管理頁面指過去。**只用 `*.run.app` 網址不需要做第 11～13 節**，但 LINE Callback URL 與網站網址都要用 run.app 那一個，且沒有 Cloud Armor／IPv6／CDN。

### 11.1 選類型

1. 負載平衡器類型：「**應用程式負載平衡器（HTTP/HTTPS）**」→「開始設定」。
2. 面向公開或內部：「**面向公開（外部）（Public facing (external)）**」。
3. 全域或單一區域：「**最佳化全球工作負載（Best for global workloads）**」。
4. 負載平衡器世代：「**全域外部應用程式負載平衡器（Global external Application Load Balancer）**」，按「設定」。
5. 名稱填 `amb-lb`。

### 11.2 前端設定（Frontend configuration）：4 條轉送規則

要建立 **2 個 HTTPS 前端（IPv4、IPv6 各一）**，並各自勾選 HTTP 轉址（會自動多出 2 條 80 埠規則）。

**前端 1（IPv4）**：按「新增前端 IP 與通訊埠」：

| 欄位 | 填什麼 |
|---|---|
| 名稱 | `amb-https-ipv4` |
| 通訊協定 | **HTTPS (包括 HTTP/2)** |
| 網路服務層級 | Premium |
| IP 版本 | IPv4 |
| IP 位址 | 下拉選「**建立 IP 位址**」→ 名稱 `amb-ipv4` →「保留」 |
| 通訊埠 | 443 |
| 憑證 | 下拉選「**建立新憑證**」→ 見下面「建立代管憑證」 |
| 啟用 HTTP 至 HTTPS 重新導向（Enable HTTP to HTTPS redirect） | **勾選** |

**建立代管憑證**（只做一次）：名稱 `amb-cert`；建立模式「**建立 Google 代管憑證**」；網域填 `allmoneyback.howhan.com.tw`；按「建立」。

**前端 2（IPv6）**：再按一次「新增前端 IP 與通訊埠」：

| 欄位 | 填什麼 |
|---|---|
| 名稱 | `amb-https-ipv6` |
| 通訊協定 | HTTPS (包括 HTTP/2) |
| IP 版本 | **IPv6** |
| IP 位址 | 「建立 IP 位址」→ 名稱 `amb-ipv6` →「保留」 |
| 通訊埠 | 443 |
| 憑證 | 選剛建好的 `amb-cert` |
| 啟用 HTTP 至 HTTPS 重新導向 | **勾選** |

> 兩個「啟用重新導向」勾選後，系統會自動替 80 埠各建一條規則（名稱會以 `-redirect` 結尾），合計 4 條轉送規則（`amb-https-ipv4`、`amb-https-ipv6` 加兩條 redirect）。

### 11.3 後端設定（Backend configuration）+ CDN

1. 「後端服務與後端值區（Backend services & backend buckets）」下拉 →「**建立後端服務（Create a backend service）**」。
2. 填：

| 欄位 | 填什麼 |
|---|---|
| 名稱 | `amb-backend` |
| 後端類型 | **無伺服器網路端點群組（Serverless network endpoint group）** |
| 通訊協定 | HTTPS |
| 後端 → 新增後端 → 無伺服器網路端點群組 | 下拉選「**建立無伺服器網路端點群組**」 |

3. **建立無伺服器 NEG**（彈出視窗）：
   - 名稱 `amb-neg`
   - 區域 `asia-east1`
   - 無伺服器網路端點群組類型：**Cloud Run**
   - 選取服務：**`allmoneyback`**
   - 按「建立」，再按後端的「完成」
4. 在同一個後端服務畫面：
   - 勾選「**啟用 Cloud CDN（Enable Cloud CDN）**」
   - 快取模式：「**根據 Cache-Control 標頭使用來源設定（Use origin settings based on Cache-Control headers）**」（即 `USE_ORIGIN_HEADERS`）
   - 「安全性」區塊的 Cloud Armor 政策**先留空**（第 13 節再掛）
5. 按「建立」。

> CDN 使用「依來源標頭」：只有回應帶 `Cache-Control: public` 才會被快取。登入後的個人頁面不會帶這個標頭，所以**不會被 CDN 快取給別人看**。目前程式的靜態檔也沒有設定 public 快取，CDN 等於先就位、命中率低；之後要加速靜態檔再請 dev 調整。

### 11.4 轉送規則（Routing rules）與建立

1. 「主機與路徑規則」維持預設「**簡單的主機與路徑規則（Simple host and path rule）**」，所有流量導向 `amb-backend`。
2. 往下按「**檢查並完成（Review and finalize）**」，確認摘要：前端 2 個 HTTPS（含轉址）、後端 `amb-backend`。
3. 按「**建立（Create）**」，約 2～5 分鐘。

### 11.5 記下兩個 IP

搜尋列輸入「**IP 位址**」（**VPC 網路 → IP 位址**）（或在負載平衡器詳細資料頁的「前端」區看到），找到 `amb-ipv4`、`amb-ipv6` 兩列，**把兩個位址記下**，下一節設定 DNS 要用。

**驗證**：

- **負載平衡** → 點進 `amb-lb`，「前端」區看到 **HTTPS 443 × 2**（IPv4、IPv6）；
- 切到負載平衡的「**負載平衡元件（Load balancing components view）**」→「**轉送規則（Forwarding rules）**」，應有 **4 條**：HTTPS 的 IPv4／IPv6，以及 HTTP（80）的 IPv4／IPv6 轉址規則；
- 憑證 `amb-cert` 此時狀態為 `Provisioning`（正常，第 12 節處理）。

---

## 12. DNS 與憑證生效，然後鎖住 Cloud Run 直連

### 12.1 設定 DNS

到 `howhan.com.tw` 的 DNS 管理處（網域註冊商或 DNS 代管）新增：

| 類型 | 主機名稱 | 值 | TTL |
|---|---|---|---|
| A | `allmoneyback` | 第 11.5 節的 `amb-ipv4` | 300 |
| AAAA | `allmoneyback` | 第 11.5 節的 `amb-ipv6` | 300 |

> A 與 AAAA **都要指向這個 ALB**，若其中一個指到別處，代管憑證會一直卡在 `FAILED_NOT_VISIBLE`。如果 `allmoneyback` 原本有 CNAME 紀錄，要先刪掉。

**驗證 DNS（畫面）**：用瀏覽器開 <https://toolbox.googleapps.com/apps/dig/>，網域填 `allmoneyback.howhan.com.tw`，記錄類型分別選 `A`、`AAAA` 按「Lookup」，結果要等於 `amb-ipv4`、`amb-ipv6`。

### 12.2 等代管憑證變成 ACTIVE（15 分鐘～數小時）

1. 搜尋列輸入「**負載平衡**」→ 點 `amb-lb`，在「前端」區看憑證欄；或 **負載平衡 → 上方「憑證」分頁** → 點 `amb-cert`。
2. 「狀態」從 `PROVISIONING` 變 `ACTIVE`，且網域 `allmoneyback.howhan.com.tw` 的狀態也是 `ACTIVE` 即完成。

**驗證**：

- 瀏覽器開 `https://allmoneyback.howhan.com.tw/auth/login`，應看到登入頁且網址列有鎖頭。
- 瀏覽器開 `http://allmoneyback.howhan.com.tw/`（不是 https），應自動跳到 `https://…`（301 轉址）。

### 12.3 鎖住 Cloud Run 直連（只允許經過 ALB）

1. **Cloud Run → `allmoneyback` →「網路（Networking）」分頁**（舊版為「編輯並部署新修訂版本」→「網路」）。
2. 「輸入控制（Ingress control）」選「**內部與 Cloud Load Balancing（Internal and Cloud Load Balancing）**」，按「儲存」。

**驗證**：用瀏覽器開 10.1 節記下的 `https://allmoneyback-xxxxx-de.a.run.app/auth/login`，**應顯示 Google 標誌的 404（直連被擋；鎖之前這個網址會顯示登入頁）**；而 `https://allmoneyback.howhan.com.tw/auth/login` 仍正常顯示登入頁。這樣 Cloud Armor 才無法被繞過。

### 12.4 網域生效後，必須同步更新的地方

| 地方 | 做什麼 | 位置 |
|---|---|---|
| **LINE Login Callback URL** | 確認已有 `https://allmoneyback.howhan.com.tw/auth/line/callback`（第 14 節表格）；網域登入測試成功、12.3 鎖直連後，可把 `*.run.app/auth/line/callback` 那一行刪掉 | LINE Developers → LINE Login Channel → 「LINE Login」分頁 → Callback URL |
| **Cloud Run 環境變數** | `App__BaseUrl`、`Jobs__Audience` 應該是 `https://allmoneyback.howhan.com.tw`（10.1 第 5 步已這樣設）。若當時填的是 run.app，改成網域後按「部署」 | 搜尋列「Cloud Run」→ `allmoneyback` →「編輯並部署新修訂版本」→「容器」→「變數與密鑰」 |
| **Cloud Scheduler 5 個排程** | 目標網址須是 `https://allmoneyback.howhan.com.tw/internal/jobs/...`，「目標對象（Audience）」是 `https://allmoneyback.howhan.com.tw`（第 15 節）；若曾填 run.app 網址要改，否則 12.3 鎖直連後排程會 404 | 搜尋列「Cloud Scheduler」→ 每個工作「編輯」 |
| **12.3 鎖直連** | 網域用 `https://allmoneyback.howhan.com.tw/auth/login` 能登入並開啟頁面後再鎖（鎖了以後 `*.run.app` 不能再用） | 12.3 |
| **LINE Bot Webhook** | 切換當天才改（第 14、17 節） | LINE Developers → Messaging API |

> **用網域登入時**，LINE 送出的 `redirect_uri` 是 `https://allmoneyback.howhan.com.tw/auth/line/callback`；沒登記就會再看到 400 Invalid redirect_uri，處理見第 14 節。

### 12.5 現在就做：從「只用 run.app」切換到自訂網域的順序

1. 11.1～11.5：建負載平衡器（含 `amb-cert`、兩個 IP、`amb-backend`、NEG）。約 10～15 分鐘。
2. 12.1：到 DNS 管理頁面新增 A、AAAA 兩筆記錄，用 Google Admin Toolbox 驗證。
3. 12.2：等憑證 ACTIVE（通常 15 分鐘～數小時；DNS 沒設對會卡 `FAILED_NOT_VISIBLE`）。
4. 第 14 節：LINE Callback URL 確認有網域那一行。
5. 用網域登入測試成功 → 12.3 鎖直連 → 12.4 其餘項目。
6. （選用，省錢）練習結束或不需要 Cloud Armor／CDN 時，見第 19 節停掉轉送規則，此時網域不會服務，要重新用 run.app 網址並解除 12.3 的鎖。

---

## 13. Cloud Armor（1 個政策 + 1 條速率限制）

1. **☰ → 網路安全性（Network Security）→ Cloud Armor 政策（Cloud Armor policies）→ 建立政策（Create policy）**。
2. 「設定政策」：
   - 名稱 `amb-armor`；說明 `AllMoneyBack 速率限制`
   - 政策類型：**後端安全性政策（Backend security policy）**
   - 預設規則動作：**允許（Allow）**（預設規則優先順序 2147483647，所以只有超量的 IP 會被擋）
   - 按「下一步」
3. 「新增規則」→「新增規則（Add rule）」：
   - 說明 `每 IP 每分鐘 120 次`
   - 模式：**基本模式（Basic mode）**；相符條件（來源 IP 範圍）填 `*`
   - 動作：**節流（Throttle）**
   - 優先順序 `1000`
   - 符合時動作（Conform action）：**允許**；超過時動作（Exceed action）：**拒絕（Deny）** 狀態碼 **429**
   - 要求速率：每 **60** 秒 **120** 次要求
   - 對下列項目強制執行（Enforce on key）：**IP**
   - 按「新增」，再按「下一步」
4. 「將政策套用到目標」：按「新增目標」→ 類型「後端服務」→ 選 `amb-backend`，按「下一步」略過進階設定，按「建立政策」。

> 套用政策需要 1～5 分鐘生效。

**驗證**：

- Cloud Armor 政策清單 `amb-armor` 的「目標」欄顯示 `amb-backend`；點進去「規則」分頁有兩條（1000 節流、2147483647 允許）。
- **壓測（畫面版）**：瀏覽器開 `https://allmoneyback.howhan.com.tw/auth/login`，按住 **F5**（或 Ctrl+R 反覆）約 1 分鐘，應在中途開始看到 **429** 錯誤頁面；停手等 1 分鐘就恢復。
- **壓測（選用，Cloud Shell）**：貼上下列指令，應看到大部分 200、最後幾個 429：

  ```bash
  for i in $(seq 1 130); do curl -s -o /dev/null -w '%{http_code}\n' https://allmoneyback.howhan.com.tw/auth/login; done | sort | uniq -c
  ```

---

## 14. LINE Developers 設定

（本節本來就是在 LINE 網站的畫面操作，內容不變。）

| Channel | 欄位 | 值 | 何時改 |
|---|---|---|---|
| LINE Login（與 Bot 同 Provider） | Callback URL | `https://allmoneyback.howhan.com.tw/auth/line/callback`；**若要在網域生效前就用 Cloud Run 直連網址測試登入，再多加一行** `https://<10.1 記下的 Cloud Run 網址>/auth/line/callback`（例如 `https://allmoneyback-385892630353.asia-east1.run.app/auth/line/callback`） | 現在 |
| LINE Login | Linked LINE Official Account | 現有 Bot | 現在 |
| LINE Login | 發布狀態 | **Published**（Developing 狀態只有開發者本人能登入） | 正式開放前 |
| Messaging API（現有 Bot） | Webhook URL | `https://allmoneyback.howhan.com.tw/webhooks/line` | **切換當天**（第 17 節步驟 6） |

**Callback URL 登記的位置與規則**（沒登記或不一致，LINE 會顯示「400 Bad Request：Invalid redirect_uri value. Check if it is registered in a LINE developers site」）：

1. 開 <https://developers.line.biz/console/> → 選你的 Provider → 選 **LINE Login 的 Channel**（不是 Messaging API 那個）。
2. 上方分頁選「**LINE Login**」（不是「Basic settings」）→ 找到「**Callback URL**」欄位 → 按「Edit」。
3. 每個網址一行（可多行），貼上要用的網址後按「Update」。
4. **登記的網址必須和程式送出的 `redirect_uri` 逐字相同**：`https` 開頭、主機名稱完全一致（網站是用哪個網址開的，就登記那個網址）、路徑固定是 `/auth/line/callback`、**結尾不加斜線**、不含查詢字串。程式送出的 `redirect_uri` 取自你**瀏覽器實際開啟的網址**，不是 `App__BaseUrl`；所以用 `*.run.app` 直連網址登入就要登記 `*.run.app` 那一行，用 `allmoneyback.howhan.com.tw` 登入就要登記網域那一行。
5. 要確認程式實際送出什麼：登入失敗頁的網址列有 `redirect_uri=`（已 URL 編碼，`%3A%2F%2F` 就是 `://`），把它解碼後整串複製貼到 Callback URL 最準確。
6. 第 12.3 節鎖住直連後，`*.run.app` 那一行就不會再被用到，可以刪掉。

> 練習期間若舊系統還在服務，**不要先改 Bot 的 Webhook URL**，否則舊系統會收不到 LINE 訊息。

**驗證**：開 `https://allmoneyback.howhan.com.tw`，點 LINE 登入能回到網站；第一位登入者會成為主管理員，`/admin/users` 可以進入。

---

## 15. Cloud Scheduler（5 個排程）

> 排程經由網域（ALB）呼叫，所以必須在第 12 節憑證 ACTIVE 之後才會成功。程式會驗證 OIDC token 的 audience（`Jobs__Audience`）與簽發帳號（`Jobs__ServiceAccountEmail`），外人無法直接呼叫。

**☰ → Cloud Scheduler → 建立工作（Create job）**，做 5 次。每次共用下列設定：

| 欄位 | 值 |
|---|---|
| 區域 | `asia-east1` |
| 時區 | `Asia/Taipei`（輸入「Taipei」選「台北標準時間」） |
| 目標類型 | **HTTP** |
| HTTP 方法 | **POST** |
| 驗證標頭（Auth header） | **新增 OIDC 權杖（Add OIDC token）** |
| 服務帳戶 | `amb-scheduler@<專案 ID>.iam.gserviceaccount.com` |
| 目標對象（Audience） | `https://allmoneyback.howhan.com.tw` |

**各工作不同的欄位**：

| 名稱 | 頻率（cron） | 網址（URL） |
|---|---|---|
| `amb-backup` | `0 3 * * *` | `https://allmoneyback.howhan.com.tw/internal/jobs/backup` |
| `amb-purge-trash` | `0 4 * * *` | `https://allmoneyback.howhan.com.tw/internal/jobs/purge-trash` |
| `amb-push-daily` | `0 22 * * *` | `https://allmoneyback.howhan.com.tw/internal/jobs/push-daily` |
| `amb-push-monthly` | `0 9 1 * *` | `https://allmoneyback.howhan.com.tw/internal/jobs/push-monthly` |
| `amb-recurring` | `30 0,5 * * *` | `https://allmoneyback.howhan.com.tw/internal/jobs/recurring` |

> `amb-recurring`（V007 固定收支自動記帳）每天 00:30 主跑、05:30 再叫一次：前一次成功時程式回 `already-ran`，失敗或卡住超過 12 分鐘才會接手重跑。部署 V007 後才新增這個工作；**回退到 V006 前要先暫停它**（V006 版沒有這個網址，會一直回 404 並重試）。沒建這個工作時固定收支不會每日自動記帳，建好後「強制執行」一次會補到今天。

每個工作按「**繼續**」到「**設定選用設定（Configure optional settings）**」區塊，統一設定：

- 嘗試期限（Attempt deadline）：**630s**（輸入 `10m 30s` 或畫面支援的格式）
- 重試次數上限（Max retry attempts）：**5**
- 最短退避時間（Min backoff）：**60s**
- 最長退避時間（Max backoff）：**600s**
- 最大倍增次數（Max doublings）：**4**

最後按「建立」。

**驗證**：

1. Cloud Scheduler 清單有 5 個工作，狀態皆「已啟用（Enabled）」。
2. 逐一對每個工作按該列右側「**⋮ → 強制執行（Force run）**」，等 1 分鐘後重新整理，「**上次執行結果（Last run result）**」欄應顯示「**成功（Success）**」（綠色）。
3. **Cloud Storage → `<BUCKET>` → `backups/`** 資料夾，出現當日 `allmoneyback_YYYYMMDD.sql.gz`。

> 「上次執行結果」若為失敗，點該工作的「記錄」看狀態碼（401／403 見附錄 A）。`push-daily`／`push-monthly`／`recurring` 若當天已執行過，程式會因 `job_run` 去重而略過（回 `already-ran`），屬正常。

---

## 16. Logging / Monitoring（預設值 + 1 個 uptime check）

### 16.1 建立 uptime check 與告警（同一個精靈）

1. **☰ → Monitoring（觀測 Observability）→ Uptime checks → 建立 Uptime Check（Create uptime check）**。
2. 目標：

| 欄位 | 填什麼 |
|---|---|
| 通訊協定 | **HTTPS** |
| 資源類型 | **網址（URL）** |
| 主機名稱 | `allmoneyback.howhan.com.tw` |
| 路徑 | `/health` |
| 檢查頻率 | **15 分鐘** |
| 區域 | 勾選 **3 個**：亞太地區（Asia Pacific）、美國俄勒岡（USA-Oregon）、歐洲（Europe） |
| 標題 | `amb-health` |

3. 按「**下一步**」→「回應驗證」維持預設（回應碼 2xx）→ 按「下一步」。
4. 「**快訊與通知（Alert & notification）**」：開啟「**建立快訊（Create an alert）**」；通知管道按「**管理通知管道（Manage notification channels）**」→「新增」→ **Email** → 填你的信箱與顯示名稱 → 儲存 → 回到精靈重新整理並勾選這個 Email。
5. 按「下一步」→「**建立**」。

> 間隔設 15 分鐘、3 個檢查地區，避免一直把縮到 0 的 Cloud Run 叫醒而增加費用。

> 💡 **已照舊版建好 `amb-healthz`（檢查 `/auth/login`）的人**：等含 `/health` 的新版程式部署後（10.2 節），到 **Uptime checks → `amb-healthz` →「編輯」**，把路徑改成 `/health`、標題改成 `amb-health` 後儲存即可，不必刪掉重建。改用 `/health` 的好處是資料庫連不上時會回 503 觸發告警，`/auth/login` 則不會。

### 16.2 看 log

- **☰ → Cloud Run → `allmoneyback` →「記錄（Logs）」**分頁。
- 進階查詢：**☰ → Logging → 記錄檔探索工具（Logs Explorer）**。

**驗證**：uptime check 頁面顯示各地區皆綠燈（建立後約 15 分鐘）；通知管道清單有你的 Email。

> Logging 免費額度每月 50 GiB，個人使用遠低於此，保持預設即可。程式不會寫入 token、API Key、Cookie（SA 第 8 節）。

---

## 17. 舊資料搬遷與正式切換

正式切換請照 [SA 9.4 Runbook](../sa/AllMoneyBack-改版SA規格書.md) 的順序。這裡補上練習版的畫面操作。

> **練習時**：用 `ledger.db` 的**複本**，只跑到 dry-run 即可；舊系統與 Bot Webhook 不要動。

### 17.1 上傳 ledger.db（含個人財務資料，用完要刪）

1. 從舊主機複製 `prisma/ledger.db`（正式切換時先 `pm2 stop allmoneyback`，並在 Windows 用 `certutil -hashfile ledger.db SHA256` 記下雜湊值）。
2. **Cloud Storage → 值區 → `<BUCKET>` → 物件（Objects）分頁 → 建立資料夾（Create folder）**，名稱 `migration`。
3. 進入 `migration/` 資料夾 →「**上傳檔案（Upload files）**」→ 選 `ledger.db`。
4. **核對雜湊值**（Console 只顯示 MD5/CRC32C，不顯示 SHA256，所以這一步用 Cloud Shell，貼一行即可；開法見 2.3）：

   ```bash
   gcloud storage cat gs://<BUCKET>/migration/ledger.db | sha256sum
   ```

   印出的值要與 Windows 算的雜湊一致。

**驗證**：`migration/` 底下看得到 `ledger.db`，大小與原檔一致，且 SHA256 一致。

### 17.2 建立搬遷 Job 並 dry-run

前置條件：**主管理員已在新網站用 LINE 登入過**（第 14 節驗證），且新資料庫還沒有帳目。

1. 搜尋列輸入「Cloud Run」→ 左側選「**工作**」→ 上方按「**部署容器（Deploy container）**」→ 選「**工作（Job）**」（這一步才是建 Job；第 10 節請建「服務」）。
2. 「容器映像檔 URL」按「選取」→ Artifact Registry → `amb` → `migrator` → 第 9.2 節的標籤。
3. 填寫：

| 欄位 | 填什麼 |
|---|---|
| 工作名稱 | `amb-migrator` |
| 區域 | `asia-east1` |
| 容器引數（Container arguments） | 三個引數：`--sqlite`、`gs://<BUCKET>/migration/ledger.db`、`--dry-run`（各為獨立一項；若欄位說明寫「以逗號分隔」就用逗號隔開，引數內不含空格） |
| 工作逾時 | 10 分鐘 |
| 重試次數上限 | **0** |

4. 展開「**容器、變數與密鑰、連線、安全性**」：
   - 「容器」分頁：記憶體 **512 MiB**
   - 「變數與密鑰」分頁：環境變數 `Db__Host`（5.3 的私人 IP）、`Db__Name=allmoneyback`、`Db__User=amb_app`；**參照密鑰**：`Db__Password` ← `db-password`（公開為環境變數、`latest`）
   - 「連線」分頁：勾選「連線至 VPC」→ 「直接將流量傳送到 VPC」→ 網路 `amb-vpc`、子網路 `amb-subnet`、「只將要求傳送到私人 IP 範圍」
   - 「安全性」分頁：服務帳戶 `amb-run@<專案 ID>.iam.gserviceaccount.com`
5. 按「建立」（若有「建立後立即執行」選項，**先不要勾**，確認設定後再手動執行）。
6. 在工作頁按「**執行（Execute）**」。

**驗證**：

- 「**執行（Executions）**」分頁最新一筆狀態為綠色「成功」（結束碼 0）。
- 點該筆執行 →「**記錄（Logs）**」，報告中筆數、金額全部相等（目前資料：23 筆、收入 48,700 元）。

結束碼（在執行詳情的失敗訊息中）：`1` 前置檢查失敗（多半是主管理員還沒登入）、`2` 比對不一致（已 ROLLBACK）、`3` 例外。

### 17.3 正式執行（切換當天，dry-run 通過後）

1. **Cloud Run → 工作 → `amb-migrator` →「編輯（Edit）」**。
2. 把「容器引數」的第三項 `--dry-run` **刪掉**，只留 `--sqlite` 與 `gs://<BUCKET>/migration/ledger.db`，按「更新」。
3. 按「**執行**」，並檢查「執行」分頁狀態為成功。

> **只能執行一次**（新資料庫有帳目後程式會拒絕重跑）。

切換其餘步驟（舊網址 301 轉址、改 Bot Webhook URL、煙霧測試、通知使用者）照 SA 9.4 步驟 5～11；回復計畫見 SA 第 10 節（舊系統保留 14 天不刪不改）。

### 17.4 搬遷後清理

**Cloud Storage → `<BUCKET>` → `migration/` → 勾選 `ledger.db` →「刪除（Delete）」**。版本控管會保留 30 天的舊版本後自動刪除；想立即清掉就在「**物件（Objects）**」分頁勾選「**顯示已刪除的資料（Show deleted data）**」→ 勾選舊版本 → 刪除。

---

## 18. （可選，最後再做）Cloud NAT + 1 個固定對外 IP

**什麼時候需要**：只有當某個外部服務要求「把你的來源 IP 加入白名單」時才需要。LINE 與 Claude API 都**不需要**。不做可以省約 US$5／月。

### 18.1 建立 Cloud NAT

1. **☰ → 網路服務 → Cloud NAT → 開始使用（Get started）／建立 Cloud NAT 閘道**。
2. 填：

| 欄位 | 填什麼 |
|---|---|
| 閘道名稱 | `amb-nat` |
| NAT 類型 | 公開（Public） |
| 網路 | `amb-vpc` |
| 區域 | `asia-east1` |
| Cloud Router | 下拉選「建立新的路由器」→ 名稱 `amb-router` →「建立」 |

3. 展開「**Cloud NAT 對應（Cloud NAT mapping）**」：來源「**自訂（Custom）**」→ 子網路選 `amb-subnet` 的主要 IPv4 範圍。
4. 「**NAT IP 位址（NAT IP addresses）**」選「**手動（Manual）**」→ 下拉「建立 IP 位址」→ 名稱 `amb-nat-ip` →「保留」→ 選取它。
5. 按「建立」，記下 `amb-nat-ip` 的位址（**VPC 網路 → IP 位址** 可查），這就是固定對外 IP。

### 18.2 讓 Cloud Run 所有對外流量都走 VPC → NAT

**Cloud Run → `allmoneyback` →「網路」分頁**（或「編輯並部署新修訂版本」→「網路」）：流量路由改選「**將所有流量傳送到 VPC（Route all traffic to the VPC）**」，按「儲存／部署」。

### 驗證（用臨時 Job 查自己的對外 IP）

1. **Cloud Run → 工作 → 部署容器**：容器映像檔 URL `docker.io/curlimages/curl`（若畫面不接受 Docker Hub 映像，請在 Artifact Registry 建立 Docker Hub 遠端存放區後改用它），工作名稱 `ipcheck`，區域 `asia-east1`，容器引數 `-s`、`https://ifconfig.me`；「連線」分頁：直接將流量傳送到 VPC、`amb-vpc`／`amb-subnet`、「將所有流量傳送到 VPC」。建立後按「執行」。
2. 該次執行的「記錄」中印出的 IP **應等於 `amb-nat-ip`**。
3. 驗證完刪除 `ipcheck`：工作頁 →「刪除」。

**取消 NAT**：先到 `allmoneyback` 網路設定把流量路由改回「只將要求傳送到私人 IP 範圍的 VPC」並儲存；再到 **Cloud NAT** 刪除 `amb-nat`、**Cloud Router** 刪除 `amb-router`、**VPC 網路 → IP 位址** 釋放 `amb-nat-ip`。

---

## 19. 省錢：暫停、恢復、整個刪除

### 19.1 幾天不練習（保留設定，省大部分費用）

| 動作 | 畫面操作 | 每月約省 |
|---|---|---|
| 停止資料庫（磁碟與備份仍計費） | **SQL → `amb-pg` → 上方「停止（Stop）」** | 約 US$8 |
| 刪除 4 條轉送規則（IP 保留，DNS 不用改） | **網路服務 → 負載平衡 → `amb-lb` → 「負載平衡元件」→「轉送規則」**，勾選 4 條（`amb-https-ipv4`、`amb-https-ipv6` 與兩條 redirect）→「刪除」 | 約 US$18 |
| 暫停排程 | **Cloud Scheduler**，每個工作右側「⋮ → 暫停（Pause）」，共 5 個 | 少量 |

> 未使用中的保留 IP 會按時計費（每個每小時約 0.01 美元），但比轉送規則便宜，而且保留 IP 才不用改 DNS 和重發憑證。Cloud Armor 政策仍會收月費。

### 19.2 恢復

1. **SQL → `amb-pg` →「啟動（Start）」**。
2. **網路服務 → 負載平衡 → `amb-lb` →「編輯（Edit）」→「前端設定」**，依 11.2 節重新新增前端：HTTPS 443 的 IPv4（選已保留的 `amb-ipv4`）、IPv6（選 `amb-ipv6`），憑證選 `amb-cert`，並勾選「啟用 HTTP 至 HTTPS 重新導向」，按「更新」。
3. **Cloud Scheduler**：5 個工作各按「⋮ → 繼續（Resume）」。

**驗證**：瀏覽器開 `https://allmoneyback.howhan.com.tw/auth/login` 顯示登入頁；轉送規則清單又有 4 條。

### 19.3 練習結束，全部刪除

最乾淨的方式是**刪除整個專案**（30 天內可在「IAM 與管理 → 管理資源」復原，之後永久刪除，所有資料與備份一併消失）：

1. **SQL → `amb-pg` →「編輯（Edit）」→「資料保護」**，**取消勾選「刪除保護」**，按「儲存」（要等幾分鐘）。
2. **☰ → IAM 與管理 → 設定（Settings）→「關閉（Shut down）」**，輸入專案 ID 確認。

> 刪除前若要保留資料，先手動「強制執行」一次 `amb-backup` 排程，把 `<BUCKET>/backups/` 下載回本機（在 bucket 中勾選物件按「下載」）。刪除後記得到 DNS 管理處移除 A／AAAA 紀錄，並把 LINE Login 的 Callback URL 改回或刪除。

---

## 20. 上線檢查表

**基礎建設**

- [ ] 帳單預算警示 `amb-monthly` 已建立（第 1.3 節）
- [ ] Cloud SQL：**不是**免費試用執行個體（或已升級並縮到 `db-f1-micro`）、Enterprise、單一可用區、**無公開 IP**、自動備份 7 份、PITR 7 天、刪除保護開啟（若選 5.1.2 不升級：改確認每日匯出檔已出現在 bucket）
- [ ] Cloud Run：1 vCPU／512 MiB、最少 0／最多 2、Direct VPC egress、輸入控制為「內部與 Cloud Load Balancing」
- [ ] 直連 Cloud Run 網址（`…run.app/auth/login`）顯示 Google 404；`https://allmoneyback.howhan.com.tw/auth/login` 顯示登入頁
- [ ] 代管憑證 `amb-cert` 為 ACTIVE；`http://` 會 301 轉到 `https://`
- [ ] DNS A、AAAA 都指向 ALB（Google Admin Toolbox dig 驗證）
- [ ] Cloud Armor `amb-armor` 已掛在 `amb-backend`，壓測出現 429
- [ ] 備份 bucket：版本控管開啟、KMS 加密、禁止公開存取、30 天舊版本清除規則
- [ ] Secret Manager 6 個機密都在；repo、聊天紀錄、截圖中沒有任何密碼或金鑰
- [ ] `https://allmoneyback.howhan.com.tw/health` 顯示 `{"status":"ok"}`
- [ ] uptime check `amb-health` 綠燈，告警 Email 已設定

**應用程式**

- [ ] LINE Login Callback URL 已設定，channel 已 Published，與 Bot 同一個 Provider
- [ ] 主管理員第一個登入成功，`/admin/users` 可進入
- [ ] 主管理員對 Bot 傳「查這個月」，Bot 認得同一人（SA 9.4 步驟 8；需 Webhook 已切換）
- [ ] 5 個排程「強制執行」皆成功；`<BUCKET>/backups/` 出現當日備份檔

**正式切換（SA 9.4）**

- [ ] Migrator dry-run 結束碼 0、筆數與金額相等（23 筆／48,700 元）
- [ ] 正式搬遷結束碼 0；`migration/ledger.db` 已刪除
- [ ] Bot Webhook URL 已改為 `https://allmoneyback.howhan.com.tw/webhooks/line`，LINE 後台「Verify」成功
- [ ] 舊網址 `allmoneyback.newsafety.hk` 301 轉到新網址
- [ ] 煙霧測試：列表筆數、報表金額、網站對話新增一筆、LINE 新增一筆、垃圾桶，與舊系統一致
- [ ] 舊系統保留原狀 14 天（回復計畫，SA 第 10 節）

---

## 附錄 A：常見問題排除

| 症狀 | 可能原因 | 處理（畫面操作） |
|---|---|---|
| 開 `…run.app/healthz` 出現 Google 標誌的 404（The requested URL /healthz was not found on this server） | Cloud Run 前端保留 `/healthz` 路徑，請求沒進容器，並非容器壞掉 | 改開 `/health`；判斷方式見 10.1 的對照表 |
| `/auth/login` 回 503 或部署時容器啟動失敗 | Cloud Run 沒有 VPC 設定或 `Db__Host` 錯誤 | **Cloud Run → `allmoneyback` →「網路」分頁**確認網路 `amb-vpc`／子網路 `amb-subnet`；**變數與密鑰**確認 `Db__Host` 為 5.3 節記下的 `10.x.x.x`；到「記錄」分頁看錯誤訊息 |
| log 出現 `password authentication failed` | `db-password` 與資料庫帳號密碼不一致 | **SQL → `amb-pg` → 使用者 → `amb_app` →「⋮ → 變更密碼」**產生新密碼並複製；**Secret Manager → `db-password` → 新增版本**貼上；再到 Cloud Run「編輯並部署新修訂版本」重新部署 |
| log 出現 `Permission denied on secret` | `amb-run` 缺「Secret Manager 密鑰存取者」 | 重做 7.3 節第一個授權；並確認 Cloud Run 的服務帳戶是 `amb-run` |
| 7.3 授權時進到「建立新的授權」，授權名稱欄報錯 | 誤入 Privileged Access Manager（暫時性授權功能） | 關閉該面板，改到 **☰ → IAM 與管理 → IAM → 授予存取權**，照 7.3 設定 |
| Cloud Run 建立頁有「工作數量」「延後執行作業」，建完沒有網址 | 誤建成「工作（Job）」 | 刪除該工作，改用 **Cloud Run → 服務 → 部署容器 → 服務** 重建（10.1） |
| 憑證一直 `PROVISIONING` 或 `FAILED_NOT_VISIBLE` | DNS 還沒生效，或 A／AAAA 有一個指錯 | 用 Google Admin Toolbox dig 確認兩筆都指向 ALB；舊的 CNAME 要刪除；等 DNS TTL 過期 |
| 網域回 404 或 `no healthy upstream` | NEG 指到的服務名稱不對 | **網路服務 → 負載平衡 → 負載平衡元件 →「網路端點群組」→ `amb-neg`**，確認 Cloud Run 服務是 `allmoneyback` |
| LINE 顯示「400 Bad Request：Invalid redirect_uri value. Check if it is registered in a LINE developers site」 | 登入時瀏覽器所用網址（例如 `*.run.app` 直連網址）沒有登記在 LINE Login Channel 的 Callback URL | 照第 14 節「Callback URL 登記的位置與規則」，把失敗頁網址列 `redirect_uri=` 解碼後的完整網址加進去 |
| LINE 登入後 `redirect_uri` 不符 | Callback URL 與 `App__BaseUrl` 不同 | 兩邊都設 `https://allmoneyback.howhan.com.tw/auth/line/callback`（Cloud Run 變數 `App__BaseUrl` 要是 `https://allmoneyback.howhan.com.tw`） |
| 排程回 401／403 | `Jobs__Audience` 或 `Jobs__ServiceAccountEmail` 與排程設定不同 | 確認排程「目標對象」等於 `https://allmoneyback.howhan.com.tw`、服務帳戶是 `amb-scheduler`，並與 Cloud Run 對應變數逐字一致 |
| 備份工作失敗、主管理員收到 LINE 通知 | Cloud SQL 服務帳戶無法寫 bucket，或 `amb-run` 缺匯出權限 | 重做 6.2 節最後一個授權與 7.2、7.3 節自訂角色 |
| Migrator 結束碼 1 | 主管理員還沒登入，或資料庫已有帳目 | 先登入；若是重跑，需由 dev 判斷 |
| 建立執行個體時「資料保護」的自動備份、PITR 是灰色或「不適用」 | 建成了免費試用執行個體，該方案不支援備份 | 見 5.1：升級（5.1.1），或刪除後改建一般付費執行個體（建議） |
| 升級後 Cloud SQL 費用異常偏高 | 升級後仍是試用方案的 8 vCPU／64 GB | **SQL → `amb-pg` →「編輯」→「機器設定」** 縮到 Sandbox／`db-f1-micro`（5.1.1 第 4 步） |
| `too many clients already` | `db-f1-micro` 連線數上限 | **SQL → `amb-pg` →「編輯」→「機器設定」**改選 `db-g1-small`（共用核心、1.7 GB），儲存（會重啟數分鐘） |

## 附錄 B：與 SA 第 14 節的差異

| 項目 | SA 第 14 節 | 本練習版 | 原因 |
|---|---|---|---|
| Cloud SQL 等級 | `db-g1-small` | `db-f1-micro`（Sandbox，一般付費執行個體） | 照附圖練習版，較省錢；免費試用執行個體不支援備份與 PITR，故不採用（見 5.1） |
| 資料庫連線 | 公開 IP + Cloud SQL 連接器（Unix socket） | **只用私有 IP**，Direct VPC egress + `Db__Host` | 照附圖；資料庫不暴露在網際網路 |
| 網域 | Cloud Run 網域對應 + CNAME | 外部 ALB + 代管憑證 + A／AAAA | 照附圖；可掛 Cloud Armor、CDN、IPv6 |
| Cloud Run 規格 | 未指定 CPU／記憶體 | 1 vCPU／512 MiB，ingress 只允許 ALB | 照附圖 |
| 備份 bucket | 一般 bucket | 加版本控管、KMS 加密、禁止公開 | 照附圖 |
| 排程權限 | 加 `run.invoker` | 不加（服務允許未驗證存取，由程式驗證 OIDC） | 允許未驗證存取時 `run.invoker` 沒有作用 |
| 預算警示 | 每月 NT$500 | 每月 NT$1,500 | ALB + Cloud Armor 固定約 US$25／月，NT$500 會一開始就超過 |
| CI/CD | GitHub Actions + Workload Identity | 先手動部署，熟悉後再做 | 練習版先降低複雜度 |
| 操作方式 | 指令（gcloud） | **Console 畫面操作**，僅映像建置與雜湊核對用 Cloud Shell | v2.0 依 CfSun 要求改為圖形介面 |
