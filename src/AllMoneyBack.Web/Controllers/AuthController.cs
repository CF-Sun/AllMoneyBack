using System.Security.Claims;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers;

/// <summary>LINE 登入（US-01）。原本的單一密碼登入已移除。</summary>
[Route("auth")]
public class AuthController(IAuthenticationSchemeProvider schemes, IWebHostEnvironment env, IConfiguration config, UserService users, CurrentUser current) : Controller
{
    [HttpGet("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login()
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            if (await current.GetAsync() is not null) return Redirect("/records");

            // [調整] BUG-10：Cookie 對應的使用者已被刪 → 先登出清 Cookie，再走一般登入流程
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }

        if (await schemes.GetSchemeAsync(AuthSchemes.Line) is null)
            return View("Message", new MessageModel("LINE 登入尚未設定", "請系統管理者設定 Line:Login:ChannelId 與 ChannelSecret。", "重新整理", "/auth/login"));
        return Challenge(new AuthenticationProperties { RedirectUri = "/records" }, AuthSchemes.Line);
    }

    /// <summary>
    /// 僅限本機開發（Development 且 App:DevLogin=true）：模擬 LINE 登入，方便在沒有 LINE channel 時測試。正式環境不會註冊。
    /// </summary>
    [HttpGet("dev-login")]
    [AllowAnonymous]
    public async Task<IActionResult> DevLogin([FromQuery] string lineUserId = "Udev0001", [FromQuery] string name = "開發者")
    {
        if (!env.IsDevelopment() || !config.GetValue<bool>("App:DevLogin")) return NotFound();
        var user = await users.SignInAsync(lineUserId, name, null);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        return Redirect(user.Status == AllMoneyBack.Core.Domain.UserStatus.Active ? "/records" : "/pending");
    }

    [HttpGet("failed")]
    [AllowAnonymous]
    public IActionResult Failed() => View("Message", new MessageModel("登入失敗", "LINE 登入未完成（可能取消了授權，或連線逾時）。", "重新登入", "/auth/login"));

    [HttpGet("signed-out")]
    [AllowAnonymous]
    public IActionResult SignedOut() => View("Message", new MessageModel("已登出", "您已登出 AllMoneyBack。", "用 LINE 登入", "/auth/login"));

    [HttpPost("logout")]
    [Authorize(Policy = Policies.Signed)]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Redirect("/auth/signed-out");
    }
}

public record MessageModel(string Title, string Body, string LinkText, string LinkUrl);
