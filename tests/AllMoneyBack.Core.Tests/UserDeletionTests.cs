using System.Net;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace AllMoneyBack.Core.Tests;

/// <summary>[新增] 確認文字（隱私權政策與刪除帳號 SA 5.3 C1、6 X1、9 T-09），不需資料庫</summary>
public class DeletionConfirmTextTests
{
    [TestCase("刪除", true)]
    [TestCase(" 刪除 ", true)]
    [TestCase("\t刪除\n", true)]
    [TestCase("", false)]
    [TestCase("   ", false)]
    [TestCase(null, false)]
    [TestCase("刪 除", false)]
    [TestCase("删除", false)] // 簡體
    [TestCase("delete", false)]
    [TestCase("刪除刪除", false)]
    [TestCase("        刪除 ", false)] // 11 個字元，超過上限直接視為不符
    public void IsConfirmTextValid(string? text, bool expected)
        => Assert.That(UserDeletionService.IsConfirmTextValid(text), Is.EqualTo(expected));
}

/// <summary>
/// [新增] 自行刪除帳號（US-38，隱私權政策與刪除帳號 SA 3、5.2、6、9 T-10、T-16～T-20、T-24）：
/// 函式 amb_delete_user 的刪除範圍、外鍵分類、主管理員、冪等、鎖定逾時、漏刪保護。
/// </summary>
public class UserDeletionTests : QaBase
{
    private UserDeletionService Deletion => new(S.Db, NullLogger<UserDeletionService>.Instance);

    private const string FkSql = """
        SELECT string_agg(format('%s.%s=%s', c.conrelid::regclass, a.attname, c.confdeltype), ',' ORDER BY 1)
          FROM pg_constraint c
          JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = c.conkey[1]
         WHERE c.contype = 'f' AND c.confrelid = 'app_user'::regclass
        """;

    /// <summary>3.5-D 殘留檢查：刪除後應全為 0</summary>
    private async Task<Dictionary<string, long>> ResidueAsync(long uid)
    {
        var id = uid.ToString();
        var sql = new Dictionary<string, FormattableString>
        {
            ["ledger_record"] = $"SELECT count(*) AS \"Value\" FROM ledger_record WHERE owner_user_id = {uid}",
            ["fund_account"] = $"SELECT count(*) AS \"Value\" FROM fund_account WHERE user_id = {uid}",
            ["user_setting"] = $"SELECT count(*) AS \"Value\" FROM user_setting WHERE user_id = {uid}",
            ["budget_alert"] = $"SELECT count(*) AS \"Value\" FROM budget_alert WHERE user_id = {uid}",
            ["chat_message"] = $"SELECT count(*) AS \"Value\" FROM chat_message WHERE user_id = {uid}",
            ["app_user"] = $"SELECT count(*) AS \"Value\" FROM app_user WHERE id = {uid}",
            ["audit_actor"] = $"SELECT count(*) AS \"Value\" FROM audit_log WHERE actor_user_id = {uid}",
            ["audit_user"] = $"SELECT count(*) AS \"Value\" FROM audit_log WHERE entity_type = 'app_user' AND entity_id = {id} AND action NOT IN ('USER_SELF_DELETE', 'USER_DELETE_BY_REQUEST', 'USER_DELETE_REDO')",
            ["audit_account"] = $"SELECT count(*) AS \"Value\" FROM audit_log WHERE entity_type = 'fund_account' AND after_data ->> 'userId' = {id}",
        };
        var result = new Dictionary<string, long>();
        foreach (var (k, q) in sql) result[k] = await S.Db.Database.SqlQuery<long>(q).SingleAsync();
        return result;
    }

    private async Task<AppUser> NewUserAsync(string line, string name, bool approve = true)
    {
        var u = await S.Users.SignInAsync(line, name, "https://profile.line-scdn.net/x");
        if (approve) await S.Users.ChangeStatusAsync(Admin.Id, u.Id, UserAction.Approve);
        S.Db.ClearTracker();
        return (await S.Users.FindAsync(u.Id))!;
    }

