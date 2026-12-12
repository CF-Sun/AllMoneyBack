using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Receipts;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Tests.Shared;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Tests;

/// <summary>
/// [QA] 收據照片記帳（US-56～64，V008）補強測試：Dev 測試沒有涵蓋的邊界、畸形 QR、個資過濾缺口、確認／修改併發、跨使用者。
/// 標 Category("KnownDefect") + Explicit 的是已確認的缺陷重現測試（修好後拿掉 Explicit），與 QaTests.cs 慣例相同。
/// 純函式測試不需要資料庫；資料庫測試需要 AMB_TEST_PG。
/// </summary>
public class QaReceiptPureTests
{
    private static readonly DateOnly Today = new(2026, 12, 10);

    private static string Left(string invoice = "AB12345678", string roc = "1151210", long total = 85, string tail = "ydXZt4LAN1UHN/j1juVcRA==:**********:1:1:1:美式咖啡:1:85:")
        => $"{invoice}{roc}1234{0:X8}{total:X8}0000000012345678{tail}";

    // ───────────── 電子發票 QR（SA 5.3）邊界 ─────────────

    [TestCase("1151210", true, TestName = "QA-QR-01 今天可用")]
    [TestCase("1151211", false, TestName = "QA-QR-02 明天（未來）不可用")]
    [TestCase("1141105", true, TestName = "QA-QR-03 剛好往前 400 天可用")]
    [TestCase("1141104", false, TestName = "QA-QR-04 往前 401 天不可用")]
    [TestCase("1150230", false, TestName = "QA-QR-05 不存在的日期 2/30")]
    [TestCase("1151310", false, TestName = "QA-QR-06 月份 13")]
    [TestCase("1151200", false, TestName = "QA-QR-07 日 00")]
    public void Qr_DateWindow(string roc, bool ok)
        => Assert.That(EInvoiceQr.Parse(Left(roc: roc), Today) is not null, Is.EqualTo(ok));

    [TestCase(0L, false, TestName = "QA-QR-08 總計 0 不可用")]
    [TestCase(1L, true, TestName = "QA-QR-09 總計 1")]
    [TestCase(99_999_999L, true, TestName = "QA-QR-10 總計上限")]
    [TestCase(100_000_000L, false, TestName = "QA-QR-11 超過上限")]
    [TestCase(0xFFFFFFFFL, false, TestName = "QA-QR-12 十六進位最大值")]
    public void Qr_TotalBounds(long total, bool ok)
        => Assert.That(EInvoiceQr.Parse(Left(total: total), Today) is not null, Is.EqualTo(ok));

