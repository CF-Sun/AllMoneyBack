using System.Net;
using System.Text.Json;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;

namespace AllMoneyBack.Core.Services;

/// <summary>稽核來源（audit_log.source）</summary>
public static class AuditSources
{
    public const string Web = "WEB";
    public const string Bot = "BOT";
    public const string Chat = "CHAT";
    public const string Job = "JOB";
    public const string Migration = "MIGRATION";

    /// <summary>紀錄來源 → 稽核來源</summary>
    public static string FromRecordSource(string source) => source switch
    {
        RecordSources.Line => Bot,
        RecordSources.LinePhoto => Bot, // [新增] V008（D116）
        RecordSources.WebChat => Chat,
        RecordSources.Recurring => Job, // [新增] V007：固定收支自動產生由排程或立即產生寫入（D104）
        _ => Web,
    };
}

/// <summary>寫入 audit_log（帳號狀態、方式／分類異動、紀錄修改與刪除）</summary>
public class AuditService(IAppDb db)
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    /// <summary>目前請求的來源 IP（由 Web 層設定）</summary>
    public IPAddress? IpAddress { get; set; }

    /// <summary>加入一筆稽核紀錄到變更追蹤，呼叫端負責 SaveChanges（與業務異動同一次儲存）</summary>
    public void Add(long? actorUserId, string source, string action, string entityType, string entityId,
        object? before = null, object? after = null)
    {
        db.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorUserId,
            Source = source,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            BeforeData = before is null ? null : JsonSerializer.SerializeToDocument(before, JsonOpts),
            AfterData = after is null ? null : JsonSerializer.SerializeToDocument(after, JsonOpts),
            IpAddress = IpAddress,
        });
    }
}
