namespace AllMoneyBack.Core.Data;

/// <summary>
/// [新增] 交易輔助（BUG-17、BUG-08）：業務異動與稽核要嘛一起寫入、要嘛都不寫。
/// 已在交易中時直接沿用外層交易；失敗時清掉 ChangeTracker，避免殘留的異動被之後的 SaveChanges 寫進去（BUG-01）。
/// </summary>
public static class DbTx
{
    public static async Task<T> RunAsync<T>(IAppDb db, Func<Task<T>> body, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is not null) return await body();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            var result = await body();
            await tx.CommitAsync(ct);
            return result;
        }
        catch
        {
            db.ClearTracker();
            throw;
        }
    }

    public static Task RunAsync(IAppDb db, Func<Task> body, CancellationToken ct = default)
        => RunAsync(db, async () =>
        {
            await body();
            return true;
        }, ct);
}