    [Test]
    public void Qr_ShapeRejections()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EInvoiceQr.Parse(Left(invoice: "ab12345678"), Today), Is.Null, "小寫字軌");
            Assert.That(EInvoiceQr.Parse(Left(invoice: "A123456789"), Today), Is.Null, "只有 1 個英文字母");
            Assert.That(EInvoiceQr.Parse(Left()[..76], Today), Is.Null, "長度 76");
            Assert.That(EInvoiceQr.Parse("**" + Left(), Today), Is.Null, "右方 QR");
            Assert.That(EInvoiceQr.Parse("", Today), Is.Null);
            Assert.That(EInvoiceQr.Parse(null, Today), Is.Null);
            Assert.That(EInvoiceQr.Parse(" " + Left(), Today), Is.Null, "前面多空白");
            Assert.That(EInvoiceQr.Parse(Left().Replace("12345678AAAA", "1234567ZAAAA"), Today), Is.Not.Null.Or.Null, "賣方統編欄非數字：不拋例外即可");
            var lower = EInvoiceQr.Parse(Left().Remove(29, 8).Insert(29, "0000005f"), Today);
            Assert.That(lower?.Total, Is.EqualTo(95), "十六進位小寫");
        });
    }

    /// <summary>\d 在 .NET 會比對 Unicode 數字（例如阿拉伯-印度數字），int.Parse 隨即拋 FormatException：畸形 QR 應當作「沒解到」，不是讓整張照片走例外路徑。</summary>
    [Test, Category("KnownDefect")] // BUG-P01（SA v1.1 D137 已修：正規表示式改 [0-9]，轉換失敗回 null）
    public void Qr_UnicodeDigitsInDate_ReturnsNullNotThrow()
    {
        var evil = Left(roc: "١١٥١٢١٠"); // 阿拉伯-印度數字 7 位
        Assert.That(() => EInvoiceQr.Parse(evil, Today), Throws.Nothing);
        Assert.That(EInvoiceQr.Parse(evil, Today), Is.Null);
    }

    [Test]
    public void Qr_Pick_SameInvoiceTwiceIsOne_DifferentIsMultiple_RightQrIgnored()
    {
        var a = Left();
        var b = Left(invoice: "CD87654321", roc: "1151209", total: 120);
        Assert.Multiple(() =>
        {
            Assert.That(EInvoiceQr.Pick([a, a, "**ABCDEF"], Today).Data!.InvoiceNumber, Is.EqualTo("AB12345678"));
            Assert.That(EInvoiceQr.Pick([a, b], Today), Is.EqualTo(new QrResult(null, true)));
            Assert.That(EInvoiceQr.Pick(["hello", "https://example.com/?x=1", "**x"], Today), Is.EqualTo(QrResult.None));
            Assert.That(EInvoiceQr.Pick(null, Today), Is.EqualTo(QrResult.None));
            Assert.That(EInvoiceQr.Pick([a, "garbage-" + a[..40]], Today).Data, Is.Not.Null, "垃圾 QR 不影響真的那張");
        });
    }

    // ───────────── 判讀決策（SA 5.2）邊界 ─────────────

    private static readonly CategoryTree Tree = new(
    [
        new MainCategoryDto(1, "expense", "餐飲", 10, true, [new SubCategoryDto(11, "早餐", 10, true)]),
        new MainCategoryDto(2, "expense", "交通", 20, true, []),
        new MainCategoryDto(4, "income", "薪資", 10, true, []),
    ]);

    private static readonly IReadOnlyList<FundAccount> Accounts =
    [
        new() { Id = 7, UserId = 1, Name = "現金", IsActive = true, IsDefault = true, SortOrder = 10 },
    ];

    private static RecognitionData Data(string kind = "receipt", string status = "clear", long? total = 85, IEnumerable<(long, string)>? cands = null,
        string? date = "2026-12-09", string? main = "餐飲") => new()
    {
        Kind = kind, Currency = "TWD", AmountStatus = status, TotalAmount = total, TotalLabel = "總計",
        AmountCandidates = (cands ?? (total is { } t ? [(t, "總計")] : [])).Select(c => new AmountCandidate { Amount = c.Item1, Label = c.Item2 }).ToList(),
        Date = date, Merchant = "全家", Items = ["咖啡"], ItemCount = 1, InvoiceNumber = null, PaymentMethod = null, Account = null, MainCategory = main, SubCategory = null,
    };

    private static Decision Decide(RecognitionData d) => ReceiptDecision.Decide(d, QrResult.None, Tree, Accounts, 7, Today);

    [Test]
    public void Decide_AmountBoundaries()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Decide(Data(total: 1)).Outcome, Is.EqualTo(DecisionOutcome.Card));
            Assert.That(Decide(Data(total: 99_999_999)).Outcome, Is.EqualTo(DecisionOutcome.Card));
            Assert.That(Decide(Data(total: 100_000_000)).Outcome, Is.EqualTo(DecisionOutcome.Reject));
            Assert.That(Decide(Data(total: -85)).Outcome, Is.EqualTo(DecisionOutcome.Reject));
            Assert.That(Decide(Data(total: 0)).Reply, Is.EqualTo(ReceiptTexts.ZeroAmount));
            Assert.That(Decide(Data(status: "ambiguous", total: null, cands: [(1280, "應付")])).Outcome, Is.EqualTo(DecisionOutcome.Reject), "只有一個候選且不是 clear");
            Assert.That(Decide(Data(status: "unreadable", total: 85)).Outcome, Is.EqualTo(DecisionOutcome.Reject), "unreadable 即使有金額也不出卡片");
        });
    }

    [Test]
    public void Decide_AskAmount_CandidateHandling()
    {
        var d = Decide(Data(status: "ambiguous", total: null, cands:
            [(100, "a"), (100, "dup"), (-5, "neg"), (0, "zero"), (200, "b"), (300, "c"), (400, "d"), (500, "e"), (600, "f"), (700, "g")]));
        Assert.That(d.Outcome, Is.EqualTo(DecisionOutcome.AskAmount));
        Assert.That(d.Content!.Candidates!.Select(c => c.Amount), Is.EqualTo(new long[] { 100, 200, 300, 400, 500 }), "去重、排除非正數、最多 5 個");
        Assert.That(d.Reply, Does.Not.Contain("-$5").And.Not.Contain("$0"));
    }

    [Test]
    public void Decide_UnpaidBill_WithSecondCandidate_AsksAmountNotPaid()
        => Assert.That(Decide(Data(kind: "unpaid_bill", total: 1234, cands: [(1234, "應繳"), (1300, "逾期")])).Outcome, Is.EqualTo(DecisionOutcome.AskAmount));

    [Test]
    public void Decide_LongCandidateLabel_IsTrimmedAndCleaned()
    {
        var d = Decide(Data(status: "ambiguous", total: null, cands: [(100, new string('字', 80)), (200, "卡號 1234")]));
        Assert.That(d.Outcome, Is.EqualTo(DecisionOutcome.AskAmount));
        Assert.That(d.Content!.Candidates!.All(c => c.Label.Length <= 10), Is.True);
    }

    [Test]
    public void Decide_FutureDate_UsesToday_AndFlagsNoDate()
    {
        var d = Decide(Data(date: "2026-12-11"));
        Assert.That((d.Content!.Date, d.Content.DateOnReceipt), Is.EqualTo((Today, false)));
        d = Decide(Data(date: "2026/12/09"));
        Assert.That(d.Content!.DateOnReceipt, Is.False, "非 yyyy-MM-dd 格式視為沒有日期");
        d = Decide(Data(date: "2026-02-30"));
        Assert.That(d.Content!.DateOnReceipt, Is.False);
    }

    [Test]
    public void Decide_IncomeMainCategoryFromClaude_FallsBackToFirstExpense()
    {
        var d = Decide(Data(main: "薪資"));
        Assert.That((d.Content!.MainCategoryId, d.Content.MainDefaulted), Is.EqualTo((1, true)));
    }

    // ───────────── 備註與個資（SA 5.1）─────────────

    [TestCase("0912-345-678", TestName = "QA-PII-01 手機（連字號）")]
    [TestCase("0912 345 678", TestName = "QA-PII-02 手機（空白）")]
    [TestCase("訂單 20261210123456", TestName = "QA-PII-03 長數字")]
    [TestCase("a.b+c@example.co.uk", TestName = "QA-PII-04 Email")]
    [TestCase("會員 A123", TestName = "QA-PII-05 敏感字眼整段拿掉")]
    public void Note_PersonalDataNeverSurvives(string item)
    {
        var note = ReceiptNoteBuilder.Build("全家", [item, "咖啡"], 2, false, null, null);
        Assert.That(note, Does.Not.Match(@"\d{6}|@|0912|會員"));
        Assert.That(note, Does.StartWith("全家"));
    }

    /// <summary>手機條碼載具（/ 開頭 7 碼英數）沒有「載具」字眼也沒有長數字：目前會原樣進備註。提示詞要求 Claude 不輸出，程式層無防線。</summary>
    [Test, Category("KnownDefect")] // BUG-P02（SA v1.1 D138 已修：ReceiptNoteBuilder.Clean 刪除手機條碼載具片段）
    public void Note_MobileBarcodeCarrier_IsFiltered()
    {
        var note = ReceiptNoteBuilder.Build("全家", ["/AB12+C5", "咖啡"], 2, false, null, null);
        Assert.That(note, Does.Not.Contain("/AB12+C5"));
    }

    [Test]
    public void Note_LengthCaps()
    {
        var note = ReceiptNoteBuilder.Build(new string('店', 50), [new string('品', 80), new string('項', 80), new string('目', 80), "x"], 9, false, null, null);
        Assert.That(note.Length, Is.LessThanOrEqualTo(ReceiptNoteBuilder.MaxNoteLength));
        Assert.That(ReceiptNoteBuilder.Merchant(new string('店', 50))!.Length, Is.EqualTo(ReceiptNoteBuilder.MaxMerchantLength));
    }

    // ───────────── 按鈕資料（SA 4.2）─────────────

    [TestCase("rcpt|c|ABCDEFABCDEFABCDEFABCDEFABCDEFAB|1", false, TestName = "QA-PB-01 大寫十六進位")]
    [TestCase("rcpt|c|0123456789abcdef0123456789abcdef|0", false, TestName = "QA-PB-02 版本 0")]
    [TestCase("rcpt|c|0123456789abcdef0123456789abcdef|100", false, TestName = "QA-PB-03 版本三位數")]
    [TestCase("rcpt|c|0123456789abcdef0123456789abcdef|-1", false, TestName = "QA-PB-04 負版本")]
    [TestCase("rcpt|c|0123456789abcdef0123456789abcdef|50", true, TestName = "QA-PB-05 版本上限 50")]
    [TestCase("rcpt|f|0123456789abcdef0123456789abcdef|1", true, TestName = "QA-PB-06 仍要記帳")]
    [TestCase("rcpt|c|0123456789abcdef0123456789abcdef|1|extra", false, TestName = "QA-PB-07 多餘欄位")]
    [TestCase("rcpt|c|0123456789abcdef0123456789abcdef", false, TestName = "QA-PB-08 少欄位")]
    [TestCase("RCPT|c|0123456789abcdef0123456789abcdef|1", false, TestName = "QA-PB-09 前綴大寫")]
    public void Postback_Parse(string data, bool ok)
        => Assert.That(ReceiptPostback.TryParse(data, out _, out _, out _), Is.EqualTo(ok));
}

