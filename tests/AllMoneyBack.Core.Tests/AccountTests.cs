using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NUnit.Framework.Constraints;

namespace AllMoneyBack.Core.Tests;

/// <summary>子帳戶（US-27～US-33，SA 子帳戶規格第 9 節 T-01～T-31）的服務層測試</summary>
public class AccountTests : QaBase
{
    private static readonly DateOnly Dec1 = new(2026, 12, 1);
    private static readonly DateOnly Dec31 = new(2026, 12, 31);

    private async Task<int> DefaultIdAsync(AppUser who) => (await S.Accounts.ListAsync(who.Id)).Single(a => a.IsDefault).Id;

    private async Task<RecordDto> AddToAsync(AppUser who, int amount, int? accountId, TxnType type = TxnType.Expense, DateOnly? date = null)
        => await S.Records.CreateAsync(who.Id, new RecordCreate
        {
            Amount = amount,
            Type = type,
            MainCategoryId = await S.MainIdAsync(type, "現金"),
            AccountId = accountId,
            Date = date ?? new DateOnly(2026, 12, 10),
        }, RecordSources.WebForm);

    private static IResolveConstraint Code(string code) => Throws.TypeOf<AppException>().With.Property("Code").EqualTo(code);

    // ===== 預設帳戶（US-28、US-33-3，T-07） =====

