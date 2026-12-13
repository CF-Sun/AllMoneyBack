using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Receipts;
using AllMoneyBack.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Tests;

/// <summary>[新增] 收據照片 SA v1.1 第 12 節純函式測試：D137（QR）、D138（載具）、D141（數字擷取）、D143（日期提醒）</summary>
public class ReceiptV11PureTests
{
    private static readonly DateOnly Today = new(2026, 12, 10);

    private static string Left(string roc = "1151210", long total = 85)
        => $"AB12345678{roc}1234{0:X8}{total:X8}0000000012345678ydXZt4LAN1UHN/j1juVcRA==:**********:1:1:1:美式咖啡:1:85:";

    // ───────────── D137 ─────────────

    [Test]
    public void Qr_FullWidthDigitsInDate_ReturnsNull()
    {
        var evil = Left(roc: "１１５１２１０");
        Assert.That(() => EInvoiceQr.Parse(evil, Today), Throws.Nothing);
        Assert.That(EInvoiceQr.Parse(evil, Today), Is.Null);
    }

    [Test]
    public void Qr_AsciiStillParses()
        => Assert.That(EInvoiceQr.Parse(Left(), Today), Is.EqualTo(new EInvoiceData("AB12345678", Today, 85)));

    // ───────────── D138 ─────────────

    [TestCase("咖啡 /AB12+C5", "咖啡", TestName = "D138 品項只刪載具片段")]
    [TestCase("/AB12+C5", null, TestName = "D138 只有載具的品項拿掉")]
    [TestCase("/A.B-1+2 茶", "茶", TestName = "D138 含 . + - 的載具")]
    [TestCase("a/AB12+C5", "a/AB12+C5", TestName = "D138 前面緊接英數字不算")]
    [TestCase("/AB12+C5X", "/AB12+C5X", TestName = "D138 超過 8 碼不算")]
    [TestCase("1/2 份", "1/2 份", TestName = "D138 一般分數不受影響")]
    public void Clean_MobileCarrier(string input, string? expected)
        => Assert.That(ReceiptNoteBuilder.Clean(input), Is.EqualTo(expected));

