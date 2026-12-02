using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Tests.Shared;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Tests;

/// <summary>Core 服務 × PostgreSQL 整合測試（需要 AMB_TEST_PG）</summary>
[NonParallelizable]
public class ServiceIntegrationTests
{
    private TestDatabase _tdb = null!;
    private Services _s = null!;
    private AppUser _admin = null!;
    private AppUser _user = null!;

    [SetUp]
    public async Task SetUp()
    {
        _tdb = await TestDatabase.CreateAsync();
        _s = new Services(_tdb);
        (_admin, _user) = await _s.SeedAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_s is not null) await _s.DisposeAsync();
        if (_tdb is not null) await _tdb.DisposeAsync();
    }

    private async Task<RecordDto> AddAsync(AppUser who, int amount, TxnType type = TxnType.Expense, string method = "現金", string? category = null,
        DateOnly? date = null, string? note = null)
        => await _s.Records.CreateAsync(who.Id, new RecordCreate
        {
            Amount = amount,
            Type = type,
            MethodId = await _s.MethodIdAsync(type, method),
            CategoryId = category is null ? null : await _s.CategoryIdAsync(type, category),
            Date = date ?? new DateOnly(2026, 12, 10),
            Note = note,
        }, RecordSources.WebForm);

    // ===== US-01、US-03、US-04 =====

    [Test]
    public async Task SignIn_FirstIsAdmin_OthersPending_SameLineIdNotDuplicated()
    {
        var again = await _s.Users.SignInAsync("Uadmin", "改名了", "https://x/p.png");
        var newbie = await _s.Users.SignInAsync("Unew", "新人", null);
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(_admin.Role, Is.EqualTo(UserRole.Admin));
            Assert.That(_admin.Status, Is.EqualTo(UserStatus.Active));
            Assert.That(again.Id, Is.EqualTo(_admin.Id));
            Assert.That(again.DisplayName, Is.EqualTo("改名了"));
            Assert.That(newbie.Role, Is.EqualTo(UserRole.User));
            Assert.That(newbie.Status, Is.EqualTo(UserStatus.Pending));
            Assert.That(await _s.Db.Users.CountAsync(u => u.LineUserId == "Uadmin"), Is.EqualTo(1));
            Assert.That(await _s.Db.UserSettings.AnyAsync(x => x.UserId == newbie.Id), Is.True);
        });
    }

    [Test]
    public async Task SignIn_ConcurrentFirstLogins_OnlyOneAdmin()
    {
        await using var fresh = await TestDatabase.CreateAsync();
        var tasks = Enumerable.Range(0, 6).Select(async i =>
        {
            await using var s = new Services(fresh);
            return await s.Users.SignInAsync($"Uc{i}", $"人{i}", null);
        });
        var users = await Task.WhenAll(tasks);
        Assert.That(users.Count(u => u.Role == UserRole.Admin), Is.EqualTo(1));
        Assert.That(users.Count(u => u.Status == UserStatus.Pending), Is.EqualTo(5));
    }

    [Test]
    public async Task ChangeStatus_Rules()
    {
        var self = Assert.ThrowsAsync<AppException>(() => _s.Users.ChangeStatusAsync(_admin.Id, _admin.Id, UserAction.Disable));
        Assert.That(self!.Code, Is.EqualTo(ErrorCodes.CannotChangeSelf));

        var disabled = await _s.Users.ChangeStatusAsync(_admin.Id, _user.Id, UserAction.Disable);
        Assert.That(disabled.Status, Is.EqualTo("disabled"));

        // 已停用再停用一次（例如兩個分頁同時操作）→ 409
        var again = Assert.ThrowsAsync<AppException>(() => _s.Users.ChangeStatusAsync(_admin.Id, _user.Id, UserAction.Disable));
        Assert.That(again!.Code, Is.EqualTo(ErrorCodes.InvalidStateTransition));

        var enabled = await _s.Users.ChangeStatusAsync(_admin.Id, _user.Id, UserAction.Enable);
        Assert.That(enabled.Status, Is.EqualTo("active"));

        var pending = await _s.Users.SignInAsync("Up", "待開通", null);
        await _s.Users.ChangeStatusAsync(_admin.Id, pending.Id, UserAction.Reject);
        var approved = await _s.Users.ChangeStatusAsync(_admin.Id, pending.Id, UserAction.Approve);
        Assert.That(approved.Status, Is.EqualTo("active"), "D1：已拒絕可改為開通");
        Assert.That(await _s.Db.AuditLogs.CountAsync(a => a.EntityType == "app_user" && a.Action.StartsWith("USER_")), Is.GreaterThanOrEqualTo(4));
    }

    // ===== US-05、US-06、US-07 =====

    [Test]
    public async Task Records_OwnerIsMe_OthersCannotModify()
    {
        var rec = await AddAsync(_admin, 120, note: "午餐");
        Assert.That(rec.Owner.Id, Is.EqualTo(_admin.Id));

        var upd = Assert.ThrowsAsync<AppException>(() => _s.Records.UpdateAsync(_user.Id, rec.Id, new RecordPatch { Amount = 1 }, RecordSources.WebForm));
        var del = Assert.ThrowsAsync<AppException>(() => _s.Records.SoftDeleteAsync(_user.Id, rec.Id, RecordSources.WebForm));
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(upd!.Code, Is.EqualTo(ErrorCodes.NotOwner));
            Assert.That(upd.HttpStatus, Is.EqualTo(403));
            Assert.That(del!.Code, Is.EqualTo(ErrorCodes.NotOwner));
            var stored = await _s.Db.Records.AsNoTracking().SingleAsync(r => r.Id == rec.Id);
            Assert.That(stored.Amount, Is.EqualTo(120), "資料不變");
            Assert.That(stored.DeletedAt, Is.Null);
        });

        // 主管理員同樣不能改別人的帳務
        var mine = await AddAsync(_user, 50);
        var adminUpd = Assert.ThrowsAsync<AppException>(() => _s.Records.UpdateAsync(_admin.Id, mine.Id, new RecordPatch { Amount = 1 }, RecordSources.WebForm));
        Assert.That(adminUpd!.Code, Is.EqualTo(ErrorCodes.NotOwner));
    }

    [Test]
    public async Task Records_ListShowsEveryone_WithCanEditAndOwnerFilter()
    {
        await AddAsync(_admin, 100);
        await AddAsync(_user, 200);
        var all = await _s.Records.QueryAsync(_user.Id, new RecordFilter());
        var onlyAdmin = await _s.Records.QueryAsync(_user.Id, new RecordFilter { OwnerId = _admin.Id });
        Assert.Multiple(() =>
        {
            Assert.That(all.Items, Has.Count.EqualTo(2));
            Assert.That(all.Items.Single(r => r.Owner.Id == _user.Id).CanEdit, Is.True);
            Assert.That(all.Items.Single(r => r.Owner.Id == _admin.Id).CanEdit, Is.False);
            Assert.That(all.Items.Single(r => r.Owner.Id == _admin.Id).Owner.Name, Is.EqualTo("主管理員"));
            Assert.That(onlyAdmin.Items.Select(r => r.Amount), Is.EqualTo(new[] { 100 }));
        });
    }

    [Test]
    public async Task Trash_OnlyOwn_RestoreOthersIs404()
    {
        var a = await AddAsync(_admin, 100);
        var u = await AddAsync(_user, 200);
        await _s.Records.SoftDeleteAsync(_admin.Id, a.Id, RecordSources.WebForm);
        await _s.Records.SoftDeleteAsync(_user.Id, u.Id, RecordSources.WebForm);

        var trash = await _s.Records.TrashAsync(_user.Id);
        Assert.That(trash.Select(t => t.Id), Is.EqualTo(new[] { u.Id }));

        var ex = Assert.ThrowsAsync<AppException>(() => _s.Records.RestoreAsync(_user.Id, a.Id));
        Assert.That(ex!.HttpStatus, Is.EqualTo(404));

        var restored = await _s.Records.RestoreAsync(_user.Id, u.Id);
        Assert.That(restored.DeletedAt, Is.Null);
    }

    [Test]
    public async Task Purge_RemovesOnlyOlderThan30Days()
    {
        var old = await AddAsync(_admin, 1);
        var recent = await AddAsync(_admin, 2);
        await _s.Records.SoftDeleteAsync(_admin.Id, old.Id, RecordSources.WebForm);
        await _s.Records.SoftDeleteAsync(_admin.Id, recent.Id, RecordSources.WebForm);
        await _tdb.ExecAsync($"UPDATE ledger_record SET deleted_at = now() - interval '31 days' WHERE id = '{old.Id}'");

        var (n, _) = await _s.Records.PurgeAsync();
        Assert.That(n, Is.EqualTo(1));
        Assert.That(await _s.Db.Records.AnyAsync(r => r.Id == recent.Id), Is.True);
    }

    [Test]
    public async Task Update_VersionMismatch_IsConflict()
    {
        var rec = await AddAsync(_admin, 100);
        await _s.Records.UpdateAsync(_admin.Id, rec.Id, new RecordPatch { Amount = 101, Version = uint.Parse(rec.Version) }, RecordSources.WebForm);
        var ex = Assert.ThrowsAsync<AppException>(() =>
            _s.Records.UpdateAsync(_admin.Id, rec.Id, new RecordPatch { Amount = 102, Version = uint.Parse(rec.Version) }, RecordSources.WebForm));
        Assert.That(ex!.Code, Is.EqualTo(ErrorCodes.ConcurrencyConflict));
    }

    // ===== US-09～US-11 =====

    [Test]
    public async Task Lookups_DuplicateNameIsCaseInsensitive_PerType()
    {
        await _s.Lookups.CreateAsync(_admin.Id, LookupKind.Method, TxnType.Expense, "Line Pay");
        var dup = Assert.ThrowsAsync<AppException>(() => _s.Lookups.CreateAsync(_admin.Id, LookupKind.Method, TxnType.Expense, " line pay "));
        Assert.That(dup!.Code, Is.EqualTo(ErrorCodes.DuplicateName));
        Assert.DoesNotThrowAsync(() => _s.Lookups.CreateAsync(_admin.Id, LookupKind.Method, TxnType.Income, "LINE PAY"), "不同類型可同名");
    }

    [Test]
    public async Task Lookups_InUseCannotDelete_LastActiveMethodProtected()
    {
        var rec = await AddAsync(_admin, 100, method: "轉帳");
        await _s.Records.SoftDeleteAsync(_admin.Id, rec.Id, RecordSources.WebForm); // 垃圾桶內也算使用中
        var transfer = await _s.MethodIdAsync(TxnType.Expense, "轉帳");
        var cash = await _s.MethodIdAsync(TxnType.Expense, "現金");

        var inUse = Assert.ThrowsAsync<AppException>(() => _s.Lookups.DeleteAsync(_admin.Id, LookupKind.Method, transfer));
        Assert.That(inUse!.Code, Is.EqualTo(ErrorCodes.LookupInUse));

        await _s.Lookups.SetActiveAsync(_admin.Id, LookupKind.Method, transfer, false);
        var last = Assert.ThrowsAsync<AppException>(() => _s.Lookups.SetActiveAsync(_admin.Id, LookupKind.Method, cash, false));
        Assert.That(last!.Code, Is.EqualTo(ErrorCodes.LastActiveMethod));

        // 分類可以全部停用
        foreach (var c in await _s.Lookups.ListAsync(LookupKind.Category, TxnType.Expense, false))
            await _s.Lookups.SetActiveAsync(_admin.Id, LookupKind.Category, c.Id, false);
        Assert.That(await _s.Lookups.ListAsync(LookupKind.Category, TxnType.Expense, false), Is.Empty);
    }

    [Test]
    public async Task Lookups_InactiveRejectedForNew_ButOriginalValueKeptOnEdit_AndRenameShowsNewName()
    {
        var rec = await AddAsync(_admin, 100, method: "轉帳", category: "臨托");
        var transfer = await _s.MethodIdAsync(TxnType.Expense, "轉帳");
        var temp = await _s.CategoryIdAsync(TxnType.Expense, "臨托");
        await _s.Lookups.SetActiveAsync(_admin.Id, LookupKind.Method, transfer, false);
        await _s.Lookups.SetActiveAsync(_admin.Id, LookupKind.Category, temp, false);

        var create = Assert.ThrowsAsync<AppException>(() => AddAsync(_admin, 1, method: "轉帳"));
        Assert.That(create!.Code, Is.EqualTo(ErrorCodes.LookupInactiveOrTypeMismatch));

        // 原值可直接儲存（D7）
        var (_, after) = await _s.Records.UpdateAsync(_admin.Id, rec.Id, new RecordPatch
        {
            Amount = 150, MethodId = transfer, SetCategory = true, CategoryId = temp,
        }, RecordSources.WebForm);
        Assert.That(after.Amount, Is.EqualTo(150));
        Assert.That(after.Method.IsActive, Is.False);

        // 類型不符
        var incomeCash = await _s.MethodIdAsync(TxnType.Income, "現金");
        var mismatch = Assert.ThrowsAsync<AppException>(() =>
            _s.Records.UpdateAsync(_admin.Id, rec.Id, new RecordPatch { MethodId = incomeCash }, RecordSources.WebForm));
        Assert.That(mismatch!.Code, Is.EqualTo(ErrorCodes.LookupInactiveOrTypeMismatch));

        // 改名後舊紀錄顯示新名稱（D6）
        await _s.Lookups.RenameAsync(_admin.Id, LookupKind.Method, transfer, "銀行轉帳");
        var list = await _s.Records.QueryAsync(_admin.Id, new RecordFilter());
        Assert.That(list.Items.Single().Method.Name, Is.EqualTo("銀行轉帳"));
    }

    [Test]
    public async Task Lookups_Reorder_ChangesDefaultMethod()
    {
        var cash = await _s.MethodIdAsync(TxnType.Expense, "現金");
        var transfer = await _s.MethodIdAsync(TxnType.Expense, "轉帳");
        Assert.That(await _s.Records.DefaultMethodIdAsync(TxnType.Expense), Is.EqualTo(cash));
        await _s.Lookups.ReorderAsync(_admin.Id, LookupKind.Method, TxnType.Expense, [transfer, cash]);
        Assert.That(await _s.Records.DefaultMethodIdAsync(TxnType.Expense), Is.EqualTo(transfer));

        var bad = Assert.ThrowsAsync<AppException>(() => _s.Lookups.ReorderAsync(_admin.Id, LookupKind.Method, TxnType.Expense, [transfer]));
        Assert.That(bad!.Code, Is.EqualTo(ErrorCodes.ValidationFailed));
    }

    // ===== US-15 報表 =====

    [Test]
    public async Task Report_ScopesAndCsv()
    {
        await AddAsync(_admin, 100, date: new DateOnly(2026, 12, 1), note: "=HYPERLINK()");
        await AddAsync(_admin, 1000, TxnType.Income, category: "泌乳", date: new DateOnly(2026, 12, 2));
        await AddAsync(_user, 300, method: "轉帳", category: "泌乳", date: new DateOnly(2026, 12, 3));
        await AddAsync(_user, 50, date: new DateOnly(2026, 11, 30)); // 上一期間

        var from = new DateOnly(2026, 12, 1);
        var to = new DateOnly(2026, 12, 31);
        var me = await _s.Reports.BuildAsync(_admin.Id, new ReportQuery(ReportScope.Me, null, from, to));
        var other = await _s.Reports.BuildAsync(_admin.Id, new ReportQuery(ReportScope.User, _user.Id, from, to));
        var all = await _s.Reports.BuildAsync(_admin.Id, new ReportQuery(ReportScope.All, null, from, to));

        Assert.Multiple(() =>
        {
            Assert.That((me.TotalExpense, me.TotalIncome, me.Count), Is.EqualTo((100, 1000, 2)));
            Assert.That((other.TotalExpense, other.TotalIncome, other.Count), Is.EqualTo((300, 0, 1)));
            Assert.That((all.TotalExpense, all.TotalIncome, all.Count), Is.EqualTo((400, 1000, 3)));
            Assert.That(all.ByMethod.Select(m => (m.Name, m.Amount)), Is.EqualTo(new[] { ("現金", 100), ("轉帳", 300) }));
            var milk = all.ByCategory.Single(c => c.Name == "泌乳");
            Assert.That((milk.Expense, milk.Income, milk.Count), Is.EqualTo((300, 1000, 2)));
            Assert.That(all.Trend, Has.Count.EqualTo(31));
            Assert.That(all.Previous.TotalExpense, Is.EqualTo(50));
            Assert.That(other.Previous.TotalExpense, Is.EqualTo(50));
            Assert.That(me.Previous.TotalExpense, Is.EqualTo(0));
        });

        var csv = await _s.Reports.BuildCsvAsync(_admin.Id, new ReportQuery(ReportScope.All, null, from, to));
        var lines = csv.TrimStart('﻿').Split("\r\n");
        Assert.Multiple(() =>
        {
            Assert.That(csv, Does.StartWith("﻿日期,類型,金額,方式,分類,備註,記錄人,來源,建立時間"));
            Assert.That(lines, Has.Length.EqualTo(4));
            Assert.That(lines[1], Does.Contain(",'=HYPERLINK(),主管理員,"));
            Assert.That(lines[3], Does.Contain("一般人"));
        });

        var mine = await _s.Reports.BuildCsvAsync(_user.Id, new ReportQuery(ReportScope.Me, null, from, to));
        Assert.That(mine.Split("\r\n"), Has.Length.EqualTo(2), "範圍與畫面一致");
    }

    // ===== 預算提醒（每月每階段一次） =====

    [Test]
    public async Task Budget_AlertsOncePerStage_AndOnlyOwnExpense()
    {
        await _s.Settings.UpdateAsync(_user.Id, new SettingPatch(1000, null, null));
        await AddAsync(_admin, 5000, date: new DateOnly(2026, 12, 5)); // 別人的不算
        await _s.Budget.CheckAsync(_user.Id);
        Assert.That(_s.Line.Pushes, Is.Empty);

        await AddAsync(_user, 800, date: new DateOnly(2026, 12, 5));
        await _s.Budget.CheckAsync(_user.Id);
        await _s.Budget.CheckAsync(_user.Id);
        Assert.That(_s.Line.Pushes, Has.Count.EqualTo(1));
        Assert.That(_s.Line.Pushes[0].To, Is.EqualTo("Uuser"));
        Assert.That(_s.Line.Pushes[0].Text, Does.Contain("80%"));

        await AddAsync(_user, 300, date: new DateOnly(2026, 12, 6));
        await _s.Budget.CheckAsync(_user.Id);
        await _s.Budget.CheckAsync(_user.Id);
        Assert.That(_s.Line.Pushes, Has.Count.EqualTo(2));
        Assert.That(_s.Line.Pushes[1].Text, Does.Contain("預算警告"));
    }

    // ===== 排程防重複 =====

    [Test]
    public async Task JobRunner_RunsOnce_AndRetriesAfterFailure()
    {
        var runner = new JobRunner(_s.Db, _s.Time);
        var calls = 0;
        Assert.That(await runner.RunOnceAsync("push-daily", "2026-12-15", _ => { calls++; return Task.FromResult<string?>("ok"); }), Is.EqualTo(JobOutcome.Done));
        Assert.That(await runner.RunOnceAsync("push-daily", "2026-12-15", _ => { calls++; return Task.FromResult<string?>("ok"); }), Is.EqualTo(JobOutcome.AlreadyRan));
        Assert.That(calls, Is.EqualTo(1));

        Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunOnceAsync("backup", "2026-12-15", _ => throw new InvalidOperationException("boom")));
        Assert.That(await runner.RunOnceAsync("backup", "2026-12-15", _ => Task.FromResult<string?>("ok")), Is.EqualTo(JobOutcome.Done), "FAILED 可重試");
        Assert.That(runner.RunKey("push-monthly"), Is.EqualTo("2026-12"));
    }

    [Test]
    public async Task PushJobs_SendOwnSummaryToEachActiveUser()
    {
        await AddAsync(_admin, 120, date: new DateOnly(2026, 12, 15), note: "午餐");
        await AddAsync(_user, 999, date: new DateOnly(2026, 12, 15), note: "別人的");
        await _s.Settings.UpdateAsync(_user.Id, new SettingPatch(null, false, null));
        var jobs = new PushJobs(_s.Db, _s.Line, _s.Reports, _s.Time);
        await jobs.DailyAsync();
        Assert.That(_s.Line.Pushes, Has.Count.EqualTo(1), "關閉每日推播的人不推");
        Assert.That(_s.Line.Pushes[0].To, Is.EqualTo("Uadmin"));
        Assert.That(_s.Line.Pushes[0].Text, Does.Contain("$120").And.Not.Contain("999"));
    }

    // ===== US-08 對話記帳 =====

    [Test]
    public async Task ChatExecutor_OnlyTouchesOwnRecords()
    {
        var others = await AddAsync(_admin, 500, note: "主管理員的");
        await AddAsync(_user, 70, note: "自己的");
        var lookups = await _s.Lookups.SnapshotAsync();
        var exec = new ChatToolExecutor(_user.Id, RecordSources.WebChat, lookups, _s.Records, _s.Budget);

        var upd = await exec.RunAsync("update_record", new JsonObject { ["id"] = others.Id.ToString(), ["amount"] = 1 });
        var del = await exec.RunAsync("delete_record", new JsonObject { ["id"] = others.Id.ToString(), ["confirm"] = true });
        var q = await exec.RunAsync("query_records", new JsonObject { ["from"] = "2026-12-01", ["to"] = "2026-12-31" });
        var add = await exec.RunAsync("add_record", new JsonObject { ["amount"] = 120, ["note"] = "午餐", ["category"] = "臨托" });

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(upd.IsError, Is.True);
            Assert.That(upd.Content, Does.Contain("找不到該筆紀錄"));
            Assert.That(del.Content, Does.Contain("找不到該筆紀錄"));
            Assert.That(q.Content, Does.Contain("自己的").And.Not.Contain("主管理員的"));
            Assert.That(add.IsError, Is.False);
            Assert.That(add.Added!.Owner.Id, Is.EqualTo(_user.Id));
            Assert.That(add.Added.Method.Name, Is.EqualTo("現金"), "未指定方式 → 排序第一個");
            Assert.That(add.Added.Source, Is.EqualTo("web_chat"));
            Assert.That((await _s.Db.Records.AsNoTracking().SingleAsync(r => r.Id == others.Id)).Amount, Is.EqualTo(500));
        });
    }

    [Test]
    public async Task ChatExecutor_RejectsInactiveOrUnknownMethod()
    {
        var transfer = await _s.MethodIdAsync(TxnType.Expense, "轉帳");
        await _s.Lookups.SetActiveAsync(_admin.Id, LookupKind.Method, transfer, false);
        var exec = new ChatToolExecutor(_user.Id, RecordSources.Line, await _s.Lookups.SnapshotAsync(), _s.Records, _s.Budget);
        var inactive = await exec.RunAsync("add_record", new JsonObject { ["amount"] = 1, ["method"] = "轉帳" });
        var unknown = await exec.RunAsync("add_record", new JsonObject { ["amount"] = 1, ["method"] = "比特幣" });
        Assert.Multiple(() =>
        {
            Assert.That(inactive.IsError, Is.True);
            Assert.That(inactive.Content, Does.Contain("已停用"));
            Assert.That(unknown.Content, Does.Contain("可用的有：現金"));
        });
    }

    [Test]
    public async Task ChatService_RunsToolLoop_AndStoresHistory()
    {
        var claude = new FakeClaude(
            new JsonObject
            {
                ["stop_reason"] = "tool_use",
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "tool_use", ["id"] = "tu_1", ["name"] = "add_record",
                    ["input"] = new JsonObject { ["amount"] = 120, ["note"] = "午餐" },
                }),
            },
            new JsonObject
            {
                ["stop_reason"] = "end_turn",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "已記一筆：12/15 午餐 -$120（現金）" }),
            });
        var chat = _s.Chat(claude);
        var result = await chat.HandleAsync(_user, ChatService.ChannelLine, "今天午餐120");

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(result.Reply, Does.Contain("已記一筆"));
            Assert.That(result.AddedRecords, Has.Count.EqualTo(1));
            Assert.That(result.AddedRecords[0].Source, Is.EqualTo("line"));
            Assert.That(claude.Requests, Has.Count.EqualTo(2));
            Assert.That(claude.Requests[1]["messages"]!.AsArray(), Has.Count.EqualTo(3));
            Assert.That(await _s.Db.ChatMessages.CountAsync(m => m.UserId == _user.Id && m.Channel == "line"), Is.EqualTo(4));
        });

        // 第二輪會帶入歷史
        var claude2 = new FakeClaude(new JsonObject
        {
            ["stop_reason"] = "end_turn",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "好的" }),
        });
        await _s.Chat(claude2).HandleAsync(_user, ChatService.ChannelLine, "謝謝");
        Assert.That(claude2.Requests[0]["messages"]!.AsArray(), Has.Count.EqualTo(5));
        // 網站對話的上下文與 LINE 分開
        var claude3 = new FakeClaude(new JsonObject
        {
            ["stop_reason"] = "end_turn",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "嗨" }),
        });
        await _s.Chat(claude3).HandleAsync(_user, ChatService.ChannelWeb, "嗨");
        Assert.That(claude3.Requests[0]["messages"]!.AsArray(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ChatService_ApiError_ReturnsFriendlyMessage()
    {
        var chat = _s.Chat(new ThrowingClaude(529));
        var result = await chat.HandleAsync(_user, ChatService.ChannelWeb, "午餐 100");
        Assert.That(result.Reply, Does.Contain("沒有記帳"), "v1.1（SA 15.3）：本輪沒新增時明確說沒有記帳");
        Assert.That(await _s.Db.Records.CountAsync(), Is.EqualTo(0));
    }

    private sealed class ThrowingClaude(int status) : IClaudeClient
    {
        public bool IsConfigured => true;

        public Task<JsonObject> CreateMessageAsync(JsonObject request, CancellationToken ct = default)
            => throw new ClaudeApiException(status, "overloaded");
    }
}
