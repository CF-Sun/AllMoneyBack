using System.Globalization;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Npgsql;
using NpgsqlTypes;

namespace AllMoneyBack.Migrator;

public enum MigrationExit
{
    Ok = 0,
    PrecheckFailed = 1,
    CompareMismatch = 2,
    Error = 3,
}

public record MigrationReport(
    bool DryRun,
    bool Committed,
    MigrationExit Exit,
    long AdminUserId,
    int SourceRows,
    int MigratedRows,
    int SkippedOldTrash,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Diffs,
    IReadOnlyDictionary<string, long[]> Source,
    IReadOnlyDictionary<string, long[]> Target,
    IReadOnlyDictionary<string, int> MainCategoryIds,
    IReadOnlyDictionary<string, int> SubCategoryIds,
    double ElapsedSeconds)
{
    /// <summary>[新增] V004：紀錄掛上的主管理員預設帳戶；created = 本次才建立（SA 子帳戶 3.6）</summary>
    public DefaultAccountInfo? DefaultAccount { get; init; }
}

public record DefaultAccountInfo(int Id, string Name, bool Created);

/// <summary>
/// SQLite → PostgreSQL 一次性搬遷（SA 9.2）。前置檢查 → 讀取驗證 → 單一交易寫入 → 同交易內比對 → COMMIT／ROLLBACK。
/// 所有 SQL 皆參數化。
/// </summary>
public class MigrationRunner(string sqlitePath, string pgConnectionString, bool dryRun, TextWriter log, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<MigrationReport> RunAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var now = _clock.GetUtcNow();
        // [調整] SA 15.7：Windows 上時區先找 Asia/Taipei，找不到用 Taipei Standard Time；格式一律 InvariantCulture
        var taipei = TimeZoneInfo.ConvertTime(now, TaipeiZone.Resolve());
        var yearMonth = taipei.ToString("yyyy-MM", CultureInfo.InvariantCulture);

        MigrationReport Fail(MigrationExit exit, long adminId, IReadOnlyList<string> errors, int sourceRows = 0) =>
            new(dryRun, false, exit, adminId, sourceRows, 0, 0, errors, [], new Dictionary<string, long[]>(), new Dictionary<string, long[]>(),
                new Dictionary<string, int>(), new Dictionary<string, int>(), sw.Elapsed.TotalSeconds);

        // 1. 前置檢查（不寫入）
        if (!File.Exists(sqlitePath)) return Fail(MigrationExit.PrecheckFailed, 0, [$"找不到 SQLite 檔：{sqlitePath}"]);

        await using var pg = new NpgsqlConnection(pgConnectionString);
        await pg.OpenAsync(ct);

        var admins = new List<long>();
        await using (var cmd = new NpgsqlCommand("SELECT id FROM app_user WHERE role = 1 AND status = 1", pg))
        await using (var rd = await cmd.ExecuteReaderAsync(ct))
            while (await rd.ReadAsync(ct)) admins.Add(rd.GetInt64(0));
        if (admins.Count != 1)
            return Fail(MigrationExit.PrecheckFailed, 0, [$"app_user 必須剛好一位已開通的主管理員（目前 {admins.Count} 位）。請主管理員先用 LINE 登入新系統。"]);
        var adminId = admins[0];

        foreach (var table in new[] { "ledger_record", "txn_main_category", "txn_sub_category", "account_transfer", "recurring_rule" }) // [調整] V007 加 recurring_rule（SA 固定收支 3.6）
        {
            // 資料表名稱為程式內固定常數，非使用者輸入
            await using var cmd = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM {table})", pg);
            if ((bool)(await cmd.ExecuteScalarAsync(ct))!)
                return Fail(MigrationExit.PrecheckFailed, adminId, [$"{table} 已有資料，搬遷不可重跑"]);
        }

        // 2. 讀取並驗證舊資料
        List<LegacyRecord> legacy;
        Dictionary<string, string> settings;
        try
        {
            (legacy, settings) = await ReadSqliteAsync(sqlitePath, ct);
        }
        catch (SqliteException ex)
        {
            return Fail(MigrationExit.PrecheckFailed, adminId, [$"SQLite 檔無法開啟：{ex.Message}"]);
        }

        var plan = MigrationPlanner.Build(legacy, settings, now, yearMonth);
        if (plan.Errors.Count > 0) return Fail(MigrationExit.PrecheckFailed, adminId, plan.Errors, legacy.Count);
        log.WriteLine($"讀取舊資料 {legacy.Count} 筆，將搬 {plan.Records.Count} 筆（略過 30 天前的垃圾桶 {plan.SkippedOldTrash} 筆）");

        // 3. 單一交易
        await using var tx = await pg.BeginTransactionAsync(ct);
        // [調整] V003 結構：主分類種子＋依資料推出的子分類（SA 3.6，與 V003 Migration 同一套規則）
        var mainIds = new Dictionary<string, int>();
        var subIds = new Dictionary<string, int>();
        foreach (var (type, name, sort) in MigrationPlanner.SeedMainCategories())
            mainIds[$"{type}:{name}"] = await InsertMainAsync(pg, tx, type, name, sort, adminId, ct);
        var tree = CategoryTreePlanner.Plan(plan.Records, MigrationPlanner.SeedMainCategories(), MigrationPlanner.SeedSubCategoryNames());
        foreach (var sub in tree.Subs)
            subIds[$"{sub.Type}:{sub.MainName}:{sub.Name}"] = await InsertSubAsync(pg, tx, mainIds[$"{sub.Type}:{sub.MainName}"], sub.Name, sub.Sort, adminId, ct);

        // [新增] V004：全部紀錄掛到主管理員目前的預設帳戶；沒有就建「現金」（fund_account 不要求空表）
        var account = await EnsureDefaultAccountAsync(pg, tx, adminId, ct);
        log.WriteLine($"紀錄帳戶：{account.Name}（id {account.Id}{(account.Created ? "，本次建立" : "")}）");

        await using (var cmd = new NpgsqlCommand(
                         "INSERT INTO ledger_record (id, owner_user_id, record_date, amount, txn_type, main_category_id, sub_category_id, account_id, note, source, deleted_at, created_at, updated_at) " +
                         "VALUES (@id, @owner, @date, @amount, @type, @main, @sub, @account, @note, @source, @deleted, @created, @updated)", pg, tx))
        {
            var pId = cmd.Parameters.Add("id", NpgsqlDbType.Uuid);
            var pOwner = cmd.Parameters.Add("owner", NpgsqlDbType.Bigint);
            var pDate = cmd.Parameters.Add("date", NpgsqlDbType.Date);
            var pAmount = cmd.Parameters.Add("amount", NpgsqlDbType.Integer);
            var pType = cmd.Parameters.Add("type", NpgsqlDbType.Smallint);
            var pMain = cmd.Parameters.Add("main", NpgsqlDbType.Integer);
            var pSub = cmd.Parameters.Add("sub", NpgsqlDbType.Integer);
            var pAccount = cmd.Parameters.Add("account", NpgsqlDbType.Integer);
            var pNote = cmd.Parameters.Add("note", NpgsqlDbType.Varchar);
            var pSource = cmd.Parameters.Add("source", NpgsqlDbType.Varchar);
            var pDeleted = cmd.Parameters.Add("deleted", NpgsqlDbType.TimestampTz);
            var pCreated = cmd.Parameters.Add("created", NpgsqlDbType.TimestampTz);
            var pUpdated = cmd.Parameters.Add("updated", NpgsqlDbType.TimestampTz);
            await cmd.PrepareAsync(ct);
            foreach (var r in plan.Records)
            {
                pId.Value = r.Id;
                pOwner.Value = adminId;
                pDate.Value = r.Date;
                pAmount.Value = r.Amount;
                pType.Value = r.TxnType;
                pMain.Value = mainIds[$"{r.TxnType}:{r.MainName}"];
                pSub.Value = r.SubName is null ? DBNull.Value : subIds[$"{r.TxnType}:{r.MainName}:{r.SubName}"];
                pAccount.Value = account.Id;
                pNote.Value = (object?)r.Note ?? DBNull.Value;
                pSource.Value = r.Source;
                pDeleted.Value = r.DeletedAt is { } d ? d.UtcDateTime : DBNull.Value;
                pCreated.Value = r.CreatedAt.UtcDateTime;
                pUpdated.Value = r.UpdatedAt.UtcDateTime;
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }

        var s = plan.Settings;
        await using (var cmd = new NpgsqlCommand(
                         "INSERT INTO user_setting (user_id, monthly_budget, push_daily, push_monthly) VALUES (@u, @b, @d, @m) " +
                         "ON CONFLICT (user_id) DO UPDATE SET monthly_budget = EXCLUDED.monthly_budget, push_daily = EXCLUDED.push_daily, push_monthly = EXCLUDED.push_monthly, updated_at = now()", pg, tx))
        {
            cmd.Parameters.AddWithValue("u", adminId);
            cmd.Parameters.AddWithValue("b", s.MonthlyBudget);
            cmd.Parameters.AddWithValue("d", s.PushDaily);
            cmd.Parameters.AddWithValue("m", s.PushMonthly);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        if (s.AlertYearMonth is not null && s.AlertLevel is { } level)
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO budget_alert (user_id, year_month, level) VALUES (@u, @ym, @lv) ON CONFLICT (user_id, year_month) DO UPDATE SET level = EXCLUDED.level", pg, tx);
            cmd.Parameters.AddWithValue("u", adminId);
            cmd.Parameters.AddWithValue("ym", s.AlertYearMonth);
            cmd.Parameters.AddWithValue("lv", level);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var source = MigrationPlanner.Summarize(plan.Records, account.Name);
        await using (var cmd = new NpgsqlCommand(
                         "INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, after_data) VALUES (@u, 'MIGRATION', 'MIGRATE_SQLITE', 'ledger_record', '*', @after::jsonb)", pg, tx))
        {
            cmd.Parameters.AddWithValue("u", adminId);
            cmd.Parameters.AddWithValue("after", JsonSerializer.Serialize(new
            {
                rows = plan.Records.Count,
                skippedOldTrash = plan.SkippedOldTrash,
                summary = source.Rows.ToDictionary(kv => kv.Key, kv => new[] { kv.Value.Count, kv.Value.Amount }),
            }));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // 3.5 比對（同一交易內）
        var target = await SummarizeTargetAsync(pg, tx, ct);
        var diffs = source.Diff(target);
        var exit = diffs.Count > 0 ? MigrationExit.CompareMismatch : MigrationExit.Ok;
        var commit = exit == MigrationExit.Ok && !dryRun;
        if (commit) await tx.CommitAsync(ct);
        else await tx.RollbackAsync(ct);

        return new MigrationReport(dryRun, commit, exit, adminId, legacy.Count, plan.Records.Count, plan.SkippedOldTrash, [], diffs,
            source.Rows.ToDictionary(kv => kv.Key, kv => new[] { kv.Value.Count, kv.Value.Amount }),
            target.Rows.ToDictionary(kv => kv.Key, kv => new[] { kv.Value.Count, kv.Value.Amount }),
            mainIds, subIds, sw.Elapsed.TotalSeconds) { DefaultAccount = account };
    }

    /// <summary>主管理員的預設帳戶（交易內）；沒有就以 V004 第 2 步同樣的值新增「現金」預設帳戶</summary>
    private static async Task<DefaultAccountInfo> EnsureDefaultAccountAsync(NpgsqlConnection pg, NpgsqlTransaction tx, long adminId, CancellationToken ct)
    {
        await using (var cmd = new NpgsqlCommand("SELECT id, name FROM fund_account WHERE user_id = @u AND is_default", pg, tx))
        {
            cmd.Parameters.AddWithValue("u", adminId);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            if (await rd.ReadAsync(ct)) return new DefaultAccountInfo(rd.GetInt32(0), rd.GetString(1), false);
        }

        await using (var cmd = new NpgsqlCommand(
                         "INSERT INTO fund_account (user_id, name, sort_order, is_active, is_default) VALUES (@u, @n, 10, true, true) RETURNING id", pg, tx))
        {
            cmd.Parameters.AddWithValue("u", adminId);
            cmd.Parameters.AddWithValue("n", "現金");
            return new DefaultAccountInfo((int)(await cmd.ExecuteScalarAsync(ct))!, "現金", true);
        }
    }

    private static async Task<int> InsertMainAsync(NpgsqlConnection pg, NpgsqlTransaction tx, short type, string name, int sort, long adminId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO txn_main_category (txn_type, name, sort_order, created_by, updated_by) VALUES (@t, @n, @s, @u, @u) RETURNING id", pg, tx);
        cmd.Parameters.AddWithValue("t", type);
        cmd.Parameters.AddWithValue("n", name);
        cmd.Parameters.AddWithValue("s", sort);
        cmd.Parameters.AddWithValue("u", adminId);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private static async Task<int> InsertSubAsync(NpgsqlConnection pg, NpgsqlTransaction tx, int mainId, string name, int sort, long adminId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO txn_sub_category (main_category_id, name, sort_order, created_by, updated_by) VALUES (@m, @n, @s, @u, @u) RETURNING id", pg, tx);
        cmd.Parameters.AddWithValue("m", mainId);
        cmd.Parameters.AddWithValue("n", name);
        cmd.Parameters.AddWithValue("s", sort);
        cmd.Parameters.AddWithValue("u", adminId);
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    public static async Task<Summary> SummarizeTargetAsync(NpgsqlConnection pg, NpgsqlTransaction? tx, CancellationToken ct)
    {
        const string sql = """
            SELECT CASE WHEN r.deleted_at IS NULL THEN 'live' ELSE 'trash' END AS bucket,
                   CASE r.txn_type WHEN 1 THEN 'expense' ELSE 'income' END AS type,
                   m.name AS main, coalesce(s.name, '(未選子分類)') AS sub,
                   count(*) AS cnt, sum(r.amount) AS amount, a.name AS account
            FROM ledger_record r
            JOIN txn_main_category m ON m.id = r.main_category_id
            LEFT JOIN txn_sub_category s ON s.id = r.sub_category_id
            JOIN fund_account a ON a.id = r.account_id
            GROUP BY 1, 2, 3, 4, 7
            """;
        var rows = new Dictionary<string, (long, long)>();

        void Add(string key, long cnt, long amount)
        {
            var cur = rows.TryGetValue(key, out var v) ? v : (0L, 0L);
            rows[key] = (cur.Item1 + cnt, cur.Item2 + amount);
        }

        await using var cmd = new NpgsqlCommand(sql, pg, tx);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            var bucket = rd.GetString(0);
            var type = rd.GetString(1);
            var cnt = rd.GetInt64(4);
            var amount = Convert.ToInt64(rd.GetValue(5));
            Add($"{bucket}:all", cnt, amount);
            Add($"{bucket}:{type}", cnt, amount);
            Add($"main:{type}:{rd.GetString(2)}", cnt, amount);
            Add($"sub:{type}:{rd.GetString(2)}:{rd.GetString(3)}", cnt, amount);
            Add($"account:{rd.GetString(6)}", cnt, amount);
        }

        return new Summary(rows);
    }

    public static async Task<(List<LegacyRecord>, Dictionary<string, string>)> ReadSqliteAsync(string path, CancellationToken ct)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString();
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync(ct);

        var records = new List<LegacyRecord>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, date, amount, payment_method, type, category, note, source, deleted_at, created_at, updated_at FROM records ORDER BY created_at, id";
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                records.Add(new LegacyRecord(
                    rd.GetString(0), rd.GetString(1), rd.GetInt64(2), rd.GetString(3), rd.GetString(4),
                    rd.IsDBNull(5) ? null : rd.GetString(5),
                    rd.IsDBNull(6) ? null : rd.GetString(6),
                    rd.GetString(7),
                    rd.IsDBNull(8) ? null : rd.GetValue(8),
                    rd.IsDBNull(9) ? null : rd.GetValue(9),
                    rd.IsDBNull(10) ? null : rd.GetValue(10)));
            }
        }

        var settings = new Dictionary<string, string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT key, value FROM settings";
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct)) settings[rd.GetString(0)] = rd.GetString(1);
        }

        return (records, settings);
    }
}
