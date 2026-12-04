using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Tests.Shared;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Tests;

/// <summary>首頁儀表板（US-16～18）、管理員角色（US-25～26）的服務層測試</summary>
public class DashboardAndRoleTests : QaBase
{
    // ===== 管理員角色（T-25～T-30） =====

    [Test]
    public async Task Role_OwnerAssignsAndRevokesManager_WithAudit()
    {
        var dto = await S.Users.ChangeRoleAsync(Admin.Id, User.Id, UserRole.Manager);
        var again = await S.Users.ChangeRoleAsync(Admin.Id, User.Id, UserRole.Manager); // 冪等
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(dto.Role, Is.EqualTo("manager"));
            Assert.That(dto.RoleLabel, Is.EqualTo("管理員"));
            Assert.That(again.Role, Is.EqualTo("manager"));
            Assert.That((await S.Users.FindAsync(User.Id))!.CanManageCategories, Is.True);
            Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "USER_ROLE_CHANGE"), Is.EqualTo(1), "同角色重送不另寫稽核");
        });

        var back = await S.Users.ChangeRoleAsync(Admin.Id, User.Id, UserRole.User);
        Assert.That(back.Role, Is.EqualTo("user"));
        Assert.That((await S.Users.FindAsync(User.Id))!.CanManageCategories, Is.False);
    }

    [Test]
    public async Task Role_CannotChangeOwner_PendingUser_OrMissingUser()
    {
        var pending = await S.Users.SignInAsync("Upending", "待開通", null);
        Assert.Multiple(() =>
        {
            Assert.That(async () => await S.Users.ChangeRoleAsync(Admin.Id, Admin.Id, UserRole.Manager),
                Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.CannotChangeSelf));
            Assert.That(async () => await S.Users.ChangeRoleAsync(Admin.Id, pending.Id, UserRole.Manager),
                Throws.TypeOf<AppException>().With.Property("HttpStatus").EqualTo(409));
            Assert.That(async () => await S.Users.ChangeRoleAsync(Admin.Id, 999_999, UserRole.Manager),
                Throws.TypeOf<AppException>().With.Property("HttpStatus").EqualTo(404));
            Assert.That(async () => await S.Users.ChangeRoleAsync(Admin.Id, User.Id, UserRole.Owner),
                Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ValidationFailed));
        });
    }

    [TestCase("manager", true, UserRole.Manager)]
    [TestCase(" USER ", true, UserRole.User)]
    [TestCase("owner", false, UserRole.User)]
    [TestCase("admin", false, UserRole.User)]
    [TestCase(null, false, UserRole.User)]
    public void Role_ParseAssignable(string? s, bool ok, UserRole expected)
    {
        Assert.That(UserService.TryParseAssignableRole(s, out var r), Is.EqualTo(ok));
        if (ok) Assert.That(r, Is.EqualTo(expected));
    }

    [Test]
    public async Task Role_DisabledManager_LosesCategoryPermission()
    {
        await S.Users.ChangeRoleAsync(Admin.Id, User.Id, UserRole.Manager);
        await S.Users.ChangeStatusAsync(Admin.Id, User.Id, UserAction.Disable);
        var u = (await S.Users.FindAsync(User.Id))!;
        Assert.That(u.CanManageCategories, Is.False);
        Assert.That(u.Role, Is.EqualTo(UserRole.Manager), "停用不改角色，重新啟用後仍是管理員");
    }

    // ===== 儀表板（T-1～T-9） =====

    [Test]
    public async Task Dashboard_TotalsMatchReport_AndPieSortedByAmount()
    {
        await AddAsync(User, 100, date: new DateOnly(2026, 12, 1));
        await AddAsync(User, 300, main: "轉帳", date: new DateOnly(2026, 12, 2));
        await AddAsync(User, 5000, TxnType.Income, date: new DateOnly(2026, 12, 3));
        var trash = await AddAsync(User, 999, date: new DateOnly(2026, 12, 4));
        await S.Records.SoftDeleteAsync(User.Id, trash.Id, RecordSources.WebForm);
        await AddAsync(Admin, 70, date: new DateOnly(2026, 12, 5));

        var d = await S.Dashboard.BuildAsync(User.Id, new DateOnly(2026, 12, 1), ReportScope.Me, null);
        var r = await S.Reports.BuildAsync(User.Id, new ReportQuery(ReportScope.Me, null, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)));
        var all = await S.Dashboard.BuildAsync(User.Id, new DateOnly(2026, 12, 1), ReportScope.All, null);

        Assert.Multiple(() =>
        {
            Assert.That((d.Totals.Expense, d.Totals.Income, d.Totals.Net, d.Totals.Count), Is.EqualTo((400L, 5000L, 4600L, 3)));
            Assert.That((d.Totals.Expense, d.Totals.Income, d.Totals.Count), Is.EqualTo((r.TotalExpense, r.TotalIncome, r.Count)), "與報表同月份一致");
            Assert.That((d.Month, d.From, d.To, d.Scope), Is.EqualTo(("2026-12", "2026-12-01", "2026-12-31", "me")));
            Assert.That(d.Pie.Expense.Slices.Select(x => (x.Name, x.Amount, x.Pct)), Is.EqualTo(new[] { ("轉帳", 300L, 75.0), ("現金", 100L, 25.0) }));
            Assert.That(d.Pie.Income.Total, Is.EqualTo(5000));
            Assert.That(all.Totals.Expense, Is.EqualTo(470));
            Assert.That(all.Budget, Is.Null, "預算卡只有 scope=me");
        });
    }

    [Test]
    public async Task Dashboard_Budget_UsesCurrentBudget_AndNotSetWhenZero()
    {
        await AddAsync(User, 2500, date: new DateOnly(2026, 11, 3));
        var notSet = await S.Dashboard.BuildAsync(User.Id, new DateOnly(2026, 11, 1), ReportScope.Me, null);
        await S.Settings.UpdateAsync(User.Id, new SettingPatch(10000, null, null));
        var past = await S.Dashboard.BuildAsync(User.Id, new DateOnly(2026, 11, 1), ReportScope.Me, null);

        Assert.Multiple(() =>
        {
            Assert.That(notSet.Budget!.IsSet, Is.False);
            Assert.That(notSet.Budget.UsedPct, Is.Null);
            Assert.That(past.Budget!.IsSet, Is.True);
            Assert.That(past.Budget.UsedPct, Is.EqualTo(25.0));
            Assert.That(past.Budget.Remaining, Is.EqualTo(7500));
            Assert.That(past.Budget.Basis, Is.EqualTo("current"), "Q2：過去月份也用目前月預算");
        });
    }

    [Test]
    public async Task Dashboard_Trend_SixMonthsAcrossYear_ZeroFilled()
    {
        await AddAsync(User, 10, date: new DateOnly(2026, 9, 1));
        await AddAsync(User, 20, TxnType.Income, date: new DateOnly(2027, 1, 31));
        await AddAsync(User, 99, date: new DateOnly(2026, 7, 31)); // 範圍外
        var d = await S.Dashboard.BuildAsync(User.Id, new DateOnly(2027, 1, 1), ReportScope.Me, null);
        Assert.Multiple(() =>
        {
            Assert.That(d.Trend.Select(t => t.Month), Is.EqualTo(new[] { "2026-08", "2026-09", "2026-10", "2026-11", "2026-12", "2027-01" }));
            Assert.That(d.Trend[1].Expense, Is.EqualTo(10));
            Assert.That(d.Trend[5].Income, Is.EqualTo(20));
            Assert.That(d.Trend.Sum(t => t.Expense), Is.EqualTo(10));
        });
    }

    [Test]
    public async Task Dashboard_UserScope_RequiresListedUser_AndDefaultsToThisMonth()
    {
        Assert.That(async () => await S.Dashboard.BuildAsync(Admin.Id, null, ReportScope.User, null),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ValidationFailed));
        Assert.That(async () => await S.Dashboard.BuildAsync(Admin.Id, null, ReportScope.User, 987_654),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ValidationFailed));
        var ok = await S.Dashboard.BuildAsync(Admin.Id, null, ReportScope.User, User.Id);
        Assert.Multiple(() =>
        {
            Assert.That(ok.UserId, Is.EqualTo(User.Id));
            Assert.That(ok.Month, Is.EqualTo(S.Time.YearMonth));
            Assert.That(ok.Budget, Is.Null);
        });
    }

    [Test]
    public async Task Dashboard_InactiveMainCategory_StillShownWithFlag()
    {
        await AddAsync(User, 50, main: "轉帳", date: new DateOnly(2026, 12, 1));
        await S.Categories.SetMainActiveAsync(Admin.Id, await S.MainIdAsync(TxnType.Expense, "轉帳"), false);
        var d = await S.Dashboard.BuildAsync(User.Id, new DateOnly(2026, 12, 1), ReportScope.Me, null);
        var slice = d.Pie.Expense.Slices.Single();
        Assert.That((slice.Name, slice.IsActive), Is.EqualTo(("轉帳", false)));
    }

    // ===== 純邏輯 =====

    [TestCase("2026-12", 2026, 12)]
    [TestCase(" 2000-01 ", 2000, 1)]
    [TestCase("2100-12", 2100, 12)]
    public void ParseMonth_Accepts(string s, int y, int m)
        => Assert.That(DashboardService.ParseMonth(s), Is.EqualTo(new DateOnly(y, m, 1)));

    [TestCase("2026-13")]
    [TestCase("2026-00")]
    [TestCase("2026-1")]
    [TestCase("1999-12")]
    [TestCase("2101-01")]
    [TestCase("2026/12")]
    [TestCase("abc")]
    public void ParseMonth_Rejects(string s)
    {
        var ex = Assert.Throws<AppException>(() => DashboardService.ParseMonth(s));
        Assert.That(ex!.Errors!.ContainsKey("month"), Is.True);
    }

    [Test]
    public void ParseMonth_BlankIsNull() => Assert.That(DashboardService.ParseMonth("  "), Is.Null);

    private static List<MainCategoryStat> Stats(int n, string? nameOverride = null)
        => Enumerable.Range(1, n).Select(i => new MainCategoryStat(i, i == n && nameOverride is not null ? nameOverride : $"主{i}", true, (n + 1 - i) * 10L, 1)).ToList();

    [TestCase(8, 8, false)]
    [TestCase(9, 9, true)]
    [TestCase(12, 9, true)]
    public void BuildPie_MergesBeyondEight(int n, int expectedSlices, bool hasOthers)
    {
        var stats = Stats(n);
        var total = stats.Sum(x => x.Amount);
        var pie = DashboardService.BuildPie(stats, total);
        Assert.Multiple(() =>
        {
            Assert.That(pie, Has.Count.EqualTo(expectedSlices));
            Assert.That(pie.Sum(x => x.Amount), Is.EqualTo(total));
            Assert.That(pie[^1].IsOthers, Is.EqualTo(hasOthers));
            if (hasOthers)
            {
                Assert.That(pie[^1].Name, Is.EqualTo("其他"));
                Assert.That(pie[^1].MergedCount, Is.EqualTo(n - 8));
                Assert.That(pie[^1].MainCategoryId, Is.Null);
            }
        });
    }

    [Test]
    public void BuildPie_RealCategoryNamedOthers_NotConfusedWithMerged()
    {
        var stats = Stats(10, "其他");
        var pie = DashboardService.BuildPie(stats, stats.Sum(x => x.Amount));
        var merged = pie.Single(x => x.IsOthers);
        Assert.That(merged.MergedCount, Is.EqualTo(2), "真的叫「其他」的主分類被併入合併項，但合併項仍以 isOthers 區分");
        Assert.That(DashboardService.BuildPie(Stats(3, "其他"), 60).Single(x => x.Name == "其他").IsOthers, Is.False);
    }

    [TestCase(0, 500, false)]
    [TestCase(-1, 500, false)]
    [TestCase(3000, 1000, true)]
    public void BuildBudget_ZeroMeansNotSet(int budget, long expense, bool isSet)
    {
        var b = DashboardService.BuildBudget(budget, expense);
        Assert.That(b.IsSet, Is.EqualTo(isSet));
        if (isSet) Assert.That((b.UsedPct, b.Remaining), Is.EqualTo(((double?)33.3, (long?)2000)));
    }

    [TestCase(1, 3, 33.3)]
    [TestCase(2, 3, 66.7)]
    [TestCase(5, 0, 0.0)]
    [TestCase(1500, 1000, 150.0)]
    public void Pct_RoundsHalfUp(long part, long whole, double expected)
        => Assert.That(DashboardService.Pct(part, whole), Is.EqualTo(expected));
}

