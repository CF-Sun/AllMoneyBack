using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Jobs;

public enum JobOutcome
{
    Done,
    AlreadyRan,
}

/// <summary>
/// 排程防重複（SA 2.3）：先 INSERT job_run … ON CONFLICT DO NOTHING；
/// 插入 0 筆代表已執行過；FAILED 時允許重試覆寫。
/// </summary>
public class JobRunner(IAppDb db, AppTime time)
{
    public static readonly IReadOnlyList<string> Names = ["backup", "purge-trash", "push-daily", "push-monthly"];

    /// <summary>run_key：月報為上個月份（如 2026-11），其餘為台北日期</summary>
    public string RunKey(string jobName)
    {
        var today = time.Today;
        return jobName == "push-monthly" ? today.ToString("yyyy-MM") : DateRange.Fmt(today);
    }

    public async Task<JobOutcome> RunOnceAsync(string jobName, string runKey, Func<CancellationToken, Task<string?>> work, CancellationToken ct = default)
    {
        var inserted = await db.Database.ExecuteSqlAsync(
            $"INSERT INTO job_run (job_name, run_key, status) VALUES ({jobName}, {runKey}, 'RUNNING') ON CONFLICT DO NOTHING", ct);
        if (inserted == 0)
        {
            var retried = await db.Database.ExecuteSqlAsync(
                $"UPDATE job_run SET status = 'RUNNING', started_at = now(), finished_at = NULL, message = NULL WHERE job_name = {jobName} AND run_key = {runKey} AND status = 'FAILED'", ct);
            if (retried == 0) return JobOutcome.AlreadyRan;
        }

        try
        {
            var message = await work(ct);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE job_run SET status = 'DONE', finished_at = now(), message = {message} WHERE job_name = {jobName} AND run_key = {runKey}", ct);
            return JobOutcome.Done;
        }
        catch (Exception ex)
        {
            var msg = ex.Message.Length > 2000 ? ex.Message[..2000] : ex.Message;
            await db.Database.ExecuteSqlAsync(
                $"UPDATE job_run SET status = 'FAILED', finished_at = now(), message = {msg} WHERE job_name = {jobName} AND run_key = {runKey}",
                CancellationToken.None);
            throw;
        }
    }
}
