using AllMoneyBack.Core.Domain;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers;

/// <summary>Razor 頁面。資料由各頁 JS 呼叫 /api/*。</summary>
public class PagesController(CurrentUser current) : Controller
{
    /// <summary>[調整] 首頁＝儀表板（US-16）</summary>
    [HttpGet("/")]
    public Task<IActionResult> Home() => PageAsync("Dashboard", "首頁");

    [HttpGet("/records")]
    public Task<IActionResult> Records() => PageAsync("Records", "帳務紀錄");

    [HttpGet("/reports")]
    public Task<IActionResult> Reports() => PageAsync("Reports", "報表");

    [HttpGet("/trash")]
    public Task<IActionResult> Trash() => PageAsync("Trash", "垃圾桶");

    /// <summary>[新增] V006：單一帳戶明細（US-46）。頁面本身不查資料，JS 呼叫 statement API</summary>
    [HttpGet("/accounts/{id:int}")]
    public Task<IActionResult> AccountStatement(int id)
    {
        ViewData["AccountId"] = id;
        return PageAsync("AccountStatement", "帳戶明細");
    }

    [HttpGet("/settings")]
    public Task<IActionResult> Settings() => PageAsync("Settings", "設定");

    [HttpGet("/admin/users")]
    [Authorize(Policy = Policies.OwnerOnly)]
    public Task<IActionResult> AdminUsers() => PageAsync("AdminUsers", "帳號管理");

    [HttpGet("/admin/categories")]
    [Authorize(Policy = Policies.CategoryManager)]
    public Task<IActionResult> AdminCategories() => PageAsync("AdminCategories", "分類維護");

    /// <summary>[調整] 舊網址轉到分類維護（D28）</summary>
    [HttpGet("/admin/lookups")]
    public IActionResult AdminLookups() => Redirect("/admin/categories");

    /// <summary>待開通／已拒絕／已停用：只顯示狀態，沒有選單、沒有任何資料（US-02）</summary>
    [HttpGet("/pending")]
    [Authorize(Policy = Policies.Signed)]
    public async Task<IActionResult> Pending()
    {
        var user = await current.GetAsync();
        if (user is null)
        {
            // [調整] BUG-10：Cookie 有效但使用者列已不存在 → 先登出清 Cookie，避免 / ↔ /pending ↔ /auth/login 無限轉址
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Redirect("/auth/login");
        }

        if (user.Status == UserStatus.Active) return Redirect("/");
        var text = user.Status switch
        {
            UserStatus.Rejected => "您的申請未獲同意",
            UserStatus.Disabled => "帳號已停用",
            _ => "等待管理員開通",
        };
        return View("Pending", text);
    }

    private async Task<IActionResult> PageAsync(string view, string title)
    {
        var user = await current.GetAsync();
        ViewData["Title"] = title;
        ViewData["Page"] = view;
        return View(view, user!);
    }
}
