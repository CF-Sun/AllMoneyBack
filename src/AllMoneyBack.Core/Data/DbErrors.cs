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
}