/// <summary>[QA] 收據照片記帳資料庫層補強（併發、跨使用者、狀態機）。需要 AMB_TEST_PG。今天＝2026-12-15（台北）。</summary>
public class QaReceiptDbTests : QaBase
{
    private static readonly DateOnly Today = new(2026, 12, 15);
    private int _cash;
    private int _expMain;
    private int _msg;

    [SetUp]
    public async Task SetUpRefs()
    {
        _cash = (await S.Accounts.ListAsync(User.Id)).Single(a => a.IsDefault).Id;
        _expMain = await S.MainIdAsync(TxnType.Expense, "現金");
    }

    private Decision Card(int amount = 85, string? invoice = null) => new(DecisionOutcome.Card, null, new DraftContent
    {
        Amount = amount, Date = Today, DateOnReceipt = true, MainCategoryId = _expMain, AccountId = _cash,
        Merchant = "全家", Note = "全家 美式咖啡", InvoiceNumber = invoice, FromQr = invoice is not null,
    }, invoice is not null, false, "card");

    private async Task<ReceiptDraft> NewAsync(AppUser? who = null, int amount = 85, string? invoice = null)
    {
        var r = await S.Drafts.CreateAsync((who ?? User).Id, $"{700000 + ++_msg}", Card(amount, invoice), Today, 1000, 100);
        return r.Draft!;
    }

