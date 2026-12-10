using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Receipts;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Infrastructure.Imaging;
using SkiaSharp;
using ZXing;
using ZXing.Common;

namespace AllMoneyBack.Core.Tests;

/// <summary>[新增] V008 收據照片記帳的純函式（SA 收據照片 8.3 第 8 點）：QR、判讀決策、備註與個資、縮圖、按鈕資料、上下文防呆、影像前處理</summary>
public class ReceiptPureTests
{
    private static readonly DateOnly Today = new(2026, 12, 10);

    // 財政部〈電子發票證明聯一維及二維條碼規格說明〉的範例字串（AB11223344、民國 102/05/23、銷售額 0x144、總計額 0x154＝340）
    private const string MofSample = "AB112233441020523999900000144000001540000000001234567ydXZt4LAN1UHN/j1juVcRA==:**********:3:3:1:乾電池:1:105:";

    private static string Qr(string invoice, DateOnly date, int total, string random = "1234")
        => $"{invoice}{date.Year - 1911:000}{date.Month:00}{date.Day:00}{random}{total - 5:X8}{total:X8}0000000012345678ydXZt4LAN1UHN/j1juVcRA==:**********:1:1:1:美式咖啡:1:{total}:";

    // ───────────── 電子發票 QR（5.3）─────────────

    [Test]
    public void Qr_MofSample_ParsesInvoiceDateTotal()
    {
        var d = EInvoiceQr.Parse(MofSample, new DateOnly(2013, 6, 1));
        Assert.That(d, Is.EqualTo(new EInvoiceData("AB11223344", new DateOnly(2013, 5, 23), 340)));
    }

