using System.Text;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>報表與 CSV（US-15：我自己／指定某人／全部人合計，只能看）</summary>
[ApiController]
[Route("api/reports")]
public class ReportsApiController(CurrentUser current, ReportService reports) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] string? scope, [FromQuery] long? userId, [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? accountId, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await reports.BuildAsync(me.Id, Query(scope, userId, from, to, accountId), ct));
    }

    [HttpGet("export")]
    public async Task<IActionResult> Export([FromQuery] string? scope, [FromQuery] long? userId, [FromQuery] string? from, [FromQuery] string? to,
        [FromQuery] string? accountId, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var q = Query(scope, userId, from, to, accountId);
        var csv = await reports.BuildCsvAsync(me.Id, q, ct);
        // 伺服器不留檔；Content-Disposition: attachment
        return File(new UTF8Encoding(false).GetBytes(csv), "text/csv; charset=utf-8", ReportService.CsvFileName(q));
    }

    private static ReportQuery Query(string? scope, long? userId, string? from, string? to, string? accountId)
    {
        if (!ReportService.TryParseScope(scope, out var s)) throw AppException.Validation("scope 需為 me、user 或 all");
        if (s == ReportScope.User && userId is null) throw AppException.Validation("請選擇要查看的人");
        return new ReportQuery(s, userId, ApiHelpers.ParseDate(from, "from"), ApiHelpers.ParseDate(to, "to"), ApiHelpers.ParseOptionalAccountId(accountId));
    }
}
