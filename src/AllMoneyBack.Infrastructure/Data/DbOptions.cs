using Npgsql;

namespace AllMoneyBack.Infrastructure;

/// <summary>
/// 資料庫設定。可直接給 ConnectionStrings:Default，
/// 或在 Cloud Run 用 Db__Instance（project:region:instance）＋ Db__Name／Db__User／Db__Password，
/// 透過 Cloud SQL 連接器 Unix socket（/cloudsql/{instance}）連線（SA 14.7）。
/// </summary>
public class DbOptions
{
    public string? Instance { get; set; }
    public string Name { get; set; } = "allmoneyback";
    public string User { get; set; } = "amb_app";
    public string? Password { get; set; }
    public string? Host { get; set; }
    public int Port { get; set; } = 5432;

    public (string Project, string Region, string Instance)? InstanceParts
    {
        get
        {
            var parts = Instance?.Split(':');
            return parts is { Length: 3 } ? (parts[0], parts[1], parts[2]) : null;
        }
    }

    /// <summary>[新增] SA 15.7：連線池上限 10（2 個執行個體 × 10 加 Migrator，仍在 db-f1-micro 約 25 條連線內）</summary>
    public const int MaxPoolSize = 10;

    public string BuildConnectionString(string? explicitConnectionString)
    {
        if (!string.IsNullOrWhiteSpace(explicitConnectionString))
        {
            // 完整連線字串有自行指定 Maximum Pool Size 時尊重；沒指定才套用 10
            var e = new NpgsqlConnectionStringBuilder(explicitConnectionString);
            if (!HasMaxPoolSize(explicitConnectionString)) e.MaxPoolSize = MaxPoolSize;
            return e.ConnectionString;
        }

        var b = new NpgsqlConnectionStringBuilder
        {
            Host = Host ?? (string.IsNullOrEmpty(Instance) ? "localhost" : $"/cloudsql/{Instance}"),
            Port = Port,
            Database = Name,
            Username = User,
            Password = Password,
            MaxPoolSize = MaxPoolSize,
        };
        return b.ConnectionString;
    }

    private static bool HasMaxPoolSize(string cs)
    {
        var keys = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = cs }.Keys.Cast<string>();
        return keys.Any(k => k.Replace(" ", "").Equals("MaximumPoolSize", StringComparison.OrdinalIgnoreCase)
                             || k.Replace(" ", "").Equals("MaxPoolSize", StringComparison.OrdinalIgnoreCase));
    }
}
