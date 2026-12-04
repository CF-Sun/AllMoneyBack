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
