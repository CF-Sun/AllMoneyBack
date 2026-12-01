using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers;

/// <summary>Cloud Scheduler 以 OIDC 呼叫的排程端點（SA 2.3）。失敗回 500 讓 Scheduler 重試。</summary>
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
                var (records, events) = await services.GetRequiredService<RecordService>().PurgeAsync(c);
                return $"purged {records} records, {events} webhook events";
            },
            "push-daily" => async c => await services.GetRequiredService<PushJobs>().DailyAsync(c),
            "push-monthly" => async c => await services.GetRequiredService<PushJobs>().MonthlyAsync(c),
            _ => null,
        };
        if (work is null) return NotFound(new { code = "NOT_FOUND", message = "未知的排程" });

        var key = runner.RunKey(name);
        try
        {
            var outcome = await runner.RunOnceAsync(name, key, work, ct);
            return Ok(new { job = name, runKey = key, outcome = outcome == JobOutcome.Done ? "done" : "already-ran" });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Job {Job} {RunKey} failed", name, key);
            return StatusCode(500, new { code = "JOB_FAILED", message = ex.Message });
        }
    }
}
