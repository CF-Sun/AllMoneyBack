using System.Diagnostics;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>[新增] 首頁儀表板（US-16～US-18，SA 4.1）</summary>
[ApiController]
[Route("api/dashboard")]
public class DashboardApiController(CurrentUser current, DashboardService dashboard, ILogger<DashboardApiController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string? month, [FromQuery] string? scope, [FromQuery] string? userId, [FromQuery] string? accountId, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var sw = Stopwatch.StartNew();
        var m = DashboardService.ParseMonth(month);
        if (!ReportService.TryParseScope(scope, out var s))
            throw AppException.Validation("檢視對象不正確", new Dictionary<string, string> { ["scope"] = "檢視對象不正確" });
        long? uid = null;
        if (s == ReportScope.User)
            uid = long.TryParse(userId, out var parsed)
                ? parsed
                : throw AppException.Validation("請選擇要查看的人", new Dictionary<string, string> { ["userId"] = "請選擇要查看的人" });

        var dto = await dashboard.BuildAsync(me.Id, m, s, uid, ApiHelpers.ParseOptionalAccountId(accountId), ct);
        logger.LogInformation("Dashboard built {ElapsedMs}", sw.ElapsedMilliseconds); // 可觀測性：elapsedMs
        return Ok(dto);
    }
}