    [Test]
    public async Task V005_EveryForeignKeyToAppUser_IsClassified()
    {
        // SA 8.2：5 個「屬於誰」NO ACTION（a）＋「誰做的」SET NULL（n，含 zz_v003_txn_category 共 8 個）。日後加表沒歸類，這個測試會失敗
        var fks = (string)(await Tdb.ScalarAsync(FkSql))!;
        Assert.That(fks.Split(','), Is.EquivalentTo(new[]
        {
            "account_transfer.user_id=a", // [新增] V006（D84）
            "recurring_rule.user_id=a", // [新增] V007（D106）
            "receipt_draft.user_id=a", "receipt_photo_usage.user_id=a", // [新增] V008（SA 收據照片 3.3 第 4 段）
            "app_user.status_changed_by=n", "audit_log.actor_user_id=n", "budget_alert.user_id=a", "chat_message.user_id=a",
            "fund_account.user_id=a", "ledger_record.owner_user_id=a", "txn_main_category.created_by=n", "txn_main_category.updated_by=n",
            "txn_sub_category.created_by=n", "txn_sub_category.updated_by=n", "user_setting.user_id=a",
            "zz_v003_txn_category.created_by=n", "zz_v003_txn_category.updated_by=n",
        }));
        Assert.That(await Tdb.ScalarAsync("SELECT count(*) FROM pg_proc WHERE proname = 'amb_delete_user'"), Is.EqualTo(1L));
    }

    [Test]
    public async Task DeleteSelf_EverythingUser_RemovesAllOwnData_KeepsOthers()
    {
        // 準備「什麼都有」的使用者 A（T-10）：管理員、建過分類、改過紀錄、垃圾桶、多帳戶、設定、預算提醒、兩個管道的對話、核准過別人
        var a = await NewUserAsync("Ua", "甲");
        await S.Users.ChangeRoleAsync(Admin.Id, a.Id, UserRole.Manager);
        var c = await NewUserAsync("Uc", "丙");
        await S.Db.Database.ExecuteSqlAsync($"UPDATE app_user SET status_changed_by = {a.Id} WHERE id = {c.Id}");

        S.Audit.IpAddress = IPAddress.Parse("203.0.113.9");
        var cat = await S.Categories.CreateMainAsync(a.Id, TxnType.Expense, "甲建的分類");
        var post = await S.Accounts.CreateAsync(a.Id, "郵局");
        var r1 = await AddAsync(a, 100, note: "甲的備註");
        await AddAsync(a, 5000, TxnType.Income);
        var trash = await AddAsync(a, 300);
        await S.Records.SoftDeleteAsync(a.Id, trash.Id, RecordSources.WebForm);
        await S.Settings.UpdateAsync(a.Id, new SettingPatch(1000, true, null));
        await S.Db.Database.ExecuteSqlAsync($"INSERT INTO budget_alert (user_id, year_month, level) VALUES ({a.Id}, '2026-12', 80)");
        await S.Db.Database.ExecuteSqlAsync($"""
            INSERT INTO chat_message (user_id, channel, role, content, kind) VALUES
              ({a.Id}, 'web', 'user', '"午餐 100"'::jsonb, 'turn'), ({a.Id}, 'line', 'user', '"晚餐 200"'::jsonb, 'turn')
            """);

        // 別人的資料
        await AddAsync(User, 70);
        await AddAsync(Admin, 80);
        var othersBefore = await S.Db.Records.IgnoreQueryFilters().CountAsync(r => r.OwnerUserId != a.Id);
        // 別人操作、但對象不是 A 的稽核（核准 A、改 A 的角色、替 A 自動建帳戶屬於「以本人為對象」，D53-1 會刪）
        var othersAuditSql = $"""
            SELECT count(*) FROM audit_log
             WHERE actor_user_id IN ({Admin.Id}, {User.Id})
               AND NOT (entity_type = 'app_user' AND entity_id = '{a.Id}')
               AND NOT (entity_type = 'fund_account' AND after_data ->> 'userId' = '{a.Id}')
            """;
        var othersAuditBefore = await Tdb.ScalarAsync(othersAuditSql);
        S.Db.ClearTracker();

        var summary = await Deletion.SummaryAsync(a.Id);
        Assert.That(summary, Is.EqualTo(new DeletionSummary(2, 1, 2, 2, 1, true)), "刪除頁顯示的筆數");

        var result = await Deletion.DeleteSelfAsync(a.Id);

        Assert.That(result, Is.EqualTo(new DeletionResult(2, 1, 2, 2, 1)));
        var residue = await ResidueAsync(a.Id);
        await Assert.MultipleAsync(async () =>
        {
            foreach (var (k, v) in residue) Assert.That(v, Is.Zero, $"3.5-D {k}");

            // 分類保留，建立者清空；分類稽核保留，操作者與 IP 清空（D53-2）
            var keptCat = await S.Db.MainCategories.SingleAsync(m => m.Id == cat.Id);
            Assert.That(keptCat.CreatedBy, Is.Null);
            var catAudit = await S.Db.AuditLogs.Where(l => l.EntityType == "txn_main_category" && l.EntityId == cat.Id.ToString()).ToListAsync();
            Assert.That(catAudit, Is.Not.Empty);
            Assert.That(catAudit.All(l => l.ActorUserId == null && l.IpAddress == null), Is.True);

            // 被核准者狀態不變、核准者清空（X7）
            var keptC = await S.Db.Users.SingleAsync(u => u.Id == c.Id);
            Assert.That(keptC.Status, Is.EqualTo(UserStatus.Active));
            Assert.That(keptC.StatusChangedBy, Is.Null);

            // 別人的資料與稽核不變
            Assert.That(await S.Db.Records.IgnoreQueryFilters().CountAsync(), Is.EqualTo(othersBefore));
            Assert.That(await Tdb.ScalarAsync(othersAuditSql), Is.EqualTo(othersAuditBefore));
            Assert.That(await Tdb.ScalarAsync($"SELECT count(*) FROM audit_log WHERE entity_type = 'app_user' AND entity_id = '{c.Id}'"), Is.GreaterThan(0L), "丙的核准稽核保留");

            // 一筆 USER_SELF_DELETE：只有編號、角色、狀態與筆數，不含名稱、LINE 代碼、IP（D53-4）
            var log = await S.Db.AuditLogs.SingleAsync(l => l.Action == "USER_SELF_DELETE");
            Assert.That(log.ActorUserId, Is.Null);
            Assert.That(log.Source, Is.EqualTo("WEB"));
            Assert.That(log.EntityId, Is.EqualTo(a.Id.ToString()));
            Assert.That(log.IpAddress, Is.Null);
            Assert.That(log.BeforeData!.RootElement.GetProperty("role").GetInt32(), Is.EqualTo(3));
            Assert.That(log.BeforeData.RootElement.GetProperty("status").GetInt32(), Is.EqualTo(1));
            Assert.That(log.AfterData!.RootElement.GetProperty("records").GetInt32(), Is.EqualTo(2));
            Assert.That(log.AfterData.RootElement.GetProperty("trashRecords").GetInt32(), Is.EqualTo(1));
            Assert.That(log.AfterData.RootElement.GetProperty("chatMessages").GetInt32(), Is.EqualTo(2));
            var all = (string)(await Tdb.ScalarAsync("SELECT string_agg(coalesce(before_data::text, '') || coalesce(after_data::text, ''), '|') FROM audit_log"))!;
            Assert.That(all, Does.Not.Contain("Ua\"").And.Not.Contain("甲的備註").And.Not.Contain("郵局"), "稽核不留 A 的 LINE 代碼、備註、帳戶名稱");
        });
        var ownAudit = await S.Db.AuditLogs.CountAsync(l => (l.EntityType == "ledger_record" && (l.EntityId == r1.Id.ToString() || l.EntityId == trash.Id.ToString()))
                                                        || (l.EntityType == "fund_account" && l.EntityId == post.Id.ToString()));
        Assert.That(ownAudit, Is.Zero, "本人紀錄與帳戶的稽核刪除（D53-1）");
    }