    /// <summary>US-56：同一時間「按確認」與「打字改金額」。不論誰先到，紀錄的內容一定是「使用者按的那一版卡片」，不會記到使用者沒看過的金額。</summary>
    [Test]
    public async Task Confirm_RacingWithTypedCorrection_NeverRecordsUnseenAmount()
    {
        for (var i = 0; i < 12; i++)
        {
            var d = await NewAsync();
            await using var s2 = new Services(Tdb, S.Clock.UtcNow);
            var confirm = S.Drafts.ConfirmAsync(User.Id, d.Id, 1, false);
            var update = s2.Drafts.UpdateAsync(User.Id, d.Id, new DraftPatch { Amount = 350 });
            await Task.WhenAll(confirm, update);
            var c = await confirm;
            var u = await update;
            var recs = await S.Db.Records.AsNoTracking().Where(r => r.Source == RecordSources.LinePhoto && r.Note == "全家 美式咖啡").ToListAsync();
            S.Db.ChangeTracker.Clear();
            if (c.Outcome == DraftActionOutcome.Confirmed)
            {
                Assert.That(recs.Count(r => r.Amount == 350), Is.Zero, $"第 {i} 輪：確認先到，紀錄必須是 85");
                Assert.That(u.Ok, Is.False, "確認後不能再改卡片");
            }
            else
            {
                Assert.That(c.Outcome, Is.EqualTo(DraftActionOutcome.Stale), $"第 {i} 輪：改先到，舊版本的確認必須作廢");
                Assert.That(u.Ok, Is.True);
            }

            await S.Db.Records.Where(r => r.Source == RecordSources.LinePhoto).ExecuteDeleteAsync();
        }
    }

