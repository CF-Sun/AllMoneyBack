using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>個人設定（只改自己的 user_setting）</summary>
[ApiController]
[Route("api/settings")]
public class SettingsApiController(CurrentUser current, SettingService settings, ILineMessaging line, IClaudeClient claude) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var s = await settings.GetAsync(me.Id, ct);
        return Ok(new { s.MonthlyBudget, s.PushDaily, s.PushMonthly, lineConfigured = line.IsConfigured, claudeConfigured = claude.IsConfigured });
    }

    [HttpPut]
    public async Task<IActionResult> Put([FromBody] SettingsRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await settings.UpdateAsync(me.Id, new SettingPatch(req.MonthlyBudget, req.PushDaily, req.PushMonthly), ct));
    }
}
