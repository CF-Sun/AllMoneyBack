using System.Diagnostics;
using AllMoneyBack.Core.Errors;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Web.Infrastructure;

/// <summary>錯誤一律回 { code, message, traceId }（SA 6.1）</summary>
public class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken ct)
    {
        var traceId = Activity.Current?.Id ?? http.TraceIdentifier;
        int status;
        object body;
        switch (exception)
        {
            case AppException app:
                status = app.HttpStatus;
                body = new { code = app.Code, message = app.Message, traceId, errors = app.Errors };
                break;
            case DbUpdateConcurrencyException:
                status = 409;
                body = new { code = ErrorCodes.ConcurrencyConflict, message = "資料已被其他人修改，請重新整理後再試", traceId };
                break;
            case BadHttpRequestException bad:
                status = bad.StatusCode;
                body = new { code = ErrorCodes.ValidationFailed, message = "請求格式錯誤", traceId };
                break;
            default:
                logger.LogError(exception, "Unhandled exception");
                status = 500;
                body = new { code = "INTERNAL_ERROR", message = "系統發生錯誤，請稍後再試", traceId };
                break;
        }

        http.Response.StatusCode = status;
        await http.Response.WriteAsJsonAsync(body, ct);
        return true;
    }

    public static Task WriteErrorAsync(HttpContext http, int status, string code, string message)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(new { code, message, traceId = Activity.Current?.Id ?? http.TraceIdentifier });
    }
}
