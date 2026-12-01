using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Core.Infrastructure;

namespace AllMoneyBack.Web.Infrastructure;

/// <summary>Antiforgery 驗證失敗也回 { code, message, traceId }</summary>
public class AntiforgeryResultFilter : IAlwaysRunResultFilter, IOrderedFilter
{
    /// <summary>要早於 [ApiController] 的 ClientErrorResultFilter（-2000）把它轉成 ProblemDetails</summary>
    public int Order => -3000;

    public void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is IAntiforgeryValidationFailedResult)
        {
            context.Result = new ObjectResult(new
            {
                code = "ANTIFORGERY_FAILED",
                message = "頁面已過期，請重新整理後再試",
                traceId = context.HttpContext.TraceIdentifier,
            }) { StatusCode = 400 };
        }
    }

    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}
