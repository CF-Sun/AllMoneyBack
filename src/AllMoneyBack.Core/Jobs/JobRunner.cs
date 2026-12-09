using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Jobs;

public enum JobOutcome
{
    Done,
    AlreadyRan,

    /// <summary>[新增] 另一個執行還在跑且未超過 12 分鐘（回 409 讓 Scheduler 依退避重試，BUG-09）</summary>
    Running,
}

/// <summary>
/// 排程防重複（SA 2.3、15.2）：先 INSERT job_run … ON CONFLICT DO NOTHING；
/// 插入 0 筆時，以單一條原子 UPDATE 接手 FAILED 或「RUNNING 且 started_at 超過 12 分鐘」的紀錄（attempts + 1）；
/// 仍是 0 筆就讀狀態：DONE 回 AlreadyRan、RUNNING 回 Running。
/// </summary>
public class JobRunner(IAppDb db, AppTime time)
{
    public static readonly IReadOnlyList<string> Names = ["backup", "purge-trash", "push-daily", "push-monthly", "recurring"]; // [調整] V007 加 recurring（D91）

    /// <summary>[新增] RUNNING 超過此時間視為失效，可接手重跑（SA 15.1 #3）</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(12);

    /// <summary>[新增] 最近一次 RunOnceAsync 的執行次數（job_run.attempts）</summary>
    public int Attempts { get; private set; }

    /// <summary>run_key：push-monthly 為「執行當月」（如 3/1 執行推 2 月報表時為 2026-03），其餘為台北日期（[調整] 註解依 SA 15.1 #9）</summary>
    public string RunKey(string jobName)
    {
        var today = time.Today;
        return jobName == "push-monthly" ? today.ToString("yyyy-MM") : DateRange.Fmt(today);
    }

    public async Task<JobOutcome> RunOnceAsync(string jobName, string runKey, Func<CancellationToken, Task<string?>> work, CancellationToken ct = default)
    {
        Attempts = 0;
        var inserted = await db.Database.ExecuteSqlAsync(
            $"INSERT INTO job_run (job_name, run_key, status) VALUES ({jobName}, {runKey}, 'RUNNING') ON CONFLICT DO NOTHING", ct);
        if (inserted == 0)
        {
            // 單一條 SQL 接手，不可先 SELECT 再 UPDATE（SA 15.2）
            var staleMinutes = (int)StaleAfter.TotalMinutes;
            var retried = await db.Database.ExecuteSqlAsync(
                $"""
                UPDATE job_run SET status = 'RUNNING', started_at = now(), finished_at = NULL, message = NULL, attempts = attempts + 1
                 WHERE job_name = {jobName} AND run_key = {runKey}
                   AND (status = 'FAILED' OR (status = 'RUNNING' AND started_at < now() - make_interval(mins => {staleMinutes})))
                """, ct);
            if (retried == 0)
            {
                var status = await db.JobRuns.AsNoTracking()
                    .Where(j => j.JobName == jobName && j.RunKey == runKey)
                    .Select(j => j.Status).FirstOrDefaultAsync(ct);
                return status == "RUNNING" ? JobOutcome.Running : JobOutcome.AlreadyRan;
            }
        }

        Attempts = await db.JobRuns.AsNoTracking()
            .Where(j => j.JobName == jobName && j.RunKey == runKey)
            .Select(j => (int)j.Attempts).FirstAsync(ct);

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