    [Test]
    public async Task Default_CreatedOnBootstrapAndApprove_NotDuplicatedOnReEnable()
    {
        var adminAccounts = await S.Accounts.SnapshotAsync(Admin.Id);
        var userAccounts = await S.Accounts.SnapshotAsync(User.Id);
        await S.Users.ChangeStatusAsync(Admin.Id, User.Id, UserAction.Disable);
        await S.Users.ChangeStatusAsync(Admin.Id, User.Id, UserAction.Enable);

        // 被拒絕後再核准，也會建立
        var later = await S.Users.SignInAsync("Ulater", "晚來", null);
        Assert.That(await S.Accounts.SnapshotAsync(later.Id), Is.Empty, "待開通不建帳戶");
        await S.Users.ChangeStatusAsync(Admin.Id, later.Id, UserAction.Reject);
        await S.Users.ChangeStatusAsync(Admin.Id, later.Id, UserAction.Approve);

        await Assert.MultipleAsync(async () =>
        {
            foreach (var list in new[] { adminAccounts, userAccounts, await S.Accounts.SnapshotAsync(later.Id) })
            {
                Assert.That(list, Has.Count.EqualTo(1));
                Assert.That(list[0].Name, Is.EqualTo("現金"));
                Assert.That(list[0].IsDefault && list[0].IsActive, Is.True);
                Assert.That(list[0].SortOrder, Is.EqualTo(10));
            }

            Assert.That(await S.Accounts.SnapshotAsync(User.Id), Has.Count.EqualTo(1), "重新啟用不多建");
            Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "ACCOUNT_AUTO_CREATE"), Is.EqualTo(3));
        });
    }

    [Test]
    public async Task Default_EnsureIsIdempotent_AndBackfillsWhenMissing()
    {
        // 維運腳本直接改狀態開通（X25）：GET /api/accounts 會補建
        var u = await S.Users.SignInAsync("Uscript", "腳本開通", null);
        await Tdb.ExecAsync($"UPDATE app_user SET status = 1 WHERE id = {u.Id}");
        var list = await S.Accounts.ListAsync(u.Id);
        Assert.That(await S.Accounts.EnsureDefaultAsync(u.Id, u.Id, AuditSources.Web), Is.False);
        Assert.That(list.Single().IsDefault, Is.True);
    }

    // ===== 帳戶維護（US-27，T-01～T-06） =====

    [Test]
    public async Task Create_AppendsToEnd_AndRejectsDuplicatesIncludingNfkcCaseAndInactive()
    {
        var post = await S.Accounts.CreateAsync(User.Id, "郵局");
        var abc = await S.Accounts.CreateAsync(User.Id, "ＡＢＣ"); // NFKC → ABC
        var old = await S.Accounts.CreateAsync(User.Id, "舊卡");
        await S.Accounts.SetActiveAsync(User.Id, old.Id, false);

        Assert.Multiple(() =>
        {
            Assert.That(post.SortOrder, Is.EqualTo(20));
            Assert.That(abc.Name, Is.EqualTo("ABC"));
            Assert.That(async () => await S.Accounts.CreateAsync(User.Id, "郵局"), Code(ErrorCodes.DuplicateName));
            Assert.That(async () => await S.Accounts.CreateAsync(User.Id, "abc"), Code(ErrorCodes.DuplicateName));
            Assert.That(async () => await S.Accounts.CreateAsync(User.Id, " 舊卡 "), Code(ErrorCodes.DuplicateName), "停用的也算");
            Assert.That(async () => await S.Accounts.RenameAsync(User.Id, post.Id, "abc"), Code(ErrorCodes.DuplicateName));
        });
        Assert.That((await S.Accounts.CreateAsync(Admin.Id, "郵局")).Name, Is.EqualTo("郵局"), "不同人可同名");
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("1234567890123456789012345678901")]
    [TestCase("郵\n局")]
    [TestCase("郵​局")]
    public void Create_InvalidName_Is400(string name)
        => Assert.That(async () => await S.Accounts.CreateAsync(User.Id, name), Code(ErrorCodes.ValidationFailed));

    [Test]
    public async Task Create_ScriptTagIsStoredLiterally()
        => Assert.That((await S.Accounts.CreateAsync(User.Id, "<script>")).Name, Is.EqualTo("<script>"));

    [Test]
    public async Task Disable_DefaultAccount_GivesIsDefaultOrLastActive()
    {
        var cash = await DefaultIdAsync(User);
        Assert.That(async () => await S.Accounts.SetActiveAsync(User.Id, cash, false), Code(ErrorCodes.LastActiveAccount));
        var post = await S.Accounts.CreateAsync(User.Id, "郵局");
        Assert.That(async () => await S.Accounts.SetActiveAsync(User.Id, cash, false), Code(ErrorCodes.AccountIsDefault));

        var disabled = await S.Accounts.SetActiveAsync(User.Id, post.Id, false);
        Assert.That(disabled.IsActive, Is.False);
        Assert.That(async () => await S.Accounts.SetDefaultAsync(User.Id, post.Id), Code(ErrorCodes.AccountInactive));
        var enabled = await S.Accounts.SetActiveAsync(User.Id, post.Id, true);
        Assert.That(enabled.IsActive, Is.True);
    }

    [Test]
    public async Task SetDefault_SwitchesExactlyOne_AndWritesAudit()
    {
        var cash = await DefaultIdAsync(User);
        var post = await S.Accounts.CreateAsync(User.Id, "郵局");
        var list = await S.Accounts.SetDefaultAsync(User.Id, post.Id);
        var again = await S.Accounts.SetDefaultAsync(User.Id, post.Id);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(list.Where(a => a.IsDefault).Select(a => a.Id), Is.EqualTo(new[] { post.Id }));
            Assert.That(again.Count(a => a.IsDefault), Is.EqualTo(1));
            Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "ACCOUNT_SET_DEFAULT"), Is.EqualTo(1), "已是預設不寫稽核");
            // 原本的預設現在可以停用
            Assert.That((await S.Accounts.SetActiveAsync(User.Id, cash, false)).IsActive, Is.False);
        });
    }

    [Test]
    public async Task Delete_UnusedOk_UsedOrTrashOnly409_Default422()
    {
        var unused = await S.Accounts.CreateAsync(User.Id, "沒用");
        var used = await S.Accounts.CreateAsync(User.Id, "有用");
        var trashOnly = await S.Accounts.CreateAsync(User.Id, "垃圾桶");
        await AddToAsync(User, 10, used.Id);
        var t = await AddToAsync(User, 20, trashOnly.Id);
        await S.Records.SoftDeleteAsync(User.Id, t.Id, RecordSources.WebForm);

        await S.Accounts.DeleteAsync(User.Id, unused.Id);
        Assert.Multiple(() =>
        {
            Assert.That(async () => await S.Accounts.DeleteAsync(User.Id, used.Id), Code(ErrorCodes.AccountInUse));
            Assert.That(async () => await S.Accounts.DeleteAsync(User.Id, trashOnly.Id), Code(ErrorCodes.AccountInUse));
        });
        var cash = await DefaultIdAsync(User);
        Assert.That(async () => await S.Accounts.DeleteAsync(User.Id, cash), Code(ErrorCodes.AccountIsDefault));
        var list = await S.Accounts.ListAsync(User.Id);
        Assert.That(list.Select(a => a.Name), Is.EqualTo(new[] { "現金", "有用", "垃圾桶" }));
        Assert.That(list.Single(a => a.Name == "垃圾桶").RecordCount, Is.EqualTo(1), "recordCount 含垃圾桶");
    }

    [Test]
    public async Task OthersAccount_Is404Everywhere_AndNotListed()
    {
        var adminPost = await S.Accounts.CreateAsync(Admin.Id, "主管理員的郵局");
        Assert.Multiple(() =>
        {
            Assert.That(async () => await S.Accounts.RenameAsync(User.Id, adminPost.Id, "偷改"), Code(ErrorCodes.NotFound));
            Assert.That(async () => await S.Accounts.SetActiveAsync(User.Id, adminPost.Id, false), Code(ErrorCodes.NotFound));
            Assert.That(async () => await S.Accounts.SetDefaultAsync(User.Id, adminPost.Id), Code(ErrorCodes.NotFound));
            Assert.That(async () => await S.Accounts.DeleteAsync(User.Id, adminPost.Id), Code(ErrorCodes.NotFound));
        });
        Assert.That((await S.Accounts.ListAsync(User.Id)).Select(a => a.Id), Does.Not.Contain(adminPost.Id));
        Assert.That((await S.Accounts.ListAsync(Admin.Id)).Single(a => a.Id == adminPost.Id).Name, Is.EqualTo("主管理員的郵局"), "資料不變");
    }

    [Test]
    public async Task Reorder_MustBeCompleteAndDistinct()
    {
        var cash = await DefaultIdAsync(User);
        var post = await S.Accounts.CreateAsync(User.Id, "郵局");
        var list = await S.Accounts.ReorderAsync(User.Id, [post.Id, cash]);
        Assert.That(list.Select(a => a.Name), Is.EqualTo(new[] { "郵局", "現金" }));
        Assert.Multiple(() =>
        {
            Assert.That(async () => await S.Accounts.ReorderAsync(User.Id, [post.Id]), Code(ErrorCodes.ValidationFailed));
            Assert.That(async () => await S.Accounts.ReorderAsync(User.Id, [post.Id, post.Id]), Code(ErrorCodes.ValidationFailed));
            Assert.That(async () => await S.Accounts.ReorderAsync(User.Id, null), Code(ErrorCodes.ValidationFailed));
        });
    }

    // ===== 資料庫層的保證（D33，T-13） =====

    [Test]
    public async Task Database_BlocksForeignAccount_SecondDefault_AndInactiveDefault()
    {
        var adminCash = await DefaultIdAsync(Admin);
        var rec = await AddAsync(User, 100);
        var userId = User.Id;
        Assert.Multiple(() =>
        {
            Assert.That(async () => await Tdb.ExecAsync($"UPDATE ledger_record SET account_id = {adminCash} WHERE id = '{rec.Id}'"),
                Throws.TypeOf<PostgresException>().With.Property("SqlState").EqualTo("23503"));
            Assert.That(async () => await Tdb.ExecAsync($"INSERT INTO fund_account (user_id, name, is_default) VALUES ({userId}, '第二個', true)"),
                Throws.TypeOf<PostgresException>().With.Property("SqlState").EqualTo("23505"));
            Assert.That(async () => await Tdb.ExecAsync($"UPDATE fund_account SET is_active = false WHERE user_id = {userId} AND is_default"),
                Throws.TypeOf<PostgresException>().With.Property("SqlState").EqualTo("23514"));
            Assert.That(async () => await Tdb.ExecAsync($"INSERT INTO fund_account (user_id, name) VALUES ({userId}, 'CASH'), ({userId}, 'cash')"),
                Throws.TypeOf<PostgresException>().With.Property("SqlState").EqualTo("23505"));
        });
    }

    // ===== 紀錄的帳戶（US-29，T-10～T-14） =====

    [Test]
    public async Task Record_DefaultsToDefaultAccount_AndRejectsForeignOrInactive()
    {
        var rec = await AddAsync(User, 100); // 沒指定帳戶 = 預設（對話用）
        var adminCash = await DefaultIdAsync(Admin);
        var old = await S.Accounts.CreateAsync(User.Id, "舊卡");
        await S.Accounts.SetActiveAsync(User.Id, old.Id, false);

        Assert.That(rec.Account.Name, Is.EqualTo("現金"));
        Assert.Multiple(() =>
        {
            Assert.That(async () => await AddToAsync(User, 1, adminCash), Code(ErrorCodes.AccountInvalid));
            Assert.That(async () => await AddToAsync(User, 1, 987_654), Code(ErrorCodes.AccountInvalid));
            Assert.That(async () => await AddToAsync(User, 1, old.Id), Code(ErrorCodes.AccountInactive));
        });
    }

    [Test]
    public async Task Record_UpdateKeepsInactiveOriginal_ButCannotSwitchBack()
    {
        var a = await S.Accounts.CreateAsync(User.Id, "A");
        var b = await S.Accounts.CreateAsync(User.Id, "B");
        var rec = await AddToAsync(User, 100, a.Id);
        await S.Accounts.SetActiveAsync(User.Id, a.Id, false);

        var (_, kept) = await S.Records.UpdateAsync(User.Id, rec.Id, new RecordPatch { Amount = 200, AccountId = a.Id }, RecordSources.WebForm);
        Assert.That(kept.Account, Is.EqualTo(new AccountRef(a.Id, "A", false)));
        var (before, moved) = await S.Records.UpdateAsync(User.Id, rec.Id, new RecordPatch { AccountId = b.Id }, RecordSources.WebForm);
        Assert.That(before.Account.Name, Is.EqualTo("A"));
        Assert.That(moved.Account.Name, Is.EqualTo("B"));
        Assert.That(async () => await S.Records.UpdateAsync(User.Id, rec.Id, new RecordPatch { AccountId = a.Id }, RecordSources.WebForm),
            Code(ErrorCodes.AccountInactive));
        var audit = await S.Db.AuditLogs.Where(x => x.Action == "RECORD_UPDATE").OrderBy(x => x.Id).LastAsync();
        Assert.That(audit.AfterData!.RootElement.GetProperty("account").GetProperty("name").GetString(), Is.EqualTo("B"), "稽核 DTO 自動帶帳戶");
    }

    [Test]
    public async Task Record_RestoreKeepsInactiveAccount()
    {
        var a = await S.Accounts.CreateAsync(User.Id, "A");
        var rec = await AddToAsync(User, 100, a.Id);
        await S.Records.SoftDeleteAsync(User.Id, rec.Id, RecordSources.WebForm);
        await S.Accounts.SetActiveAsync(User.Id, a.Id, false);
        var restored = await S.Records.RestoreAsync(User.Id, rec.Id);
        Assert.That(restored.Account, Is.EqualTo(new AccountRef(a.Id, "A", false)));
    }

    // ===== 篩選與統計（US-30、US-31，T-17～T-22） =====

    [Test]
    public async Task Filter_ListReportDashboardCsv_AgreeAndSumToAll()
    {
        var cash = await DefaultIdAsync(User);
        var post = await S.Accounts.CreateAsync(User.Id, "郵局");
        await AddToAsync(User, 100, cash, date: Dec1);
        await AddToAsync(User, 300, post.Id, date: new DateOnly(2026, 12, 2));
        await AddToAsync(User, 5000, post.Id, TxnType.Income, new DateOnly(2026, 12, 3));
        var trash = await AddToAsync(User, 999, post.Id);
        await S.Records.SoftDeleteAsync(User.Id, trash.Id, RecordSources.WebForm);
        await AddAsync(Admin, 777); // 別人的不算

        var list = await S.Records.SummarizeAsync(new RecordFilter { OwnerId = User.Id, AccountId = post.Id, From = Dec1, To = Dec31 });
        var report = await S.Reports.BuildAsync(User.Id, new ReportQuery(ReportScope.Me, null, Dec1, Dec31, post.Id));
        var dash = await S.Dashboard.BuildAsync(User.Id, Dec1, ReportScope.Me, null, post.Id);
        var csv = await S.Reports.BuildCsvAsync(User.Id, new ReportQuery(ReportScope.Me, null, Dec1, Dec31, post.Id));
        var cashReport = await S.Reports.BuildAsync(User.Id, new ReportQuery(ReportScope.Me, null, Dec1, Dec31, cash));
        var all = await S.Reports.BuildAsync(User.Id, new ReportQuery(ReportScope.Me, null, Dec1, Dec31));

        Assert.Multiple(() =>
        {
            Assert.That((list.Count, list.TotalExpense, list.TotalIncome), Is.EqualTo((2, 300L, 5000L)));
            Assert.That((report.Count, report.TotalExpense, report.TotalIncome), Is.EqualTo((2, 300L, 5000L)));
            Assert.That((dash.Totals.Count, dash.Totals.Expense, dash.Totals.Income), Is.EqualTo((2, 300L, 5000L)));
            Assert.That(report.Account, Is.EqualTo(new AccountRef(post.Id, "郵局", true)));
            Assert.That(dash.AccountId, Is.EqualTo(post.Id));
            Assert.That(csv.Split("\r\n"), Has.Length.EqualTo(3), "標題 + 2 筆");
            Assert.That(csv, Does.Contain(",郵局,"));
            Assert.That(cashReport.TotalExpense + report.TotalExpense, Is.EqualTo(all.TotalExpense), "各帳戶加總 = 全部帳戶（成功標準 3）");
            Assert.That(cashReport.TotalIncome + report.TotalIncome, Is.EqualTo(all.TotalIncome));
            Assert.That(ReportService.CsvFileName(new ReportQuery(ReportScope.Me, null, Dec1, Dec31, post.Id)),
                Is.EqualTo($"records_me_a{post.Id}_2026-12-01-2026-12-31.csv"));
        });
    }

    [Test]
    public async Task Filter_OnlySelfView_AndOnlyOwnAccount()
    {
        var mine = await DefaultIdAsync(User);
        var others = await DefaultIdAsync(Admin);
        Assert.Multiple(() =>
        {
            Assert.That(async () => await S.Reports.BuildAsync(User.Id, new ReportQuery(ReportScope.All, null, Dec1, Dec31, mine)),
                Throws.TypeOf<AppException>().With.Property("Message").EqualTo("只能篩選自己的帳戶"));
            Assert.That(async () => await S.Reports.BuildCsvAsync(User.Id, new ReportQuery(ReportScope.User, Admin.Id, Dec1, Dec31, mine)),
                Code(ErrorCodes.ValidationFailed));
            Assert.That(async () => await S.Dashboard.BuildAsync(User.Id, Dec1, ReportScope.All, null, mine), Code(ErrorCodes.ValidationFailed));
            Assert.That(async () => await S.Reports.BuildAsync(User.Id, new ReportQuery(ReportScope.Me, null, Dec1, Dec31, others)),
                Throws.TypeOf<AppException>().With.Property("Message").EqualTo("找不到該帳戶"));
            Assert.That(async () => await S.Reports.BuildAsync(User.Id, new ReportQuery(ReportScope.Me, null, Dec1, Dec31, 987_654)),
                Throws.TypeOf<AppException>().With.Property("Message").EqualTo("找不到該帳戶"), "不存在與別人的同一訊息");
        });
    }

    [Test]
    public async Task Filter_InactiveAccountAllowed()
    {
        var a = await S.Accounts.CreateAsync(User.Id, "舊卡");
        await AddToAsync(User, 50, a.Id, date: Dec1);
        await S.Accounts.SetActiveAsync(User.Id, a.Id, false);
        var r = await S.Reports.BuildAsync(User.Id, new ReportQuery(ReportScope.Me, null, Dec1, Dec31, a.Id));
        Assert.That(r.TotalExpense, Is.EqualTo(50));
    }

    [Test]
    public async Task Dashboard_BudgetUsesAllAccounts_WhenFilteredByAccount()
    {
        await S.Settings.UpdateAsync(User.Id, new SettingPatch(20_000, null, null));
        var post = await S.Accounts.CreateAsync(User.Id, "郵局");
        await AddToAsync(User, 12_000, null, date: Dec1);
        await AddToAsync(User, 3_000, post.Id, date: Dec1);
        var d = await S.Dashboard.BuildAsync(User.Id, Dec1, ReportScope.Me, null, post.Id);
        Assert.Multiple(() =>
        {
            Assert.That(d.Totals.Expense, Is.EqualTo(3_000));
            Assert.That(d.Budget!.Expense, Is.EqualTo(15_000));
            Assert.That(d.Budget.UsedPct, Is.EqualTo(75));
            Assert.That(d.Budget.Remaining, Is.EqualTo(5_000));
        });
    }

    // ===== 對話記帳（US-32，T-23～T-27） =====

    private async Task<ChatToolExecutor> ExecAsync()
        => new(User.Id, RecordSources.Line, await S.Categories.SnapshotAsync(), S.Records, S.Budget, await S.Accounts.SnapshotAsync(User.Id));

    [Test]
    public async Task Chat_AccountMatching_ExactNfkcCaseInsensitive_NoGuessing()
    {
        await S.Accounts.CreateAsync(User.Id, "郵局帳戶");
        await S.Accounts.CreateAsync(User.Id, "POST");
        var old = await S.Accounts.CreateAsync(User.Id, "舊卡");
        await S.Accounts.SetActiveAsync(User.Id, old.Id, false);
        var exec = await ExecAsync();

        var post = await exec.RunAsync("add_record", new JsonObject { ["amount"] = 100, ["account"] = "ｐｏｓｔ" });
        var none = await exec.RunAsync("add_record", new JsonObject { ["amount"] = 120 });
        var miss = await exec.RunAsync("add_record", new JsonObject { ["amount"] = 300, ["account"] = "郵局" });
        var card = await exec.RunAsync("add_record", new JsonObject { ["amount"] = 300, ["account"] = "信用卡" });
        var inactive = await exec.RunAsync("add_record", new JsonObject { ["amount"] = 500, ["account"] = "舊卡" });

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(post.IsError, Is.False);
            Assert.That(post.Added!.Account.Name, Is.EqualTo("POST"));
            Assert.That(JsonNode.Parse(post.Content)!["defaults_applied"]!["account"]!.GetValue<bool>(), Is.False);
            Assert.That(none.Added!.Account.Name, Is.EqualTo("現金"));
            Assert.That(JsonNode.Parse(none.Content)!["defaults_applied"]!["account"]!.GetValue<bool>(), Is.True);
            Assert.That(JsonNode.Parse(none.Content)!["record"]!["account"]!.GetValue<string>(), Is.EqualTo("現金"));
            Assert.That(miss.IsError, Is.True, "部分相符不自動帶入");
            Assert.That(miss.Content, Does.Contain("找不到帳戶「郵局」").And.Contain("你是指「郵局帳戶」嗎？").And.Contain("請問要記到哪個帳戶？"));
            Assert.That(card.Content, Does.Contain("找不到帳戶「信用卡」").And.Contain("現金、郵局帳戶、POST"));
            Assert.That(inactive.Content, Does.Contain("帳戶「舊卡」已停用"));
            Assert.That(await S.Db.Records.CountAsync(r => r.OwnerUserId == User.Id), Is.EqualTo(2), "反問的都沒寫入");
        });
    }

    [Test]
    public async Task Chat_UpdateAndQueryByAccount()
    {
        await S.Accounts.CreateAsync(User.Id, "郵局");
        var exec = await ExecAsync();
        var rec = (await exec.RunAsync("add_record", new JsonObject { ["amount"] = 100 })).Added!;
        await exec.RunAsync("add_record", new JsonObject { ["amount"] = 800, ["account"] = "郵局" });

        var upd = await exec.RunAsync("update_record", new JsonObject { ["id"] = rec.Id.ToString(), ["account"] = "郵局" });
        var q = JsonNode.Parse((await exec.RunAsync("query_records", new JsonObject { ["account"] = "郵局" })).Content)!;
        var qMissing = await exec.RunAsync("query_records", new JsonObject { ["account"] = "不存在" });

        Assert.Multiple(() =>
        {
            Assert.That(JsonNode.Parse(upd.Content)!["before"]!["account"]!.GetValue<string>(), Is.EqualTo("現金"));
            Assert.That(JsonNode.Parse(upd.Content)!["after"]!["account"]!.GetValue<string>(), Is.EqualTo("郵局"));
            Assert.That(q["count"]!.GetValue<int>(), Is.EqualTo(2));
            Assert.That(q["total_expense"]!.GetValue<long>(), Is.EqualTo(900));
            Assert.That(qMissing.IsError, Is.True);
        });
    }

    [Test]
    public async Task Chat_ReplyAlwaysMentionsAccount_ServerAppendsWhenMissing()
    {
        var claude = new FakeClaude(
            ToolUse("t1", "add_record", new JsonObject { ["amount"] = 120, ["note"] = "午餐" }),
            EndTurn("已記一筆：午餐 -$120"));
        var result = await S.Chat(claude).HandleAsync(User, ChatService.ChannelLine, "午餐120");
        var system = claude.Requests[0]["system"]!.GetValue<string>();
        var tools = claude.Requests[0]["tools"]!.AsArray();

        Assert.Multiple(() =>
        {
            Assert.That(result.Reply, Does.EndWith("已記到【現金】"));
            Assert.That(system, Does.Contain("- 現金（預設）").And.Contain("記到【郵局】"));
            var account = tools.Single(t => t!["name"]!.GetValue<string>() == "add_record")!["input_schema"]!["properties"]!["account"]!;
            Assert.That(account["enum"], Is.Null, "account 不設 enum（不自己猜）");
            Assert.That(ChatService.EnsureAccountMentioned("記到【現金】了", result.AddedRecords), Is.EqualTo("記到【現金】了"), "已提到就不補");
        });
    }

    [Test]
    public void Flex_HasAccountRowAfterSubCategory()
    {
        var dto = new RecordDto(Guid.NewGuid(), "2026-12-01", 120, "expense", new CategoryRef(1, "餐飲", true), new CategoryRef(2, "午餐", true),
            new AccountRef(3, "舊卡", false), "午餐", "line", new OwnerRef(1, "A", true), true, "1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        var rows = FlexBuilder.RecordCard("已記帳", dto)["contents"]!["body"]!["contents"]![2]!["contents"]!.AsArray()
            .Select(r => r!["contents"]![0]!["text"]!.GetValue<string>() + "=" + r["contents"]![1]!["text"]!.GetValue<string>()).ToList();
        Assert.That(rows, Is.EqualTo(new[] { "日期=2026-12-01", "形式=支出", "主分類=餐飲", "子分類=午餐", "帳戶=舊卡（已停用）", "備註=午餐" }));
    }

    [TestCase("ＡＢＣ", "abc")]
    [TestCase("  Post ", "post")]
    [TestCase("郵局", "郵局")]
    public void MatchKey_NfkcTrimLower(string input, string expected) => Assert.That(AccountService.MatchKey(input), Is.EqualTo(expected));
}

