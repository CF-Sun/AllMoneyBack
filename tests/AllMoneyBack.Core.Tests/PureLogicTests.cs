using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using AllMoneyBack.Infrastructure.Line;

namespace AllMoneyBack.Core.Tests;

/// <summary>不需資料庫的純邏輯測試</summary>
public class PureLogicTests
{
    [Test]
    public void DateRange_Previous_IsSameLengthImmediatelyBefore()
    {
        var (from, to) = DateRange.Previous(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30));
        Assert.Multiple(() =>
        {
            Assert.That(from, Is.EqualTo(new DateOnly(2026, 10, 2)));
            Assert.That(to, Is.EqualTo(new DateOnly(2026, 10, 31)));
        });
    }

    [Test]
    public void DateRange_Month_HandlesLeapYear()
    {
        Assert.That(DateRange.Month(2028, 2).To, Is.EqualTo(new DateOnly(2028, 2, 29)));
        Assert.That(DateRange.DaysInclusive(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)), Is.EqualTo(31));
    }

    [Test]
    public void AppTime_UsesTaipeiForToday()
    {
        // UTC 12/31 17:00 = 台北 1/1 01:00
        var time = new AppTime(new FakeClock(new DateTimeOffset(2026, 12, 31, 17, 0, 0, TimeSpan.Zero)));
        Assert.Multiple(() =>
        {
            Assert.That(time.Today, Is.EqualTo(new DateOnly(2027, 1, 1)));
            Assert.That(time.YearMonth, Is.EqualTo("2027-01"));
        });
    }

    [TestCase("=1+1", "'=1+1")]
    [TestCase("+886", "'+886")]
    [TestCase("-5", "'-5")]
    [TestCase("@SUM(A1)", "'@SUM(A1)")]
    [TestCase("\tx", "'\tx")]
    [TestCase("午餐", "午餐")]
    [TestCase("a,b", "\"a,b\"")]
    [TestCase("say \"hi\"", "\"say \"\"hi\"\"\"")]
    [TestCase(null, "")]
    public void CsvCell_PreventsFormulaInjectionAndEscapes(string? input, string expected)
        => Assert.That(ReportService.CsvCell(input), Is.EqualTo(expected));

    [Test]
    public void CsvFileName_FollowsScope()
    {
        var from = new DateOnly(2026, 11, 1);
        var to = new DateOnly(2026, 11, 30);
        Assert.Multiple(() =>
        {
            Assert.That(ReportService.CsvFileName(new ReportQuery(ReportScope.Me, null, from, to)), Is.EqualTo("records_me_2026-11-01-2026-11-30.csv"));
            Assert.That(ReportService.CsvFileName(new ReportQuery(ReportScope.User, 7, from, to)), Is.EqualTo("records_u7_2026-11-01-2026-11-30.csv"));
            Assert.That(ReportService.CsvFileName(new ReportQuery(ReportScope.All, null, from, to)), Is.EqualTo("records_all_2026-11-01-2026-11-30.csv"));
        });
    }

    [Test]
    public void CsvHeader_UsesNewWording()
    {
        Assert.That(ReportService.CsvHeader, Is.EqualTo(new[] { "日期", "形式", "金額", "主分類", "子分類", "帳戶", "備註", "記錄人", "來源", "建立時間", "轉出帳戶", "轉入帳戶" })); // V006（D74）：新兩欄放最後
        Assert.That(string.Join(",", ReportService.CsvHeader), Does.Not.Contain("方式").And.Not.Contain("類型"));
        Assert.That(ReportService.CsvHeader, Does.Contain("記錄人"));
    }

    [TestCase(120, 100, 20.0)]
    [TestCase(80, 100, -20.0)]
    [TestCase(1, 3, -66.7)]
    [TestCase(100, 0, null)]
    public void ChangePct_RoundsToOneDecimal(int cur, int prev, double? expected)
        => Assert.That(ReportService.ChangePct(cur, prev), Is.EqualTo(expected));

    [Test]
    public void RoundJs_MatchesJavaScript()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ReportService.RoundJs(2.5), Is.EqualTo(3));
            Assert.That(ReportService.RoundJs(3.5), Is.EqualTo(4));
            Assert.That(ReportService.RoundJs(3.49), Is.EqualTo(3));
        });
    }

    [Test]
    public void BuildSubCategoryStats_OrdersByMainThenSub_NoSubLast()
    {
        var mains = new Dictionary<int, MainCategory>
        {
            [1] = new() { Id = 1, TxnType = TxnType.Expense, Name = "餐飲", SortOrder = 10, IsActive = true },
            [2] = new() { Id = 2, TxnType = TxnType.Expense, Name = "交通", SortOrder = 20, IsActive = false },
            [3] = new() { Id = 3, TxnType = TxnType.Income, Name = "薪資", SortOrder = 10, IsActive = true },
        };
        var subs = new Dictionary<int, SubCategory>
        {
            [10] = new() { Id = 10, MainCategoryId = 1, Name = "早餐", SortOrder = 10, IsActive = true },
            [11] = new() { Id = 11, MainCategoryId = 1, Name = "午餐", SortOrder = 20, IsActive = true },
            [20] = new() { Id = 20, MainCategoryId = 2, Name = "捷運", SortOrder = 10, IsActive = true },
        };
        var stats = ReportService.BuildSubCategoryStats(mains, subs,
        [
            (TxnType.Income, 3, null, 3000, 1),
            (TxnType.Expense, 1, null, 7, 1),
            (TxnType.Expense, 1, 11, 120, 2),
            (TxnType.Expense, 2, 20, 30, 1),
            (TxnType.Expense, 1, 10, 50, 1),
        ]);

        Assert.Multiple(() =>
        {
            Assert.That(stats.Select(x => $"{x.MainName}/{x.SubName}"),
                Is.EqualTo(new[] { "餐飲/早餐", "餐飲/午餐", $"餐飲/{ReportService.NoSubCategory}", "交通/捷運", $"薪資/{ReportService.NoSubCategory}" }));
            Assert.That(stats[2].SubCategoryId, Is.Null);
            Assert.That(stats[3].IsActive, Is.False, "主分類停用 → 子分類不可選");
            Assert.That(stats[4].Type, Is.EqualTo("income"));
        });
    }

    [TestCase(79.9, 0, 0)]
    [TestCase(80, 0, 80)]
    [TestCase(95, 80, 0)]
    [TestCase(100, 80, 100)]
    [TestCase(150, 0, 100)]
    [TestCase(120, 100, 0)]
    public void Budget_DecideLevel_OnlyOncePerStage(double pct, int already, int expected)
        => Assert.That(BudgetService.DecideLevel(pct, already), Is.EqualTo(expected));

    [Test]
    public void ChatHistory_SlicesFromTenthLastTurn()
    {
        var msgs = new List<StoredMessage>();
        for (var i = 0; i < 12; i++)
        {
            msgs.Add(new StoredMessage("user", JsonValue.Create($"q{i}")!, "turn"));
            msgs.Add(new StoredMessage("assistant", new JsonArray(), "part"));
        }

        var sliced = ChatHistory.SliceRecentTurns(msgs);
        Assert.Multiple(() =>
        {
            Assert.That(sliced, Has.Count.EqualTo(20));
            Assert.That(sliced[0].Content.GetValue<string>(), Is.EqualTo("q2"));
            Assert.That(sliced[0].Kind, Is.EqualTo("turn"));
        });
    }

    [TestCase("  現金 ", "現金")]
    [TestCase("123456789012345678901234567890", "123456789012345678901234567890")]
    public void NormalizeName_TrimsAndAccepts(string input, string expected)
        => Assert.That(CategoryService.NormalizeName(input), Is.EqualTo(expected));

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("1234567890123456789012345678901")]
    public void NormalizeName_RejectsBlankOrTooLong(string input)
    {
        var ex = Assert.Throws<AppException>(() => CategoryService.NormalizeName(input));
        Assert.That(ex!.Code, Is.EqualTo(ErrorCodes.ValidationFailed));
    }

    [Test]
    public void Backup_ToDelete_KeepsNewestThree()
    {
        var names = new[]
        {
            "backups/allmoneyback_20261201.sql.gz", "backups/allmoneyback_20261128.sql.gz",
            "backups/allmoneyback_20261130.sql.gz", "backups/allmoneyback_20261129.sql.gz", "backups/other.txt",
        };
        Assert.That(BackupJob.ToDelete(names), Is.EqualTo(new[] { "backups/allmoneyback_20261128.sql.gz" }));
        Assert.That(BackupJob.ObjectName(new DateOnly(2026, 12, 1)), Is.EqualTo("backups/allmoneyback_20261201.sql.gz"));
    }

    [Test]
    public void FlexCard_UsesCategoryWording()
    {
        var dto = new RecordDto(Guid.NewGuid(), "2026-12-01", 120, "expense", new CategoryRef(1, "餐飲", true), new CategoryRef(2, "午餐", true),
            new AccountRef(3, "郵局", true), "午餐", "line", new OwnerRef(1, "A", true), true, "1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        var json = FlexBuilder.RecordCard("已記帳 ✅", dto).ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        Assert.Multiple(() =>
        {
            Assert.That(json, Does.Contain("\"主分類\"").And.Contain("\"子分類\"").And.Contain("\"形式\""));
            Assert.That(json, Does.Not.Contain("方式").And.Not.Contain("付款"));
            Assert.That(json, Does.Contain("-$120"));
        });
    }

    [Test]
    public void DailyText_ShowsMainAndSubCategory()
    {
        var rows = new List<LedgerRecord>
        {
            new() { Amount = 120, TxnType = TxnType.Expense, Note = "午餐", MainCategory = new MainCategory { Name = "餐飲" }, SubCategory = new SubCategory { Name = "早餐" } },
            new() { Amount = 2000, TxnType = TxnType.Income, MainCategory = new MainCategory { Name = "服務收入" } },
        };
        var text = PushJobs.DailyText(new DateOnly(2026, 12, 1), rows);
        Assert.Multiple(() =>
        {
            Assert.That(text, Does.StartWith("📋 2026-12-01 今日摘要\n支出 $120，收入 $2,000，共 2 筆"));
            Assert.That(text, Does.Contain("• -$120 午餐（餐飲／早餐）"));
            Assert.That(text, Does.Contain("• +$2,000 無備註（服務收入）"));
        });
        Assert.That(PushJobs.DailyText(new DateOnly(2026, 12, 1), []), Does.Contain("今日沒有任何記帳紀錄"));
    }

    private static CategoryTree SampleTree() => new(
    [
        new MainCategoryDto(1, "expense", "餐飲", 10, true, [new SubCategoryDto(11, "早餐", 10, true), new SubCategoryDto(12, "宵夜", 20, false)]),
        new MainCategoryDto(2, "expense", "交通", 20, false, [new SubCategoryDto(21, "捷運", 10, true)]),
        new MainCategoryDto(3, "expense", "醫療", 30, true, []),
        new MainCategoryDto(4, "income", "薪資", 10, true, []),
    ]);

    [Test]
    public void ChatTools_UseActiveCategories_AndHaveNoOwnerField()
    {
        var tree = SampleTree();
        var tools = ChatTools.Build(tree);
        var add = tools.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == "add_record");
        var props = add["input_schema"]!["properties"]!;
        List<string> Enum(string key) => props[key]!["enum"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        var json = tools.ToJsonString();
        var prompt = ChatTools.SystemPrompt(new DateOnly(2026, 12, 1), tree);

        Assert.Multiple(() =>
        {
            Assert.That(Enum("main_category"), Is.EquivalentTo(new[] { "餐飲", "醫療", "薪資" }), "停用的「交通」不列入");
            Assert.That(Enum("sub_category"), Is.EquivalentTo(new[] { "早餐" }), "停用的子分類、停用主分類底下的子分類不列入");
            Assert.That(props["method"], Is.Null);
            Assert.That(json, Does.Not.Contain("owner").And.Not.Contain("userId").And.Not.Contain("user_id"));
            Assert.That(prompt, Does.Contain("- 餐飲：早餐"));
            Assert.That(prompt, Does.Contain("- 醫療（無子分類）"));
            Assert.That(prompt, Does.Not.Contain("交通").And.Not.Contain("宵夜"));
            Assert.That(prompt, Does.Contain("支出：餐飲；收入：薪資"), "Q1：預設主分類為排序第一個");
            Assert.That(prompt, Does.Contain("主分類預設為X"));
            Assert.That(prompt, Does.Not.Contain("方式"));
            Assert.That(prompt, Does.Contain("2026-12-01"));
        });
    }

    [Test]
    public void LineSignature_VerifiesHmac()
    {
        var body = "{\"events\":[]}"u8.ToArray();
        var sig = LineSignature.Compute("secret", body);
        Assert.Multiple(() =>
        {
            Assert.That(LineSignature.Verify("secret", body, sig), Is.True);
            Assert.That(LineSignature.Verify("other", body, sig), Is.False);
            Assert.That(LineSignature.Verify("secret", body, null), Is.False);
            Assert.That(LineSignature.Verify("secret", body, "not-base64!"), Is.False);
        });
    }

    [Test]
    public void EscapeLike_EscapesWildcards()
        => Assert.That(RecordService.EscapeLike("50%_off\\"), Is.EqualTo("50\\%\\_off\\\\"));
}