/// <summary>V003 資料轉換（T-19）：先停在 V002 放舊資料，再升到 V003 核對；最後測 Down</summary>
public class V003MigrationTests
{
    private const string V002 = "20261201081959_V002_QaFixes";

    [Test]
    public async Task V003_ConvertsMethodCategoryToTree_AndDownRestores()
    {
        await using var tdb = await TestDatabase.CreateAsync(V002);
        await tdb.ExecAsync("""
            INSERT INTO app_user (line_user_id, display_name, role, status) VALUES ('Uowner', '主', 1, 1), ('Uuser', '人', 2, 1);
            INSERT INTO txn_method (txn_type, name, sort_order, is_active) VALUES
              (1, '現金', 10, true), (1, '轉帳', 20, true), (2, '薪資', 10, true);
            INSERT INTO txn_category (txn_type, name, sort_order, is_active) VALUES
              (1, 'A', 10, true), (1, 'B', 20, true), (1, 'C', 30, true), (1, 'D', 40, false), (2, 'E', 10, true);
            INSERT INTO ledger_record (owner_user_id, record_date, amount, txn_type, method_id, category_id, deleted_at)
            SELECT u.id, DATE '2026-12-01', v.amount, v.t, m.id, c.id, CASE WHEN v.trash THEN now() END
              FROM (VALUES (100, 1, '現金', 'A', false), (200, 1, '轉帳', 'A', false), (300, 1, '現金', 'B', false),
                           (400, 1, '轉帳', 'D', false), (500, 1, '現金', NULL, false),
                           (600, 1, '現金', 'A', true), (700, 1, '轉帳', 'D', true), (5000, 2, '薪資', NULL, false)) AS v(amount, t, method, cat, trash)
              JOIN app_user u ON u.line_user_id = 'Uuser'
              JOIN txn_method m ON m.txn_type = v.t AND m.name = v.method
              LEFT JOIN txn_category c ON c.txn_type = v.t AND c.name = v.cat;
            INSERT INTO chat_message (user_id, channel, role, content, kind)
            SELECT id, 'line', 'user', '"hi"'::jsonb, 'turn' FROM app_user WHERE line_user_id = 'Uuser';
            """);

        await tdb.MigrateToAsync(null);

        await using var db = tdb.CreateContext();
        var subs = await db.SubCategories.AsNoTracking().Include(x => x.MainCategory)
            .Select(x => new { Main = x.MainCategory!.Name, x.Name, x.IsActive }).ToListAsync();
        var recs = await db.Records.AsNoTracking()
            .Select(r => new { r.Amount, Main = r.MainCategory!.Name, Sub = r.SubCategory == null ? null : r.SubCategory.Name, Trash = r.DeletedAt != null })
            .OrderBy(r => r.Amount).ToListAsync();

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(subs.Select(x => $"{x.Main}/{x.Name}/{x.IsActive}"), Is.EquivalentTo(new[]
            {
                "現金/A/True", "轉帳/A/True", "現金/B/True", "轉帳/D/False", "現金/C/True", "薪資/E/True",
            }));
            Assert.That(recs.Select(r => $"{r.Amount}:{r.Main}/{r.Sub ?? "-"}/{r.Trash}"), Is.EqualTo(new[]
            {
                "100:現金/A/False", "200:轉帳/A/False", "300:現金/B/False", "400:轉帳/D/False",
                "500:現金/-/False", "600:現金/A/True", "700:轉帳/D/True", "5000:薪資/-/False",
            }));
            Assert.That(await db.MainCategories.CountAsync(), Is.EqualTo(3), "方式 id 直接變主分類");
            Assert.That(await db.ChatMessages.CountAsync(), Is.Zero, "D24：對話上下文清空");
            Assert.That(await db.AuditLogs.CountAsync(a => a.Action == "CATEGORY_TREE_CONVERT"), Is.EqualTo(1));
            Assert.That(await tdb.ScalarAsync("SELECT to_regclass('zz_v003_txn_category') IS NOT NULL"), Is.True, "舊分類表保留");
        });

        // 管理員角色可寫入（CHECK 已放寬）
        await tdb.ExecAsync("UPDATE app_user SET role = 3 WHERE line_user_id = 'Uuser'");

        // Down：回到 V002，紀錄的分類還原、管理員降回一般使用者
        await tdb.MigrateToAsync(V002);
        Assert.Multiple(async () =>
        {
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM ledger_record r JOIN txn_category c ON c.id = r.category_id"), Is.EqualTo(6L));
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM ledger_record WHERE category_id IS NULL"), Is.EqualTo(2L));
            Assert.That(await tdb.ScalarAsync("SELECT role FROM app_user WHERE line_user_id = 'Uuser'"), Is.EqualTo((short)2));
            Assert.That(await tdb.ScalarAsync("SELECT to_regclass('txn_method') IS NOT NULL"), Is.True);
        });
    }
}