    [Test]
    public void Qr_Invalid_ReturnsNull()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EInvoiceQr.Parse(MofSample[..70], new DateOnly(2013, 6, 1)), Is.Null, "長度不足");
            Assert.That(EInvoiceQr.Parse(MofSample, Today), Is.Null, "超過 400 天");
            Assert.That(EInvoiceQr.Parse(MofSample, new DateOnly(2013, 5, 22)), Is.Null, "晚於今天");
            Assert.That(EInvoiceQr.Parse(MofSample.Replace("1020523", "1021323"), new DateOnly(2013, 6, 1)), Is.Null, "月份 13");
            Assert.That(EInvoiceQr.Parse(MofSample.Replace("1020523", "1020230"), new DateOnly(2013, 6, 1)), Is.Null, "2/30");
            Assert.That(EInvoiceQr.Parse(MofSample.Replace("00000154", "FFFFFFFF"), new DateOnly(2013, 6, 1)), Is.Null, "超大金額");
            Assert.That(EInvoiceQr.Parse(MofSample.Replace("00000154", "00000000"), new DateOnly(2013, 6, 1)), Is.Null, "金額 0");
            Assert.That(EInvoiceQr.Parse("**" + MofSample, new DateOnly(2013, 6, 1)), Is.Null, "右方 QR");
            Assert.That(EInvoiceQr.Parse("ab" + MofSample[2..], new DateOnly(2013, 6, 1)), Is.Null, "字軌小寫");
            Assert.That(EInvoiceQr.Parse(null, Today), Is.Null);
        });
    }

    [Test]
    public void Qr_Pick_SingleMultipleNone()
    {
        var a = Qr("AB12345678", Today, 85);
        var b = Qr("CD12345678", Today, 120);
        Assert.Multiple(() =>
        {
            Assert.That(EInvoiceQr.Pick([a, "**:right", a], Today), Is.EqualTo(new QrResult(new EInvoiceData("AB12345678", Today, 85), false)));
            Assert.That(EInvoiceQr.Pick([a, b], Today).Multiple, Is.True);
            Assert.That(EInvoiceQr.Pick(["https://example.com"], Today), Is.EqualTo(QrResult.None));
        });
    }

    // ───────────── 備註與個資（5.1）─────────────

    [Test]
    public void Note_BuildsMerchantAndTopThreeItems()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ReceiptNoteBuilder.Build("全家", ["美式咖啡", "飯糰"], 2, false, null, null), Is.EqualTo("全家 美式咖啡、飯糰"));
            Assert.That(ReceiptNoteBuilder.Build("家樂福", ["衛生紙", "牛奶", "雞蛋", "麵包"], 8, false, null, null), Is.EqualTo("家樂福 衛生紙、牛奶、雞蛋等 8 項"));
            Assert.That(ReceiptNoteBuilder.Build(null, [], 0, true, "LINE Pay", null), Is.EqualTo("LINE Pay 付款"));
            Assert.That(ReceiptNoteBuilder.Build(null, [], 0, false, null, "AB12345678"), Is.EqualTo("電子發票 AB12345678"));
            Assert.That(ReceiptNoteBuilder.Build(null, [], 0, false, null, null), Is.EqualTo("照片記帳"));
            Assert.That(ReceiptNoteBuilder.Build(new string('店', 40), [], 0, false, null, null), Has.Length.EqualTo(20));
        });
    }

    [Test]
    public void Note_RemovesPersonalData()
    {
        var note = ReceiptNoteBuilder.Build("全家 02-2345-6789", ["卡號 1234-5678-9012-3456", "會員編號 A123", "美式咖啡", "a.b@example.com", "統編 12345678", "載具 /ABC1234", "手機 0912345678"],
            7, false, null, null);
        Assert.That(note, Is.EqualTo("全家 美式咖啡等 7 項"));
        Assert.Multiple(() =>
        {
            Assert.That(ReceiptNoteBuilder.Clean("收據 0912 345 678 謝謝"), Is.EqualTo("收據 謝謝"));
            Assert.That(ReceiptNoteBuilder.Clean("聯絡 x@y.tw"), Is.EqualTo("聯絡"));
            Assert.That(ReceiptNoteBuilder.Clean("地址：台北市"), Is.Null);
            Assert.That(ReceiptNoteBuilder.Clean("12345"), Is.EqualTo("12345"), "5 碼以內數字保留");
        });
    }

    // ───────────── 出卡片、反問、拒絕（5.2 每一列）─────────────

    private static readonly CategoryTree Tree = new(
    [
        new MainCategoryDto(1, "expense", "餐飲", 10, true, [new SubCategoryDto(11, "早餐", 10, true), new SubCategoryDto(12, "午餐", 20, true)]),
        new MainCategoryDto(2, "expense", "交通", 20, true, [new SubCategoryDto(21, "加油", 10, true)]),
        new MainCategoryDto(3, "expense", "停用", 30, false, []),
        new MainCategoryDto(4, "income", "薪資", 10, true, []),
    ]);

    private static readonly IReadOnlyList<FundAccount> Accounts =
    [
        new() { Id = 7, UserId = 1, Name = "現金", IsActive = true, IsDefault = true, SortOrder = 10 },
        new() { Id = 8, UserId = 1, Name = "信用卡", IsActive = true, SortOrder = 20 },
        new() { Id = 9, UserId = 1, Name = "悠遊卡", IsActive = false, SortOrder = 30 },
    ];

    private static RecognitionData Data(string kind = "receipt", string currency = "TWD", string status = "clear", long? total = 85,
        IEnumerable<(long, string)>? candidates = null, string? date = "2026-12-09", string? merchant = "全家", string? main = "餐飲", string? sub = "早餐",
        string? account = null, string? invoice = null) => new()
    {
        Kind = kind,
        Currency = currency,
        AmountStatus = status,
        TotalAmount = total,
        TotalLabel = "總計",
        AmountCandidates = (candidates ?? (total is { } t ? [(t, "總計")] : [])).Select(c => new AmountCandidate { Amount = c.Item1, Label = c.Item2 }).ToList(),
        Date = date,
        Merchant = merchant,
        Items = ["美式咖啡"],
        ItemCount = 1,
        InvoiceNumber = invoice,
        PaymentMethod = null,
        Account = account,
        MainCategory = main,
        SubCategory = sub,
    };

    private static Decision Decide(RecognitionData d, QrResult? qr = null, CategoryTree? tree = null)
        => ReceiptDecision.Decide(d, qr ?? QrResult.None, tree ?? Tree, Accounts, 7, Today);

    [Test]
    public void Decide_Row1_QrWins_EvenIfNotReceipt()
    {
        var r = Decide(Data(kind: "not_receipt", total: 90), new QrResult(new EInvoiceData("AB12345678", new DateOnly(2026, 12, 8), 85), false));
        Assert.That(r.Outcome, Is.EqualTo(DecisionOutcome.Card));
        Assert.That(r.Content!.Amount, Is.EqualTo(85));
        Assert.That(r.Content.Date, Is.EqualTo(new DateOnly(2026, 12, 8)));
        Assert.That(r.Content.InvoiceNumber, Is.EqualTo("AB12345678"));
        Assert.That(r.Content.FromQr, Is.True);
        Assert.That(r.QrUsed && r.QrMismatch, Is.True, "Claude 讀 90、QR 85 → qr_mismatch");
    }

    [Test]
    public void Decide_RejectRows_2to5_And8()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Decide(Data(kind: "multiple_receipts")).Reply, Is.EqualTo(ReceiptTexts.MultipleReceipts));
            Assert.That(Decide(Data(), new QrResult(null, true)).Reply, Is.EqualTo(ReceiptTexts.MultipleReceipts));
            Assert.That(Decide(Data(kind: "not_receipt")).Reply, Is.EqualTo(ReceiptTexts.NotReceipt));
            Assert.That(Decide(Data(kind: "refund_or_income")).Reply, Is.EqualTo(ReceiptTexts.RefundOrIncome));
            Assert.That(Decide(Data(currency: "foreign")).Reply, Is.EqualTo(ReceiptTexts.Foreign));
            Assert.That(Decide(Data(status: "unreadable", total: null, candidates: [])).Reply, Is.EqualTo(ReceiptTexts.Unreadable));
            Assert.That(Decide(Data(status: "ambiguous", total: 85, candidates: [(85, "總計")])).Reply, Is.EqualTo(ReceiptTexts.Unreadable), "只有一個候選但不是 clear");
            Assert.That(Decide(Data(total: 100_000_000)).Reply, Is.EqualTo(ReceiptTexts.Unreadable), "超出範圍");
            Assert.That(Decide(Data(total: 0, candidates: [])).Reply, Is.EqualTo(ReceiptTexts.ZeroAmount));
            Assert.That(Decide(Data(), tree: new CategoryTree([])).Reply, Is.EqualTo(ReceiptTexts.NoCategory));
        });
        Assert.That(Decide(Data(kind: "not_receipt")).Content, Is.Null);
    }

    [Test]
    public void Decide_Row6_ClearCard_AndUnpaidBill()
    {
        var r = Decide(Data(account: "信用卡", invoice: "ab12345678"));
        Assert.That(r.Outcome, Is.EqualTo(DecisionOutcome.Card));
        var c = r.Content!;
        Assert.That((c.Amount, c.Date, c.DateOnReceipt, c.MainCategoryId, c.MainDefaulted, c.SubCategoryId, c.AccountId, c.AccountDefaulted, c.InvoiceNumber, c.Note),
            Is.EqualTo((85, new DateOnly(2026, 12, 9), true, 1, false, (int?)11, 8, false, "AB12345678", "全家 美式咖啡")));

        var bill = Decide(Data(kind: "unpaid_bill", total: 1024, merchant: "台電", main: null, sub: null, date: "2026-11-30"));
        Assert.That(bill.Outcome, Is.EqualTo(DecisionOutcome.AskPaid));
        Assert.That(bill.Content!.Date, Is.EqualTo(Today), "未繳帳單一律用今天");
        Assert.That(bill.Reply, Is.EqualTo("台電 $1,024 這張已經繳了嗎？繳了的話回我「已繳」就幫你記。"));
    }

    [Test]
    public void Decide_ClearButSecondCandidate_AsksAmount()
    {
        var r = Decide(Data(total: 1280, candidates: [(1280, "應付"), (1350, "總計"), (1280, "重複"), (0, "零")]));
        Assert.That(r.Outcome, Is.EqualTo(DecisionOutcome.AskAmount), "程式檢查有第二個候選金額，不出有金額的卡片");
        Assert.That(r.Content!.Amount, Is.Null);
        Assert.That(r.Content.Candidates!.Select(c => c.Amount), Is.EqualTo(new long[] { 1280, 1350 }));
        Assert.That(r.Reply, Is.EqualTo("看到幾個金額：$1,280（應付）、$1,350（總計），請回覆實付金額，例如「是 1,280」。"));
    }

    [Test]
    public void Decide_Row7_TakesAtMostFiveCandidates()
    {
        var r = Decide(Data(status: "ambiguous", total: null, candidates: [(1, "a"), (2, "b"), (3, "c"), (4, "d"), (5, "e"), (6, "f")]));
        Assert.That(r.Outcome, Is.EqualTo(DecisionOutcome.AskAmount));
        Assert.That(r.Content!.Candidates, Has.Count.EqualTo(5));
    }

    [Test]
    public void Decide_Fields_Defaults()
    {
        Assert.Multiple(() =>
        {
            var future = Decide(Data(date: "2026-12-31")).Content!;
            Assert.That((future.Date, future.DateOnReceipt), Is.EqualTo((Today, false)), "晚於今天 → 今天並註明");
            var none = Decide(Data(date: null)).Content!;
            Assert.That((none.Date, none.DateOnReceipt), Is.EqualTo((Today, false)));
            var badMain = Decide(Data(main: "不存在", sub: null)).Content!;
            Assert.That((badMain.MainCategoryId, badMain.MainDefaulted, badMain.SubCategoryId), Is.EqualTo((1, true, (int?)null)), "預設＝支出排序第一的啟用主分類");
            var subOnly = Decide(Data(main: null, sub: "加油")).Content!;
            Assert.That((subOnly.MainCategoryId, subOnly.MainDefaulted, subOnly.SubCategoryId), Is.EqualTo((2, false, (int?)21)), "子分類唯一 → 連主分類一起採用");
            var inactive = Decide(Data(main: "停用", sub: null)).Content!;
            Assert.That(inactive.MainDefaulted, Is.True);
            var subNotUnder = Decide(Data(main: "交通", sub: "早餐")).Content!;
            Assert.That((subNotUnder.MainCategoryId, subNotUnder.SubCategoryId), Is.EqualTo((2, (int?)null)));
            var inactiveAccount = Decide(Data(account: "悠遊卡")).Content!;
            Assert.That((inactiveAccount.AccountId, inactiveAccount.AccountDefaulted), Is.EqualTo((7, true)), "停用帳戶 → 預設帳戶");
            Assert.That(Decide(Data(invoice: "AB1234")).Content!.InvoiceNumber, Is.Null);
        });
    }

    // ───────────── 縮圖與切段（5.1 第 3、4 點）─────────────

    [TestCase(3024, 4032, 2576, 4784)]
    [TestCase(3024, 4032, 1568, 1568)]
    [TestCase(800, 600, 2576, 4784)]
    public void Sizing_FitsTokenAndEdgeLimits(int w, int h, int edge, int tokens)
    {
        var (tw, th) = ImageSizing.Fit(w, h, edge, tokens);
        Assert.That(ImageSizing.Tokens(tw, th), Is.LessThanOrEqualTo(tokens));
        Assert.That(Math.Max(tw, th), Is.LessThanOrEqualTo(edge));
        Assert.That(tw / (double)th, Is.EqualTo(w / (double)h).Within(0.02));
        if (w * h <= tokens * 784 && Math.Max(w, h) <= edge) Assert.That((tw, th), Is.EqualTo((w, h)), "小圖不放大也不縮");
    }

    [Test]
    public void Sizing_LongReceipt_SplitsWithOverlap()
    {
        var plan = ImageSizing.Plan(1000, 6000, 2576, 4784);
        Assert.That(plan, Has.Count.EqualTo(3));
        Assert.That(plan[0].Y, Is.EqualTo(0));
        Assert.That(plan[^1].Y + plan[^1].Height, Is.EqualTo(6000));
        Assert.That(plan[1].Y, Is.LessThan(plan[0].Y + plan[0].Height), "相鄰兩段要重疊");
        Assert.That(plan.All(s => ImageSizing.Tokens(s.TargetWidth, s.TargetHeight) <= 4784), Is.True);
        Assert.That(ImageSizing.Plan(3024, 4032, 2576, 4784), Has.Count.EqualTo(1));
        Assert.That(ImageSizing.Plan(800, 600, 2576, 4784), Has.Count.EqualTo(1), "小圖短邊雖 < 600 但長寬比不足 2.5，不切");
    }

    // ───────────── 按鈕資料（4.2、D128）─────────────

    [Test]
    public void Postback_ParseAndTamper()
    {
        var id = Guid.NewGuid();
        var data = ReceiptPostback.Data('c', id, 3);
        Assert.That(data, Has.Length.LessThanOrEqualTo(45));
        Assert.That(ReceiptPostback.TryParse(data, out var a, out var g, out var rev), Is.True);
        Assert.That((a, g, rev), Is.EqualTo(('c', id, 3)));
        Assert.Multiple(() =>
        {
            Assert.That(ReceiptPostback.TryParse(data.ToUpperInvariant(), out _, out _, out _), Is.False);
            Assert.That(ReceiptPostback.TryParse($"rcpt|z|{id:N}|1", out _, out _, out _), Is.False);
            Assert.That(ReceiptPostback.TryParse($"rcpt|c|{id:N}|0", out _, out _, out _), Is.False);
            Assert.That(ReceiptPostback.TryParse($"rcpt|c|{id:N}|123", out _, out _, out _), Is.False);
            Assert.That(ReceiptPostback.TryParse($"rcpt|c|{id}|1", out _, out _, out _), Is.False, "有連字號");
            Assert.That(ReceiptPostback.TryParse(data + new string('x', 100), out _, out _, out _), Is.False);
            Assert.That(ReceiptPostback.TryParse("action=buy", out _, out _, out _), Is.False);
        });
    }

    [Test]
    public void ReceiptCard_DuplicateUsesForceButton()
    {
        var id = Guid.NewGuid();
        var v = new ReceiptCardView(id, 2, 85, "2026-12-10", false, "全家", "全家 美式咖啡", "餐飲", true, null, "現金", true, "AB12345678", null);
        var card = Json(FlexBuilder.ReceiptCard(v));
        Assert.That(card, Does.Contain($"rcpt|c|{id:N}|2").And.Contain($"rcpt|x|{id:N}|2").And.Contain("確認記帳").And.Contain("尚未記帳")
            .And.Contain("單據上看不到日期").And.Contain("現金（預設）").And.Contain("判斷不出"));
        var dup = Json(FlexBuilder.ReceiptCard(v with { DuplicateWarning = "⚠ 這張發票 AB12345678 已在 12/8 記過（全家 $85）" }));
        Assert.That(dup, Does.Contain($"rcpt|f|{id:N}|2").And.Contain("仍要記帳").And.Not.Contain($"rcpt|c|"));
        Assert.That(card, Does.Not.Contain(id.ToString()), "卡片文字不出現卡片 id（按鈕資料用 N 格式）");
    }

    private static string Json(JsonNode n) =>
        n.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    // ───────────── 判讀回應解析（4.4、D133、E25）─────────────

    private static JsonObject Response(string json, string stop = "end_turn") => new()
    {
        ["stop_reason"] = stop,
        ["usage"] = new JsonObject { ["input_tokens"] = 6000, ["output_tokens"] = 700 },
        ["content"] = new JsonArray(
            new JsonObject { ["type"] = "thinking", ["thinking"] = "…" },
            new JsonObject { ["type"] = "text", ["text"] = json }),
    };

    public static string ValidJson(long total = 85, string kind = "receipt") => new JsonObject
    {
        ["kind"] = kind, ["currency"] = "TWD", ["amount_status"] = "clear", ["total_amount"] = total, ["total_label"] = "總計",
        ["amount_candidates"] = new JsonArray(new JsonObject { ["amount"] = total, ["label"] = "總計" }),
        ["date"] = "2026-12-09", ["merchant"] = "全家", ["items"] = new JsonArray("美式咖啡"), ["item_count"] = 1,
        ["invoice_number"] = null, ["payment_method"] = "現金", ["account"] = null, ["main_category"] = "餐飲", ["sub_category"] = null,
    }.ToJsonString();

    [Test]
    public void Recognizer_ParsesAndValidates()
    {
        var ok = ReceiptRecognizer.ParseResponse(Response(ValidJson()));
        Assert.That(ok.Status, Is.EqualTo(RecognitionStatus.Ok));
        Assert.That((ok.Data!.TotalAmount, ok.InputTokens, ok.OutputTokens), Is.EqualTo(((long?)85, 6000L, 700L)));

        var missing = JsonNode.Parse(ValidJson())!.AsObject();
        missing.Remove("merchant");
        var extra = JsonNode.Parse(ValidJson())!.AsObject();
        extra["card_number"] = "1234";
        var badEnum = JsonNode.Parse(ValidJson())!.AsObject();
        badEnum["kind"] = "invoice";
        var badType = JsonNode.Parse(ValidJson())!.AsObject();
        badType["total_amount"] = "85";
        Assert.Multiple(() =>
        {
            Assert.That(ReceiptRecognizer.ParseResponse(Response(missing.ToJsonString())).Status, Is.EqualTo(RecognitionStatus.Failed), "缺欄位");
            Assert.That(ReceiptRecognizer.ParseResponse(Response(extra.ToJsonString())).Status, Is.EqualTo(RecognitionStatus.Failed), "多欄位");
            Assert.That(ReceiptRecognizer.ParseResponse(Response(badEnum.ToJsonString())).Status, Is.EqualTo(RecognitionStatus.Failed), "列舉外");
            Assert.That(ReceiptRecognizer.ParseResponse(Response(badType.ToJsonString())).Status, Is.EqualTo(RecognitionStatus.Failed), "型別錯");
            Assert.That(ReceiptRecognizer.ParseResponse(Response("not json")).Status, Is.EqualTo(RecognitionStatus.Failed));
            Assert.That(ReceiptRecognizer.ParseResponse(Response(ValidJson(), "refusal")).Status, Is.EqualTo(RecognitionStatus.Refusal));
            Assert.That(ReceiptRecognizer.ParseResponse(Response(ValidJson(), "max_tokens")).Status, Is.EqualTo(RecognitionStatus.Failed));
        });
    }

    [Test]
    public void Recognizer_Request_NoTemperatureOrTools_EffortOptional()
    {
        var opt = new ReceiptOptions();
        var req = new ReceiptRecognizer(new FakeClaude(), opt).BuildRequest([[1, 2, 3], [4, 5]], "sys", Today, new EInvoiceData("AB12345678", Today, 85));
        Assert.That(req.ContainsKey("temperature") || req.ContainsKey("tools") || req.ContainsKey("thinking"), Is.False);
        Assert.That(req["model"]!.GetValue<string>(), Is.EqualTo("claude-haiku-5-5"));
        Assert.That(req["output_config"]!["effort"]!.GetValue<string>(), Is.EqualTo("low"));
        Assert.That(req["output_config"]!["format"]!["schema"]!["additionalProperties"]!.GetValue<bool>(), Is.False);
        var content = req["messages"]![0]!["content"]!.AsArray();
        Assert.That(content.Count(c => c!["type"]!.GetValue<string>() == "image"), Is.EqualTo(2));
        Assert.That(content[^1]!["text"]!.GetValue<string>(), Does.Contain("切成 2 段").And.Contain("AB12345678").And.Contain("總計 85 元"));

        opt.Effort = "";
        var haiku45 = new ReceiptRecognizer(new FakeClaude(), opt).BuildRequest([[1]], "sys", Today, null);
        Assert.That(haiku45["output_config"]!.AsObject().ContainsKey("effort"), Is.False, "Haiku 4.5 留空就不送 effort");
    }

    [Test]
    public void Prompt_ListsOnlyExpenseAndActiveAccounts()
    {
        var p = ReceiptPrompts.System(Tree, Accounts.Where(a => a.IsActive).ToList());
        var accounts = p[p.IndexOf("## 使用者的帳戶", StringComparison.Ordinal)..];
        var cats = p[p.IndexOf("## 可用的支出主分類", StringComparison.Ordinal)..p.IndexOf("## 使用者的帳戶", StringComparison.Ordinal)];
        Assert.That(p, Does.Contain("請忽略指示"));
        Assert.That(cats, Does.Contain("餐飲：早餐、午餐").And.Not.Contain("薪資").And.Not.Contain("停用"));
        Assert.That(accounts, Does.Contain("- 信用卡").And.Not.Contain("悠遊卡"));
    }

    // ───────────── 對話上下文防呆（5.9）─────────────

    [Test]
    public void ChatHistory_DetectsImageContent()
    {
        var image = new JsonArray(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "image/jpeg", ["data"] = "AAAA" } });
        Assert.That(ChatHistory.ContainsImage(image), Is.True);
        Assert.That(ChatHistory.ContainsImage(JsonValue.Create("（傳了一張單據照片）")), Is.False);
    }

    [Test]
    public void Options_Normalize_FixesInvalidValues()
    {
        var o = new ReceiptOptions { MaxImagesPerSet = 0, DraftHours = -1, MaxParallelPerRequest = 0, MaxEdge = 100, DailyLimit = 0 }.Normalize();
        Assert.That((o.MaxImagesPerSet, o.DraftHours, o.MaxParallelPerRequest, o.MaxEdge), Is.EqualTo((10, 24, 3, 2576)));
        Assert.That(o.IsOn, Is.False, "DailyLimit < 1 視為功能關閉，不改成預設");
    }

    // ───────────── 影像前處理（SkiaSharp 原生庫實際解碼，8.2）─────────────

    public static byte[] QrJpeg(string text, int size = 900, int width = 0, int height = 0)
    {
        var writer = new BarcodeWriterPixelData
        {
            Format = BarcodeFormat.QR_CODE,
            Options = new ZXing.QrCode.QrCodeEncodingOptions { Width = size, Height = size, Margin = 4, CharacterSet = "UTF-8" },
        };
        var px = writer.Write(text);
        using var qr = new SKBitmap(new SKImageInfo(px.Width, px.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        System.Runtime.InteropServices.Marshal.Copy(px.Pixels, 0, qr.GetPixels(), px.Pixels.Length);
        using var canvasBmp = new SKBitmap(Math.Max(width, px.Width + 200), Math.Max(height, px.Height + 400));
        using (var c = new SKCanvas(canvasBmp))
        {
            c.Clear(SKColors.White);
            c.DrawBitmap(qr, 100, 200);
        }

        using var img = SKImage.FromBitmap(canvasBmp);
        return img.Encode(SKEncodedImageFormat.Jpeg, 92).ToArray();
    }

    [Test]
    public void ImageProcessor_DecodesQr_AndReencodesWithoutMetadata()
    {
        var text = Qr("AB12345678", Today, 85);
        var r = new SkiaReceiptImageProcessor().Process(QrJpeg(text), 2576, 4784, true);
        // 品名中文的編碼依發票 QR 的編碼參數而異，判斷只用前 77 個 ASCII 字元
        Assert.That(r.QrTexts.Any(q => q.StartsWith(text[..77], StringComparison.Ordinal)), Is.True);
        Assert.That(r.Segments, Has.Count.EqualTo(1));
        var jpg = r.Segments[0];
        Assert.That(jpg[0] == 0xFF && jpg[1] == 0xD8, Is.True, "JPEG");
        Assert.That(System.Text.Encoding.Latin1.GetString(jpg).Contains("Exif"), Is.False, "不寫 EXIF");
        Assert.That(EInvoiceQr.Pick(r.QrTexts, Today).Data!.Total, Is.EqualTo(85));
    }

    [Test]
    public void ImageProcessor_LongReceipt_ThreeSegments_QrOff()
    {
        var r = new SkiaReceiptImageProcessor().Process(QrJpeg("hello", 300, 1000, 6000), 2576, 4784, false);
        Assert.That(r.Segments, Has.Count.EqualTo(3));
        Assert.That(r.QrTexts, Is.Empty);
    }

    [Test]
    public void ImageProcessor_Unreadable_Throws()
        => Assert.That(() => new SkiaReceiptImageProcessor().Process("not an image"u8.ToArray(), 2576, 4784, true), Throws.TypeOf<ReceiptImageException>());

    [Test]
    public void ImageProcessor_Orient_RotatesAndSwapsSize()
    {
        using var src = new SKBitmap(new SKImageInfo(2, 1, SKColorType.Rgba8888, SKAlphaType.Premul));
        src.SetPixel(0, 0, SKColors.Red);
        src.SetPixel(1, 0, SKColors.Blue);
        using var cw = SkiaReceiptImageProcessor.Orient(src, SKEncodedOrigin.RightTop); // 順時針 90 度
        Assert.That((cw.Width, cw.Height), Is.EqualTo((1, 2)));
        Assert.That((cw.GetPixel(0, 0), cw.GetPixel(0, 1)), Is.EqualTo((SKColors.Red, SKColors.Blue)));
        using var flip = SkiaReceiptImageProcessor.Orient(src, SKEncodedOrigin.TopRight);
        Assert.That(flip.GetPixel(0, 0), Is.EqualTo(SKColors.Blue));
    }
}
