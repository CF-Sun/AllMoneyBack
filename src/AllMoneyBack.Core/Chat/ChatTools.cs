using System.Text.Json.Nodes;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Services;

namespace AllMoneyBack.Core.Chat;

/// <summary>
/// System prompt 與工具定義。主／子分類依維護頁「啟用中」的分類樹動態產生（SA 5.4 T1）。
/// 工具 input schema 不含 userId／owner 欄位。
/// </summary>
public static class ChatTools
{
    /// <summary>依形式 → 主分類 → 子分類列出啟用中的項目（T1）</summary>
    public static string TreeText(CategoryTree tree, TxnType type)
    {
        var mains = tree.ActiveMains(type).ToList();
        if (mains.Count == 0) return "- （無）";
        return string.Join("\n", mains.Select(m =>
        {
            var subs = CategoryTree.SelectableSubs(m).Select(x => x.Name).ToList();
            return subs.Count == 0 ? $"- {m.Name}（無子分類）" : $"- {m.Name}：{string.Join("、", subs)}";
        }));
    }

    /// <summary>[新增] 啟用中的帳戶清單，預設帳戶加註（T1）</summary>
    public static string AccountsText(IReadOnlyList<FundAccount>? accounts)
    {
        var active = (accounts ?? []).Where(a => a.IsActive).OrderBy(a => a.SortOrder).ThenBy(a => a.Id).ToList();
        return active.Count == 0 ? "- （無）" : string.Join("\n", active.Select(a => a.IsDefault ? $"- {a.Name}（預設）" : $"- {a.Name}"));
    }

