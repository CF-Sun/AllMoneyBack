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
    /// <summary>
    /// [調整] 登入頁（US-39-4、D58）：原本直接轉去 LINE，改成顯示品牌、「用 LINE 登入」與政策連結，按下按鈕才發起 LINE 登入。
    /// returnUrl 只接受站內白名單（ReturnUrls.Safe）；Cookie 驗證導來時是 ReturnUrl，模型繫結不分大小寫。
    /// </summary>
    [HttpGet("login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromQuery] string? returnUrl = null)
    {
        var safe = ReturnUrls.Safe(returnUrl);
        if (User.Identity?.IsAuthenticated == true)
        {
            if (await current.GetAsync() is { } user) return Redirect(ReturnUrls.AfterLogin(user.Status, safe));

            // [調整] BUG-10：Cookie 對應的使用者已被刪 → 先登出清 Cookie，再走一般登入流程
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }

        var lineUrl = safe is null ? "/auth/login/line" : "/auth/login/line?returnUrl=" + Uri.EscapeDataString(safe);
        return View("Login", new LoginModel(lineUrl));
    }

    /// <summary>[新增] 發起 LINE 登入（原本 /auth/login 的 Challenge）。returnUrl 存進 AuthenticationProperties，由 OnTokenValidated 決定去處</summary>
    [HttpGet("login/line")]
    [AllowAnonymous]
    public async Task<IActionResult> LoginLine([FromQuery] string? returnUrl = null)
    {
        if (await schemes.GetSchemeAsync(AuthSchemes.Line) is null)
            return View("Message", new MessageModel("LINE 登入尚未設定", "請系統管理者設定 Line:Login:ChannelId 與 ChannelSecret。", "回到登入頁", "/auth/login"));

        var props = new AuthenticationProperties { RedirectUri = "/" };
        if (ReturnUrls.Safe(returnUrl) is { } safe) props.Items[ReturnUrls.ItemKey] = safe;
        return Challenge(props, AuthSchemes.Line);
    }

    /// <summary>
    /// 僅限本機開發（Development 且 App:DevLogin=true）：模擬 LINE 登入，方便在沒有 LINE channel 時測試。正式環境不會註冊。
    /// </summary>
    [HttpGet("dev-login")]
    [AllowAnonymous]
    public async Task<IActionResult> DevLogin([FromQuery] string lineUserId = "Udev0001", [FromQuery] string name = "開發者", [FromQuery] string? returnUrl = null)
    {
        if (!env.IsDevelopment() || !config.GetValue<bool>("App:DevLogin")) return NotFound();
        var user = await users.SignInAsync(lineUserId, name, null);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        return Redirect(ReturnUrls.AfterLogin(user.Status, returnUrl));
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

/// <summary>[新增] 登入頁：LineUrl 已帶上安全的 returnUrl</summary>
public record LoginModel(string LineUrl);
