using System.Text.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Chat;

/// <summary>對話上下文中的一則訊息。Kind：turn = 使用者的一句話（一輪起點）、part = 其餘</summary>
public record StoredMessage(string Role, JsonNode Content, string Kind);

/// <summary>對話上下文（照搬現行 history.ts：保留最近 10 輪，每人每通道最多 120 列）</summary>
public class ChatHistory(IAppDb db)
{
    public const int MaxTurns = 10;
    public const int MaxRowsPerSession = 120;

    /// <summary>從第 N 個 turn 起切，確保 tool_use／tool_result 成對</summary>
    public static IReadOnlyList<StoredMessage> SliceRecentTurns(IReadOnlyList<StoredMessage> messages, int maxTurns = MaxTurns)
    {
        var turnIdx = messages.Select((m, i) => (m, i)).Where(x => x.m.Kind == "turn").Select(x => x.i).ToList();
        var start = turnIdx.Count > maxTurns ? turnIdx[^maxTurns] : 0;
        return messages.Skip(start).ToList();
    }

    /// <summary>[新增] V008：內容中有 "type":"image"（或 base64 影像來源）就視為影像</summary>
    public static bool ContainsImage(JsonNode? content)
    {
        var json = content?.ToJsonString() ?? "";
        return json.Contains("\"type\":\"image\"", StringComparison.Ordinal) || json.Contains("\"media_type\":\"image/", StringComparison.Ordinal);
    }

    public async Task<IReadOnlyList<StoredMessage>> LoadAsync(long userId, string channel, CancellationToken ct = default)
    {
        var rows = await db.ChatMessages.AsNoTracking()
            .Where(m => m.UserId == userId && m.Channel == channel)
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Take(MaxRowsPerSession)
            .ToListAsync(ct);
        rows.Reverse();
        var parsed = rows.Select(r => new StoredMessage(r.Role, JsonNode.Parse(r.Content.RootElement.GetRawText())!, r.Kind)).ToList();
        return SliceRecentTurns(parsed);
    }

    public async Task AppendAsync(long userId, string channel, IReadOnlyList<StoredMessage> messages, CancellationToken ct = default)
    {
        // [新增] V008：照片絕不寫進對話上下文（US-63、SA 收據照片 5.9 程式防呆）
        if (messages.Any(m => ContainsImage(m.Content)))
            throw new InvalidOperationException("對話上下文不可包含影像內容");

        // [新增] BUG-01：只寫入對話訊息，先丟掉 ChangeTracker 中其他尚未儲存的異動（例如驗證失敗的紀錄修改）
        db.ClearTracker();
        var baseTime = DateTimeOffset.UtcNow;
        var i = 0;
        foreach (var m in messages)
        {
            db.ChatMessages.Add(new ChatMessage
            {
                UserId = userId,
                Channel = channel,
                Role = m.Role,
                Kind = m.Kind,
                Content = JsonDocument.Parse(m.Content.ToJsonString()),
                CreatedAt = baseTime.AddTicks(i++), // 保持寫入順序
            });
        }

        await db.SaveChangesAsync(ct);
        db.ClearTracker();

        // 修剪過舊的訊息，避免無限成長
        var keepFrom = await db.ChatMessages
            .Where(m => m.UserId == userId && m.Channel == channel)
            .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
            .Skip(MaxRowsPerSession - 1)
            .Select(m => (long?)m.Id)
            .FirstOrDefaultAsync(ct);
        if (keepFrom is { } minId)
        {
            await db.ChatMessages.Where(m => m.UserId == userId && m.Channel == channel && m.Id < minId)
                .ExecuteDeleteAsync(ct);
        }
    }
}
