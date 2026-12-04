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
}
