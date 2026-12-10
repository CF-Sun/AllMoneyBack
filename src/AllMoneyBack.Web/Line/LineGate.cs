using System.Text.Json.Nodes;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Web.Line;

/// <summary>
/// [新增] V008：Webhook 事件共用的前置檢查（文字、照片、按鈕事件都走同一套，SA 收據照片 4.0）：
/// 事件去重 → 一對一 → 找使用者且已開通（否則回現行提示）。
/// </summary>
public static class LineGate
{
    /// <summary>LINE 重送時以 webhookEventId 去重；第一次看到回 true</summary>
    public static async Task<bool> FirstTimeAsync(IAppDb db, JsonObject ev, CancellationToken ct)
    {
        var eventId = Str(ev["webhookEventId"]);
        if (string.IsNullOrEmpty(eventId)) return true;
        var inserted = await db.Database.ExecuteSqlAsync(
            $"INSERT INTO line_webhook_event (webhook_event_id) VALUES ({eventId}) ON CONFLICT DO NOTHING", ct);
        return inserted > 0;
    }

    /// <summary>BUG-11／D15：群組、多人聊天室一律不回應</summary>
    public static bool IsOneToOne(JsonObject ev) => Str((ev["source"] as JsonObject)?["type"]) == "user";

    public static string? LineUserId(JsonObject ev) => Str((ev["source"] as JsonObject)?["userId"]);

    /// <summary>找已開通的使用者；找不到或未開通時回現行提示並回 null（D4、US-56-6）</summary>
    public static async Task<AppUser?> ActiveUserAsync(JsonObject ev, string replyToken, UserService users, ILineMessaging line, string baseUrl, CancellationToken ct)
    {
        var lineUserId = LineUserId(ev);
        var user = string.IsNullOrEmpty(lineUserId) ? null : await users.FindByLineIdAsync(lineUserId, ct);
        if (user is null)
        {
            await line.ReplyAsync(replyToken, [LineMessages.Text($"請先到網站用 LINE 登入並等候開通：{baseUrl}")], ct);
            return null;
        }

        if (user.Status != UserStatus.Active)
        {
            var msg = user.Status == UserStatus.Disabled ? "帳號已停用，無法記帳。" : "帳號尚未開通，無法記帳，請等候管理員開通。";
            await line.ReplyAsync(replyToken, [LineMessages.Text(msg)], ct);
            return null;
        }

        return user;
    }

    public static bool IsImage(JsonObject ev) => Str(ev["type"]) == "message" && Str((ev["message"] as JsonObject)?["type"]) == "image";

    public static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
}
