using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Data;

/// <summary>[新增] 資料庫錯誤判斷（BUG-16：只有 unique 違反才視為名稱重複）</summary>
public static class DbErrors
{
    public const string UniqueViolation = "23505";
    public const string ForeignKeyViolation = "23503";

    public static bool IsUniqueViolation(DbUpdateException ex) => ex.InnerException is DbException { SqlState: UniqueViolation };

    /// <summary>[新增] 外鍵違反（並發刪除主／子分類，SA 7）</summary>
    public static bool IsForeignKeyViolation(DbUpdateException ex) => ex.InnerException is DbException { SqlState: ForeignKeyViolation };

    /// <summary>[新增] 違反的限制名稱（PostgresException.ConstraintName），用來區分 fk_record_account 與分類外鍵（SA 4.2）</summary>
    public static string? ConstraintName(DbUpdateException ex) => ConstraintName(ex.InnerException);

    public static string? ConstraintName(Exception? ex) => (ex as Npgsql.PostgresException)?.ConstraintName;

    /// <summary>[新增] 紀錄帳戶的複合外鍵名稱（V004）</summary>
    public const string RecordAccountFk = "fk_record_account";

    public static bool IsRecordAccountFk(DbUpdateException ex) => IsForeignKeyViolation(ex) && ConstraintName(ex) == RecordAccountFk;

    /// <summary>[新增] 轉帳兩個帳戶的複合外鍵名稱（V006）</summary>
    public const string TransferFromAccountFk = "fk_transfer_from_account";

    public const string TransferToAccountFk = "fk_transfer_to_account";

    /// <summary>[新增] 撞到轉帳帳戶外鍵時回傳是哪一邊（fromAccountId／toAccountId）；不是轉帳帳戶外鍵回 null</summary>
    public static string? TransferAccountFkField(DbUpdateException ex)
    {
        if (!IsForeignKeyViolation(ex)) return null;
        return ConstraintName(ex) switch
        {
            TransferFromAccountFk => "fromAccountId",
            TransferToAccountFk => "toAccountId",
            _ => null,
        };
    }

    /// <summary>[新增] V007：固定收支帳戶的複合外鍵名稱（刪除帳戶並發撞到時回 409，D99）</summary>
    public const string RecurringAccountFk = "fk_recurring_account";

    public const string RecurringToAccountFk = "fk_recurring_to_account";

    public static bool IsRecurringAccountFk(DbUpdateException ex)
        => IsForeignKeyViolation(ex) && ConstraintName(ex) is RecurringAccountFk or RecurringToAccountFk;

    /// <summary>[新增] 等不到鎖（SET LOCAL lock_timeout 逾時，隱私權政策與刪除帳號 SA D60）</summary>
    public const string LockNotAvailable = "55P03";

    /// <summary>[新增] plpgsql RAISE EXCEPTION 的預設 SqlState</summary>
    public const string RaiseException = "P0001";

    /// <summary>amb_delete_user 擋下主管理員時的訊息</summary>
    public const string OwnerCannotDeleteMessage = "OWNER_CANNOT_DELETE";

    public static bool IsLockTimeout(Exception? ex) => FindPostgres(ex) is { SqlState: LockNotAvailable };

    public static bool IsOwnerCannotDelete(Exception? ex)
        => FindPostgres(ex) is { SqlState: RaiseException, MessageText: OwnerCannotDeleteMessage };

    private static Npgsql.PostgresException? FindPostgres(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is Npgsql.PostgresException pg) return pg;
        return null;
    }
}