    [Test]
    public void Note_ItemAndMerchantWithCarrier()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ReceiptNoteBuilder.Build("全家", ["咖啡 /AB12+C5"], 1, false, null, null), Is.EqualTo("全家 咖啡"));
            Assert.That(ReceiptNoteBuilder.Merchant("全家 /AB12+C5"), Is.EqualTo("全家"));
        });
    }

    // ───────────── D141 數字擷取 ─────────────

    [Test]
    public void ExtractNumbers_FullWidthAndThousands()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ReceiptAddGuard.ExtractNumbers("全家 85"), Is.EquivalentTo(new long[] { 85 }));
            Assert.That(ReceiptAddGuard.ExtractNumbers("晚餐 1,280 元"), Is.EquivalentTo(new long[] { 1280 }));
            Assert.That(ReceiptAddGuard.ExtractNumbers("８５"), Is.EquivalentTo(new long[] { 85 }));
            Assert.That(ReceiptAddGuard.ExtractNumbers("12/3 午餐 85、飲料 50"), Is.EquivalentTo(new long[] { 12, 3, 85, 50 }));
            Assert.That(ReceiptAddGuard.ExtractNumbers("確認"), Is.Empty);
            Assert.That(ReceiptAddGuard.ExtractNumbers(null), Is.Empty);
        });
    }

    [Test]
    public void ShouldBlock_Rules()
    {
        var open = new HashSet<int> { 85 };
        Assert.Multiple(() =>
        {
            Assert.That(ReceiptAddGuard.ShouldBlock(85, open, "確認"), Is.True);
            Assert.That(ReceiptAddGuard.ShouldBlock(85, open, "全家 85"), Is.False);
            Assert.That(ReceiptAddGuard.ShouldBlock(50, open, "確認"), Is.False, "金額不同");
            Assert.That(ReceiptAddGuard.ShouldBlock(85, new HashSet<int>(), "好"), Is.False, "沒有卡片");
        });
    }

    // ───────────── D143 日期提醒 ─────────────

    [TestCase("2026-10-01", true, "2026-10-01（距今超過 60 天，請確認日期）", TestName = "D143 70 天前提醒")]
    [TestCase("2026-10-11", true, "2026-10-11", TestName = "D143 剛好 60 天前不提醒")]
    [TestCase("2026-12-10", true, "2026-12-10", TestName = "D143 今天不提醒")]
    [TestCase("2026-12-11", true, "2026-12-11（晚於今天，請確認日期）", TestName = "D143 明天提醒")]
    [TestCase("2026-12-10", false, "2026-12-10（單據上看不到日期，先記今天）", TestName = "D143 看不到日期維持原文字")]
    public void ReceiptDateText(string date, bool onReceipt, string expected)
        => Assert.That(FlexBuilder.ReceiptDateText(date, onReceipt, Today, 60), Is.EqualTo(expected));

    [Test]
    public void ReceiptDateText_WarnDaysZero_OnlyFutureWarns()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FlexBuilder.ReceiptDateText("2020-01-01", true, Today, 0), Is.EqualTo("2020-01-01"));
            Assert.That(FlexBuilder.ReceiptDateText("2099-01-01", true, Today, 0), Does.Contain("晚於今天"));
            Assert.That(FlexBuilder.ReceiptDateText("2020-01-01", true, null, 60), Is.EqualTo("2020-01-01"), "沒有今天日期不比較");
        });
    }

    [Test]
    public void ReceiptCard_ShowsDateWarning()
    {
        var v = new ReceiptCardView(Guid.NewGuid(), 1, 85, "2026-09-01", true, "全家", "全家 咖啡", "餐飲", false, null, "現金", false, null, null,
            Today, 60);
        Assert.That(FlexBuilder.ReceiptCard(v).ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
            Does.Contain("距今超過 60 天，請確認日期").And.Contain("確認記帳"));
    }
}

/// <summary>[新增] 收據照片 SA v1.1 D141：LINE 通道 add_record 的程式防線（資料庫測試，今天＝2026-12-15）</summary>
public class ReceiptV11GuardTests : QaBase
{
    private static readonly DateOnly Today = new(2026, 12, 15);
    private int _msg;

    private async Task<ReceiptDraft> DraftAsync(int? amount, DecisionOutcome outcome = DecisionOutcome.Card)
    {
        var cash = (await S.Accounts.ListAsync(User.Id)).Single(a => a.IsDefault).Id;
        var main = await S.MainIdAsync(TxnType.Expense, "現金");
        var d = new Decision(outcome, null, new DraftContent
        {
            Amount = amount,
            Candidates = amount is null ? [new AmountCandidate { Amount = 85, Label = "小計" }, new AmountCandidate { Amount = 95, Label = "總計" }] : null,
            Date = Today,
            DateOnReceipt = true,
            MainCategoryId = main,
            AccountId = cash,
            Merchant = "全家",
            Note = "全家 美式咖啡",
        }, false, false, outcome == DecisionOutcome.Card ? "card" : "ask");
        var r = await S.Drafts.CreateAsync(User.Id, $"{800000 + ++_msg}", d, Today, 6000, 700);
        return r.Draft!;
    }

    private async Task<ChatToolExecutor> LineExecAsync(string userText)
        => new(User.Id, RecordSources.Line, await S.Categories.SnapshotAsync(), S.Records, S.Budget,
            await S.Accounts.SnapshotAsync(User.Id), S.Transfers, S.Drafts, userText);

    private static JsonObject Add(int amount) => new() { ["amount"] = amount, ["type"] = "expense", ["note"] = "全家" };

    private Task<int> CountAsync() => S.Db.Records.AsNoTracking().CountAsync(r => r.OwnerUserId == User.Id && r.DeletedAt == null);

