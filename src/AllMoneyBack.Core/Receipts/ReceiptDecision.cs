using System.Globalization;
using System.Text.Json;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;

namespace AllMoneyBack.Core.Receipts;

public enum DecisionOutcome
{
    /// <summary>出確認卡片（pending）</summary>
    Card,
    /// <summary>反問金額（ask_amount），不出按鈕</summary>
    AskAmount,
    /// <summary>反問是否已繳（ask_paid），不出按鈕</summary>
    AskPaid,
    /// <summary>不記帳，回說明文字</summary>
    Reject,
}

/// <summary>要寫進 receipt_draft 的內容（開著的卡片）</summary>
public sealed record DraftContent
{
    public int? Amount { get; init; }
    public IReadOnlyList<AmountCandidate>? Candidates { get; init; }
    public DateOnly Date { get; init; }
    public bool DateOnReceipt { get; init; }
    public int MainCategoryId { get; init; }
    public bool MainDefaulted { get; init; }
    public int? SubCategoryId { get; init; }
    public int AccountId { get; init; }
    public bool AccountDefaulted { get; init; }
    public string? Merchant { get; init; }
    public string Note { get; init; } = "";
    public string? InvoiceNumber { get; init; }
    public bool FromQr { get; init; }

    public string? CandidatesJson => Candidates is null
        ? null
        : JsonSerializer.Serialize(Candidates.Select(c => new { amount = c.Amount, label = c.Label }));
}

public sealed record Decision(DecisionOutcome Outcome, string? Reply, DraftContent? Content, bool QrUsed, bool QrMismatch, string LogOutcome);

/// <summary>
/// [新增] V008 判讀結果 → 出卡片、反問或拒絕（SA 收據照片 5.1、5.2、D114）。純函式：
/// Claude 只回報看到什麼，要不要出卡片由這裡判斷；金額沒把握時一律不出卡片。
/// </summary>
public static class ReceiptDecision
{
    public const int MaxAmount = RecordService.MaxAmount;
    public const int MaxCandidates = 5;

    public static Decision Decide(RecognitionData d, QrResult qr, CategoryTree tree, IReadOnlyList<FundAccount> accounts, int defaultAccountId, DateOnly today)
    {
        // 第 2 條：兩個以上不同發票號碼的 QR，或一張照片多張單據
        if (qr.Multiple || (qr.Data is null && d.Kind == "multiple_receipts"))
            return Reject(ReceiptTexts.MultipleReceipts, "rejected:multiple");

        // 沒有任何啟用的支出主分類 → 不出卡片（5.1 主分類）
        var mains = tree.ActiveMains(TxnType.Expense).ToList();
        if (mains.Count == 0) return Reject(ReceiptTexts.NoCategory, "rejected:no_category");

        // 第 1 條：QR 解得出 → 金額、日期、發票號碼以 QR 為準（D115），即使 Claude 判斷不是單據
        if (qr.Data is { } q)
        {
            var mismatch = d.TotalAmount is { } t && t != q.Total;
            var content = Fields(d, tree, mains, accounts, defaultAccountId, today) with
            {
                Amount = q.Total,
                Date = q.Date,
                DateOnReceipt = true,
                InvoiceNumber = q.InvoiceNumber,
                FromQr = true,
                Note = ReceiptNoteBuilder.Build(d.Merchant, d.Items, d.ItemCount, false, d.PaymentMethod, q.InvoiceNumber),
            };
            return new Decision(DecisionOutcome.Card, null, content, true, mismatch, "card");
        }

        switch (d.Kind)
        {
            case "not_receipt": return Reject(ReceiptTexts.NotReceipt, "rejected:not_receipt");
            case "refund_or_income": return Reject(ReceiptTexts.RefundOrIncome, "rejected:refund");
        }

        if (d.Currency == "foreign") return Reject(ReceiptTexts.Foreign, "rejected:foreign");

        // 第 6 條：金額清楚＝clear、1～99,999,999、沒有第二個不同的候選金額
        var total = d.TotalAmount;
        var others = d.AmountCandidates.Select(c => c.Amount).Where(a => a != total).Distinct().Count();
        if (d.AmountStatus == "clear" && total == 0) return Reject(ReceiptTexts.ZeroAmount, "rejected:zero");
        if (d.AmountStatus == "clear" && total is >= 1 and <= MaxAmount && others == 0)
        {
            var content = Fields(d, tree, mains, accounts, defaultAccountId, today) with { Amount = (int)total.Value };
            if (d.Kind == "unpaid_bill")
            {
                // 未繳帳單一律用今天（繳費日），使用者可打字改
                content = content with { Date = today, DateOnReceipt = true };
                return new Decision(DecisionOutcome.AskPaid, ReceiptTexts.AskPaid(content.Merchant, content.Amount!.Value), content, false, false, "ask_paid");
            }

            return new Decision(DecisionOutcome.Card, null, content, false, false, "card");
        }

        // 第 7 條：2～5 個合法候選 → 反問金額
        var candidates = d.AmountCandidates
            .Where(c => c.Amount is >= 1 and <= MaxAmount)
            .GroupBy(c => c.Amount).Select(g => g.First())
            .ToList();
        if (total is >= 1 and <= MaxAmount && candidates.All(c => c.Amount != total))
            candidates.Insert(0, new AmountCandidate { Amount = total.Value, Label = d.TotalLabel ?? "總計" });
        if (candidates.Count >= 2)
        {
            var top = candidates.Take(MaxCandidates).Select(c => new AmountCandidate { Amount = c.Amount, Label = Trim(c.Label, 10) }).ToList();
            var content = Fields(d, tree, mains, accounts, defaultAccountId, today) with { Amount = null, Candidates = top };
            return new Decision(DecisionOutcome.AskAmount, ReceiptTexts.AskAmount(top), content, false, false, "ask_amount");
        }

        // 第 8 條：其他（unreadable、null、只有一個候選但不是 clear、金額超出範圍）
        return Reject(ReceiptTexts.Unreadable, "rejected:unreadable");
    }

