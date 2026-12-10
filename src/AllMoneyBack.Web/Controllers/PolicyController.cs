using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace AllMoneyBack.Web.Controllers;

/// <summary>
/// [新增] 公開頁（US-39，隱私權政策與刪除帳號 SA 2.4、4.1、4.2）：不用登入、不查資料庫，Google 的檢查程式抓得到。
/// Play Console 的「隱私權政策」填 /privacy，「刪除帳號網址」填 /privacy/account-deletion（D56）。
/// </summary>
[AllowAnonymous]
public class PolicyController(IOptions<OperatorOptions> op) : Controller
{
    /// <summary>政策內文最後更新日（P3：修改內文時同一個 PR 更新這裡）</summary>
    public const string LastUpdated = "2026-12-10"; // [調整] V008：隱私權政策、刪除帳號說明加入照片記帳（上線日如不同，部署前改成上線日，SA 收據照片 D131）

    [HttpGet("/privacy")]
    public IActionResult Privacy() => View("Privacy", Model());

    [HttpGet("/privacy/account-deletion")]
    public IActionResult AccountDeletion() => View("AccountDeletion", Model());

    // 只用 Cookie 是否存在來決定頁首按鈕（回到 App／用 LINE 登入），不讀任何使用者資料
    private PolicyModel Model() => new(op.Value, User.Identity?.IsAuthenticated == true, LastUpdated);
}

public record PolicyModel(OperatorOptions Operator, bool SignedIn, string LastUpdated);
