using AllMoneyBack.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace AllMoneyBack.Tests.Shared;

/// <summary>
/// 整合測試用 PostgreSQL：每個 fixture 建一個新資料庫並套用 Migrations，結束後刪除。
/// 連線由環境變數 AMB_TEST_PG 提供（例如 Host=localhost;Username=postgres;Password=postgres），
/// 沒設定時相關測試標記為 Ignored（CI 以 PostgreSQL service container 提供）。
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    public string ConnectionString { get; }
    private readonly string _admin;
    private readonly string _name;

    private TestDatabase(string admin, string name, string cs)
    {
        _admin = admin;
        _name = name;
        ConnectionString = cs;
    }

    public static string? ServerConnectionString => Environment.GetEnvironmentVariable("AMB_TEST_PG");

    /// <summary>建立測試資料庫；targetMigration 有給時只套用到該版（例如 V003 轉換測試先停在 V002）</summary>
    public static async Task<TestDatabase> CreateAsync(string? targetMigration = null)
    {
        var server = ServerConnectionString;
        if (string.IsNullOrEmpty(server)) Assert.Ignore("未設定 AMB_TEST_PG，略過 PostgreSQL 整合測試");

        var name = "amb_test_" + Guid.NewGuid().ToString("N")[..12];
        await using (var conn = new NpgsqlConnection(server))
        {
            await conn.OpenAsync();
            // 資料庫名稱由程式產生（英數），非外部輸入
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE {name}", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        var cs = new NpgsqlConnectionStringBuilder(server) { Database = name, Pooling = false }.ConnectionString;
        var tdb = new TestDatabase(server!, name, cs);
        await tdb.MigrateToAsync(targetMigration);
        return tdb;
    }

    /// <summary>套用（或回退）到指定 Migration；null = 最新版</summary>
    public async Task MigrateToAsync(string? targetMigration)
    {
        await using var db = CreateContext(ConnectionString);
        await db.GetService<IMigrator>().MigrateAsync(targetMigration);
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteScalarAsync();
    }

    public static AppDbContext CreateContext(string cs)
        => new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(cs).Options);

    public AppDbContext CreateContext() => CreateContext(ConnectionString);

    public async Task ExecAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var conn = new NpgsqlConnection(_admin);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS {_name} WITH (FORCE)", conn);
        await cmd.ExecuteNonQueryAsync();
    }
}
