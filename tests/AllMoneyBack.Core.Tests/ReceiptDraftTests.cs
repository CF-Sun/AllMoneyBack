using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Receipts;
using AllMoneyBack.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AllMoneyBack.Core.Tests;

/// <summary>
/// [新增] V008 確認卡片（receipt_draft）與每日額度的資料庫測試（SA 收據照片 2.4～2.6、5.4～5.6、D118～D124、D134）。
/// 今天＝2026-12-15（台北）。
/// </summary>
public class ReceiptDraftTests : QaBase
{
    private static readonly DateOnly Today = new(2026, 12, 15);
    private int _cash;
    private int _card;
    private int _expMain;
    private int _expMain2;
    private int _msg;

    [SetUp]
    public async Task SetUpRefs()
    {
        _cash = (await S.Accounts.ListAsync(User.Id)).Single(a => a.IsDefault).Id;
        _card = (await S.Accounts.CreateAsync(User.Id, "信用卡")).Id;
        _expMain = await S.MainIdAsync(TxnType.Expense, "現金");
        _expMain2 = await S.MainIdAsync(TxnType.Expense, "轉帳");
    }

    private Decision CardDecision(int? amount = 85, string? invoice = null, DecisionOutcome outcome = DecisionOutcome.Card,
        IReadOnlyList<AmountCandidate>? candidates = null, int? main = null, int? account = null) => new(
        outcome, null, new DraftContent
        {
            Amount = amount,
            Candidates = candidates,
            Date = Today,
            DateOnReceipt = true,
            MainCategoryId = main ?? _expMain,
            AccountId = account ?? _cash,
            Merchant = "全家",
            Note = "全家 美式咖啡",
            InvoiceNumber = invoice,
            FromQr = invoice is not null,
        }, invoice is not null, false, "card");

    private async Task<ReceiptDraft> NewDraftAsync(Decision? d = null, AppUser? who = null, Services? svc = null)
    {
        var r = await (svc ?? S).Drafts.CreateAsync((who ?? User).Id, $"{900000 + ++_msg}", d ?? CardDecision(), Today, 6000, 700);
        Assert.That(r.Draft, Is.Not.Null);
        return r.Draft!;
    }

    private Task<ReceiptDraft> RowAsync(Guid id) => S.Db.ReceiptDrafts.AsNoTracking().SingleAsync(x => x.Id == id);

    private Task<List<LedgerRecord>> PhotoRecordsAsync()
        => S.Db.Records.AsNoTracking().Where(r => r.Source == RecordSources.LinePhoto).ToListAsync();

    private Task<ReceiptPhotoUsage?> UsageAsync(AppUser? who = null)
        => S.Db.ReceiptPhotoUsages.AsNoTracking().SingleOrDefaultAsync(u => u.UserId == (who ?? User).Id && u.UsageDate == Today);