    [Test]
    public async Task DeleteSelf_Owner_Refused_NothingDeleted()
    {
        await AddAsync(Admin, 100);
        var before = await S.Db.Records.CountAsync(r => r.OwnerUserId == Admin.Id);

        Assert.That(() => Deletion.DeleteSelfAsync(Admin.Id),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.OwnerCannotDelete).And.Property("HttpStatus").EqualTo(422));
        Assert.That(await S.Db.Users.AnyAsync(u => u.Id == Admin.Id), Is.True);
        Assert.That(await S.Db.Records.CountAsync(r => r.OwnerUserId == Admin.Id), Is.EqualTo(before));
        Assert.That(await S.Db.AuditLogs.AnyAsync(l => l.Action == "USER_SELF_DELETE"), Is.False);
    }

    [Test]
    public async Task DeleteSelf_PendingDisabledRejected_AllAllowed_AndIdempotent()
    {
        var pending = await NewUserAsync("Upending", "待", approve: false);
        var disabled = await NewUserAsync("Udisabled", "停");
        await S.Users.ChangeStatusAsync(Admin.Id, disabled.Id, UserAction.Disable);
        var rejected = await NewUserAsync("Urejected", "拒", approve: false);
        await S.Users.ChangeStatusAsync(Admin.Id, rejected.Id, UserAction.Reject);
        S.Db.ClearTracker();

        foreach (var u in new[] { pending, disabled, rejected })
        {
            Assert.That(await Deletion.DeleteSelfAsync(u.Id), Is.Not.Null, u.DisplayName);
            Assert.That(await Deletion.DeleteSelfAsync(u.Id), Is.Null, "第二次（另一台裝置）回 null，視為成功（D59、X3）");
        }

        Assert.That(await S.Db.Users.CountAsync(u => u.Id == pending.Id || u.Id == disabled.Id || u.Id == rejected.Id), Is.Zero);
        Assert.That(await S.Db.AuditLogs.CountAsync(l => l.Action == "USER_SELF_DELETE"), Is.EqualTo(3));
    }

    [Test]
    public async Task DeleteSelf_ThenSameLineSignsIn_IsNewPendingUser()
    {
        var a = await NewUserAsync("Uagain", "再來");
        await AddAsync(a, 100);
        await Deletion.DeleteSelfAsync(a.Id);

        var again = await S.Users.SignInAsync("Uagain", "再來", null);
        Assert.Multiple(() =>
        {
            Assert.That(again.Id, Is.Not.EqualTo(a.Id), "新編號（R4、X12）");
            Assert.That(again.Status, Is.EqualTo(UserStatus.Pending));
        });
        Assert.That(await S.Db.Records.CountAsync(r => r.OwnerUserId == again.Id), Is.Zero);
    }

    [Test]
    public async Task DeleteSelf_RowLockedByOtherConnection_ReturnsServiceBusy_NothingDeleted()
    {
        await AddAsync(User, 100);
        await using var other = new NpgsqlConnection(Tdb.ConnectionString);
        await other.OpenAsync();
        await using var tx = await other.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("SELECT id FROM app_user WHERE id = @id FOR UPDATE", other, tx))
        {
            cmd.Parameters.AddWithValue("id", User.Id);
            await cmd.ExecuteScalarAsync();
        }

        Assert.That(() => Deletion.DeleteSelfAsync(User.Id),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ServiceBusy).And.Property("HttpStatus").EqualTo(503));
        await tx.RollbackAsync();

        Assert.That(await S.Db.Records.CountAsync(r => r.OwnerUserId == User.Id), Is.EqualTo(1));
        Assert.That(await Deletion.DeleteSelfAsync(User.Id), Is.Not.Null, "放開鎖後再按就成功（T-19）");
    }

    [Test]
    public async Task DeleteSelf_UnclassifiedTableReferencingUser_RollsBackEverything()
    {
        // T-24／X17：新增一張指向 app_user 的表卻沒改函式 → 外鍵擋下、整批回滾（D52「寧可刪不掉也不留殘骸」）
        await AddAsync(User, 100);
        await Tdb.ExecAsync("CREATE TABLE zz_test_new (id serial PRIMARY KEY, user_id bigint NOT NULL REFERENCES app_user(id))");
        await S.Db.Database.ExecuteSqlAsync($"INSERT INTO zz_test_new (user_id) VALUES ({User.Id})");

        Assert.That(() => Deletion.DeleteSelfAsync(User.Id), Throws.InstanceOf<PostgresException>().With.Property("SqlState").EqualTo("23503"));
        Assert.That(await S.Db.Users.AnyAsync(u => u.Id == User.Id), Is.True);
        Assert.That(await S.Db.Records.CountAsync(r => r.OwnerUserId == User.Id), Is.EqualTo(1));
        Assert.That(await S.Db.Accounts.CountAsync(x => x.UserId == User.Id), Is.EqualTo(1));
        Assert.That(await S.Db.AuditLogs.AnyAsync(l => l.Action == "USER_SELF_DELETE"), Is.False);

        // 外鍵分類檢查（3.5-A）也抓得到
        Assert.That((string)(await Tdb.ScalarAsync(FkSql))!, Does.Contain("zz_test_new.user_id=a"));
    }

    [Test]
    public async Task Function_RejectsUnknownAction_AndOpsActionsUseMigrationSource()
    {
        var a = await NewUserAsync("Uops", "來信");
        Assert.That(async () => await Tdb.ScalarAsync($"SELECT amb_delete_user({a.Id}, 'WHATEVER')"),
            Throws.InstanceOf<PostgresException>().With.Property("SqlState").EqualTo("22023"));

        await Tdb.ScalarAsync($"SELECT amb_delete_user({a.Id}, 'USER_DELETE_BY_REQUEST')");
        Assert.That(await Tdb.ScalarAsync($"SELECT amb_delete_user({a.Id}, 'USER_DELETE_REDO')"), Is.EqualTo(DBNull.Value), "重做時已不存在回 NULL");
        Assert.That(await Tdb.ScalarAsync("SELECT source FROM audit_log WHERE action = 'USER_DELETE_BY_REQUEST'"), Is.EqualTo("MIGRATION"));
    }
}