    private static Decision Reject(string text, string log) => new(DecisionOutcome.Reject, text, null, false, false, log);

    /// <summary>5.1：日期、主分類、子分類、帳戶、店家、備註、發票號碼（QR 以外的來源）</summary>
    private static DraftContent Fields(RecognitionData d, CategoryTree tree, List<MainCategoryDto> mains, IReadOnlyList<FundAccount> accounts,
        int defaultAccountId, DateOnly today)
    {
        // 日期：合法且不晚於今天才採用；否則今天並註明
        var hasDate = DateOnly.TryParseExact(d.Date ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date <= today;

        // 主分類：與啟用中的支出主分類同名（去空白、不分大小寫）→ 採用；否則支出排序第一的啟用主分類
        var main = d.MainCategory is { } mn ? mains.FirstOrDefault(m => NameEq(m.Name, mn)) : null;
        var mainDefaulted = main is null;
        SubCategoryDto? sub = null;
        if (main is not null && d.SubCategory is { } sn)
            sub = CategoryTree.SelectableSubs(main).FirstOrDefault(s => NameEq(s.Name, sn));
        else if (main is null && d.SubCategory is { } sn2)
        {
            // Claude 沒給（或給錯）主分類，但子分類在啟用支出主分類中只有一個同名 → 連主分類一起採用
            var hits = mains.SelectMany(m => CategoryTree.SelectableSubs(m).Where(s => NameEq(s.Name, sn2)).Select(s => (m, s))).ToList();
            if (hits.Count == 1)
            {
                (main, sub) = hits[0];
                mainDefaulted = false;
            }
        }

        main ??= mains[0];

        // 帳戶：與本人啟用中的帳戶名稱相同 → 採用；否則預設帳戶
        var acct = d.Account is { } an
            ? accounts.FirstOrDefault(a => a.IsActive && AccountService.MatchKey(a.Name) == AccountService.MatchKey(an))
            : null;

        var invoice = d.InvoiceNumber?.Trim().ToUpperInvariant();
        return new DraftContent
        {
            Date = hasDate ? date : today,
            DateOnReceipt = hasDate,
            MainCategoryId = main.Id,
            MainDefaulted = mainDefaulted,
            SubCategoryId = sub?.Id,
            AccountId = acct?.Id ?? defaultAccountId,
            AccountDefaulted = acct is null,
            Merchant = ReceiptNoteBuilder.Merchant(d.Merchant),
            Note = ReceiptNoteBuilder.Build(d.Merchant, d.Items, d.ItemCount, d.Kind == "payment_screenshot", d.PaymentMethod, null),
            InvoiceNumber = EInvoiceQr.IsInvoiceNumber(invoice) ? invoice : null,
        };
    }

    private static string Trim(string s, int max)
    {
        var t = ReceiptNoteBuilder.Clean(s) ?? "";
        return t.Length > max ? t[..max] : t;
    }

    private static bool NameEq(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

/// <summary>[新增] V008 回覆文字（SA 收據照片 5.11），一律台灣用語</summary>
public static class ReceiptTexts
{
    public const string Disabled = "目前僅支援文字訊息記帳。";
    public const string Unsupported = "目前支援文字與照片記帳。";
    public const string ExternalImage = "這張照片無法讀取，請直接從手機相簿傳照片。";
    public const string TooManyInSet = "一次最多處理 10 張，其餘請分批再傳。";
    public const string Busy = "目前照片較多，這張沒有處理，請稍後再傳一次。";
    public const string Gone = "這張照片已無法取得，請重新傳一次。";
    public const string Unreadable = "看不清楚總金額，請重拍，或直接打字告訴我（例：全家 85）。";
    public const string BadImage = "無法讀取這張照片，請改傳一般照片（10 MB 以內）。";
    public const string SystemError = "暫時無法辨識這張照片，沒有記帳，請稍後再傳一次。";
    public const string Refusal = "這張照片無法辨識，請改用文字記帳（例：全家 85）。";
    public const string NotReceipt = "這張看起來不是收據或發票，目前只能用單據照片記帳。";
    public const string MultipleReceipts = "一張照片請只拍一張單據，這張沒有記帳。";
    public const string Foreign = "目前只支援新台幣，請用文字告訴我台幣金額。";
    public const string RefundOrIncome = "這張看起來是退款／收入單據，請用文字記帳。";
    public const string ZeroAmount = "這張的實付金額是 0 元，不需要記帳。";
    public const string NoCategory = "目前沒有可用的支出分類，請管理員先到分類維護頁新增，這張沒有記帳。";
    public const string RateLimited = "訊息太頻繁，請稍後再試";

    public const string AlreadyConfirmed = "這張已經記過了。";
    public const string AlreadyCancelled = "這張已經取消了。";
    public const string Expired = "這張已過期，請重新傳照片。";
    public const string Stale = "這張已更新，請按最新的卡片。";
    public const string CardGone = "這張卡片已失效，請重新傳照片。";
    public const string NotReady = "這張還沒確定金額，請先回覆金額。";
    public const string Cancelled = "已取消，這張沒有記帳。";
    public const string CancelAfterConfirm = "這張已經記過了，要刪除請說「刪掉剛剛那筆」。";
    public const string DbError = "暫時無法處理，這張沒有記帳，請稍後再按一次。";
    public const string Retry = "卡片上的分類或帳戶剛被修改，請再按一次。";

    public static string DailyLimit(int n) => $"今天的照片記帳已達 {n} 張上限，明天再傳，或改用文字記帳（例：全家 85）。";

    public static string AskAmount(IEnumerable<AmountCandidate> c)
        => $"看到幾個金額：{string.Join("、", c.Select(x => string.IsNullOrEmpty(x.Label) ? FlexBuilder.Money(x.Amount) : $"{FlexBuilder.Money(x.Amount)}（{x.Label}）"))}，請回覆實付金額，例如「是 {c.First().Amount.ToString("#,0", CultureInfo.InvariantCulture)}」。";

    public static string AskPaid(string? merchant, int amount)
        => $"{(string.IsNullOrEmpty(merchant) ? "" : merchant + " ")}{FlexBuilder.Money(amount)} 這張已經繳了嗎？繳了的話回我「已繳」就幫你記。";

    public static string Duplicate(string invoice, DateOnly date, string? note, int amount)
    {
        var n = string.IsNullOrEmpty(note) ? "" : (note.Length > 10 ? note[..10] : note) + " ";
        return $"⚠ 這張發票 {invoice} 已在 {date.Month}/{date.Day} 記過（{n}{FlexBuilder.Money(amount)}）";
    }
}