    [Test]
    public async Task Confirm_WritesOneLinePhotoRecord_AndClearsCard()
    {
        var d = await NewDraftAsync(CardDecision(invoice: "AB12345678"));
        Assert.That((await RowAsync(d.Id)).Status, Is.EqualTo(ReceiptDraftStatus.Pending));

        var r = await S.Drafts.ConfirmAsync(User.Id, d.Id, 1, false);
        Assert.That(r.Outcome, Is.EqualTo(DraftActionOutcome.Confirmed), r.Message);
        Assert.That(r.Message, Does.StartWith("已記一筆").And.Contain("-$85").And.Contain("【現金】"));

        var rec = (await PhotoRecordsAsync()).Single();
        var row = await RowAsync(d.Id);
        var usage = await UsageAsync();
        Assert.Multiple(() =>
        {
            Assert.That((rec.Amount, rec.InvoiceNumber, rec.Note, rec.RecordDate, rec.AccountId), Is.EqualTo((85, "AB12345678", "全家 美式咖啡", Today, _cash)));
            Assert.That(r.Record!.InvoiceNumber, Is.EqualTo("AB12345678"), "本人看得到發票號碼");
            Assert.That((row.Status, row.RecordId), Is.EqualTo((ReceiptDraftStatus.Confirmed, (Guid?)rec.Id)));
            Assert.That(new object?[] { row.Amount, row.Note, row.Merchant, row.InvoiceNumber, row.MainCategoryId, row.AccountId, row.RecordDate },
                Is.All.Null, "確認後清空內容（D121）");
            Assert.That((usage!.Cards, usage.Confirmed, usage.QrUsed, usage.InputTokens, usage.OutputTokens), Is.EqualTo((1, 1, 1, 6000L, 700L)));
            Assert.That(usage.Photos, Is.EqualTo(0), "建卡片不扣額度（額度在下載前扣）");
        });

        var hist = await new ChatHistory(S.Db).LoadAsync(User.Id, ChatService.ChannelLine);
        Assert.That(hist.Select(m => m.Content.ToJsonString()), Has.Some.Contain(rec.Id.ToString()), "對話上下文記下紀錄 id（D122）");

        var again = await S.Drafts.ConfirmAsync(User.Id, d.Id, 1, false);
        Assert.That((again.Outcome, again.Message), Is.EqualTo((DraftActionOutcome.AlreadyConfirmed, ReceiptTexts.AlreadyConfirmed)));
        Assert.That(await PhotoRecordsAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Confirm_ThreeConcurrentPresses_OnlyOneRecord()
    {
        var d = await NewDraftAsync();
        await using var s2 = new Services(Tdb, S.Clock.UtcNow);
        await using var s3 = new Services(Tdb, S.Clock.UtcNow);
        var results = await Task.WhenAll(
            S.Drafts.ConfirmAsync(User.Id, d.Id, 1, false),
            s2.Drafts.ConfirmAsync(User.Id, d.Id, 1, false),
            s3.Drafts.ConfirmAsync(User.Id, d.Id, 1, true));
        Assert.Multiple(async () =>
        {
            Assert.That(results.Count(x => x.Outcome == DraftActionOutcome.Confirmed), Is.EqualTo(1));
            Assert.That(results.Count(x => x.Outcome == DraftActionOutcome.AlreadyConfirmed), Is.EqualTo(2));
            Assert.That(await PhotoRecordsAsync(), Has.Count.EqualTo(1));
            Assert.That((await UsageAsync())!.Confirmed, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Confirm_StaleRevision_Expired_OtherUser()
    {
        var d = await NewDraftAsync();
        var up = await S.Drafts.UpdateAsync(User.Id, d.Id, new DraftPatch { Amount = 350 });
        Assert.That((up.Ok, up.ShowCard, up.Draft!.Revision, up.Draft.Amount), Is.EqualTo((true, true, 2, (int?)350)));

        Assert.That((await S.Drafts.ConfirmAsync(User.Id, d.Id, 1, false)).Outcome, Is.EqualTo(DraftActionOutcome.Stale));
        Assert.That((await S.Drafts.ConfirmAsync(Admin.Id, d.Id, 2, false)).Outcome, Is.EqualTo(DraftActionOutcome.Gone), "別人的卡片當作不存在");
        Assert.That((await S.Drafts.CancelAsync(Admin.Id, d.Id, null)).Outcome, Is.EqualTo(DraftActionOutcome.Gone));

        S.Clock.UtcNow = S.Clock.UtcNow.AddHours(24);
        var r = await S.Drafts.ConfirmAsync(User.Id, d.Id, 2, false);
        Assert.That((r.Outcome, r.Message), Is.EqualTo((DraftActionOutcome.Expired, ReceiptTexts.Expired)));
        var row = await RowAsync(d.Id);
        Assert.That((row.Status, row.Amount, row.Note), Is.EqualTo((ReceiptDraftStatus.Expired, (int?)null, (string?)null)));
        Assert.That(await PhotoRecordsAsync(), Is.Empty);
    }

    [Test]
    public async Task ExpireOpen_ClosesOnlyExpiredOpenCards()
    {
        var old = await NewDraftAsync();
        S.Clock.UtcNow = S.Clock.UtcNow.AddHours(23);
        var fresh = await NewDraftAsync(); // 建卡片時順便把本人過期的關掉（此時 old 還沒過期）
        S.Clock.UtcNow = S.Clock.UtcNow.AddHours(2);
        var open = await S.Drafts.ListOpenAsync(User.Id);
        Assert.That(open.Select(x => x.Id), Is.EqualTo(new[] { fresh.Id }));
        Assert.That((await RowAsync(old.Id)).Status, Is.EqualTo(ReceiptDraftStatus.Expired));
    }

    [Test]
    public async Task DuplicateInvoice_WarnsOnCreate_AndOnConfirm_ForceRecords()
    {
        var first = await NewDraftAsync(CardDecision(invoice: "AB12345678"));
        var second = await NewDraftAsync(CardDecision(invoice: "AB12345678")); // 第一張還沒確認：還不算重複
        Assert.That((await S.Drafts.ConfirmAsync(User.Id, first.Id, 1, false)).Outcome, Is.EqualTo(DraftActionOutcome.Confirmed));

        var created = await S.Drafts.CreateAsync(User.Id, "990001", CardDecision(invoice: "AB12345678"), Today, 0, 0);
        Assert.That(created.Duplicate, Is.Not.Null, "建卡片時就提醒");
        Assert.That(created.Duplicate!.Amount, Is.EqualTo(85));

        var r = await S.Drafts.ConfirmAsync(User.Id, second.Id, 1, false);
        Assert.That(r.Outcome, Is.EqualTo(DraftActionOutcome.Duplicate));
        Assert.That(r.Message, Does.Contain("AB12345678"));
        Assert.That((r.NewCard!.Revision, r.NewCard.DuplicateWarning), Is.EqualTo((2, r.NewCard.DuplicateWarning)));
        Assert.That(r.NewCard.DuplicateWarning, Is.Not.Null);
        Assert.That(await PhotoRecordsAsync(), Has.Count.EqualTo(1));

        var forced = await S.Drafts.ConfirmAsync(User.Id, second.Id, 2, true);
        Assert.That(forced.Outcome, Is.EqualTo(DraftActionOutcome.Confirmed));
        Assert.That(await PhotoRecordsAsync(), Has.Count.EqualTo(2));

        // 刪到垃圾桶的不算重複
        foreach (var rec in await PhotoRecordsAsync()) await S.Records.SoftDeleteAsync(User.Id, rec.Id, RecordSources.WebForm);
        S.Db.ClearTracker();
        Assert.That(await S.Drafts.FindDuplicateAsync(User.Id, "AB12345678"), Is.Null);
    }

    [Test]
    public async Task Confirm_CategoryOrAccountDisabled_ShowsNewCard_ThenRecords()
    {
        var d = await NewDraftAsync(CardDecision(account: _card));
        await S.Categories.SetMainActiveAsync(Admin.Id, _expMain, false);
        await S.Accounts.SetActiveAsync(User.Id, _card, false);
        S.Db.ClearTracker();

        var r = await S.Drafts.ConfirmAsync(User.Id, d.Id, 1, false);
        Assert.That(r.Outcome, Is.EqualTo(DraftActionOutcome.Changed));
        Assert.That(r.Message, Does.Contain("主分類「現金」已停用").And.Contain("信用卡"));
        Assert.That((r.NewCard!.Revision, r.NewCard.MainName, r.NewCard.MainDefaulted), Is.EqualTo((2, "轉帳", true)));
        Assert.That(await PhotoRecordsAsync(), Is.Empty, "分類變了不直接記（D120）");

        var ok = await S.Drafts.ConfirmAsync(User.Id, d.Id, 2, false);
        Assert.That(ok.Outcome, Is.EqualTo(DraftActionOutcome.Confirmed), ok.Message);
        var rec = (await PhotoRecordsAsync()).Single();
        Assert.That((rec.MainCategoryId, rec.AccountId), Is.EqualTo((_expMain2, _cash)));
    }

    [Test]
    public async Task Cancel_ThenConfirm_AndCancelAfterConfirm()
    {
        var d = await NewDraftAsync();
        var c = await S.Drafts.CancelAsync(User.Id, d.Id, 1);
        Assert.That((c.Outcome, c.Message), Is.EqualTo((DraftActionOutcome.Cancelled, ReceiptTexts.Cancelled)));
        Assert.That((await S.Drafts.ConfirmAsync(User.Id, d.Id, 1, false)).Outcome, Is.EqualTo(DraftActionOutcome.AlreadyCancelled));
        var row = await RowAsync(d.Id);
        Assert.That((row.Status, row.Note), Is.EqualTo((ReceiptDraftStatus.Cancelled, (string?)null)));

        var d2 = await NewDraftAsync();
        await S.Drafts.ConfirmAsync(User.Id, d2.Id, 1, false);
        var late = await S.Drafts.CancelAsync(User.Id, d2.Id, 1);
        Assert.That((late.Outcome, late.Message), Is.EqualTo((DraftActionOutcome.AlreadyConfirmed, ReceiptTexts.CancelAfterConfirm)));
        Assert.That((await UsageAsync())!.Cancelled, Is.EqualTo(1));
    }

    [Test]
    public async Task AskAmount_NotReadyUntilAmountGiven()
    {
        var d = await NewDraftAsync(CardDecision(amount: null, outcome: DecisionOutcome.AskAmount,
            candidates: [new AmountCandidate { Amount = 500, Label = "總計" }, new AmountCandidate { Amount = 450, Label = "折扣後" }]));
        var row = await RowAsync(d.Id);
        Assert.That((row.Status, row.Amount, row.AmountCandidates), Is.EqualTo((ReceiptDraftStatus.AskAmount, (int?)null, row.AmountCandidates)));
        Assert.That(ReceiptDraftService.Candidates(row.AmountCandidates).Select(x => x.Amount), Is.EqualTo(new[] { 500L, 450L }));
        Assert.That((await S.Drafts.ConfirmAsync(User.Id, d.Id, 1, false)).Outcome, Is.EqualTo(DraftActionOutcome.NotReady));

        var up = await S.Drafts.UpdateAsync(User.Id, d.Id, new DraftPatch { Amount = 450 });
        Assert.That((up.ShowCard, up.Draft!.Status, up.Draft.Revision), Is.EqualTo((true, ReceiptDraftStatus.Pending, 2)));
        Assert.That((await RowAsync(d.Id)).AmountCandidates, Is.Null);
        Assert.That((await S.Drafts.ConfirmAsync(User.Id, d.Id, 2, false)).Outcome, Is.EqualTo(DraftActionOutcome.Confirmed));
        Assert.That((await UsageAsync())!.Asked, Is.EqualTo(1));
    }

    [Test]
    public async Task Update_RejectsBadValues_AndClosedCards()
    {
        var d = await NewDraftAsync();
        await S.Accounts.SetActiveAsync(User.Id, _card, false);
        S.Db.ClearTracker();
        var bad = await S.Drafts.UpdateAsync(User.Id, d.Id, new DraftPatch { AccountId = _card });
        Assert.That(bad.Error, Is.EqualTo("帳戶已停用，請問要記到哪個帳戶？"));
        var income = await S.MainIdAsync(TxnType.Income, "現金");
        Assert.That((await S.Drafts.UpdateAsync(User.Id, d.Id, new DraftPatch { MainCategoryId = income })).Ok, Is.False, "只能用支出分類");
        Assert.That((await S.Drafts.UpdateAsync(User.Id, d.Id, new DraftPatch { Amount = 0 })).Ok, Is.False);
        Assert.That((await RowAsync(d.Id)).Revision, Is.EqualTo(1), "失敗不改版本");

        var same = await S.Drafts.UpdateAsync(User.Id, d.Id, new DraftPatch { Amount = 85 });
        Assert.That(same.Draft!.Revision, Is.EqualTo(1), "內容沒變不改版本");

        await S.Drafts.CancelAsync(User.Id, d.Id, null);
        Assert.That((await S.Drafts.UpdateAsync(User.Id, d.Id, new DraftPatch { Amount = 90 })).Error, Does.Contain("已取消"));
        Assert.That((await S.Drafts.UpdateAsync(Admin.Id, d.Id, new DraftPatch { Amount = 90 })).Error, Is.EqualTo("找不到這張卡片"));
    }

    [Test]
    public async Task Create_SameLineMessageTwice_SecondIsIgnored()
    {
        var a = await S.Drafts.CreateAsync(User.Id, "777", CardDecision(), Today, 0, 0);
        var b = await S.Drafts.CreateAsync(User.Id, "777", CardDecision(), Today, 0, 0);
        Assert.That((a.Draft is not null, b.Draft, b.DuplicateMessage), Is.EqualTo((true, (ReceiptDraft?)null, true)));
        Assert.That(await S.Db.ReceiptDrafts.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task DailyLimit_ConcurrentConsume_StopsExactlyAtLimit_RefundGivesBack()
    {
        const int limit = 5;
        var svcs = Enumerable.Range(0, 8).Select(_ => new Services(Tdb, S.Clock.UtcNow)).ToList();
        try
        {
            var ok = await Task.WhenAll(svcs.Select(s => s.ReceiptUsage.TryConsumeAsync(User.Id, Today, limit)));
            Assert.That(ok.Count(x => x), Is.EqualTo(limit));
        }
        finally
        {
            foreach (var s in svcs) await s.DisposeAsync();
        }

        Assert.That((await UsageAsync())!.Photos, Is.EqualTo(limit));
        await S.ReceiptUsage.RefundAsync(User.Id, Today);
        var u = await UsageAsync();
        Assert.That((u!.Photos, u.Failed), Is.EqualTo((limit - 1, 1)));
        Assert.That(await S.ReceiptUsage.TryConsumeAsync(User.Id, Today, limit), Is.True);
        Assert.That(await S.ReceiptUsage.TryConsumeAsync(User.Id, Today, limit), Is.False);
        Assert.That(await S.ReceiptUsage.TryConsumeAsync(Admin.Id, Today, limit), Is.True, "上限每人計算");
        Assert.That(await S.ReceiptUsage.TryConsumeAsync(User.Id, Today.AddDays(1), limit), Is.True, "隔天重算");
    }

    [Test]
    public async Task PurgeEverything_RemovesExpiredDraftsAndOldUsage()
    {
        var keep = await NewDraftAsync();
        await S.ReceiptUsage.AddAsync(User.Id, Today.AddDays(-401), new UsageDelta { Cards = 1 });
        await S.ReceiptUsage.AddAsync(User.Id, Today.AddDays(-399), new UsageDelta { Cards = 1 });
        S.Clock.UtcNow = S.Clock.UtcNow.AddHours(25);
        var gone = await NewDraftAsync(); // 此時 keep 已過期（建卡片時改成 expired），gone 還沒過期

        var r = await S.Records.PurgeEverythingAsync();
        Assert.That(r.ReceiptDrafts, Is.EqualTo(1));
        Assert.That(r.ReceiptUsageRows, Is.EqualTo(1));
        Assert.That(await S.Db.ReceiptDrafts.Select(x => x.Id).ToListAsync(), Is.EqualTo(new[] { gone.Id }));
        Assert.That(keep.Id, Is.Not.EqualTo(gone.Id));
    }

    [Test]
    public async Task DeleteSelf_RemovesDraftsAndUsage()
    {
        await NewDraftAsync();
        await S.ReceiptUsage.TryConsumeAsync(User.Id, Today, 30);
        var adminCash = (await S.Accounts.ListAsync(Admin.Id)).Single(a => a.IsDefault).Id;
        await NewDraftAsync(CardDecision(account: adminCash), Admin);
        S.Db.ClearTracker();
        var res = await new UserDeletionService(S.Db, NullLogger<UserDeletionService>.Instance).DeleteSelfAsync(User.Id);
        Assert.That(res, Is.Not.Null);
        Assert.That(await S.Db.ReceiptDrafts.CountAsync(x => x.UserId == User.Id), Is.EqualTo(0));
        Assert.That(await S.Db.ReceiptPhotoUsages.CountAsync(x => x.UserId == User.Id), Is.EqualTo(0));
        Assert.That(await S.Db.ReceiptDrafts.CountAsync(x => x.UserId == Admin.Id), Is.EqualTo(1), "別人的不動");
    }

    [Test]
    public void InvoiceNumber_OnlyForLinePhotoSource()
    {
        Assert.That(async () => await S.Records.CreateAsync(User.Id, new RecordCreate
        {
            Amount = 10, Type = TxnType.Expense, Date = Today, InvoiceNumber = "AB12345678",
        }, RecordSources.WebForm), Throws.InstanceOf<InvalidOperationException>());
        Assert.That(async () => await S.Records.CreateAsync(User.Id, new RecordCreate
        {
            Amount = 10, Type = TxnType.Expense, Date = Today, InvoiceNumber = "ab12345678",
        }, RecordSources.LinePhoto), Throws.InstanceOf<InvalidOperationException>());
    }

    [Test]
    public void ChatHistory_RejectsImageContent()
    {
        var img = new JsonArray(new JsonObject { ["type"] = "image", ["source"] = new JsonObject { ["type"] = "base64", ["data"] = "xx" } });
        Assert.That(async () => await new ChatHistory(S.Db).AppendAsync(User.Id, ChatService.ChannelLine, [new StoredMessage("user", img, "turn")]),
            Throws.InstanceOf<InvalidOperationException>());
    }

    // ───────────── 打字修正（2.4、4.5）─────────────

    [Test]
    public async Task Chat_TypedCorrection_UpdatesCard_DoesNotRecord()
    {
        var d = await NewDraftAsync();
        var claude = new ScriptedClaude(
            ToolUse("t1", "update_receipt_draft", new JsonObject { ["draft_id"] = $"{d.Id:N}", ["amount"] = 350, ["main_category"] = "轉帳" }),
            EndTurn("已幫你改好卡片，請按確認記帳"));
        var r = await S.ChatWithDrafts(claude).HandleAsync(User, ChatService.ChannelLine, "金額是 350，改成轉帳");

        var sys = claude.Requests[0]["system"]!.ToJsonString();
        var tools = claude.Requests[0]["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Multiple(async () =>
        {
            Assert.That(sys, Does.Contain($"draft_id={d.Id:N}"), "開著的卡片列在系統提示");
            Assert.That(tools, Does.Contain("update_receipt_draft").And.Contain("cancel_receipt_draft"));
            Assert.That(r.UpdatedDrafts, Has.Count.EqualTo(1));
            Assert.That((r.UpdatedDrafts[0].Amount, r.UpdatedDrafts[0].Revision, r.UpdatedDrafts[0].MainName), Is.EqualTo((350, 2, "轉帳")));
            Assert.That(r.AddedRecords, Is.Empty);
            Assert.That(await PhotoRecordsAsync(), Is.Empty, "打字修正不入帳");
        });
    }

    [Test]
    public async Task Chat_TypedCancel_AndWebChannelHasNoDraftTools()
    {
        var d = await NewDraftAsync();
        var claude = new ScriptedClaude(
            ToolUse("t1", "cancel_receipt_draft", new JsonObject { ["draft_id"] = $"{d.Id:N}" }),
            EndTurn("已取消"));
        await S.ChatWithDrafts(claude).HandleAsync(User, ChatService.ChannelLine, "剛剛那張不要了");
        Assert.That((await RowAsync(d.Id)).Status, Is.EqualTo(ReceiptDraftStatus.Cancelled));

        var web = new ScriptedClaude(EndTurn("好"));
        await S.ChatWithDrafts(web).HandleAsync(User, ChatService.ChannelWeb, "你好");
        var names = web.Requests[0]["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>());
        Assert.That(names, Does.Not.Contain("update_receipt_draft"));
    }
}
