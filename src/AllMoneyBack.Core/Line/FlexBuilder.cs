using System.Globalization;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Services;

namespace AllMoneyBack.Core.Line;

/// <summary>記帳確認 Flex 卡片：日期、形式、主分類、子分類（有才列）、帳戶、備註（T7）</summary>
public static class FlexBuilder
{
    public static string Money(long n) => "$" + n.ToString("#,0", CultureInfo.InvariantCulture);

    public static JsonObject RecordCard(string title, RecordDto r)
    {
        var income = r.Type == "income";
        var amountText = $"{(income ? "+" : "-")}{Money(r.Amount)}";
        var rows = new JsonArray
        {
            Row("日期", r.Date),
            Row("形式", income ? "收入" : "支出"),
            Row("主分類", r.MainCategory.Name),
        };
        if (r.SubCategory is not null) rows.Add(Row("子分類", r.SubCategory.Name));
        rows.Add(Row("帳戶", AccountService.Label(r.Account))); // [新增] T7：子分類之後、備註之前
        if (!string.IsNullOrEmpty(r.Note)) rows.Add(Row("備註", r.Note));

        var alt = $"{title} {r.Date} {amountText} {r.Note ?? ""}".Trim();
        return new JsonObject
        {
            ["type"] = "flex",
            ["altText"] = alt.Length > 400 ? alt[..400] : alt,
            ["contents"] = new JsonObject
            {
                ["type"] = "bubble",
                ["size"] = "kilo",
                ["body"] = new JsonObject
                {
                    ["type"] = "box",
                    ["layout"] = "vertical",
                    ["spacing"] = "sm",
                    ["contents"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = title, ["weight"] = "bold", ["size"] = "sm", ["color"] = "#16a34a" },
                        new JsonObject { ["type"] = "text", ["text"] = amountText, ["weight"] = "bold", ["size"] = "xxl", ["color"] = income ? "#16a34a" : "#111827" },
                        new JsonObject { ["type"] = "box", ["layout"] = "vertical", ["spacing"] = "xs", ["margin"] = "md", ["contents"] = rows },
                    },
                },
                ["footer"] = new JsonObject
                {
                    ["type"] = "box",
                    ["layout"] = "horizontal",
                    ["spacing"] = "sm",
                    ["contents"] = new JsonArray
                    {
                        Button("修改", "我要修改剛剛那筆"),
                        Button("刪除", "刪掉剛剛那筆"),
                    },
                },
            },
        };
    }

    /// <summary>[新增] V006 轉帳卡片（T15）：金額灰黑色不加正負號；列日期、轉出、轉入、手續費（有才列）、備註（有才列）；只有「刪除」</summary>
    public static JsonObject TransferCard(string title, TransferDto t)
    {
        var amountText = Money(t.Amount);
        var rows = new JsonArray
        {
            Row("日期", t.Date),
            Row("轉出", AccountService.Label(t.FromAccount)),
            Row("轉入", AccountService.Label(t.ToAccount)),
        };
        if (t.Fee is not null) rows.Add(Row("手續費", Money(t.Fee.Amount)));
        if (!string.IsNullOrEmpty(t.Note)) rows.Add(Row("備註", t.Note));

        var alt = $"{title} {t.Date} {TransferService.Label(t)} {amountText}";
        return new JsonObject
        {
            ["type"] = "flex",
            ["altText"] = alt.Length > 400 ? alt[..400] : alt,
            ["contents"] = new JsonObject
            {
                ["type"] = "bubble",
                ["size"] = "kilo",
                ["body"] = new JsonObject
                {
                    ["type"] = "box",
                    ["layout"] = "vertical",
                    ["spacing"] = "sm",
                    ["contents"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = title, ["weight"] = "bold", ["size"] = "sm", ["color"] = "#6b7280" },
                        new JsonObject { ["type"] = "text", ["text"] = amountText, ["weight"] = "bold", ["size"] = "xxl", ["color"] = "#374151" },
                        new JsonObject { ["type"] = "box", ["layout"] = "vertical", ["spacing"] = "xs", ["margin"] = "md", ["contents"] = rows },
                    },
                },
                ["footer"] = new JsonObject
                {
                    ["type"] = "box",
                    ["layout"] = "horizontal",
                    ["spacing"] = "sm",
                    ["contents"] = new JsonArray { Button("刪除", "刪掉剛剛那筆轉帳") },
                },
            },
        };
    }

    /// <summary>
    /// [新增] v1.1 D143：確認卡片日期列文字。看不到日期 →「先記今天」；晚於今天 →「晚於今天，請確認日期」；
    /// 早於「今天 − warnDays 天」→「距今超過 N 天，請確認日期」（warnDays ≤ 0 不提醒早的）。只提醒、不擋。today 為 null 時不比較。
    /// </summary>
    public static string ReceiptDateText(string date, bool dateOnReceipt, DateOnly? today, int warnDays)
    {
        if (!dateOnReceipt) return $"{date}（單據上看不到日期，先記今天）";
        if (today is not { } t || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return date;
        if (d > t) return $"{date}（晚於今天，請確認日期）";
        if (warnDays > 0 && d < t.AddDays(-warnDays)) return $"{date}（距今超過 {warnDays} 天，請確認日期）";
        return date;
    }

    /// <summary>
    /// [新增] V008 確認卡片（SA 收據照片 4.3）：標題琥珀色「請確認這筆記帳（尚未記帳）」；重複發票時紅色警示、按鈕改「仍要記帳」。
    /// 按鈕為 postback（D128），卡片與回覆不出現卡片 id。
    /// </summary>
    public static JsonObject ReceiptCard(Receipts.ReceiptCardView v)
    {
        var amountText = "-" + Money(v.Amount);
        var body = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = "請確認這筆記帳（尚未記帳）", ["weight"] = "bold", ["size"] = "sm", ["color"] = "#d97706" },
            new JsonObject { ["type"] = "text", ["text"] = amountText, ["weight"] = "bold", ["size"] = "xxl", ["color"] = "#111827" },
        };
        if (v.DuplicateWarning is { } warn)
            body.Add(new JsonObject { ["type"] = "text", ["text"] = warn, ["weight"] = "bold", ["size"] = "sm", ["color"] = "#dc2626", ["wrap"] = true });

        var rows = new JsonArray
        {
            Row("日期", ReceiptDateText(v.Date, v.DateOnReceipt, v.Today, v.DateWarnDays)),
        };
        if (!string.IsNullOrEmpty(v.Note)) rows.Add(Row("備註", v.Note));
        rows.Add(Row("主分類", v.MainDefaulted ? $"{v.MainName}（判斷不出，可告訴我改成別的）" : v.MainName));
        if (v.SubName is not null) rows.Add(Row("子分類", v.SubName));
        rows.Add(Row("帳戶", v.AccountDefaulted ? $"{v.AccountName}（預設）" : v.AccountName));
        if (v.InvoiceNumber is not null) rows.Add(Row("發票", v.InvoiceNumber));
        body.Add(new JsonObject { ["type"] = "box", ["layout"] = "vertical", ["spacing"] = "xs", ["margin"] = "md", ["contents"] = rows });
        body.Add(new JsonObject
        {
            ["type"] = "text", ["text"] = "內容不對？直接打字告訴我，例如「金額是 350」「改成交通」", ["size"] = "xs", ["color"] = "#9ca3af", ["wrap"] = true, ["margin"] = "md",
        });

        var dup = v.DuplicateWarning is not null;
        var confirmLabel = dup ? "仍要記帳" : "確認記帳";
        var action = dup ? Receipts.ReceiptPostback.Force : Receipts.ReceiptPostback.Confirm;
        var alt = $"請確認：{v.Merchant ?? v.Note} {Money(v.Amount)}（尚未記帳）";
        return new JsonObject
        {
            ["type"] = "flex",
            ["altText"] = alt.Length > 400 ? alt[..400] : alt,
            ["contents"] = new JsonObject
            {
                ["type"] = "bubble",
                ["size"] = "kilo",
                ["body"] = new JsonObject { ["type"] = "box", ["layout"] = "vertical", ["spacing"] = "sm", ["contents"] = body },
                ["footer"] = new JsonObject
                {
                    ["type"] = "box",
                    ["layout"] = "horizontal",
                    ["spacing"] = "sm",
                    ["contents"] = new JsonArray
                    {
                        PostbackButton(confirmLabel, Receipts.ReceiptPostback.Data(action, v.DraftId, v.Revision), "primary", "#16a34a"),
                        PostbackButton("取消", Receipts.ReceiptPostback.Data(Receipts.ReceiptPostback.Cancel, v.DraftId, v.Revision), "secondary", null),
                    },
                },
            },
        };
    }

    private static JsonObject PostbackButton(string label, string data, string style, string? color)
    {
        var b = new JsonObject
        {
            ["type"] = "button",
            ["style"] = style,
            ["height"] = "sm",
            ["action"] = new JsonObject { ["type"] = "postback", ["label"] = label, ["data"] = data, ["displayText"] = label },
        };
        if (color is not null) b["color"] = color;
        return b;
    }

    private static JsonObject Button(string label, string text) => new()
    {
        ["type"] = "button",
        ["style"] = "secondary",
        ["height"] = "sm",
        ["action"] = new JsonObject { ["type"] = "message", ["label"] = label, ["text"] = text },
    };

    private static JsonObject Row(string label, string value) => new()
    {
        ["type"] = "box",
        ["layout"] = "baseline",
        ["spacing"] = "sm",
        ["contents"] = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = label, ["size"] = "sm", ["color"] = "#9ca3af", ["flex"] = 2 },
            new JsonObject { ["type"] = "text", ["text"] = string.IsNullOrEmpty(value) ? "-" : value, ["size"] = "sm", ["color"] = "#374151", ["flex"] = 5, ["wrap"] = true },
        },
    };
}
