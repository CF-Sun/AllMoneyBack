using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers;

/// <summary>
/// [新增] 自行刪除帳號（US-38，隱私權政策與刪除帳號 SA 4.5～4.7、D55）：伺服器端表單，不靠 JavaScript。
/// 使用者編號只從 Cookie 取得，表單沒有 userId 欄位（防 IDOR，R3）。
/// </summary>
public class AccountDeletionController(CurrentUser current, UserDeletionService deletion) : Controller
{
    public const string DeletedPath = "/account/deleted";

    [HttpGet("/account/delete")]
    [Authorize(Policy = Policies.Signed)]
    public async Task<IActionResult> Delete(CancellationToken ct)
    {
        var user = await current.GetAsync(ct);
        if (user is null) return await GoneAsync();
        return await PageAsync(user, null, null, 200, ct);
    }

    [HttpPost("/account/delete")]
    [Authorize(Policy = Policies.Signed)]
    public async Task<IActionResult> DeleteConfirm([FromForm] string? confirmText, CancellationToken ct)
    {
        var user = await current.GetAsync(ct);
        if (user is null) return await GoneAsync(); // D59：另一台裝置剛刪完

        if (user.Role == UserRole.Owner)
            return await PageAsync(user, null, null, StatusCodes.Status422UnprocessableEntity, ct); // R1：畫面層先擋，函式也會擋

        if (!UserDeletionService.IsConfirmTextValid(confirmText))
            return await PageAsync(user, "請輸入「刪除」兩個字", confirmText, StatusCodes.Status400BadRequest, ct);

        try
        {
            await deletion.DeleteSelfAsync(user.Id, ct); // null＝原本就不存在，同樣視為成功
        }
        catch (AppException ex) when (ex.Code is ErrorCodes.OwnerCannotDelete or ErrorCodes.ServiceBusy)
        {
            return await PageAsync(user, ex.Code == ErrorCodes.ServiceBusy ? ex.Message : null, confirmText, ex.HttpStatus, ct);
        }

        return await GoneAsync();
    }

    [HttpGet(DeletedPath)]
    [AllowAnonymous]
    public IActionResult Deleted() => View("Deleted");

    /// <summary>登出（交易成功之後才做），303 到完成頁</summary>
    private async Task<IActionResult> GoneAsync()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        Response.Headers.Location = DeletedPath;
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    private async Task<IActionResult> PageAsync(AppUser user, string? error, string? confirmText, int status, CancellationToken ct)
    {
        var isOwner = user.Role == UserRole.Owner;
        var summary = isOwner ? null : await deletion.SummaryAsync(user.Id, ct);
        ViewData["Title"] = "刪除帳號";
        ViewData["Page"] = "Settings";
        ViewData["Deletion"] = new DeletionPageModel(isOwner, user.Status == UserStatus.Active, summary, error, confirmText);
        var view = View("Delete", user);
        view.StatusCode = status;
        return view;
    }
}

/// <summary>刪除頁的內容。頁面 Model 維持 AppUser，讓已開通者能套用 _Layout（導覽列）</summary>
public record DeletionPageModel(bool IsOwner, bool IsActive, DeletionSummary? Summary, string? Error, string? ConfirmText);
