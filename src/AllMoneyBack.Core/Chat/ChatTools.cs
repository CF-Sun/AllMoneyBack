using System.Text.Json.Nodes;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Services;

namespace AllMoneyBack.Core.Chat;

/// <summary>
/// System prompt 與工具定義。方式與分類依維護頁「啟用中」的清單動態產生（SA 2.4），不再寫死。
/// 工具 input schema 不含 userId／owner 欄位。
/// </summary>
public static class ChatTools
{
    public static string SystemPrompt(DateOnly today, LookupSnapshot lookups)
    {
        string Names(IEnumerable<LookupDto> items)
        {
            var list = items.Select(x => x.Name).ToList();
            return list.Count == 0 ? "（無）" : string.Join("、", list);
        }

        var defaultExpense = lookups.ActiveMethods(TxnType.Expense).FirstOrDefault()?.Name ?? "（無）";
        var defaultIncome = lookups.ActiveMethods(TxnType.Income).FirstOrDefault()?.Name ?? "（無）";

        return $"""
            你是「AllMoneyBack」的記帳助理，透過工具幫使用者管理「他自己」的帳務。

            今天日期：{Time.DateRange.Fmt(today)}（時區 Asia/Taipei）。

            ## 可用的方式與分類（由管理者維護，只能用以下名稱）
            - 支出的方式：{Names(lookups.ActiveMethods(TxnType.Expense))}
            - 收入的方式：{Names(lookups.ActiveMethods(TxnType.Income))}
            - 支出的分類：{Names(lookups.ActiveCategories(TxnType.Expense))}
            - 收入的分類：{Names(lookups.ActiveCategories(TxnType.Income))}

            ## 規則
            1. 使用者以自然語言記帳，例如「今天午餐現金120」→ 呼叫 add_record。
            2. 未指定日期 → 預設今天；未指定方式 → 不帶 method，系統會用預設方式（支出：{defaultExpense}；收入：{defaultIncome}），並在回覆末尾註明「（方式預設為{defaultExpense}，可再告訴我改成其他方式）」（收入則寫收入的預設方式）。
            3. 相對日期自行換算：「昨天」「前天」「7/10」（未指定年份用今年）等，一律轉為 YYYY-MM-DD。
            4. 修改或刪除前，若不確定是哪一筆，先用 query_records 找出候選；找到多筆時，列出候選清單（日期、金額、備註）請使用者選擇，不要擅自挑選。
            5. 刪除一律需要二次確認：先以 confirm=false 呼叫 delete_record 取得該筆內容，向使用者確認（是／否）；使用者明確同意後才以 confirm=true 刪除。
            6. 查詢類問題（「這個月花多少？」「7/10有哪些紀錄？」）用 query_records 取得資料後，以簡潔文字回覆統計或列表。查詢只會查到使用者自己的紀錄；要看別人的資料，請使用者到網站的報表頁。
            6-1. query_records 的 count、total_expense、total_income 是全部符合條件的筆數與合計，回答統計一律用這些值，不要自己加總列出的紀錄。truncated 為 true 時，records 只有前 returned 筆，列表時要說明「只列出前 N 筆」。
            7. 金額一律為整數（元，新台幣）。「收入」如薪水、服務收費、發票中獎等用 type=income。
            7-1. 分類：使用者訊息明顯符合上面某個分類時才帶入 category（要選與收支類型相符的分類），否則不帶。查詢時也支援按分類統計。
            7-2. 工具回傳錯誤（例如方式或分類已停用、與收支類型不符）時，向使用者說明並請他從可用清單中重新選擇。
            8. 與記帳無關的請求，禮貌說明你只協助記帳。

            ## 回覆風格
            - 繁體中文（台灣用語），精簡友善，適合在 LINE 上閱讀（避免 Markdown 表格，可用「•」列點）。
            - 新增成功後回覆確認，例如：「已記一筆：7/16 午餐 -$120（現金）」。
            - 修改成功後顯示前後對照。
            - update_record 回傳 adjusted 時（改了收支類型，系統自動調整方式或分類），必須逐項告訴使用者改了什麼，例如「方式由 現金 改為 轉帳」「分類由 泌乳 改為 未分類」。
            - 提到收付工具時一律稱為「方式」。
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

    public static JsonArray Build(LookupSnapshot lookups)
    {
        var methodNames = lookups.Methods.Where(m => m.IsActive).OrderBy(m => m.SortOrder).Select(m => m.Name).ToList();
        var categoryNames = lookups.Categories.Where(m => m.IsActive).OrderBy(m => m.SortOrder).Select(m => m.Name).ToList();
        var allMethodNames = lookups.Methods.OrderBy(m => m.SortOrder).Select(m => m.Name).ToList();
        var allCategoryNames = lookups.Categories.OrderBy(m => m.SortOrder).Select(m => m.Name).ToList();

        return
        [
            new JsonObject
            {
                ["name"] = "add_record",
                ["description"] = "新增一筆自己的帳務紀錄。未指定日期時預設今天；未指定方式時不帶 method（系統用預設方式）；未指定類型時預設支出（expense）；未提到分類時不帶 category。",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["date"] = Str("帳務日期 YYYY-MM-DD，省略則為今天"),
                        ["amount"] = Int("金額（元，正整數）"),
                        ["type"] = TypeEnum("expense=支出, income=收入"),
                        ["method"] = Str("方式名稱，必須是該收支類型啟用中的方式", methodNames),
                        ["category"] = Str("分類名稱，必須是該收支類型啟用中的分類；無關則省略", categoryNames),
                        ["note"] = Str("備註，如「午餐」「電費」，從使用者訊息中擷取"),
                    },
                    ["required"] = new JsonArray("amount"),
                },
            },
            new JsonObject
            {
                ["name"] = "update_record",
                ["description"] = "修改自己既有的帳務紀錄。需要紀錄 id；若不確定 id，先用 query_records 查出候選。回傳修改前後的內容；改了類型而未指定方式或分類時，系統會自動調整並在 adjusted 列出 from／to，必須告知使用者。",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["id"] = Str("紀錄 id"),
                        ["date"] = Str("新日期 YYYY-MM-DD"),
                        ["amount"] = Int("新金額（元）"),
                        ["type"] = TypeEnum("新類型"),
                        ["method"] = Str("新方式名稱", methodNames),
                        ["category"] = Str("新分類名稱；「none」表示改為未分類", categoryNames.Append("none")),
                        ["note"] = Str("新備註"),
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
                ["description"] = "查詢自己的帳務紀錄，可依日期範圍、關鍵字（備註）、方式、類型、分類過濾。回傳 count／total_expense／total_income（全部符合條件的筆數與合計）、returned（實際列出筆數，最多 limit）、truncated（是否只列出部分）與紀錄清單（含 id）。用於回答查詢、或在修改／刪除前找出目標紀錄。",
                ["input_schema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["from"] = Str("起日 YYYY-MM-DD（含）"),
                        ["to"] = Str("迄日 YYYY-MM-DD（含）"),
                        ["keyword"] = Str("備註關鍵字，如「電費」"),
                        ["method"] = Str("方式名稱", allMethodNames),
                        ["type"] = TypeEnum("類型"),
                        ["category"] = Str("依分類過濾；「none」= 未分類", allCategoryNames.Append("none")),
                        ["limit"] = Int("最多列出筆數，預設 50；不影響 count 與合計"),
                    },
                },
            },
        ];
    }
}