/// <summary>[新增] V005 Migration：V004 轉換摘要的鍵移除、回復再套用（T-12、T-25）</summary>
public class V005MigrationTests
{
    private const string V003 = "20261204024558_V003_CategoryTree";
    private const string V004 = "20261204114846_V004_Accounts";

    [Test]
    public async Task V004ConvertSummary_RemovesOnlyDeletedUsersKeys()
    {
        await using var tdb = await TestDatabase.CreateAsync(V003);
        await tdb.ExecAsync("""
            INSERT INTO app_user (line_user_id, display_name, role, status) VALUES ('Uowner', '主', 1, 1), ('Ua', '甲', 2, 1), ('Ub', '乙', 2, 1);
            INSERT INTO txn_main_category (txn_type, name, sort_order) VALUES (1, '餐飲', 10);
            INSERT INTO ledger_record (owner_user_id, record_date, amount, txn_type, main_category_id)
            SELECT u.id, DATE '2026-12-01', 100, 1, 1 FROM app_user u;
            """);
        await tdb.MigrateToAsync(null);
        var a = (long)(await tdb.ScalarAsync("SELECT id FROM app_user WHERE line_user_id = 'Ua'"))!;
        var b = (long)(await tdb.ScalarAsync("SELECT id FROM app_user WHERE line_user_id = 'Ub'"))!;
        const string keys = "SELECT string_agg(k, ',' ORDER BY k) FROM audit_log, jsonb_object_keys(before_data) k WHERE action = 'ACCOUNT_CONVERT'";
        const string groupKeys = "SELECT string_agg(k, ',' ORDER BY k) FROM audit_log, jsonb_object_keys(after_data -> 'groups') k WHERE action = 'ACCOUNT_CONVERT'";
        Assert.That((string)(await tdb.ScalarAsync(keys))!, Does.Contain($"{a}:"));

        await tdb.ScalarAsync($"SELECT amb_delete_user({a}, 'USER_SELF_DELETE')");

        Assert.Multiple(async () =>
        {
            Assert.That((string)(await tdb.ScalarAsync(keys))!, Does.Not.Contain($"{a}:").And.Contain($"{b}:"));
            Assert.That((string)(await tdb.ScalarAsync(groupKeys))!, Does.Not.Contain($"{a}:").And.Contain($"{b}:"));
            Assert.That(await tdb.ScalarAsync("SELECT after_data ? 'groups' FROM audit_log WHERE action = 'ACCOUNT_CONVERT'"), Is.True, "其他欄位保留");
        });
    }

    [Test]
    public async Task V005_DownThenUp_RestoresNoActionAndReapplies()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await tdb.ExecAsync("INSERT INTO app_user (line_user_id, display_name, role, status) VALUES ('Ux', 'x', 2, 0)");
        const string setNull = "SELECT count(*) FROM pg_constraint WHERE contype = 'f' AND confrelid = 'app_user'::regclass AND confdeltype = 'n'";
        const string fn = "SELECT count(*) FROM pg_proc WHERE proname = 'amb_delete_user'";

        await tdb.MigrateToAsync(V004);
        Assert.Multiple(async () =>
        {
            Assert.That(await tdb.ScalarAsync(setNull), Is.EqualTo(0L));
            Assert.That(await tdb.ScalarAsync(fn), Is.EqualTo(0L));
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM pg_constraint WHERE conname = 'audit_log_actor_user_id_fkey'"), Is.EqualTo(1L));
        });

        await tdb.MigrateToAsync(null);
        Assert.Multiple(async () =>
        {
            Assert.That(await tdb.ScalarAsync(setNull), Is.EqualTo(8L));
            Assert.That(await tdb.ScalarAsync(fn), Is.EqualTo(1L));
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM app_user"), Is.EqualTo(1L), "不改既有資料");
        });
    }
}
