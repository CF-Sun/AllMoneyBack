using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers;

/// <summary>Cloud Scheduler 以 OIDC 呼叫的排程端點（SA 2.3、15.5）。失敗回 500、執行中回 409，讓 Scheduler 重試。</summary>
[ApiController]
[Authorize(Policy = Policies.Scheduler)]
[IgnoreAntiforgeryToken]
public class JobsController(JobRunner runner, IServiceProvider services, ILogger<JobsController> logger) : ControllerBase
{
    [HttpPost("/internal/jobs/{name}")]
    public async Task<IActionResult> Run(string name, CancellationToken ct)
    {
        Func<CancellationToken, Task<string?>>? work = name switch
        {
            "backup" => async c => await services.GetRequiredService<BackupJob>().RunAsync(c),
            "purge-trash" => async c =>
            {
                // [調整] V008：多清過期的確認卡片與 400 天前的照片用量（SA 收據照片 4.8）
                var r = await services.GetRequiredService<RecordService>().PurgeEverythingAsync(c);
                return $"purged {r.Records} records, {r.Transfers} transfers, {r.WebhookEvents} webhook events, {r.ReceiptDrafts} receipt drafts";
            },
            "push-daily" => async c => await services.GetRequiredService<PushJobs>().DailyAsync(c),
            "push-monthly" => async c => await services.GetRequiredService<PushJobs>().MonthlyAsync(c),
            "recurring" => async c => await services.GetRequiredService<RecurringService>().RunDailyAsync(c), // [新增] V007（D91）
            _ => null,
        };
        if (work is null) return NotFound(new { code = "NOT_FOUND", message = "未知的排程" });

        var key = runner.RunKey(name);
        try
        {
            var outcome = await runner.RunOnceAsync(name, key, work, ct);
            return outcome switch
            {
                JobOutcome.Done => Ok(new { job = name, runKey = key, outcome = "done", attempts = runner.Attempts }),
                // [新增] BUG-09：執行中且未超過 12 分鐘 → 409，讓 Scheduler 依退避重試（SA 15.5）
                JobOutcome.Running => Conflict(new { code = ErrorCodes.JobRunning, message = "工作執行中，請稍後再試", job = name, runKey = key }),
                _ => Ok(new { job = name, runKey = key, outcome = "already-ran" }),
            };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // [調整] 逾時（TaskCanceledException）也回 500 JOB_FAILED（SA 15.7：以 ct.IsCancellationRequested 判斷取消）
            logger.LogError(ex, "Job {Job} {RunKey} failed", name, key);
            return StatusCode(500, new { code = "JOB_FAILED", message = ex.Message });
        }
    }
}
