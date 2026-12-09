using System.Text.Json;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AllMoneyBack.Core.Services;

/// <summary>刪除前顯示給本人的各類筆數（開頁當下的數字，C3）</summary>
public record DeletionSummary(int Records, int TrashRecords, int Accounts, int ChatMessages, int BudgetAlerts, bool HasSetting)
{
    /// <summary>[新增] V006：轉帳筆數（含垃圾桶）</summary>
    public int Transfers { get; init; }

    /// <summary>[新增] V007：固定收支設定筆數（不論狀態，D106）</summary>
    public int Recurrings { get; init; }
}

/// <summary>amb_delete_user 回傳的實際刪除筆數</summary>
public record DeletionResult(long Records, long TrashRecords, long Accounts, long ChatMessages, long BudgetAlerts)
{
    /// <summary>[新增] V006（D84）</summary>
    public long Transfers { get; init; }

    public long TrashTransfers { get; init; }

    /// <summary>[新增] V007（D106）</summary>
    public long Recurrings { get; init; }
}

/// <summary>
/// [新增] 自行刪除帳號（US-38，隱私權政策與刪除帳號 SA 8.1）。
/// 刪除邏輯只在資料庫函式 amb_delete_user（D50）；這裡只負責交易、鎖定逾時與錯誤轉換，不在 C# 另外刪任何表。
/// 命名刻意不用 Account，避免和 AccountService（帳戶＝錢放哪裡）混淆。
/// </summary>
public class UserDeletionService(IAppDb db, ILogger<UserDeletionService> logger)
{
    /// <summary>確認文字（C1）：去頭尾空白後完全等於「刪除」</summary>
    public const string ConfirmWord = "刪除";

    /// <summary>確認文字長度上限，超過直接視為不符（4.6）</summary>
    public const int ConfirmMaxLength = 10;

    public const string ActionSelfDelete = "USER_SELF_DELETE";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static bool IsConfirmTextValid(string? text)
        => text is not null && text.Length <= ConfirmMaxLength && text.Trim() == ConfirmWord;

    public async Task<DeletionSummary> SummaryAsync(long userId, CancellationToken ct = default)
    {
        var records = await db.Records.CountAsync(r => r.OwnerUserId == userId && r.DeletedAt == null, ct);
        var trash = await db.Records.CountAsync(r => r.OwnerUserId == userId && r.DeletedAt != null, ct);
        var accounts = await db.Accounts.CountAsync(a => a.UserId == userId, ct);
        var chats = await db.ChatMessages.CountAsync(c => c.UserId == userId, ct);
        var alerts = await db.BudgetAlerts.CountAsync(b => b.UserId == userId, ct);
        var setting = await db.UserSettings.AnyAsync(s => s.UserId == userId, ct);
        var transfers = await db.Transfers.CountAsync(t => t.UserId == userId, ct);
        var recurrings = await db.RecurringRules.CountAsync(r => r.UserId == userId, ct); // [新增] V007
        return new DeletionSummary(records, trash, accounts, chats, alerts, setting) { Transfers = transfers, Recurrings = recurrings };
    }

    /// <summary>
    /// 永久刪除本人。回傳 null＝使用者原本就不存在（D59，呼叫端視為成功）。
    /// 主管理員 → 422 OWNER_CANNOT_DELETE；等不到鎖 → 503 SERVICE_BUSY；其他資料庫錯誤原樣拋出（交易已回滾，什麼都沒刪）。
    /// </summary>
    public async Task<DeletionResult?> DeleteSelfAsync(long userId, CancellationToken ct = default)
    {
        string? json;
        try
        {
            json = await DbTx.RunAsync(db, async () =>
            {
                await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '5s'", ct);
                return await db.Database
                    .SqlQuery<string?>($"SELECT amb_delete_user({userId}, {ActionSelfDelete})::text AS \"Value\"")
                    .SingleAsync(ct);
            }, ct);
        }
        catch (Exception ex) when (DbErrors.IsOwnerCannotDelete(ex))
        {
            logger.LogInformation("Account deletion refused for owner userId={UserId}", userId);
            throw new AppException(ErrorCodes.OwnerCannotDelete, 422, "主管理員不能刪除帳號。若要停止使用，請先把主管理員移轉給其他人。");
        }
        catch (Exception ex) when (DbErrors.IsLockTimeout(ex))
        {
            logger.LogError(ex, "Account deletion lock timeout userId={UserId}", userId);
            throw new AppException(ErrorCodes.ServiceBusy, 503, "系統忙碌，請稍後再試。資料沒有被刪除。");
        }
        catch (Exception ex) when (ex is not AppException and not OperationCanceledException)
        {
            logger.LogError(ex, "Account deletion failed userId={UserId}", userId);
            throw;
        }

        db.ClearTracker(); // 被刪掉的實體不可再留在追蹤中
        if (json is null)
        {
            logger.LogInformation("Account deletion skipped, user already gone userId={UserId}", userId);
            return null;
        }

        // 還原備份後重做刪除時，依這行 log 找出編號（D61）；不含名稱、LINE 代碼、IP
        logger.LogInformation("Account deleted userId={UserId} action={Action}", userId, ActionSelfDelete);
        return JsonSerializer.Deserialize<DeletionResult>(json, JsonOpts);
    }
}