    [TestCase("確認")]
    [TestCase("好")]
    [TestCase("OK 記吧")]
    public async Task OpenCard85_NoNumberTyped_Blocks(string text)
    {
        await DraftAsync(85);
        var r = await (await LineExecAsync(text)).RunAsync("add_record", Add(85));
        Assert.Multiple(async () =>
        {
            Assert.That(r.IsError, Is.True);
            Assert.That(r.Content, Does.Contain("確認記帳").And.Contain("不能用 add_record"));
            Assert.That(await CountAsync(), Is.EqualTo(0));
        });
    }

    [TestCase("全家 85", 85)]
    [TestCase("全家 ８５", 85)]
    [TestCase("家電 1,280", 1280)]
    public async Task UserTypedTheAmount_Adds(string text, int amount)
    {
        await DraftAsync(amount);
        var r = await (await LineExecAsync(text)).RunAsync("add_record", Add(amount));
        Assert.That(r.IsError, Is.False, r.Content);
        Assert.That(await CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task NoOpenCard_Adds()
    {
        var r = await (await LineExecAsync("確認")).RunAsync("add_record", Add(85));
        Assert.That(r.IsError, Is.False, r.Content);
    }

    [Test]
    public async Task AskAmountCard_HasNoAmount_DoesNotBlock()
    {
        await DraftAsync(null, DecisionOutcome.AskAmount);
        var r = await (await LineExecAsync("好")).RunAsync("add_record", Add(85));
        Assert.That(r.IsError, Is.False, r.Content);
    }

    [Test]
    public async Task ConfirmedOrExpiredCard_DoesNotBlock()
    {
        var d = await DraftAsync(85);
        await S.Drafts.CancelAsync(User.Id, d.Id, 1);
        var r = await (await LineExecAsync("好")).RunAsync("add_record", Add(85));
        Assert.That(r.IsError, Is.False, "取消後的卡片不算");

        await DraftAsync(120);
        S.Clock.UtcNow = S.Clock.UtcNow.AddHours(25);
        var r2 = await (await LineExecAsync("好")).RunAsync("add_record", Add(120));
        Assert.That(r2.IsError, Is.False, "過期的卡片不算");
    }

    [Test]
    public async Task WebChannel_NotChecked()
    {
        await DraftAsync(85);
        var exec = new ChatToolExecutor(User.Id, RecordSources.WebChat, await S.Categories.SnapshotAsync(), S.Records, S.Budget,
            await S.Accounts.SnapshotAsync(User.Id), S.Transfers, null, "確認");
        var r = await exec.RunAsync("add_record", Add(85));
        Assert.That(r.IsError, Is.False, r.Content);
    }

    [Test]
    public async Task DeleteSecondConfirm_NotAffected()
    {
        var rec = await AddAsync(User, 300, note: "午餐");
        await DraftAsync(85);
        var r = await (await LineExecAsync("確認")).RunAsync("delete_record", new JsonObject { ["id"] = rec.Id.ToString(), ["confirm"] = true });
        Assert.That(r.IsError, Is.False, r.Content);
        Assert.That(await CountAsync(), Is.EqualTo(0));
    }

    [Test]
    public async Task ChatService_PassesUserText_BlocksConfirmWord()
    {
        await DraftAsync(85);
        var claude = new ScriptedClaude(
            ToolUse("t1", "add_record", Add(85)),
            EndTurn("請按卡片上的確認記帳"));
        var result = await S.ChatWithDrafts(claude).HandleAsync(User, ChatService.ChannelLine, "確認");
        Assert.Multiple(async () =>
        {
            Assert.That(result.AddedRecords, Is.Empty);
            Assert.That(await CountAsync(), Is.EqualTo(0));
            var toolResult = claude.Requests[1]["messages"]!.AsArray().Last()!["content"]![0]!["content"]!.GetValue<string>();
            Assert.That(toolResult, Does.Contain("不能用 add_record"));
        });
    }
}