/// <summary>V004 資料轉換（T-28～T-30）：先停在 V003 放資料，再升到 V004 核對；最後測 Down 與重套</summary>
public class V004MigrationTests
{
    private const string V003 = "20261204024558_V003_CategoryTree";

    [Test]
    public async Task V004_CreatesDefaultAccounts_Backfills_AndDownKeepsMapping()
    {
        await using var tdb = await TestDatabase.CreateAsync(V003);
        await tdb.ExecAsync("""
            INSERT INTO app_user (line_user_id, display_name, role, status) VALUES
              ('Uowner', '主', 1, 1), ('Uactive', '開通', 2, 1), ('Udisabled', '停用', 2, 2), ('Upending', '待開通', 2, 0), ('Urejected', '拒絕', 2, 3);
            INSERT INTO txn_main_category (txn_type, name, sort_order) VALUES (1, '餐飲', 10), (2, '薪資', 10);
            INSERT INTO ledger_record (owner_user_id, record_date, amount, txn_type, main_category_id, deleted_at)
            SELECT u.id, DATE '2026-12-01', v.amount, v.t, m.id, CASE WHEN v.trash THEN now() END
              FROM (VALUES ('Uowner', 100, 1, false), ('Uowner', 5000, 2, false), ('Uactive', 200, 1, false),
                           ('Uactive', 300, 1, true), ('Udisabled', 400, 1, false)) AS v(who, amount, t, trash)
              JOIN app_user u ON u.line_user_id = v.who
              JOIN txn_main_category m ON m.txn_type = v.t;
            INSERT INTO chat_message (user_id, channel, role, content, kind)
            SELECT id, 'line', 'user', '"hi"'::jsonb, 'turn' FROM app_user WHERE line_user_id = 'Uactive';
            """);
        const string groups = "SELECT string_agg(k, ',' ORDER BY k) FROM (SELECT owner_user_id || ':' || (deleted_at IS NOT NULL) || ':' || txn_type || ':' || count(*) || ':' || sum(amount) AS k FROM ledger_record GROUP BY owner_user_id, deleted_at IS NOT NULL, txn_type) x";
        var before = await tdb.ScalarAsync(groups);

        await tdb.MigrateToAsync(null);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await tdb.ScalarAsync(groups), Is.EqualTo(before), "每人筆數與金額不變");
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM ledger_record WHERE account_id IS NULL"), Is.EqualTo(0L));
            Assert.That(await tdb.ScalarAsync("SELECT string_agg(u.line_user_id, ',' ORDER BY u.id) FROM fund_account a JOIN app_user u ON u.id = a.user_id WHERE a.is_default AND a.name = '現金'"),
                Is.EqualTo("Uowner,Uactive,Udisabled"), "待開通與已拒絕者沒有帳戶");
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM ledger_record r JOIN fund_account a ON a.id = r.account_id AND a.user_id = r.owner_user_id AND a.is_default"), Is.EqualTo(5L));
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM chat_message"), Is.EqualTo(0L), "D36：對話上下文清空");
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM audit_log WHERE action = 'ACCOUNT_CONVERT' AND before_data IS NOT NULL"), Is.EqualTo(1L));
        });

        // 使用者自己多建帳戶並改掛，回復後對應留在 zz_v004_*
        await tdb.ExecAsync("""
            INSERT INTO fund_account (user_id, name, sort_order) SELECT id, '郵局', 20 FROM app_user WHERE line_user_id = 'Uactive';
            UPDATE ledger_record r SET account_id = a.id FROM fund_account a WHERE a.user_id = r.owner_user_id AND a.name = '郵局';
            """);
        await tdb.MigrateToAsync(V003);
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await tdb.ScalarAsync("SELECT to_regclass('fund_account') IS NULL"), Is.True);
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM information_schema.columns WHERE table_name = 'ledger_record' AND column_name = 'account_id'"), Is.EqualTo(0L));
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM zz_v004_fund_account"), Is.EqualTo(4L));
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM zz_v004_record_account r JOIN zz_v004_fund_account a ON a.id = r.account_id WHERE a.name = '郵局'"), Is.EqualTo(2L));
            Assert.That(await tdb.ScalarAsync(groups), Is.EqualTo(before));
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM audit_log WHERE action = 'ACCOUNT_ROLLBACK'"), Is.EqualTo(1L));
        });

        // 重新套用：從每人一個「現金」重新開始
        await tdb.MigrateToAsync(null);
        Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM fund_account"), Is.EqualTo(3L));
    }

    [Test]
    public async Task V004_RollsBackWhenVerificationFails()
    {
        await using var tdb = await TestDatabase.CreateAsync(V003);
        // 用 RULE 讓回填的 UPDATE 不生效 → 紀錄沒有帳戶 → 驗證失敗，整個 Migration 回滾（T-29）
        await tdb.ExecAsync("""
            INSERT INTO app_user (line_user_id, display_name, role, status) VALUES ('Uowner', '主', 1, 1);
            INSERT INTO txn_main_category (txn_type, name, sort_order) VALUES (1, '餐飲', 10);
            INSERT INTO ledger_record (owner_user_id, record_date, amount, txn_type, main_category_id)
            SELECT u.id, DATE '2026-12-01', 100, 1, m.id FROM app_user u, txn_main_category m;
            CREATE RULE zz_skip_backfill AS ON UPDATE TO ledger_record DO INSTEAD NOTHING;
            """);

        Assert.That(async () => await tdb.MigrateToAsync(null), Throws.TypeOf<PostgresException>().With.Property("MessageText").Contains("V004 驗證失敗"));
        Assert.Multiple(async () =>
        {
            Assert.That(await tdb.ScalarAsync("SELECT to_regclass('fund_account') IS NULL"), Is.True, "回滾後仍是 V003 結構");
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM information_schema.columns WHERE table_name = 'ledger_record' AND column_name = 'account_id'"), Is.EqualTo(0L));
        });
    }
}
