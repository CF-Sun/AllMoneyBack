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

    public string BuildConnectionString(string? explicitConnectionString)
    {
        if (!string.IsNullOrWhiteSpace(explicitConnectionString)) return explicitConnectionString;
        var b = new NpgsqlConnectionStringBuilder
        {
            Host = Host ?? (string.IsNullOrEmpty(Instance) ? "localhost" : $"/cloudsql/{Instance}"),
            Port = Port,
            Database = Name,
            Username = User,
            Password = Password,
        };
        return b.ConnectionString;
    }
}
