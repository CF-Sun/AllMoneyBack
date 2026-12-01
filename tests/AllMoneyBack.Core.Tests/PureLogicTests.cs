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
        Assert.That(ReportService.CsvHeader, Does.Contain("方式"));
        Assert.That(string.Join(",", ReportService.CsvHeader), Does.Not.Contain("付款方式"));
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
    public void BuildCategoryStats_MergesSameNameAcrossTypes_AndAppendsUncategorized()
    {
        var cats = new List<TxnCategory>
        {
            new() { Id = 1, TxnType = TxnType.Expense, Name = "泌乳", SortOrder = 10, IsActive = true },
            new() { Id = 2, TxnType = TxnType.Expense, Name = "臨托", SortOrder = 20, IsActive = true },
            new() { Id = 3, TxnType = TxnType.Income, Name = "泌乳", SortOrder = 10, IsActive = true },
            new() { Id = 4, TxnType = TxnType.Income, Name = "舊分類", SortOrder = 30, IsActive = false },
        };
        var stats = ReportService.BuildCategoryStats(cats,
        [
            (1, TxnType.Expense, 100, 1),
            (3, TxnType.Income, 300, 2),
            (4, TxnType.Income, 50, 1),
            (null, TxnType.Expense, 7, 1),
        ]);

        Assert.That(stats.Select(s => s.Name), Is.EqualTo(new[] { "泌乳", "臨托", "舊分類", "未分類" }));
        var milk = stats[0];
        Assert.Multiple(() =>
        {
            Assert.That(milk.Expense, Is.EqualTo(100));
            Assert.That(milk.Income, Is.EqualTo(300));
            Assert.That(milk.Count, Is.EqualTo(3));
            Assert.That(stats[1].Count, Is.EqualTo(0), "無資料的啟用分類仍列出");
            Assert.That(stats[^1].CategoryId, Is.Null);
            Assert.That(stats[^1].Expense, Is.EqualTo(7));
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
        => Assert.That(LookupService.NormalizeName(input), Is.EqualTo(expected));

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("1234567890123456789012345678901")]
    public void NormalizeName_RejectsBlankOrTooLong(string input)
    {
        var ex = Assert.Throws<AppException>(() => LookupService.NormalizeName(input));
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
    public void FlexCard_UsesMethodWording()
    {
        var dto = new RecordDto(Guid.NewGuid(), "2026-12-01", 120, "expense", new LookupRef(1, "現金", true), new LookupRef(2, "臨托", true),
            "午餐", "line", new OwnerRef(1, "A", true), true, "1", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        var json = FlexBuilder.RecordCard("已記帳 ✅", dto).ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        Assert.Multiple(() =>
        {
            Assert.That(json, Does.Contain("\"方式\""));
            Assert.That(json, Does.Not.Contain("付款"));
            Assert.That(json, Does.Contain("-$120"));
        });
    }

    [Test]
    public void DailyText_UsesMethodNames()
    {
        var rows = new List<LedgerRecord>
        {
            new() { Amount = 120, TxnType = TxnType.Expense, Note = "午餐", Method = new TxnMethod { Name = "悠遊卡" } },
            new() { Amount = 2000, TxnType = TxnType.Income, Category = new TxnCategory { Name = "臨托" }, Method = new TxnMethod { Name = "轉帳" } },
        };
        var text = PushJobs.DailyText(new DateOnly(2026, 12, 1), rows);
        Assert.Multiple(() =>
        {
            Assert.That(text, Does.StartWith("📋 2026-12-01 今日摘要\n支出 $120，收入 $2,000，共 2 筆"));
            Assert.That(text, Does.Contain("（悠遊卡）"));
            Assert.That(text, Does.Contain("[臨托]"));
        });
        Assert.That(PushJobs.DailyText(new DateOnly(2026, 12, 1), []), Does.Contain("今日沒有任何記帳紀錄"));
    }

    [Test]
    public void ChatTools_UseActiveLookups_AndHaveNoOwnerField()
    {
        var snapshot = new LookupSnapshot(
            [
                new LookupDto(1, "expense", "現金", 10, true), new LookupDto(2, "expense", "轉帳", 20, false),
                new LookupDto(3, "income", "現金", 10, true), new LookupDto(5, "expense", "悠遊卡", 30, true),
            ],
            [new LookupDto(1, "expense", "泌乳", 10, true), new LookupDto(2, "income", "臨托", 10, true)]);
        var tools = ChatTools.Build(snapshot);
        var add = tools.OfType<JsonObject>().Single(t => t["name"]!.GetValue<string>() == "add_record");
        var methodEnum = add["input_schema"]!["properties"]!["method"]!["enum"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        var json = tools.ToJsonString();
        var prompt = ChatTools.SystemPrompt(new DateOnly(2026, 12, 1), snapshot);

        Assert.Multiple(() =>
        {
            Assert.That(methodEnum, Is.EquivalentTo(new[] { "現金", "悠遊卡" }), "停用的「轉帳」不列入");
            Assert.That(json, Does.Not.Contain("owner").And.Not.Contain("userId").And.Not.Contain("user_id"));
            Assert.That(prompt, Does.Contain("支出的方式：現金、悠遊卡"));
            Assert.That(prompt, Does.Not.Contain("付款方式"));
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