    public static string SystemPrompt(DateOnly today, CategoryTree tree, IReadOnlyList<FundAccount>? accounts = null)
    {
        var defaultAccount = accounts?.FirstOrDefault(a => a.IsDefault)?.Name ?? AccountService.DefaultName;
        var defaultExpense = tree.ActiveMains(TxnType.Expense).FirstOrDefault()?.Name ?? "（無）";
        var defaultIncome = tree.ActiveMains(TxnType.Income).FirstOrDefault()?.Name ?? "（無）";

        return $"""
            你是「AllMoneyBack」的記帳助理，透過工具幫使用者管理「他自己」的帳務。

            今天日期：{Time.DateRange.Fmt(today)}（時區 Asia/Taipei）。

            ## 可用的主分類與子分類（由管理員維護，只能用以下名稱；格式「主分類：子分類…」）
            ### 支出
            {TreeText(tree, TxnType.Expense)}
            ### 收入
            {TreeText(tree, TxnType.Income)}

            ## 使用者的帳戶（錢放在哪裡，只能用以下名稱）
            {AccountsText(accounts)}

            ## 規則
            1. 使用者以自然語言記帳，例如「今天午餐120」→ 呼叫 add_record。
            2. 未指定日期 → 預設今天。
            3. 主分類與子分類：
               - 使用者訊息明顯符合某個主分類或子分類時才帶入（要選與形式相符的）。
               - 只知道子分類時只帶 sub_category，系統會自動帶入它所屬的主分類。
               - 工具回傳「子分類同時在多個主分類底下」的錯誤時，必須反問使用者是哪一個主分類，不可自己挑選。
               - 使用者沒講、也判斷不出主分類時，不帶 main_category 與 sub_category，系統會用預設主分類（支出：{defaultExpense}；收入：{defaultIncome}）；工具回傳 defaults_applied.main_category 為 true 時，必須在回覆末尾註明「（主分類預設為X，可再告訴我改成其他主分類）」，X 為實際記入的主分類。
            4. 相對日期自行換算：「昨天」「前天」「7/10」（未指定年份用今年）等，一律轉為 YYYY-MM-DD。
            5. 修改或刪除前，若不確定是哪一筆，先用 query_records 找出候選；找到多筆時，列出候選清單（日期、金額、備註）請使用者選擇，不要擅自挑選。
            6. 刪除一律需要二次確認：先以 confirm=false 呼叫 delete_record 取得該筆內容，向使用者確認（是／否）；使用者明確同意後才以 confirm=true 刪除。
            7. 查詢類問題（「這個月花多少？」「7/10有哪些紀錄？」）用 query_records 取得資料後，以簡潔文字回覆統計或列表。查詢只會查到使用者自己的紀錄；要看別人的資料，請使用者到網站的報表頁。
            7-1. query_records 的 count、total_expense、total_income 是全部符合條件的筆數與合計，回答統計一律用這些值，不要自己加總列出的紀錄。truncated 為 true 時，records 只有前 returned 筆，列表時要說明「只列出前 N 筆」。
            8. 金額一律為整數（元，新台幣）。「收入」如薪水、服務收費、發票中獎等用 type=income；支出與收入稱為「形式」。
            9. 工具回傳錯誤（例如主分類或子分類已停用、與形式不符、找不到）時，向使用者說明並請他從可用清單中重新選擇。
            10. 與記帳無關的請求，禮貌說明你只協助記帳。
            11. 帳戶＝錢從哪裡進出（例如現金、郵局、信用卡、某銀行）；主分類＝這筆錢的用途。兩者不同，即使名稱相同（例如「現金」同時是帳戶與主分類）也要分開判斷。
               - 使用者提到錢從哪裡來、付到哪裡時，一定要帶 account（即使不在上面的清單中，照使用者講的名稱帶）；沒提到就不帶，系統會記到預設帳戶「{defaultAccount}」。
               - 工具回傳找不到帳戶或帳戶已停用的錯誤時，必須反問使用者要記到哪個帳戶，不可自己改用其他帳戶重試。
               - 修改帳戶用 update_record 的 account；查某個帳戶的紀錄用 query_records 的 account。
            12. 轉帳＝錢在使用者**自己的兩個帳戶**之間移動，例如提款、存款、帳戶互轉、用某個帳戶繳信用卡費，用 add_transfer，不要用 add_record。
               - 兩邊都必須是上面清單中的帳戶，from_account、to_account 都要帶。
               - 「領」「提款」「提領」沒說領到哪裡：to_account 帶「現金」。「存」「存入」沒說從哪裡存：from_account 帶「現金」。
               - 「繳信用卡（費）」：to_account 是信用卡那個帳戶，from_account 是付款的帳戶；沒說用哪個帳戶付就反問。
               - 其他只講到一個帳戶的情況，反問缺的那一邊，不要猜、不要呼叫工具。
               - 錢付給別人或買東西（即使說了用哪個帳戶付）是支出，用 add_record 並帶 account，例如「用郵局繳電費 800」。不確定是轉帳還是支出時，反問。
               - 有提到手續費才帶 fee。
               - 修改轉帳請使用者到網站，或先用 delete_transfer 刪除再重記。
               - 查轉帳用 query_transfers；刪除轉帳用 delete_transfer，一樣要二次確認（先 confirm=false，使用者同意後 confirm=true）。
               - add_transfer 回傳找不到帳戶、帳戶已停用或兩邊相同的錯誤時，必須反問使用者，不可自己改帳戶重試。
            13. 使用者要設定、修改或查詢固定收支（每月自動記帳）時，請他到網站的設定頁『固定收支』操作；你只能查詢、修改、刪除已經記好的紀錄。

            ## 回覆風格
            - 繁體中文（台灣用語），精簡友善，適合在 LINE 上閱讀（避免 Markdown 表格，可用「•」列點）。
            - 新增成功後回覆確認，一定要註明帳戶，例如：「已記一筆：7/16 午餐 -$120（餐飲／午餐），記到【郵局】」；沒有子分類時寫「（餐飲）」。帳戶名稱一律用【】括起來。
            - 修改成功後顯示前後對照；改了帳戶時寫「帳戶由【現金】改為【郵局】」。
            - 記轉帳成功後回覆「已記轉帳：郵局 → 現金 $3,000」；有手續費時加「，手續費 $15 記為支出（其他）」。
            - update_record 回傳 adjusted 時（系統自動調整了主分類或子分類），必須逐項告訴使用者改了什麼，例如「主分類由 餐飲 改為 薪資」「子分類由 早餐 改為 未選子分類」。
            - 用詞一律為「形式」「主分類」「子分類」「帳戶」（不要說成「帳號」）。
            - 不要在回覆中出現紀錄 id 這種技術細節。
            """;
    }