    [Test]
    public async Task FindDuplicate_IsPerUser_AndIgnoresTrash()
    {
        var mine = await NewAsync(User, invoice: "AB12345678");
        Assert.That((await S.Drafts.ConfirmAsync(User.Id, mine.Id, 1, false)).Outcome, Is.EqualTo(DraftActionOutcome.Confirmed));
        Assert.That(await S.Drafts.FindDuplicateAsync(Admin.Id, "AB12345678"), Is.Null, "別人記過同一張發票不算重複");
        Assert.That(await S.Drafts.FindDuplicateAsync(User.Id, "AB12345678"), Is.Not.Null);
        Assert.That(await S.Drafts.FindDuplicateAsync(User.Id, null), Is.Null);

        var rec = await S.Db.Records.SingleAsync(r => r.InvoiceNumber == "AB12345678");
        await S.Records.SoftDeleteAsync(User.Id, rec.Id, AuditSources.Web);
        Assert.That(await S.Drafts.FindDuplicateAsync(User.Id, "AB12345678"), Is.Null, "垃圾桶中的不提醒");
    }

    [Test]
    public async Task Update_OnClosedOrForeignCard_IsRejected_AndDoesNotChangeAnything()
    {
        var d = await NewAsync();
        Assert.That((await S.Drafts.UpdateAsync(Admin.Id, d.Id, new DraftPatch { Amount = 1 })).Ok, Is.False, "別人的卡片");
        Assert.That((await S.Drafts.CancelAsync(User.Id, d.Id, 1)).Outcome, Is.EqualTo(DraftActionOutcome.Cancelled));
        var up = await S.Drafts.UpdateAsync(User.Id, d.Id, new DraftPatch { Amount = 1 });
        Assert.That(up.Ok, Is.False);
        Assert.That((await S.Drafts.ConfirmAsync(User.Id, d.Id, 1, false)).Outcome, Is.EqualTo(DraftActionOutcome.AlreadyCancelled));
        Assert.That(await S.Db.Records.CountAsync(r => r.Source == RecordSources.LinePhoto), Is.Zero);
    }

    [Test]
    public async Task Revision_CapAt50_StopsFurtherEdits_ButCardStillConfirmable()
    {
        var d = await NewAsync();
        for (var i = 0; i < 60; i++)
        {
            var r = await S.Drafts.UpdateAsync(User.Id, d.Id, new DraftPatch { Amount = 100 + i });
            if (!r.Ok) break;
        }

        S.Db.ChangeTracker.Clear();
        var row = await S.Db.ReceiptDrafts.AsNoTracking().SingleAsync(x => x.Id == d.Id);
        Assert.That(row.Revision, Is.LessThanOrEqualTo((short)ReceiptDraftService.MaxRevision));
        var c = await S.Drafts.ConfirmAsync(User.Id, d.Id, row.Revision, false);
        Assert.That(c.Outcome, Is.EqualTo(DraftActionOutcome.Confirmed), "改到上限後，最後一版仍可確認");
    }

    [Test]
    public async Task Create_ManyOpenCards_AllListedOnlyForOwner()
    {
        for (var i = 0; i < 12; i++) await NewAsync();
        var adminCash = (await S.Accounts.ListAsync(Admin.Id)).Single(a => a.IsDefault).Id;
        var other = Card();
        await S.Drafts.CreateAsync(Admin.Id, "799999", other with { Content = other.Content! with { AccountId = adminCash } }, Today, 1, 1);
        var mine = await S.Drafts.ListOpenAsync(User.Id, 50);
        Assert.That(mine, Has.Count.EqualTo(12));
        Assert.That(mine.All(x => x.UserId == User.Id), Is.True);
    }

    [Test]
    public async Task DailyUsage_RefundNeverGoesNegative()
    {
        await S.ReceiptUsage.RefundAsync(User.Id, Today);
        await S.ReceiptUsage.RefundAsync(User.Id, Today);
        Assert.That(await S.ReceiptUsage.TryConsumeAsync(User.Id, Today, 1), Is.True);
        Assert.That(await S.ReceiptUsage.TryConsumeAsync(User.Id, Today, 1), Is.False);
        await S.ReceiptUsage.RefundAsync(User.Id, Today);
        await S.ReceiptUsage.RefundAsync(User.Id, Today);
        var u = await S.Db.ReceiptPhotoUsages.AsNoTracking().SingleAsync(x => x.UserId == User.Id && x.UsageDate == Today);
        Assert.That(u.Photos, Is.GreaterThanOrEqualTo(0));
        Assert.That(await S.ReceiptUsage.TryConsumeAsync(User.Id, Today, 0), Is.False, "上限 0＝關閉");
    }
}