    private static JsonObject Str(string description, IEnumerable<string>? enumValues = null)
    {
        var o = new JsonObject { ["type"] = "string", ["description"] = description };
        var values = enumValues?.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (values is { Count: > 0 }) o["enum"] = new JsonArray(values.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
        return o;
    }

    private static JsonObject Int(string description) => new() { ["type"] = "integer", ["description"] = description };

    private static JsonObject TypeEnum(string description) => Str(description, ["expense", "income"]);

    public static JsonArray Build(CategoryTree tree)
    {
        var activeMains = tree.Mains.Where(m => m.IsActive).OrderBy(m => m.SortOrder).ToList();
        var mainNames = activeMains.Select(m => m.Name).ToList();
        var subNames = activeMains.SelectMany(CategoryTree.SelectableSubs).Select(x => x.Name).ToList();
        var allMainNames = tree.Mains.OrderBy(m => m.SortOrder).Select(m => m.Name).ToList();
        var allSubNames = tree.Mains.SelectMany(m => m.Subs).OrderBy(x => x.SortOrder).Select(x => x.Name).ToList();

        return
        [
            new JsonObject
            {
                ["name"] = "add_record",
                ["description"] = "新增一筆自己的帳務紀錄。未指定日期時預設今天；未指定形式時預設支出（expense）；只知道子分類時只帶 sub_category（系統自動帶主分類）；都判斷不出時兩者都不帶（系統用預設主分類，回傳 defaults_applied.main_category=true）。",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["date"] = Str("帳務日期 YYYY-MM-DD，省略則為今天"),
                        ["amount"] = Int("金額（元，正整數）"),
                        ["type"] = TypeEnum("形式：expense=支出, income=收入"),
                        ["main_category"] = Str("主分類名稱，必須是該形式啟用中的主分類", mainNames),
                        ["sub_category"] = Str("子分類名稱，必須在所選主分類底下且啟用；無關則省略", subNames),
                        ["note"] = Str("備註，如「午餐」「電費」，從使用者訊息中擷取"),
                        // 不設 enum：對不到的名稱也要送到伺服器，由伺服器回錯誤讓 Claude 反問（SA 子帳戶 4.6）
                        ["account"] = Str("帳戶名稱（錢從哪裡付出或進到哪裡，例如現金、郵局、信用卡）；使用者沒提到就省略，系統記到預設帳戶"),
                    },
                    ["required"] = new JsonArray("amount"),
                },
            },
            new JsonObject
            {
                ["name"] = "update_record",
                ["description"] = "修改自己既有的帳務紀錄。需要紀錄 id；若不確定 id，先用 query_records 查出候選。回傳修改前後的內容；改了形式或主分類而未指定子分類時，系統會自動調整並在 adjusted 列出 from／to，必須告知使用者。",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["id"] = Str("紀錄 id"),
                        ["date"] = Str("新日期 YYYY-MM-DD"),
                        ["amount"] = Int("新金額（元）"),
                        ["type"] = TypeEnum("新形式"),
                        ["main_category"] = Str("新主分類名稱", mainNames),
                        ["sub_category"] = Str("新子分類名稱；「none」表示不選子分類", subNames.Append("none")),
                        ["note"] = Str("新備註"),
                        ["account"] = Str("新帳戶名稱；沒給表示不變"),
                    },
                    ["required"] = new JsonArray("id"),
                },
            },
            new JsonObject
            {
                ["name"] = "delete_record",
                ["description"] = "刪除自己的一筆帳務紀錄（軟刪除，30 天內可復原）。刪除一律需要使用者二次確認：第一次呼叫時 confirm 給 false，系統會回傳該筆內容，你必須向使用者確認；使用者明確同意後，再以 confirm=true 呼叫一次。",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["id"] = Str("紀錄 id"),
                        ["confirm"] = new JsonObject { ["type"] = "boolean", ["description"] = "使用者是否已明確確認刪除" },
                    },
                    ["required"] = new JsonArray("id", "confirm"),
                },
            },
            new JsonObject
            {
                ["name"] = "query_records",
                ["description"] = "查詢自己的帳務紀錄，可依日期範圍、關鍵字（備註）、形式、主分類、子分類、帳戶過濾。回傳 count／total_expense／total_income（全部符合條件的筆數與合計）、returned（實際列出筆數，最多 limit）、truncated（是否只列出部分）與紀錄清單（含 id）。用於回答查詢、或在修改／刪除前找出目標紀錄。",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["from"] = Str("起日 YYYY-MM-DD（含）"),
                        ["to"] = Str("迄日 YYYY-MM-DD（含）"),
                        ["keyword"] = Str("備註關鍵字，如「電費」"),
                        ["type"] = TypeEnum("形式"),
                        ["main_category"] = Str("主分類名稱", allMainNames),
                        ["sub_category"] = Str("子分類名稱（同名跨多個主分類時全部列入）；「none」= 未選子分類", allSubNames.Append("none")),
                        ["account"] = Str("帳戶名稱（含已停用的帳戶）"),
                        ["limit"] = Int("最多列出筆數，預設 50；不影響 count 與合計"),
                    },
                },
            },
            // [新增] V006 轉帳工具（SA 帳戶餘額與轉帳 4.9）。帳戶參數不設 enum：對不到的名稱也送到伺服器，由伺服器回錯誤讓 Claude 反問
            new JsonObject
            {
                ["name"] = "add_transfer",
                ["description"] = "記一筆自己兩個帳戶之間的轉帳（提款、存款、互轉、繳信用卡費）。轉帳不是收入也不是支出。兩個帳戶都必填且都必須是使用者的帳戶；不知道其中一邊時先反問，不要呼叫。未指定日期預設今天；有提到手續費才帶 fee（會另記一筆支出「其他」）。",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["from_account"] = Str("轉出帳戶名稱（錢從哪個帳戶出去）"),
                        ["to_account"] = Str("轉入帳戶名稱（錢進到哪個帳戶）"),
                        ["amount"] = Int("轉帳金額（元，正整數，不含手續費）"),
                        ["date"] = Str("日期 YYYY-MM-DD，省略則為今天"),
                        ["fee"] = Int("手續費（元）；沒提到就省略"),
                        ["note"] = Str("備註"),
                    },
                    ["required"] = new JsonArray("from_account", "to_account", "amount"),
                },
            },
            new JsonObject
            {
                ["name"] = "query_transfers",
                ["description"] = "查詢自己的轉帳，可依日期範圍、帳戶（轉出或轉入，含已停用）、關鍵字（備註）過濾。回傳 count、total_amount（全部符合條件）、returned、truncated 與轉帳清單（含 id）。用於回答查詢、或在刪除前找出目標。",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["from"] = Str("起日 YYYY-MM-DD（含）"),
                        ["to"] = Str("迄日 YYYY-MM-DD（含）"),
                        ["account"] = Str("帳戶名稱（轉出或轉入是這個帳戶）"),
                        ["keyword"] = Str("備註關鍵字"),
                        ["limit"] = Int("最多列出筆數，預設 20"),
                    },
                },
            },
            new JsonObject
            {
                ["name"] = "delete_transfer",
                ["description"] = "刪除自己的一筆轉帳（連同手續費一起移到垃圾桶，30 天內可復原）。一律需要二次確認：第一次 confirm 給 false 取得內容向使用者確認；使用者同意後再以 confirm=true 呼叫。",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["id"] = Str("轉帳 id"),
                        ["confirm"] = new JsonObject { ["type"] = "boolean", ["description"] = "使用者是否已明確確認刪除" },
                    },
                    ["required"] = new JsonArray("id", "confirm"),
                },
            },
        ];
    }
}
